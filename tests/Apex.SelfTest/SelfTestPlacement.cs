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

        // room 的 key 也是数字，但它不是 uid：拿 7 去问「这个玩家归谁」会得到一个
        // 看起来很像答案的错误答案——房间与 uid=7 的玩家被绑到同一台机器，
        // 于是 kind 层刚说的「room 归本节点」被 uid 层悄悄推翻。
        var roomTheirs = Enumerable.Range(1, 2000).Select(i => (long)i)
            .First(u => !router.IsOwnedHere(u));
        Check($"[87] room 的 key 即使是数字也不过 uid 环（room:{roomTheirs} 归本地）",
            both.IsLocal(new ActorId("room", roomTheirs.ToString())));
        Check("[87] 非数字 key 的 room 仍然归本地（停在 kind 层）",
            both.IsLocal(new ActorId("room", "alpha-1")));

        // 要走环的 kind 而 key 解析不出 uid：没人认领。
        // 放行一次的后果是两台机器同时写同一个玩家。
        Check("[87] player 的 key 不是 uid 时不算本地（没人认领就别写）",
            !both.IsLocal(new ActorId("player", "abc")));

        // 整数样式会放过前导空格与正号，于是 " 42"、"+42"、"42" 是三个不同字符串、
        // 却被哈希成同一个玩家：三份状态互相覆盖。
        var u = mine;
        Check("[87] player:带空格的 uid 不算本地（不认不是数字的写法）",
            !both.IsLocal(new ActorId("player", $" {u}")));
        Check("[87] player:+号前缀的 uid 不算本地",
            !both.IsLocal(new ActorId("player", $"+{u}")));

        // 节点层：同 zone 内的另一个节点，zone 判定会说「归我」，节点判定必须说「不归我」。
        // 少了这一层，room 这类不走环的 kind 会被同 zone 的两台机器同时写。
        var twoNodes = new ActorPlacement(topology, router, localNode: "node-1");
        Check("[87] 节点名与拓扑一致时 room 整体归本地（节点层放行）",
            twoNodes.IsLocal(ActorId.Room(7)));

        // 反方向：环说 uid 归本节点，但 player 在拓扑里登记在 node-2。
        // 这是最常见的形状（一个 kind 只能登记一台节点，而它的成员散在所有节点上），
        // 拿节点层判它，本机上的玩家会全部不被恢复。
        var playerOnOther = new ActorPlacement(
            new TopologyOwnership("z1", _ => "z1", _ => "node-2"), router, localNode: "node-1");
        Check($"[87] player 登记在别的节点、但环说 uid 归本机时仍是本地（uid={mine}）",
            playerOnOther.IsLocal(ActorId.Player(mine)));
        Check($"[87] 同一张表下环说归别人的 uid 仍否（uid={theirs}）",
            !playerOnOther.IsLocal(ActorId.Player(theirs)));

        // 环自己的节点名与拓扑给的本地节点名不一致 = 宿主把两份配置各读了一半。
        // 那个组合下的行为无法解释（环说归我、拓扑说归别人），必须构造时就炸。
        var disagreed = false;
        try
        {
            _ = new ActorPlacement(topology,
                new PlayerRouter(new[] { "node-1", "node-2" }, "node-2"), localNode: "node-1");
        }
        catch (ArgumentException ex)
        {
            disagreed = ex.ParamName == "localNode" && ex.Message.Contains("node-2", StringComparison.Ordinal);
        }
        Check("[87] 环的本节点名与拓扑不一致时构造即失败（否则行为无法解释）", disagreed);

        // 未登记的 kind 谁都不会恢复，不能跟「归别的节点」混成一栏——
        // 混了以后运维会去另一台机器上找，而答案是「谁都没有」。
        var withUnknown = twoNodes.ClassifyKinds(new[] { "player", "room", "guild" });
        Check("[87] 未登记的 kind 单列一栏（不混进「归别的节点」）",
            withUnknown.Unregistered.SequenceEqual(new[] { "guild" })
                && withUnknown.Local.SequenceEqual(new[] { "room" })
                && withUnknown.UidRouted.SequenceEqual(new[] { "player" }),
            $"（本地 {string.Join(",", withUnknown.Local)}；别的节点 {string.Join(",", withUnknown.Remote)}；"
            + $"未登记 {string.Join(",", withUnknown.Unregistered)}）");

        // 分类给日志用：走环的 kind 不进「本地/别的节点」两栏，否则日志会在说谎。
        var classified = playerOnOther.ClassifyKinds(new[] { "player", "room" });
        Check("[87] ClassifyKinds 把走环的 kind 单列（player 不进本地栏）",
            classified.UidRouted.SequenceEqual(new[] { "player" }) && classified.Local.Length == 0
                && classified.Remote.SequenceEqual(new[] { "room" }));
        var wrongNode = new ActorPlacement(new TopologyOwnership("z1", _ => "z1", _ => "node-2"), null,
            localNode: "node-1");
        Check("[87] 节点不同即判否，即使 zone 相同", !wrongNode.IsLocal(ActorId.Room(7)));
        Check("[87] 没有本地节点名时退回只判 zone（单节点）",
            new ActorPlacement(new TopologyOwnership("z1", _ => "z1", _ => "node-2"), null)
                .IsLocal(ActorId.Room(7)));

        // 空集合 = 只判 kind。
        var kindOnlyAfter = new ActorPlacement(topology, router, new HashSet<string>());
        Check("[87] 显式给空集合时 uid 环完全不参与", kindOnlyAfter.IsLocal(ActorId.Player(theirs)));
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
