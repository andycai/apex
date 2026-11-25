using NexTs.Actors;
using NexTs.Persistence;

namespace NexTs.Bench;

/// <summary>
/// 给 outbox 包一层计数。
///
/// <para>
/// 单独包而不是复用 <see cref="CountingRepository"/>：outbox 的写入发生在状态文档之外，
/// 状态仓储的计数器看不见它。不单独数，「开 / 不开」两轮就会得出「outbox 没有代价」的结论，
/// 而它每笔副作用至少多一次文档写入 + 一次删除。
/// </para>
/// <para>
/// 字节数按「序号 + 种类 + 载荷 + 版本 + 时间戳」的近似长度累加，不含 BSON 字段名与
/// 文档开销——量级对得上就够，精确到字节在这里没有决策价值。
/// </para>
/// </summary>
public sealed class CountingOutboxStore : IOutboxStore
{
    private readonly IOutboxStore _inner;
    private long _ops;
    private long _bytes;
    private long _deletes;

    public CountingOutboxStore(IOutboxStore inner) => _inner = inner;

    /// <summary>写入的副作用笔数（不是批次数：一次提交里可能有多笔）。</summary>
    public long Ops => Interlocked.Read(ref _ops);

    public long Bytes => Interlocked.Read(ref _bytes);

    public long Deletes => Interlocked.Read(ref _deletes);

    public Task SaveAsync(ActorId owner, IReadOnlyList<OutboxOp> ops, CancellationToken ct)
    {
        long bytes = 0;
        for (int i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            bytes += 8 + 24 + op.Kind.Length + op.Payload.Length + 8 + 8;
        }
        Interlocked.Add(ref _ops, ops.Count);
        Interlocked.Add(ref _bytes, bytes);
        return _inner.SaveAsync(owner, ops, ct);
    }

    public Task DeleteAsync(ActorId owner, OpId id, CancellationToken ct)
    {
        Interlocked.Increment(ref _deletes);
        return _inner.DeleteAsync(owner, id, ct);
    }

    public Task<IReadOnlyList<PendingOutboxOp>> LoadPendingAsync(int limit, CancellationToken ct)
        => _inner.LoadPendingAsync(limit, ct);
}

/// <summary>
/// 基准用的消费端：什么都不做。
/// 要量的是 outbox 的写入成本，真去发邮件会把「下游延迟」混进这笔账里。
/// </summary>
public sealed class NoopBenchSink : IOutboxSink
{
    public Task ApplyAsync(OutboxOp op, CancellationToken ct) => Task.CompletedTask;
}
