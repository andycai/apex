using System.Runtime.CompilerServices;
using NexTs.Time;

namespace NexTs.Security;

/// <summary>
/// 一条审计记录：谁（<see cref="OperatorUid"/>）、什么时候（<see cref="AtUtc"/>）、
/// 对谁（<see cref="TargetUid"/>）做了什么（<see cref="Action"/>）、依据什么（<see cref="Detail"/>）。
/// <para>
/// 它记录的是**已经发生的运维动作**，不是业务日志：业务日志可以采样、可以关掉，
/// 审计不能——「上周是谁把那个号封了」这个问题只能由审计回答。
/// </para>
/// </summary>
/// <param name="OperatorUid">操作者 uid；0 = 系统自己（自动封禁、定时结算）。</param>
/// <param name="TargetUid">被操作的账号；0 = 不针对具体账号（例如全服公告）。</param>
/// <param name="DeviceId">被操作的设备标识（可为 null）。设备标识来自客户端，只作辅助线索。</param>
public readonly record struct AuditEntry(
    DateTimeOffset AtUtc,
    long OperatorUid,
    string Action,
    long TargetUid,
    string? DeviceId,
    string? Detail);

/// <summary>
/// 审计落地端。实现方必须是**只追加**的：没有任何更新或删除的入口，
/// 否则「审计」这个词就没有意义了。
/// </summary>
public interface IAuditSink
{
    ValueTask WriteAsync(AuditEntry entry, CancellationToken ct = default);
}

/// <summary>
/// 审计的写法与失败处理。
/// <para>
/// 写失败时**不把运维动作打回去**：审计库短暂不可用就拒绝封号，等于让「库出问题」
/// 升级成「出事时没法止血」。代价是审计可能缺一条，所以失败必须计数
/// （<see cref="Failed"/> 与 <c>nexts.audit.failed</c>），正常情况恒 0。
/// </para>
/// </summary>
public sealed class AuditLog
{
    private readonly IAuditSink? _sink;
    private readonly IClock _clock;
    private long _written;
    private long _failed;

    /// <param name="sink">null = 没配审计。这时仍然可以把动作做完，但要知道没有任何记录留下。</param>
    public AuditLog(IAuditSink? sink, IClock clock)
    {
        _sink = sink;
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>是否配了落地端。false 时 <see cref="WriteAsync"/> 是空操作。</summary>
    public bool Enabled => _sink is not null;

    /// <summary>成功写入的记录数。</summary>
    public long Written => Interlocked.Read(ref _written);

    /// <summary>写失败的记录数。正常应恒 0；非 0 表示有运维动作没有留下痕迹。</summary>
    public long Failed => Interlocked.Read(ref _failed);

    /// <summary>
    /// 记一条。时间取注入的 <see cref="IClock"/>——审计时间必须与其他时间同源，
    /// 否则排查时会出现「审计说 10:00 封的，会话日志说 10:05 才断」这种对不上。
    /// </summary>
    public async ValueTask WriteAsync(string action, long operatorUid, long targetUid,
        string? deviceId = null, string? detail = null, CancellationToken ct = default)
    {
        if (_sink is null) return;

        if (string.IsNullOrWhiteSpace(action))
            throw new ArgumentException("审计动作名不能为空白", nameof(action));

        var entry = new AuditEntry(_clock.UtcNow, operatorUid, action, targetUid, deviceId, detail);
        try
        {
            await _sink.WriteAsync(entry, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _written);
        }
        catch (Exception)
        {
            // 故意吞：见类注释。但计数 + 打点，让「审计断了」这件事本身可见。
            Interlocked.Increment(ref _failed);
            Diagnostics.NexTsTelemetry.AuditFailed.Add(1);
        }
    }
}

/// <summary>
/// 内存审计端：给测试与单机开发用。容量上限是为了避免「跑一天开发环境吃掉几个 G」，
/// 超限丢最旧的——它**不是**生产落地端，生产必须用只追加的持久化实现。
/// </summary>
public sealed class InMemoryAuditSink : IAuditSink
{
    private readonly Queue<AuditEntry> _entries = new();
    private readonly int _capacity;
    private readonly object _gate = new();

    public InMemoryAuditSink(int capacity = 1024)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>快照，避免调用方一边数一边被后台写改掉。</summary>
    public AuditEntry[] Snapshot()
    {
        lock (_gate) return _entries.ToArray();
    }

    public ValueTask WriteAsync(AuditEntry entry, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > _capacity) _entries.Dequeue();
        }

        return default;
    }
}
