namespace Apex.Time;

/// <summary>
/// 单调计时器：只用来量「花了多久」，不用来回答「现在几点」。
/// <para>
/// 为什么单独开一个类型而不是直接 <c>Stopwatch.GetTimestamp()</c>：架构规则把墙钟读取
/// 收敛到 <c>Time/</c> 与 <c>Persistence.Mongo/</c>，目的是让任何「现在几点」的判断都能被
/// 注入的 <see cref="IClock"/> 替换。延迟测量不属于那类判断——它要的是时钟跳变无关的差值，
/// 用 <see cref="IClock"/> 反而错（NTP 校时会让耗时变成负数）。放在这个文件里，
/// 规则仍然是「只有 Time/ 读时钟」，读者也不必猜为什么这里能破例。
/// </para>
/// </summary>
public static class MonotonicTimer
{
    /// <summary>取一个单调时间戳，单位是 <see cref="System.Diagnostics.Stopwatch.Frequency"/>。</summary>
    public static long GetTimestamp() => System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>两个时间戳之间的毫秒数。</summary>
    public static double ElapsedMs(long startTimestamp, long endTimestamp)
        => (endTimestamp - startTimestamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>「从现在起再过 <paramref name="timeout"/>」对应的时间戳，可直接与 <see cref="GetTimestamp"/> 比较。</summary>
    public static long DeadlineAfter(TimeSpan timeout)
        // 「永不超时」不能算成「几纳秒后」：它必须是一个比任何时间戳都大的值。
        => timeout == Timeout.InfiniteTimeSpan
            ? long.MaxValue
            : GetTimestamp() + (long)(timeout.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
}
