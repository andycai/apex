using System;
using System.Threading;
using System.Threading.Tasks;
using NexTs.Actors;
using NexTs.Persistence;

namespace NexTs.Demo;

public sealed class PlayerActor : ActorBase<PlayerState>
{
    private readonly long _uid;

    public PlayerActor(
        ActorId id,
        IStateRepository<PlayerState> repository,
        TimeSpan? persistInterval = null,
        int mailboxCapacity = DefaultMailboxCapacity)
        : base(id, repository, persistInterval, mailboxCapacity: mailboxCapacity)
        => _uid = long.Parse(id.Key);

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
    /// </summary>
    protected override ValueTask<object?> HandleAsync(object message, CancellationToken ct)
    {
        switch (message)
        {
            case GetProfile:
                return ValueTask.FromResult<object?>(Snapshot());

            case AddCoins add:
                State.Coins += add.Delta;
                MarkDirty();
                return ValueTask.FromResult<object?>(new CoinsDto(State.Coins));

            case RegisterLogin login:
                State.Nickname = login.Nickname;
                State.LoginCount++;
                MarkDirty();
                return ValueTask.FromResult<object?>(Snapshot());

            default:
                throw new InvalidOperationException($"未知 Actor 消息: {message.GetType().Name}");
        }
    }

    private ProfileDto Snapshot()
        => new(State.Uid, State.Nickname, State.Level, State.Coins, State.LoginCount);

    protected override void OnHandlerError(Exception ex)
        => Console.WriteLine($"[actor {Id}] {ex.GetType().Name}: {ex.Message}");
}
