using System.Diagnostics.Metrics;

namespace Apex.Diagnostics;

/// <summary>
/// 用 BCL 的 <see cref="MeterListener"/> 把 <c>ApexTelemetry</c> 的指标汇成一份可直接回答
/// 「最慢的 handler 是谁 / 最深的邮箱有多深 / 落库 p99 多少」的快照。
/// <para>
/// 为什么不用 OpenTelemetry：宿主要的是三个数字，不是一条到后端的管道。
/// OTLP 导出可以另外接（同一个 Meter，监听者互不干扰），但框架自己不该为此引入依赖。
/// </para>
/// <para>
/// 只保留**有界的**聚合：handler 按 MsgId 聚（数量 = 契约消息数），Actor 按种类聚。
/// 若按 ActorId 聚合，一个 20 万在线的区就会在内存里长出一张同规模的表——
/// 这不是诊断，这是第二个数据库。
/// </para>
/// </summary>
public sealed class MetricsCollector : IDisposable
{
    private readonly MeterListener _listener;
    private readonly object _gate = new();
    private readonly Dictionary<int, Latency> _handlerLatency = new();
    private readonly Dictionary<int, int> _handlerErrors = new();
    private readonly Dictionary<string, Latency> _persistLatency = new();
    private readonly Dictionary<string, int> _persistConflicts = new();
    private long _inFlightRpc;
    private long _rateLimited;
    private long _kicked;
    private long _slowConsumer;
    private long _dedupeDropped;
    private long _dedupeEvicted;
    private long _dedupeExpired;
    private int _maxDedupeEntries;
    private int _maxMailboxDepth;
    private long _mailboxSamples;
    private long _mailboxDepthSum;

