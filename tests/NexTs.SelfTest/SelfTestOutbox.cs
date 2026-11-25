using NexTs.Actors;
using NexTs.Demo;
using NexTs.Persistence;
using NexTs.Time;

namespace NexTs.Demo;

/// <summary>
/// [76] outbox：多文档一致性。
///
/// <para>
/// 要钉住的是三条不对称的失败路径，它们在正常的成功路径上完全看不出来：
/// </para>
/// <list type="number">
/// <item>状态落库了、副作用没投出去 → 必须留记录，重放时必须投（否则玩家扣了钱没收到邮件）。</item>
/// <item>副作用写了记录、状态没落库 → 必须丢弃而不是补发（否则凭空发东西）。</item>
/// <item>副作用投了、删记录失败 → 重启后重放，消费端按 OpId 去重（投两次只生效一次）。</item>
/// </list>
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task OutboxAsync()
    {
        await OutboxStoreAsync().ConfigureAwait(false);
        await OutboxHappyPathAsync().ConfigureAwait(false);
        await OutboxCrashRecoveryAsync().ConfigureAwait(false);
        await OutboxDiscardsUncommittedAsync().ConfigureAwait(false);
    }

    /// <summary>存储本身的行为：覆盖而不是追加、删除幂等、超限拒绝而不是截断。</summary>
    private static async Task OutboxStoreAsync()
    {
        var store = new InMemoryOutboxStore();
        var owner = ActorId.Player(4001);
        var clock = new ManualClock();

        OutboxOp Make(long seq, string kind = "ledger.append") => new()
        {
            Id = new OpId(owner.ToString(), seq),
            Kind = kind,
            Payload = new byte[] { (byte)seq },
            ExpectedVersion = seq,
            CreatedUtc = clock.UtcNow.UtcDateTime,
        };

        var first = Make(1);
        var second = Make(2);
        await store.SaveAsync(owner, new[] { first, second }, CancellationToken.None).ConfigureAwait(false);
        var loaded = await store.LoadPendingAsync(100, CancellationToken.None).ConfigureAwait(false);
        CheckEq("[76] 写入两笔后能读回两笔", loaded.Count, 2);
        Check("[76] 读回顺序按序号升序",
            loaded[0].Op.Id.Sequence < loaded[1].Op.Id.Sequence,
            $"({loaded[0].Op.Id.Sequence} vs {loaded[1].Op.Id.Sequence})");

        // 同一批重写（「上次写成功、状态写失败」的重试）必须是覆盖，不能变成四条。
        await store.SaveAsync(owner, new[] { Make(1), Make(2) }, CancellationToken.None).ConfigureAwait(false);
        CheckEq("[76] 同 id 重写是覆盖而不是追加", store.Count, 2);

        await store.DeleteAsync(owner, first.Id, CancellationToken.None).ConfigureAwait(false);
        var afterDelete = await store.LoadPendingAsync(100, CancellationToken.None).ConfigureAwait(false);
        CheckEq("[76] 删除一笔后只剩一笔", afterDelete.Count, 1);

        await store.DeleteAsync(owner, first.Id, CancellationToken.None).ConfigureAwait(false);
        CheckEq("[76] 重复删除不抛错", store.Count, 1);

        // 超限必须抛：截断等于静默忘掉一批副作用，而忘掉的那批永远没人发现。
        // 注意「等于上限」不算超：这里是 2 笔对上限 1，刚好越过一格。
        await store.SaveAsync(owner, new[] { Make(3) }, CancellationToken.None).ConfigureAwait(false);
        bool refused = false;
        try { await store.LoadPendingAsync(1, CancellationToken.None).ConfigureAwait(false); }
        catch (InvalidOperationException) { refused = true; }
        Check("[76] 超过上限时拒绝启动而不是截断", refused);

        // 边界：恰好等于上限时必须放行，否则「上限 1、实际 1 笔」会变成永远起不来。
        var exact = await store.LoadPendingAsync(2, CancellationToken.None).ConfigureAwait(false);
        CheckEq("[76] 恰好等于上限时放行", exact.Count, 2);

        // 只配一半比不配更糟：业务以为副作用会投出去，实际永远躺在内存里。
        var repository = new InMemoryStateRepository<PlayerState>();
        bool rejected = false;
        try
        {
            _ = new PlayerActor(ActorId.Player(4002), repository, new ManualClock(),
                outbox: store, outboxSink: null);
        }
        catch (ArgumentException) { rejected = true; }
        Check("[76] 只配存储不配投递端在构造期被拒", rejected);
    }

    /// <summary>成功路径：状态落库 → 副作用投一次 → 记录删掉。</summary>
    private static async Task OutboxHappyPathAsync()
    {
        var repository = new InMemoryStateRepository<PlayerState>();
        var store = new InMemoryOutboxStore();
        var sink = new DemoLedgerSink();
        var actor = new PlayerActor(
            ActorId.Player(4101), repository, new ManualClock(), TimeSpan.FromMinutes(10),
            outbox: store, outboxSink: sink);

        try
        {
            var coins = await actor.AskAsync<CoinsDto>(new AddCoins(5, "happy-1")).ConfigureAwait(false);
            CheckEq("[76] 加币落地", coins.Coins, 5L);
            CheckEq("[76] 副作用被投递一次", sink.TotalApplied, 1);
            CheckEq("[76] 投递成功后 outbox 记录被删掉", store.Count, 0);
            CheckEq("[76] 载荷带上了余额", sink.LastEffect, "4101|5|5");
            CheckEq("[76] 重复投递不会产生第二份效果", sink.DistinctEffects, 1);

            // 投递端失败不能把 Actor 判死：状态是好的，下游抖动不该变成数据不确定。
            var failing = new FailingLedgerSink();
            var store2 = new InMemoryOutboxStore();
            var actor2 = new PlayerActor(
                ActorId.Player(4102), repository, new ManualClock(), TimeSpan.FromMinutes(10),
                outbox: store2, outboxSink: failing);
            try
            {
                var coins2 = await actor2.AskAsync<CoinsDto>(new AddCoins(7, "happy-2")).ConfigureAwait(false);
                CheckEq("[76] 投递失败不影响业务回包", coins2.Coins, 7L);
                CheckEq("[76] 投递失败时记录留在库里", store2.Count, 1);
            }
            finally { await actor2.StopAsync().ConfigureAwait(false); }
        }
        finally { await actor.StopAsync().ConfigureAwait(false); }
    }

    /// <summary>
    /// 崩溃恢复：状态落库了、副作用没投出去（下游挂掉），进程重启后必须补投一次。
    /// 这正是「扣道具 + 发邮件」中途崩掉的现场。
    /// </summary>
    private static async Task OutboxCrashRecoveryAsync()
    {
        var repository = new InMemoryStateRepository<PlayerState>();
        var store = new InMemoryOutboxStore();
        var uid = 4201;

        // 第一轮：下游全程不可用，记录留了下来。
        var deadSink = new FailingLedgerSink();
        var first = new PlayerActor(
            ActorId.Player(uid), repository, new ManualClock(), TimeSpan.FromMinutes(10),
            outbox: store, outboxSink: deadSink);
        try
        {
            await first.AskAsync<CoinsDto>(new AddCoins(3, "crash-1")).ConfigureAwait(false);
        }
        finally { await first.StopAsync().ConfigureAwait(false); }

        CheckEq("[76] 崩溃现场：库里有 1 笔待投递", store.Count, 1);
        Check("[76] 崩溃现场：投递端确实被试过", deadSink.Attempts > 0, $"({deadSink.Attempts} 次)");

        var pending = await store.LoadPendingAsync(100, CancellationToken.None).ConfigureAwait(false);
        var recoveredSink = new DemoLedgerSink();
        var second = new PlayerActor(
            ActorId.Player(uid), repository, new ManualClock(), TimeSpan.FromMinutes(10),
            outbox: store, outboxSink: recoveredSink);
        try
        {
            // GetProfile 返回的是 ProfileDto，不是 CoinsDto——取错类型时 AskAsync<CoinsDto>
            // 会静默返回 default!（null），直到解引用才炸。这正是它诚实的表现，也说明
            // 「按类型取」这条约定需要调用方自己对准。
            var profile = await second.AskAsync<ProfileDto>(new GetProfile()).ConfigureAwait(false);
            CheckEq("[76] 重启后余额来自库（上一轮已落库）", profile.Coins, 3L);

            await second.TellAsync(new OutboxReplay(pending.Select(p => p.Op).ToArray()), CancellationToken.None).ConfigureAwait(false);
            // 用邮箱屏障确认恢复消息处理完：Ask 排在它后面，返回时前者必然已执行。
            await second.AskAsync<ProfileDto>(new GetProfile()).ConfigureAwait(false);

            CheckEq("[76] 重启后补投一次", recoveredSink.TotalApplied, 1);
            CheckEq("[76] 补投后记录被删掉", store.Count, 0);
            CheckEq("[76] 补投的载荷是当初那笔", recoveredSink.LastEffect, "4201|3|3");

            // 再投一遍（模拟「投了但删记录失败」→ 重启又扫到）：消费端按 OpId 去重，
            // 效果只应有一份。At-least-once 的正确性全押在这一条上。
            await second.TellAsync(new OutboxReplay(pending.Select(p => p.Op).ToArray()), CancellationToken.None).ConfigureAwait(false);
            await second.AskAsync<ProfileDto>(new GetProfile()).ConfigureAwait(false);
            CheckEq("[76] 同一笔重复投递只生效一次", recoveredSink.DistinctEffects, 1);
        }
        finally { await second.StopAsync().ConfigureAwait(false); }
    }

    /// <summary>
    /// 反向的失败路径：记录写了、状态没落库。这笔操作**从未发生**，绝不能补发。
    /// 少了这条判断，「写 outbox 成功 + 写状态前崩溃」会凭空发东西。
    /// </summary>
    private static async Task OutboxDiscardsUncommittedAsync()
    {
        var repository = new InMemoryStateRepository<PlayerState>();
        var store = new InMemoryOutboxStore();
        var sink = new DemoLedgerSink();
        var uid = 4301;
        var owner = ActorId.Player(uid);

        var orphan = new OutboxOp
        {
            Id = new OpId(owner.ToString(), 99),
            Kind = PlayerActor.LedgerOpKind,
            Payload = System.Text.Encoding.UTF8.GetBytes("4301|999|999"),
            // 状态版本会从 0 开始，这条要求「至少写到第 5 版」的一笔永远不会成立。
            ExpectedVersion = 5,
            CreatedUtc = DateTime.UtcNow,
        };
        await store.SaveAsync(owner, new[] { orphan }, CancellationToken.None).ConfigureAwait(false);

        var actor = new PlayerActor(
            owner, repository, new ManualClock(), TimeSpan.FromMinutes(10),
            outbox: store, outboxSink: sink);
        try
        {
            await actor.TellAsync(new OutboxReplay(new[] { orphan }), CancellationToken.None).ConfigureAwait(false);
            await actor.AskAsync<ProfileDto>(new GetProfile()).ConfigureAwait(false);

            CheckEq("[76] 状态没落库的副作用不去投递", sink.TotalApplied, 0);
            CheckEq("[76] 但它必须被删掉，不能永远挂着", store.Count, 0);
        }
        finally { await actor.StopAsync().ConfigureAwait(false); }
    }
}
