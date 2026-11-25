namespace NexTs.Persistence;

/// <summary>
/// 一次「把某个 Actor 的脏分区写下去」的请求，供跨 Actor 合批用。
///
/// <para>
/// 为什么需要这个类型：<see cref="IPartitionedStateRepository{TState}.SavePartitionsAsync"/> 一次只能写
/// <b>一个</b> Actor，于是 2000 个 Actor 每 5 秒各发一次 <c>bulkWrite</c>，连接池和 Mongo 的写锁
/// 被一堆只有一个文档的批次占满。实测后果是 <c>MongoWaitQueueFullException</c>
/// 成批抛出（12748 条），而那一轮的状态根本没落库——写放大数字反而"更好看"。
/// 合批要跨越 Actor 边界，就必须把「写什么」变成一个可以排队、可以被别人一起带走的值。
/// </para>
///
/// <para>
/// 它是只读的值：合批方拿到的是一份快照，不再回访 Actor 的内部状态。
/// 这不是洁癖——排队期间 Actor 还在继续处理消息，若持有活引用，合批那一刻写下去的
/// 会是「版本号 A、内容 B」，而版本号是冲突检测的全部依据。
/// </para>
/// </summary>
public readonly struct StateWrite<TState>
    where TState : class, new()
{
    public StateWrite(StateKey key, TState state, long expectedVersion, IReadOnlyList<StatePartition> dirty)
    {
        ArgumentNullException.ThrowIfNull(dirty);
        Key = key;
        State = state;
        ExpectedVersion = expectedVersion;
        Dirty = dirty;
    }

    public StateKey Key { get; }

    /// <summary>状态本体。只在合批写那一刻被读，且读的是分区体（<see cref="IPartitionedState.BodyOf"/>）。</summary>
    public TState State { get; }

    /// <summary>写入前库里的版本号。写成功后库里的版本是它 + 1。</summary>
    public long ExpectedVersion { get; }

    /// <summary>要写的分区。空表示没有脏分区，写方应当原样返回版本号、不发请求。</summary>
    public IReadOnlyList<StatePartition> Dirty { get; }
}

/// <summary>
/// 一次写入的结果：要么拿到新版本，要么拿到错误。
///
/// <para>
/// 为什么不用「成功返回版本 / 失败抛异常」：合批里一条失败不能把同一批里其他九十九条的
/// 结果一起吞掉。写成结果值之后，「这一批里第 3 条版本冲突、其余成功」是可表达的，
/// 而异常只能表达「整批失败」。
/// </para>
/// </summary>
public readonly struct StateWriteOutcome
{
    private StateWriteOutcome(long version, Exception? error)
    {
        Version = version;
        Error = error;
    }

    /// <summary>写入成功后的版本号；失败时是原样的期望版本（没有推进）。</summary>
    public long Version { get; }

    /// <summary>失败原因；成功为 <c>null</c>。</summary>
    public Exception? Error { get; }

    public bool Succeeded => Error is null;

    public static StateWriteOutcome Success(long version) => new(version, null);

    public static StateWriteOutcome Failure(long unchangedVersion, Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(unchangedVersion, error);
    }

    public override string ToString() => Succeeded ? $"成功 v{Version}" : $"失败 v{Version}：{Error!.Message}";
}

/// <summary>
/// 能一次写多个 Actor 的分区仓储。
///
/// <para>
/// 为什么是独立接口而不是给 <see cref="IPartitionedStateRepository{TState}"/> 加方法：
/// 加方法会让所有现有实现（内存仓储、计数装饰器、业务仓里的假仓储）一起编译失败，
/// 而合批只是一条可选路径。子接口让「没实现」等价于「不支持合批」——
/// <see cref="Actors.ActorBase{TState}"/> 会退回单条写。
/// </para>
///
/// <para>
/// <b>语义要求</b>：返回数组长度必须与 <paramref name="writes"/> 一致、顺序一一对应。
/// 允许部分成功（<c>IsOrdered = false</c> 的批量写本来就可能部分失败），
/// 但**不允许**用异常表示部分失败——那条通道只留给「整批连不上库」。
/// </para>
/// </summary>
public interface IPartitionedStateBatchWriter<TState> : IPartitionedStateRepository<TState>
    where TState : class, new()
{
    /// <summary>
    /// 一次写完这一批。实现方可以合并成一次 <c>bulkWrite</c>（按集合分组），
    /// 也可以串行发——但那样就失去了合批的意义。
    /// </summary>
    Task<StateWriteOutcome[]> SaveBatchAsync(IReadOnlyList<StateWrite<TState>> writes, CancellationToken ct);
}
