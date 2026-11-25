using NexTs.Actors;
using NexTs.Persistence;
using NexTs.Time;
using NexTs.Timers;

namespace NexTs.Demo;

public sealed class PlayerActor : ActorBase<PlayerState>
{
    private readonly long _uid;
    private readonly IClock _clock;

    public PlayerActor(
        ActorId id,
        IStateRepository<PlayerState> repository,
        IClock clock,
        TimeSpan? persistInterval = null,
        int mailboxCapacity = DefaultMailboxCapacity,
        ITimerScheduler? timers = null,
        IOutboxStore? outbox = null,
        IOutboxSink? outboxSink = null)
        : base(id, repository, clock, persistInterval, mailboxCapacity: mailboxCapacity, timers: timers,
               outbox: outbox, outboxSink: outboxSink)
    {
        _uid = long.Parse(id.Key);
        _clock = clock;
    }

    protected override ValueTask OnActivatedAsync(CancellationToken ct)
    {
        if (State.Uid == 0)
        {
            State.Uid = _uid;
            MarkDirty();
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 这里是唯一能写 State 的地方：邮箱单 reader，天然串行，不用锁、不用 Interlocked。
    /// 并发 10 个 AddCoins(+1) 最终必然是 +10。
    ///
    /// 经济类操作改完状态立刻 <see cref="ActorBase{TState}.CommitAsync"/>：
    /// 回包之前必须先落库，否则「客户端收到成功、库里没有」只能靠运气不存在。
    /// </summary>
    protected override async ValueTask<object?> HandleAsync(object message, CancellationToken ct)
    {
        switch (message)
        {
            case GetProfile:
                return Snapshot();

            case AddCoins add:
                // 幂等账本和余额在同一个文档里，所以「判重 + 加币 + 记账 + 落库」是一个原子步骤：
                // 重连、重启之后账本还在，同一次逻辑操作不会被再加一遍。
                // 重放：不重复执行、不重新写库，回当初那一次的结果（与 HTTP 幂等键回放存下来的
                // 响应同义）。回当前余额会让「重发上一条请求」把 UI 上的数字往回拨。
                if (add.IdemKey.Length != 0 && State.AppliedOps.TryGetValue(add.IdemKey, out var applied))
                    return new CoinsDto(applied.Result);

                State.Coins += add.Delta;
                if (add.IdemKey.Length != 0) Remember(add.IdemKey, State.Coins);
                MarkDirty();
                // 流水是 Actor 状态之外的一笔写：分区化之后它和余额不在同一个文档里，
                // 中途崩就可能「钱扣了、流水没了」。登记成 outbox 记录，落库后投递、崩溃后重放。
                // 没配 outbox 的宿主（自测里的最小替身）不登记——EnqueueOutbox 会明确抛错。
                EnqueueLedgerOp(add.Delta);
                // 落库失败让异常穿到 handler：客户端拿到 500 而不是一个只存在于内存的余额。
                await CommitAsync(ct).ConfigureAwait(false);
                return new CoinsDto(State.Coins);

            case RegisterLogin login:
                State.Nickname = login.Nickname;
                State.LoginCount++;
                MarkDirty();
                return Snapshot();

            default:
                throw new InvalidOperationException($"未知 Actor 消息: {message.GetType().Name}");
        }
    }

    /// <summary>流水副作用的种类名，消费端据此分派。</summary>
    public const string LedgerOpKind = "ledger.append";

    /// <summary>登记一笔流水。载荷是给人看的文本，真实项目换 protobuf 即可，框架不解释它。</summary>
    private void EnqueueLedgerOp(long delta)
    {
        if (!HasOutbox) return;
        EnqueueOutbox(LedgerOpKind, System.Text.Encoding.UTF8.GetBytes($"{State.Uid}|{delta}|{State.Coins}"));
    }

    /// <summary>
    /// 幂等键的合法形状。它要原样进 MongoDB 文档、当字段名用，所以不能由客户端随意决定：
    /// <c>.</c> 与 <c>$</c> 在 BSON 里是保留字节，而任意长的键堆到上限里能把状态文档撑爆。
    /// </summary>
    public static bool IsValidIdemKey(string? key)
    {
        if (key is null || key.Length == 0) return true;   // 空 = 不要幂等保护，走旧行为
        if (key.Length > MaxIdemKeyLength) return false;
        foreach (var c in key)
        {
            var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                     || c == '-' || c == '_' || c == ':' || c == '.';
            if (!ok) return false;
        }
        // BSON 字段名不能以 $ 开头；单个「.」在 Mongo 5+ 虽然能存，但会让查询语义变味
        return key != "." && key != "..";
    }

    /// <summary>幂等键长度上限：64 字节足够放 UUID / 雪花号 / 订单号，再长的键就是在撑文档。</summary>
    public const int MaxIdemKeyLength = 64;

    /// <summary>
    /// 记账并保持有界：先按重发时间窗淘汰过期条目，再按硬上限兜底。
    /// 淘汰顺序是先窗后条数：条目先按「还该不该认得」筛一遍，剩下的才是「太热点只能舍弃」的。
    /// </summary>
    private void Remember(string idemKey, long result)
    {
        var now = _clock.TimestampMs;
        State.AppliedOps[idemKey] = new AppliedOp { Result = result, AtUnixMs = now };

        // 时间窗：比窗口更早的条目本来就不该被重发命中，留着只会把热点玩家挤到只剩几十秒覆盖。
        if (State.AppliedOps.Count > 1)
        {
            var cutoff = now - PlayerState.AppliedOpsWindowMs;
            List<string>? expired = null;
            foreach (var kv in State.AppliedOps)
                if (kv.Key != idemKey && kv.Value.AtUnixMs < cutoff) (expired ??= new List<string>()).Add(kv.Key);
            if (expired is not null)
                foreach (var key in expired) State.AppliedOps.Remove(key);
        }

        if (State.AppliedOps.Count <= PlayerState.MaxAppliedOps) return;

        // 淘汰必须真的删掉一条：只「尽量」删（比如永远跳过刚写入的那条）时，
        // 时钟回拨让新键成为最旧的一条，账本就再也删不动了——上限变成摆设。
        string? oldestKey = null;
        long oldestAt = long.MaxValue;
        foreach (var kv in State.AppliedOps)
            if (kv.Key != idemKey && kv.Value.AtUnixMs < oldestAt) { oldestAt = kv.Value.AtUnixMs; oldestKey = kv.Key; }
        // 除自己以外没有可删的（上限配成 0 之类的病态配置），那就删自己，保持有界。
        oldestKey ??= idemKey;
        State.AppliedOps.Remove(oldestKey);
    }

    private ProfileDto Snapshot()
        => new(State.Uid, State.Nickname, State.Level, State.Coins, State.LoginCount);

    protected override void OnHandlerError(Exception ex)
        => Console.WriteLine($"[actor {Id}] {ex.GetType().Name}: {ex.Message}");
}
