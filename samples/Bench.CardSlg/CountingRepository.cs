using System.Collections.Concurrent;
using MongoDB.Bson;
using Apex.Persistence;

namespace Apex.Bench;

/// <summary>
/// 计量装饰器：只为了回答「每秒往 Mongo 写多少字节」。
///
/// 为什么不在 Mongo 侧读 <c>serverStatus()</c>：那会把 WiredTiger 的压缩比、
/// 索引开销、journal 全算进来，数字很大但没法归因；写放大要回答的是
/// 「业务改 8 个字节，框架搬了多少字节」，所以必须在文档这一层量。
///
/// <para>
/// **分区之后量法必须跟着变**：写放大不是「状态有多大」，而是「这次落库实际搬了哪些分区」。
/// 如果还按整份状态记账，改金币会被记成 143 KB，那正是 We 要修的问题本身，
/// 用它当判据等于用错误答案去验收。所以这里按 <c>SavePartitionsAsync</c>
/// 收到的脏分区列表逐个累加。
/// </para>
/// <para>
/// 文档字节数每个 actor 分区只量一次（第一次落库时用 BSON 序列化得出）：
/// 每次落库都序列化一遍会把测量本身变成被测负载的一部分。
/// </para>
/// </summary>
public sealed class CountingRepository : IPartitionedStateBatchWriter<BenchPlayerState>
{
    private readonly IStateRepository<BenchPlayerState> _inner;
    private readonly IPartitionedStateRepository<BenchPlayerState>? _partitioned;
    private readonly IPartitionedStateBatchWriter<BenchPlayerState>? _batchWriter;
    private readonly ConcurrentDictionary<string, int> _docBytes = new();
    private readonly ConcurrentDictionary<string, int> _partBytes = new();
    private long _saves;
    private long _bytes;
    private long _loads;
    private long _conflicts;
    private long _partitionWrites;
    private long _batchCalls;
    private long _maxBatch;

    public CountingRepository(IStateRepository<BenchPlayerState> inner)
    {
        _inner = inner;
        _partitioned = inner as IPartitionedStateRepository<BenchPlayerState>;
        _batchWriter = inner as IPartitionedStateBatchWriter<BenchPlayerState>;
    }

    public bool SupportsPartitions => _partitioned is not null;

    public long Saves => Interlocked.Read(ref _saves);
    public long Bytes => Interlocked.Read(ref _bytes);
    public long Loads => Interlocked.Read(ref _loads);
    public long Conflicts => Interlocked.Read(ref _conflicts);

    /// <summary>实际发出的分区文档写入条数（一次 SavePartitions 可能写多个分区）。</summary>
    public long PartitionWrites => Interlocked.Read(ref _partitionWrites);

    /// <summary>
    /// 真正发出去的批量写次数 = 存储往返次数。
    /// 它与 <see cref="Saves"/> 的比值就是实测批大小——合批有没有生效只看这一个比值，
    /// 因为 <see cref="Saves"/> 按 Actor 计（那是写放大判据的分母，两轮必须可比）。
    /// </summary>
    public long BatchCalls => Interlocked.Read(ref _batchCalls);

    /// <summary>实测单批最大条数。</summary>
    public long MaxBatch => Interlocked.Read(ref _maxBatch);

    /// <summary>本进程见过的玩家状态文档平均字节数（整份状态，不是单次写入量）。</summary>
    public double AverageDocumentBytes
        => _docBytes.IsEmpty ? 0 : _docBytes.Values.Average();

    public int DistinctStates => _docBytes.Count;

    /// <summary>各分区体的平均字节数，按分区名排序。用来解释写放大为什么是这个数。</summary>
    public IReadOnlyList<(string Partition, double AverageBytes)> PartitionSizes()
        => _partBytes
            .GroupBy(kv => kv.Key[(kv.Key.IndexOf('#') + 1)..], StringComparer.Ordinal)
            .Select(g => (g.Key, g.Average(kv => (double)kv.Value)))
            .OrderBy(t => t.Key, StringComparer.Ordinal)
            .ToArray();

    public async Task<StateEnvelope<BenchPlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
    {
        Interlocked.Increment(ref _loads);
        var envelope = await _inner.LoadAsync(key, ct).ConfigureAwait(false);
        if (envelope is { } loaded) _docBytes.TryAdd(key.Value, Measure(loaded.State));
        return envelope;
    }

    public Task<long> SaveAsync(StateKey key, BenchPlayerState state, long expectedVersion, long? fence, CancellationToken ct)
    {
        // 分区仓储的整份写就是「把所有分区都算脏」——走同一条记账口径，
        // 否则两条路径的数字不可比。
        if (_partitioned is not null)
            return SavePartitionsAsync(key, state, expectedVersion, state.Partitions, ct);
        return SaveWholeAsync(key, state, expectedVersion, ct);
    }

