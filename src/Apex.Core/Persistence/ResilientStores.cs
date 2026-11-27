using Apex.Actors;

namespace Apex.Persistence;

// 三个「不是状态仓储、但同样连着数据库」的装饰器。
//
// 为什么必须补上：ResilientStateRepository 只包了单条读写，而实测那次事故
// （12,748 条 MongoWaitQueueFullException 被静默）恰恰发生在**批写**路径上；
// outbox 与定时器存储则在「状态已落库、副作用还没登记」的窗口里被调用——
// 它们失败一次，丢的是玩家的钱或一个永不触发的行军令。
//
// 重试语义都建立在同一个前提上：这些调用要么整体成功、要么整体没生效。
// 批写满足这一点（部分失败走 StateWriteOutcome 返回，异常只表示「整批连不上库」），
// outbox 的 Save 是按 id 覆盖写，定时器的 Save/Delete 是覆盖与幂等删除。

/// <summary>
/// 给 <see cref="IPartitionedStateBatchWriter{TState}"/> 加韧性。
///
/// <para>
/// <b>与单条装饰器的区别</b>：这里一次重试的是一整次 <c>bulkWrite</c>，不是 N 次单写。
/// 部分成功由 <see cref="StateWriteOutcome"/> 逐条返回（冲突的写重试也没用），
/// 异常只留给「整批没连上库」——所以整批重试既不会放大往返，也不会把「谁写错了」掩盖成「存储慢」。
/// </para>
/// </summary>
public sealed class ResilientPartitionedStateBatchWriter<TState> : IPartitionedStateBatchWriter<TState>
    where TState : class, new()
{
    private readonly IPartitionedStateBatchWriter<TState> _inner;
    private readonly ResilienceKernel _kernel;

    public ResilientPartitionedStateBatchWriter(
        IPartitionedStateBatchWriter<TState> inner, PersistenceResilienceOptions? options = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _kernel = new ResilienceKernel(options ?? new PersistenceResilienceOptions());
    }

    public long Retries => _kernel.Retries;

    public long CircuitRejections => _kernel.CircuitRejections;

    public Task<StateEnvelope<TState>?> LoadAsync(StateKey key, CancellationToken ct)
        => _kernel.ExecuteAsync($"load {key.Value}", token => _inner.LoadAsync(key, token), ct);

    public Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, long? fence, CancellationToken ct)
        => _kernel.ExecuteAsync(
            $"save {key.Value}", token => _inner.SaveAsync(key, state, expectedVersion, fence, token), ct);

    public Task<long> SavePartitionsAsync(
        StateKey key, TState state, long expectedVersion, IReadOnlyList<StatePartition> dirty, CancellationToken ct)
        => _kernel.ExecuteAsync(
            $"savePartitions {key.Value}",
            token => _inner.SavePartitionsAsync(key, state, expectedVersion, dirty, token), ct);

    public Task DeleteAsync(StateKey key, CancellationToken ct)
        => _kernel.ExecuteAsync($"delete {key.Value}", token => _inner.DeleteAsync(key, token), ct);

    public Task<StateEnvelope<TState>?[]> LoadManyAsync(IReadOnlyList<StateKey> keys, CancellationToken ct)
        => _kernel.ExecuteAsync("loadMany", token => _inner.LoadManyAsync(keys, token), ct);

    public Task<StateWriteOutcome[]> SaveBatchAsync(IReadOnlyList<StateWrite<TState>> writes, CancellationToken ct)
        => _kernel.ExecuteAsync(
            $"saveBatch({writes.Count})", token => _inner.SaveBatchAsync(writes, token), ct);
}

/// <summary>
/// 给 <see cref="IOutboxStore"/> 加韧性。
/// <para>
/// <b>为什么 Save 必须重试</b>：outbox 的顺序约定是「先登记副作用、再落状态」。
/// 登记失败而调用方继续落状态，崩溃后那笔副作用就永久丢了——重试是把这条约定补成真的唯一办法。
/// </para>
/// </summary>
public sealed class ResilientOutboxStore : IOutboxStore
{
    private readonly IOutboxStore _inner;
    private readonly ResilienceKernel _kernel;

    public ResilientOutboxStore(IOutboxStore inner, PersistenceResilienceOptions? options = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _kernel = new ResilienceKernel(options ?? new PersistenceResilienceOptions());
    }

    public long Retries => _kernel.Retries;

    public long CircuitRejections => _kernel.CircuitRejections;

    public Task SaveAsync(ActorId owner, IReadOnlyList<OutboxOp> ops, CancellationToken ct)
        => _kernel.ExecuteAsync($"outbox.save {owner}", token => _inner.SaveAsync(owner, ops, token), ct);

    public Task DeleteAsync(ActorId owner, OpId id, CancellationToken ct)
        => _kernel.ExecuteAsync($"outbox.del {id}", token => _inner.DeleteAsync(owner, id, token), ct);

    public Task<IReadOnlyList<PendingOutboxOp>> LoadPendingAsync(int limit, CancellationToken ct)
        => _kernel.ExecuteAsync("outbox.load", token => _inner.LoadPendingAsync(limit, token), ct);
}

/// <summary>
/// 给 <see cref="Apex.Timers.ITimerStore"/> 加韧性。
/// <para>
/// <b>为什么 Schedule 必须重试</b>：<c>ScheduleAsync</c> 的契约是「返回即已持久化」，
/// 业务在它返回后就回包给玩家了。一次读超时把这条承诺打成谎话，玩家看到的是
/// 「说好两小时后到，结果永远不到」，而且要等到自己拉主城才被发现。
/// </para>
/// </summary>
public sealed class ResilientTimerStore : Apex.Timers.ITimerStore
{
    private readonly Apex.Timers.ITimerStore _inner;
    private readonly ResilienceKernel _kernel;

    public ResilientTimerStore(Apex.Timers.ITimerStore inner, PersistenceResilienceOptions? options = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _kernel = new ResilienceKernel(options ?? new PersistenceResilienceOptions());
    }

    public long Retries => _kernel.Retries;

    public long CircuitRejections => _kernel.CircuitRejections;

    public Task<IReadOnlyList<Apex.Timers.ScheduledTimer>> LoadAsync(ActorId owner, CancellationToken ct)
        => _kernel.ExecuteAsync($"timer.load {owner}", token => _inner.LoadAsync(owner, token), ct);

    public Task SaveAsync(ActorId owner, Apex.Timers.ScheduledTimer timer, CancellationToken ct)
        => _kernel.ExecuteAsync($"timer.save {timer.TimerId}", token => _inner.SaveAsync(owner, timer, token), ct);

    public Task DeleteAsync(ActorId owner, string timerId, CancellationToken ct)
        => _kernel.ExecuteAsync($"timer.del {timerId}", token => _inner.DeleteAsync(owner, timerId, token), ct);

    public Task<IReadOnlyList<Apex.Timers.TimerOwner>> ScanAsync(DateTimeOffset upToUtc, int limit, CancellationToken ct)
        => _kernel.ExecuteAsync("timer.scan", token => _inner.ScanAsync(upToUtc, limit, token), ct);

    public Task<IReadOnlyList<Apex.Timers.TimerOwner>> LoadAllAsync(int limit, CancellationToken ct)
        => _kernel.ExecuteAsync("timer.loadAll", token => _inner.LoadAllAsync(limit, token), ct);

    public Task<int> CountAsync(CancellationToken ct)
        => _kernel.ExecuteAsync("timer.count", token => _inner.CountAsync(token), ct);
}
