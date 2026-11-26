using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Apex.Actors;
using Apex.Distribution;
using Apex.Persistence;
using Apex.Routing;
using Apex.Time;
using Apex.Timers;

namespace Apex.Demo;

/// <summary>
/// [87] 归属判定：同一个库里的定时器和 outbox，只由它们的属主节点装上。
///
/// <para>
/// 断言的靶子是「恢复出了多少条」而不是「能起来」：两台节点各装一遍全库时，
/// 服务不会报错、日志也看不出异常，症状只在业务上——同一个玩家两份时间轮、
/// 两次发奖、两份被同时激活的 Actor 状态。所以只能用计数去钉住它。
/// </para>
///
/// <para>
/// 反向断言同样重要：<b>跳过不等于删除</b>。被跳过的那部分必须仍在库里，
/// 否则「两台节点各自跳过一半」就变成了两边都把对方那一半丢了。
/// </para>
/// </summary>
internal static class SelfTestPlacement
{
    internal static async Task RunAsync()
    {
        PlacementPredicate();
        await TimerRecoveryRespectsPlacementAsync().ConfigureAwait(false);
        await OutboxRecoveryRespectsPlacementAsync().ConfigureAwait(false);
    }

    // ── 判据本身 ──────────────────────────────────────────────
    private static void PlacementPredicate()
    {
        Check("[87] 单机放置不判归属", ActorPlacement.Local.IsSingleNode
            && ActorPlacement.Local.IsLocal(ActorId.Player(1))
            && ActorPlacement.Local.IsLocal(ActorId.Room(7)));

        // 拓扑只登记了 player/room，且都在本 zone/本 node
        var topology = new TopologyOwnership("z1", ZoneOf, NodeOf);
        Check("[87] 拓扑登记在本地 zone 的 kind 算本地", topology.IsOwnedLocally("player"));
        Check("[87] 拓扑没登记的 kind 一律不算本地（宁可报错也不猜）", !topology.IsOwnedLocally("guild"));

        // 只靠 kind 判定：没有 uid 环
        var kindOnly = new ActorPlacement(topology, null);
        Check("[87] 只有拓扑时 player 归本地", kindOnly.IsLocal(ActorId.Player(42)));
        Check("[87] 只有拓扑时未登记 kind 不归本地", !kindOnly.IsLocal(new ActorId("guild", "9")));

        // 加 uid 环：同样是 player，uid 的归属要参与判定
        var router = new PlayerRouter(new[] { "node-1", "node-2" }, "node-1");
        var both = new ActorPlacement(topology, router);
        var mine = Enumerable.Range(1, 2000).First(u => router.IsOwnedHere(u));
        var theirs = Enumerable.Range(1, 2000).First(u => !router.IsOwnedHere(u));
        Check($"[87] uid 归本节点时 player 可写（uid={mine}）", both.IsLocal(ActorId.Player(mine)));
        Check($"[87] uid 归别的节点时 player 不可写（uid={theirs}）", !both.IsLocal(ActorId.Player(theirs)));
        Check("[87] 未登记 kind 即使 key 是数字也不归本地", !both.IsLocal(new ActorId("guild", mine.ToString())));

        // 非数字 key 只有 kind 这一层可判：不许为它凭空发明一条哈希规则
        Check("[87] 非数字 key 停在 kind 层（room:alpha-1 归本地）",
            both.IsLocal(new ActorId("room", "alpha-1")));
    }

    // ── 定时器恢复 ────────────────────────────────────────────
    private static async Task TimerRecoveryRespectsPlacementAsync()
    {
        var store = new InMemoryTimerStore();
        var clock = SystemClock.Instance;
        var router = new PlayerRouter(new[] { "node-1", "node-2" }, "node-1");

        var mine = Enumerable.Range(1, 2000).First(u => router.IsOwnedHere(u));
        var theirs = Enumerable.Range(1, 2000).First(u => !router.IsOwnedHere(u));

        await store.SaveAsync(ActorId.Player(mine), Timer("march", clock), default).ConfigureAwait(false);
        await store.SaveAsync(ActorId.Player(theirs), Timer("march", clock), default).ConfigureAwait(false);

        var delivered = new List<ActorId>();
        var timers = new TimerService(
            (owner, message, ct) => { lock (delivered) delivered.Add(owner); return Task.CompletedTask; },
            store, clock,
            new TimerOptions
            {
                Placement = id => router.IsOwnedHere(long.Parse(id.Key, System.Globalization.CultureInfo.InvariantCulture)),
                TickInterval = TimeSpan.FromMilliseconds(50),
            });

        await timers.RecoverAsync().ConfigureAwait(false);
        CheckEq("[87] 只装归本节点的定时器", timers.RecoveredCount, 1L);
        CheckEq("[87] 不归本节点的条数要能看见（跳过而不是只装漏了）", timers.RecoveredSkipped, 1L);

        // 跳过不等于删除：对方那条还在库里，等它自己的节点来装
        var stillThere = await store.LoadAsync(ActorId.Player(theirs), default).ConfigureAwait(false);
        CheckEq("[87] 被跳过的定时器仍留在库里", stillThere.Count, 1);

        await timers.DisposeAsync().ConfigureAwait(false);
    }

