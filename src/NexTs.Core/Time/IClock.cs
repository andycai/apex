namespace NexTs.Time;

/// <summary>
/// 时间源。存在的理由是「现在几点」和「过了多久」必须是可替换的输入：
/// 令牌宽限、限速窗口、去重窗口、Actor 空闲回收都依赖时间，
/// 直接调 <c>DateTime.UtcNow</c> 会让这些行为只能靠真实等待或手工构造时间戳来测，
/// 而且每新增一处调用就多一处隐式依赖。
/// </summary>
public interface IClock
{
    /// <summary>墙上时间，用于对外可见的时间戳（令牌到期、LastActiveUtc）。</summary>
    DateTimeOffset UtcNow { get; }

    /// <summary>
    /// 单调毫秒，用于「过了多久」的窗口计算。
    /// 不能用 <see cref="UtcNow"/> 代替：NTP 回拨会让窗口倒流，
    /// 去重表会把重放当新请求、限速额度永远补不回来。
    /// </summary>
    long TimestampMs { get; }
}

/// <summary>生产实现：墙上时间取 UTC，间隔取 <c>Environment.TickCount64</c>（64 位，不会回绕）。</summary>
public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();

    private SystemClock() { }

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    public long TimestampMs => Environment.TickCount64;
}

/// <summary>测试实现：时间只在 <see cref="Advance"/> 时前进，两个维度一起走，不会互相漂移。</summary>
public sealed class ManualClock : IClock
{
    private readonly object _gate = new();
    private long _timestampMs;
    private DateTimeOffset _utcNow;

    /// <param name="start">墙上时间的起点；单调时间总是从 0 开始，断言里不需要知道进程启动了多久。</param>
    public ManualClock(DateTimeOffset? start = null) => _utcNow = start ?? DateTimeOffset.UnixEpoch;

    public DateTimeOffset UtcNow
    {
        get { lock (_gate) return _utcNow; }
    }

    public long TimestampMs
    {
        get { lock (_gate) return _timestampMs; }
    }

    public void Advance(TimeSpan by)
    {
        if (by < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(by), "单调时间不能倒流");
        lock (_gate)
        {
            _utcNow += by;
            _timestampMs += (long)by.TotalMilliseconds;
        }
    }
}
