using NexTs.Actors;
using NexTs.Time;
using NexTs.Timers;

namespace NexTs.Bench;

/// <summary>
/// 时间轮容量与抖动基准。
///
/// <para>
/// 用 <see cref="ManualClock"/> 而不是真实时钟：判据里的 ±100ms 量的是**时间轮的结构性延迟**
/// （槽位粒度 + 一圈绕行），不是操作系统的调度抖动。用真时钟量，得到的数字里
/// 90% 来自线程唤醒与 CPU 争抢，跟被改的代码没关系，也就在任何机器上都不可复现。
/// </para>
/// </summary>
internal static class TimerBench
{
    public static Task<bool> RunAsync(int count, int spreadSeconds)
    {
        Console.WriteLine($"== 时间轮基准：{count} 条 / {spreadSeconds}s 铺开 ==");

        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var wheel = new TimingWheel(clock);
        var owner = ActorId.Player(1);
        var start = clock.UtcNow;

        // 到期时刻均匀铺开，覆盖 ms / s / min 三层：单铺在 1 秒内只能测到 ms 层，
        // 而真实业务里建造、科技、护盾都是分钟级，那才是层间转发的泄漏点。
        var expected = new Dictionary<string, DateTime>(count);
        for (int i = 0; i < count; i++)
        {
            var due = start.AddMilliseconds((double)spreadSeconds * 1000.0 * i / Math.Max(1, count));
            string id = "t" + i;
            expected[id] = due.UtcDateTime;
            wheel.Add(owner, id, due.UtcDateTime);
        }

        var delayMs = new List<double>(count);
        void Deliver(ActorId _, string timerId, string __)
        {
            var actual = clock.UtcNow.UtcDateTime;
            delayMs.Add((actual - expected[timerId]).TotalMilliseconds);
        }

        // 按 20ms 的 tick 推进，与 TimerService 的生产配置一致：
        // 换成 1ms tick 会让抖动看起来完美，但那是基准在替生产配置做弊。
        while (clock.UtcNow < start.AddSeconds(spreadSeconds + 1))
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            wheel.Advance(clock.UtcNow, Deliver);
        }

        delayMs.Sort();
        double p50 = delayMs.Count > 0 ? delayMs[delayMs.Count / 2] : 0;
        double p99 = delayMs.Count > 0 ? delayMs[Math.Min(delayMs.Count - 1, (int)(delayMs.Count * 0.99))] : 0;
        double max = delayMs.Count > 0 ? delayMs[^1] : 0;

        Console.WriteLine($"[timers] 排定 {count} 条，投递 {delayMs.Count} 条，作废 {wheel.SkippedStaleCount} 条");
        Console.WriteLine($"[timers] 延迟 p50 {p50:F1}ms  p99 {p99:F1}ms  max {max:F1}ms（判据 p99 < 100ms）");
        Console.WriteLine($"[timers] 剩余在轮 {wheel.Count} 条");

        // 两条判据，缺一不可：延迟达标但丢事件的时间轮是最糟的组合——
        // 指标好看，而玩家那边「兵永远回不来」。
        bool allDelivered = delayMs.Count == count;
        bool jitterOk = p99 < 100;
        if (!allDelivered) Console.WriteLine($"[timers] 丢失 {count - delayMs.Count} 条（必须为 0）");
        bool ok = allDelivered && jitterOk;
        Console.WriteLine(ok ? "== 时间轮基准通过 ==" : "== 时间轮基准未达标 ==");
        return Task.FromResult(ok);
    }
}
