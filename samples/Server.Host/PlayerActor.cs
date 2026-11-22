using NexTs.Actors;
using NexTs.Persistence;
using NexTs.Time;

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
        int mailboxCapacity = DefaultMailboxCapacity)
        : base(id, repository, clock, persistInterval, mailboxCapacity: mailboxCapacity)
    {
        _uid = long.Parse(id.Key);
        _clock = clock;
    }

    protected override async ValueTask OnActivateAsync(CancellationToken ct)
    {
        await base.OnActivateAsync(ct).ConfigureAwait(false);
        if (State.Uid == 0)
        {
            State.Uid = _uid;
            MarkDirty();
        }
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
                if (add.IdemKey.Length != 0 && State.AppliedOps.TryGetValue(add.IdemKey, out var applied))
                    return new CoinsDto(applied.Result);   // 重放：不重复执行，也不会重新写库

                State.Coins += add.Delta;
                if (add.IdemKey.Length != 0) Remember(add.IdemKey, State.Coins);
                MarkDirty();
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

    /// <summary>记账并保持有界：满了就淘汰最早写入的那一条（键是客户端的一次性幂等键，不会有热点）。</summary>
    private void Remember(string idemKey, long result)
    {
        State.AppliedOps[idemKey] = new AppliedOp { Result = result, AtUnixMs = _clock.TimestampMs };
        if (State.AppliedOps.Count <= PlayerState.MaxAppliedOps) return;

        string? oldestKey = null;
        long oldestAt = long.MaxValue;
        foreach (var kv in State.AppliedOps)
            if (kv.Value.AtUnixMs < oldestAt) { oldestAt = kv.Value.AtUnixMs; oldestKey = kv.Key; }
        if (oldestKey is not null && oldestKey != idemKey) State.AppliedOps.Remove(oldestKey);
    }

    private ProfileDto Snapshot()
        => new(State.Uid, State.Nickname, State.Level, State.Coins, State.LoginCount);

    protected override void OnHandlerError(Exception ex)
        => Console.WriteLine($"[actor {Id}] {ex.GetType().Name}: {ex.Message}");
}
