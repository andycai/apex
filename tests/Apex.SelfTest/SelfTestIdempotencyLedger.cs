using Apex.Actors;
using Apex.Persistence;
using Apex.Time;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>
    /// 幂等账本：键与状态同一次落库，所以重启后重放仍然只生效一次。
    /// 以前靠 RequestDeduplicator（纯内存、2min 窗口）：重启后表一空，重发就会被再执行一遍。
    /// </summary>
    private static async Task IdempotencyLedgerAsync()
    {
        var key = StateKey.Of(ActorId.Player(9941));
        var repo = new InMemoryStateRepository<LedgerState>();
        var clock = SystemClock.Instance;

        await using (var first = new ActorSystem(
            (id, c) => new LedgerProbeActor(id, repo, c), clock: clock))
        {
            var id = ActorId.Player(9941);
            CheckEq("[93] 首次请求生效", await first.AskAsync<int>(id, new ApplyOnce(7001), null, default), 1);
            CheckEq("[93] 同键重试不重复生效", await first.AskAsync<int>(id, new ApplyOnce(7001), null, default), 1);
        }

        var saved = await repo.LoadAsync(key, CancellationToken.None);
        CheckEq("[93] 账本随状态一起落库", saved?.State.Ledger.Count, 1);

        // 换一个容器（等价于重启）：账本从库里读回来，重放照样被挡
        await using (var second = new ActorSystem(
            (id, c) => new LedgerProbeActor(id, repo, c), clock: clock))
        {
            var id = ActorId.Player(9941);
            CheckEq("[93] 重启后重放同键仍只生效一次",
                await second.AskAsync<int>(id, new ApplyOnce(7001), null, default), 1);
            CheckEq("[93] 新键在重启后照常生效",
                await second.AskAsync<int>(id, new ApplyOnce(7002), null, default), 2);
        }

        // 账本自身的淘汰语义：窗口外不算命中，容量满时砍最旧
        var ledger = new IdempotencyLedger { Capacity = 3 };
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        ledger.Record(1, now);
        Check("[93] 窗口内命中", ledger.Contains(1, now.AddMinutes(1)));
        Check("[93] 窗口外不算命中（否则账本会永远挡着同一个键）",
            !ledger.Contains(1, now.AddMinutes(30)));
        for (int i = 2; i <= 6; i++) ledger.Record(i, now);
        Check("[93] 容量上限生效，超出时砍最旧", ledger.Count == 3 && !ledger.Contains(6 - 3, now));
        Check("[93] 最新的一笔还在", ledger.Contains(6, now));
    }

    private sealed class LedgerState : IIdempotentState
    {
        // 必须可写：System.Text.Json 不填只读属性，账本会在落库后「静默消失」——
        // 那正是这个账本要防的 bug，不能让它自己长出来。
        public IdempotencyLedger Ledger { get; set; } = new();

        public long Coins { get; set; }
    }

    private sealed record ApplyOnce(long Key);

    /// <summary>一条只该生效一次的「加钱」：键已记账就跳过副作用，但仍然返回当前金币。</summary>
    private sealed class LedgerProbeActor : ActorBase<LedgerState>
    {
        public LedgerProbeActor(ActorId id, IStateRepository<LedgerState> repository, IClock clock)
            : base(id, repository, clock, persistInterval: TimeSpan.FromHours(1))
            => Ledger.Capacity = 16;

        private IdempotencyLedger Ledger => State.Ledger;

        protected override ValueTask<object?> HandleAsync(object message, CancellationToken ct)
        {
            if (message is not ApplyOnce once) return ValueTask.FromResult<object?>(Throw(message));
            // 顺序就是判据：先问再记，记完由框架在同一次 SaveAsync 里落库。
            if (!AlreadyApplied(once.Key))
            {
                State.Coins += 1;
                RecordApplied(once.Key);
            }
            // 显式 int：AskAsync<int> 收到的是装箱值，装箱 long 到 int 的转换会落到 default。
            return ValueTask.FromResult<object?>((int)State.Coins);
        }

        private static object? Throw(object message)
            => throw new InvalidOperationException($"未知消息 {message.GetType().Name}");
    }
}
