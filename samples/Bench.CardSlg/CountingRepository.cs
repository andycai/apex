using System.Collections.Concurrent;
using MongoDB.Bson;
using NexTs.Persistence;

namespace NexTs.Bench;

/// <summary>
/// 计量装饰器：只为了回答「每秒往 Mongo 写多少字节」。
///
/// 为什么不在 Mongo 侧读 <c>serverStatus()</c>：那会把 WiredTiger 的压缩比、
/// 索引开销、journal 全算进来，数字很大但没法归因；写放大要回答的是
/// 「业务改 8 个字节，框架搬了多少字节」，所以必须在文档这一层量。
///
/// 文档字节数每个 actor 只量一次（第一次落库时用 BSON 序列化得出）：
/// 每次落库都序列化一遍会把测量本身变成被测负载的一部分。
/// </summary>
public sealed class CountingRepository : IStateRepository<BenchPlayerState>
{
    private readonly IStateRepository<BenchPlayerState> _inner;
    private readonly ConcurrentDictionary<string, int> _docBytes = new();
    private long _saves;
    private long _bytes;
    private long _loads;
    private long _conflicts;

    public CountingRepository(IStateRepository<BenchPlayerState> inner) => _inner = inner;

    public long Saves => Interlocked.Read(ref _saves);
    public long Bytes => Interlocked.Read(ref _bytes);
    public long Loads => Interlocked.Read(ref _loads);
    public long Conflicts => Interlocked.Read(ref _conflicts);

    /// <summary>本进程见过的玩家状态文档平均字节数。</summary>
    public double AverageDocumentBytes
        => _docBytes.IsEmpty ? 0 : _docBytes.Values.Average();

    public int DistinctStates => _docBytes.Count;

    public async Task<StateEnvelope<BenchPlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
    {
        Interlocked.Increment(ref _loads);
        var envelope = await _inner.LoadAsync(key, ct).ConfigureAwait(false);
        if (envelope is { } loaded) _docBytes.TryAdd(key.Value, Measure(loaded.State));
        return envelope;
    }

    public async Task<long> SaveAsync(StateKey key, BenchPlayerState state, long expectedVersion, CancellationToken ct)
    {
        Interlocked.Increment(ref _saves);
        // 只在第一次见这个 actor 时量：状态大小在稳态下不变，每轮量一次纯属浪费
        int size = _docBytes.GetOrAdd(key.Value, _ => Measure(state));
        Interlocked.Add(ref _bytes, size);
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

    public Task DeleteAsync(StateKey key, CancellationToken ct)
    {
        _docBytes.TryRemove(key.Value, out _);
        return _inner.DeleteAsync(key, ct);
    }

    private int _measureFailureReported;

    private int Measure(BenchPlayerState state)
    {
        try { return state.ToBson().Length; }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _measureFailureReported, 1) == 0)
                Console.WriteLine($"[bench] BSON 量尺寸失败（后续静默）：{ex.GetType().Name}: {ex.Message}");
            return 0;
        }
    }
}