    private async Task<long> SaveWholeAsync(StateKey key, BenchPlayerState state, long expectedVersion, CancellationToken ct)
    {
        Interlocked.Increment(ref _saves);
        Interlocked.Add(ref _bytes, _docBytes.GetOrAdd(key.Value, _ => Measure(state)));
        try
        {
            return await _inner.SaveAsync(key, state, expectedVersion, ct).ConfigureAwait(false);
        }
        catch (StateConflictException)
        {
            Interlocked.Increment(ref _conflicts);
            throw;
        }
    }

    public async Task<long> SavePartitionsAsync(
        StateKey key, BenchPlayerState state, long expectedVersion,
        IReadOnlyList<StatePartition> dirty, CancellationToken ct)
    {
        Interlocked.Increment(ref _saves);
        Interlocked.Add(ref _partitionWrites, dirty.Count);

        int size = 0;
        foreach (var partition in dirty)
            size += _partBytes.GetOrAdd($"{key.Value}#{partition.Name}", _ => MeasurePart(state, partition));
        Interlocked.Add(ref _bytes, size);

        var target = _partitioned;
        if (target is null) return await SaveWholeAsync(key, state, expectedVersion, ct).ConfigureAwait(false);

        try
        {
            long version = await target.SavePartitionsAsync(key, state, expectedVersion, dirty, ct).ConfigureAwait(false);
            _docBytes.TryAdd(key.Value, Measure(state));
            return version;
        }
        catch (StateConflictException)
        {
            Interlocked.Increment(ref _conflicts);
            throw;
        }
    }

    /// <summary>
    /// 跨 Actor 合批写的计数入口。
    ///
    /// <para>
    /// 必须在这里逐个 Actor 累加，而不是「按批算一次」：写放大判据的分母是 Actor 数量，
    /// 按批记会让合批开 / 关两轮的数字不可比（合批后批次少了 64 倍，
    /// 按批记会让写放大看起来降了 64 倍，而实际一个字节都没省）。
    /// </para>
    /// </summary>
    public async Task<StateWriteOutcome[]> SaveBatchAsync(
        IReadOnlyList<StateWrite<BenchPlayerState>> writes, CancellationToken ct)
    {
        var target = _batchWriter;
        if (target is null)
        {
            var outcomes = new StateWriteOutcome[writes.Count];
            for (int i = 0; i < writes.Count; i++)
            {
                var write = writes[i];
                try
                {
                    long version = await SavePartitionsAsync(write.Key, write.State, write.ExpectedVersion, write.Dirty, ct)
                        .ConfigureAwait(false);
                    outcomes[i] = StateWriteOutcome.Success(version);
                }
                catch (Exception ex)
                {
                    outcomes[i] = StateWriteOutcome.Failure(write.ExpectedVersion, ex);
                }
            }
            return outcomes;
        }

        Interlocked.Increment(ref _batchCalls);
        long current = Volatile.Read(ref _maxBatch);
        if (writes.Count > current) Volatile.Write(ref _maxBatch, writes.Count);

        // 与单条路径完全相同的字节累加规则，只是循环在批次上。
        foreach (var write in writes)
        {
            Interlocked.Increment(ref _saves);
            Interlocked.Add(ref _partitionWrites, write.Dirty.Count);
            int size = 0;
            foreach (var partition in write.Dirty)
                size += _partBytes.GetOrAdd($"{write.Key.Value}#{partition.Name}", _ => MeasurePart(write.State, partition));
            Interlocked.Add(ref _bytes, size);
        }

        var results = await target.SaveBatchAsync(writes, ct).ConfigureAwait(false);
        foreach (var write in writes)
        {
            if (write.Dirty.Count > 0) _docBytes.TryAdd(write.Key.Value, Measure(write.State));
        }
        for (int i = 0; i < results.Length; i++)
            if (results[i].Error is StateConflictException) Interlocked.Increment(ref _conflicts);
        return results;
    }

    public Task DeleteAsync(StateKey key, CancellationToken ct)
    {
        _docBytes.TryRemove(key.Value, out _);
        foreach (var partition in BenchPlayerStatePartitions)
            _partBytes.TryRemove($"{key.Value}#{partition}", out _);
        return _inner.DeleteAsync(key, ct);
    }

    private static readonly string[] BenchPlayerStatePartitions =
        new BenchPlayerState().Partitions.Select(p => p.Name).ToArray();

    private int _measureFailureReported;

    private int Measure(BenchPlayerState state)
    {
        try { return state.ToBson().Length; }
        catch (Exception ex)
        {
            ReportMeasureFailure(ex);
            return 0;
        }
    }

    private int MeasurePart(BenchPlayerState state, StatePartition partition)
    {
        try { return state.BodyOf(partition).ToBsonDocument(state.BodyTypeOf(partition)).ToBson().Length; }
        catch (Exception ex)
        {
            ReportMeasureFailure(ex);
            return 0;
        }
    }

    private void ReportMeasureFailure(Exception ex)
    {
        if (Interlocked.Exchange(ref _measureFailureReported, 1) == 0)
            Console.WriteLine($"[bench] BSON 量尺寸失败（后续静默）：{ex.GetType().Name}: {ex.Message}");
    }
}
