using NexTs.Sessions;

namespace NexTs.Demo;

public static partial class SelfTestSuite
{
    private static Task TicketSweepAsync()
    {
        var clock = new NexTs.Time.ManualClock();
        var registry = new PlayerSessionRegistry(clock);
        var now = clock.UtcNow;
        var expiry = now.AddDays(7);
        var ids = new long[4352];
        for (int i = 0; i < ids.Length; i++) ids[i] = registry.BeginSession(i + 1, expiry);
        CheckEq("[R4] 高水位清扫保留 4352 张未来票", registry.TicketCount, ids.Length);
        Check("[R4] 清扫后每张未来票仍有效",
            ids.Select((id, index) => registry.IsCurrentSession(index + 1, id, now)).All(valid => valid));
        Check("[R4] 到期票仍被拒绝并移除", !registry.IsCurrentSession(1, ids[0], expiry));
        clock.Advance(TimeSpan.FromDays(8));
        for (int i = 0; i < 256; i++) registry.BeginSession(5000 + i, clock.UtcNow.AddDays(7));
        CheckEq("[R4] 注入钟推进后高水位清扫回收过期票", registry.TicketCount, 256);
        return Task.CompletedTask;
    }

}