    // ── outbox 恢复 ───────────────────────────────────────────
    private static async Task OutboxRecoveryRespectsPlacementAsync()
    {
        var store = new InMemoryOutboxStore();
        var router = new PlayerRouter(new[] { "node-1", "node-2" }, "node-1");
        var mine = Enumerable.Range(1, 2000).First(u => router.IsOwnedHere(u));
        var theirs = Enumerable.Range(1, 2000).First(u => !router.IsOwnedHere(u));

        await store.SaveAsync(ActorId.Player(mine),
            new[] { Op("mail.send", "mine-1") }, default).ConfigureAwait(false);
        await store.SaveAsync(ActorId.Player(theirs),
            new[] { Op("mail.send", "theirs-1"), Op("mail.send", "theirs-2") }, default).ConfigureAwait(false);

        // ActorSystem 只要一个能建出来的工厂：这两个属主都不需要真的被激活，
        // 判据是「谁收到了 OutboxReplay」，不是 Actor 里做了什么。
        var actors = new ActorSystem(
            (id, c) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), c),
            TimeSpan.FromSeconds(30), SystemClock.Instance, 1024);

        var result = await OutboxRecovery.ReplayAsync(
            store, actors, 1000,
            id => router.IsOwnedHere(long.Parse(id.Key, System.Globalization.CultureInfo.InvariantCulture)))
            .ConfigureAwait(false);

        CheckEq("[87] outbox 只投归本节点的属主", result.Owners, 1);
        CheckEq("[87] outbox 跳过的条数与实际条数一致（不是按属主数算的）", result.Skipped, 2);

        // 重放本身不删任何东西（删除是属主 Actor 处理完之后的动作），所以这里 3 笔都还在。
        // 真正要钉住的是「跳过」与「删除」不是一回事：对方那 2 笔必须原样留着。
        var left = await store.LoadPendingAsync(1000, default).ConfigureAwait(false);
        CheckEq("[87] 重放不删除任何 pending（删除是属主 Actor 的职责）", left.Count, 3);
        CheckEq("[87] 被跳过的副作用原样留在库里等属主投（删掉等于永久丢一次发奖）",
            left.Count(p => p.Owner == ActorId.Player(theirs)), 2);

        var none = await OutboxRecovery.ReplayAsync(store, actors, 1000, _ => false).ConfigureAwait(false);
        CheckEq("[87] 全部不归本地时一个属主都不投", none.Owners, 0);
        CheckEq("[87] 全部不归本地时也不删任何东西", (await store.LoadPendingAsync(1000, default)
            .ConfigureAwait(false)).Count, 3);

        await actors.DisposeAsync().ConfigureAwait(false);
    }

    private static string? ZoneOf(string kind) => kind is "player" or "room" ? "z1" : null;

    private static string? NodeOf(string kind) => kind is "player" or "room" ? "node-1" : null;

    private static ScheduledTimer Timer(string id, IClock clock) => new()
    {
        TimerId = id,
        DueAtUtc = clock.UtcNow.UtcDateTime.AddHours(2),
        Payload = id,
    };

    private static OutboxOp Op(string kind, string tag) => new()
    {
        Id = new OpId(tag, 1),
        Kind = kind,
        Payload = Array.Empty<byte>(),
        ExpectedVersion = 0,
        CreatedUtc = DateTime.UtcNow,
    };

    private static void Check(string what, bool ok, string detail = "")
        => SelfTestSuite.Check(what, ok, detail);

    private static void CheckEq(string what, long actual, long expected)
        => SelfTestSuite.Check(what, actual == expected, $"（实际 {actual}，期望 {expected}）");
}