    public MetricsCollector()
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == ApexTelemetry.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            },
        };
        _listener.SetMeasurementEventCallback<double>(OnDouble);
        _listener.SetMeasurementEventCallback<int>(OnInt);
        _listener.SetMeasurementEventCallback<long>(OnLong);
        _listener.Start();
    }

    private void OnDouble(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        if (instrument == ApexTelemetry.HandlerDuration)
        {
            int msgId = TagInt(tags, "apex.msg_id");
            bool error = TagString(tags, "apex.outcome") == "error";
            lock (_gate)
            {
                Bucket(_handlerLatency, msgId).Add(value);
                if (error) _handlerErrors[msgId] = _handlerErrors.GetValueOrDefault(msgId) + 1;
            }
        }
        else if (instrument == ApexTelemetry.PersistDuration)
        {
            string kind = TagString(tags, "apex.kind");
            lock (_gate)
            {
                Bucket(_persistLatency, kind).Add(value);
                if (TagString(tags, "apex.outcome") == "conflict")
                    _persistConflicts[kind] = _persistConflicts.GetValueOrDefault(kind) + 1;
            }
        }
    }

    private void OnInt(Instrument instrument, int value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        if (instrument == ApexTelemetry.MailboxDepth)
        {
            lock (_gate)
            {
                _mailboxSamples++;
                _mailboxDepthSum += value;
                if (value > _maxMailboxDepth) _maxMailboxDepth = value;
            }
        }
        else if (instrument == ApexTelemetry.DedupeEntries)
        {
            // 只要峰值：运维要回答的是「离容量上限还有多远」，均值没有意义。
            lock (_gate)
            {
                if (value > _maxDedupeEntries) _maxDedupeEntries = value;
            }
        }
    }

    private void OnLong(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        if (instrument == ApexTelemetry.InFlightRpc) Interlocked.Add(ref _inFlightRpc, value);
        else if (instrument == ApexTelemetry.RateLimited) Interlocked.Add(ref _rateLimited, value);
        else if (instrument == ApexTelemetry.Kicked) Interlocked.Add(ref _kicked, value);
        else if (instrument == ApexTelemetry.SlowConsumerDropped) Interlocked.Add(ref _slowConsumer, value);
        else if (instrument == ApexTelemetry.DedupeDropped) Interlocked.Add(ref _dedupeDropped, value);
        else if (instrument == ApexTelemetry.DedupeEvicted) Interlocked.Add(ref _dedupeEvicted, value);
        else if (instrument == ApexTelemetry.DedupeExpired) Interlocked.Add(ref _dedupeExpired, value);
    }

    /// <summary>取一份快照。调用方拿到的是一份拷贝，可以安全地跨线程读。</summary>
    public MetricsReport Snapshot()
    {
        lock (_gate)
        {
            var handlers = new List<HandlerLatency>(_handlerLatency.Count);
            foreach (var (msgId, latency) in _handlerLatency)
            {
                var snapshot = latency.Snapshot();
                handlers.Add(new HandlerLatency(msgId, snapshot.Count, snapshot.P50, snapshot.P99, snapshot.Max,
                    _handlerErrors.GetValueOrDefault(msgId)));
            }
            // 按 p99 降序：运维问「谁最慢」时，第一个就应该是答案。
            handlers.Sort((a, b) => b.P99Ms.CompareTo(a.P99Ms));

            var persists = new List<PersistLatency>(_persistLatency.Count);
            foreach (var (kind, latency) in _persistLatency)
            {
                var snapshot = latency.Snapshot();
                persists.Add(new PersistLatency(kind, snapshot.Count, snapshot.P50, snapshot.P99, snapshot.Max,
                    _persistConflicts.GetValueOrDefault(kind)));
            }
            persists.Sort((a, b) => b.P99Ms.CompareTo(a.P99Ms));

            return new MetricsReport(
                handlers,
                persists,
                _maxMailboxDepth,
                _mailboxSamples == 0 ? 0 : (double)_mailboxDepthSum / _mailboxSamples,
                Interlocked.Read(ref _inFlightRpc),
                Interlocked.Read(ref _rateLimited),
                Interlocked.Read(ref _kicked),
                Interlocked.Read(ref _slowConsumer),
                Interlocked.Read(ref _dedupeDropped),
                Interlocked.Read(ref _dedupeEvicted),
                _maxDedupeEntries,
                Interlocked.Read(ref _dedupeExpired));
        }
    }

    public void Dispose() => _listener.Dispose();

    private static Latency Bucket<TKey>(Dictionary<TKey, Latency> map, TKey key) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var latency))
        {
            latency = new Latency();
            map[key] = latency;
        }
        return latency;
    }

    private static int TagInt(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
    {
        foreach (var tag in tags)
            if (tag.Key == name && tag.Value is int value) return value;
        return 0;
    }

    private static string TagString(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
    {
        foreach (var tag in tags)
            if (tag.Key == name) return tag.Value as string ?? "";
        return "";
    }

    /// <summary>
    /// 固定容量的延迟分布。存 512 个样本够算 p50/p99 且内存恒定——
    /// 指标要的是趋势，不是每一次都留证；要逐条排查应该开 Activity 看 trace。
    /// </summary>
    private sealed class Latency
    {
        private const int Capacity = 512;
        private readonly double[] _samples = new double[Capacity];
        private int _count;
        private int _next;
        private long _total;
        private double _max;

        public void Add(double value)
        {
            _samples[_next] = value;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity) _count++;
            _total++;
            if (value > _max) _max = value;
        }

        public (long Count, double P50, double P99, double Max) Snapshot()
        {
            if (_count == 0) return (0, 0, 0, 0);
            var copy = new double[_count];
            Array.Copy(_samples, copy, _count);
            Array.Sort(copy);
            return (_total, Percentile(copy, 0.50), Percentile(copy, 0.99), _max);
        }

        private static double Percentile(double[] sorted, double q)
        {
            int index = (int)Math.Ceiling(q * sorted.Length) - 1;
            return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
        }
    }
}

public readonly record struct HandlerLatency(int MsgId, long Count, double P50Ms, double P99Ms, double MaxMs, int Errors);

public readonly record struct PersistLatency(string Kind, long Count, double P50Ms, double P99Ms, double MaxMs, int Conflicts);

/// <summary>
/// 一份指标快照。<see cref="Handlers"/> 与 <see cref="Persists"/> 已按 p99 降序。
/// <para>
/// <see cref="DedupeDropped"/> 非 0 = 有请求完全没获重放保护（缺陷信号）；
/// <see cref="DedupeEvicted"/> 非 0 = 重放窗口被容量压缩过（正常，但有效窗口不再是配置值）；
/// <see cref="DedupeExpired"/> 非 0 = 有客户端在拿窗口外的幂等键重发（已被拒，该查重试节奏）；
/// <see cref="MaxDedupeEntries"/> 与去重表容量对比，就知道还剩多少余量。
/// </para>
/// </summary>
public readonly record struct MetricsReport(
    IReadOnlyList<HandlerLatency> Handlers,
    IReadOnlyList<PersistLatency> Persists,
    int MaxMailboxDepth,
    double AvgMailboxDepth,
    long InFlightRpc,
    long RateLimited,
    long Kicked,
    long SlowConsumerDropped,
    long DedupeDropped,
    long DedupeEvicted,
    int MaxDedupeEntries,
    long DedupeExpired = 0);
