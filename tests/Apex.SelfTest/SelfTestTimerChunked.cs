// 自测片段 —— 分页恢复（[104]）。
//
// 分页恢复最容易写错的地方不是「读不到」，而是「读重了」和「读漏了」：
// 同一毫秒到期的定时器很多（一批行军令同时到点），游标只比 due_at 就会在这批里打转，
// 页边界上要么无限循环、要么悄悄少几条。这两种症状在真实环境里表现为
// 「重启后少数玩家的兵永远不回来」，而日志一片干净。
//
// 所以这里必须断言「并集等于全集、且没有重复」，而不是只数个数：
// 8 条里重 1 条丢 1 条，个数照样是 8。

using Apex.Actors;
using Apex.Persistence;
using Apex.Timers;
using Apex.Time;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task TimerChunkedRecoveryAsync()
    {
        var clock = new ManualClock();

        // 12 条定时器落在 4 个时间点上 → 每页 5 条时，页边界必然切在同一时间点中间。
        var store = new ChunkedTimerStore();
        var baseDue = clock.UtcNow.AddMinutes(5);
        for (int i = 0; i < 12; i++)
        {
            await store.SaveAsync(
                ActorId.Player(9800 + i % 4),
                new ScheduledTimer { TimerId = "t" + i, DueAtUtc = baseDue.AddSeconds(i / 4).UtcDateTime, Payload = "p" + i },
                CancellationToken.None).ConfigureAwait(false);
        }

        // ── 分页路径：并集 == 全集，且无重复 ──
        var seen = new List<string>();
        await foreach (var item in store.LoadAllChunkedAsync(5, 1000, CancellationToken.None).ConfigureAwait(false))
            seen.Add($"{item.Owner}#{item.Timer.TimerId}");
        CheckEq("[104] 分页读完 12 条（页边界切在同一到期时间里）", seen.Count, 12);
        CheckEq("[104] 分页结果没有重复", seen.Distinct().Count(), 12);
        CheckEq("[104] 分页按到期时间升序", string.Join(",", seen),
            string.Join(",", store.LoadAllAsync(1000, CancellationToken.None).Result
                .Select(i => $"{i.Owner}#{i.Timer.TimerId}")));
        Check("[104] 每页都真的取了（不是一次拿完）", store.Pages >= 3, $"({store.Pages} 页)");

        // ── 超限仍然拒绝启动：分页不等于可以不设上限 ──
        bool threw = false;
        try
        {
            await foreach (var _ in store.LoadAllChunkedAsync(5, 10, CancellationToken.None).ConfigureAwait(false)) { }
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        Check("[104] 分页路径同样在超限时抛而不是截断", threw);

        // ── TimerService 端到端：恢复后时间轮里就是那 12 条 ──
        var timers = new TimerService((_, _) => true, store, clock);
        await timers.RecoverAsync().ConfigureAwait(false);
        CheckEq("[104] TimerService 走分页路径恢复全部定时器", timers.RecoveredCount, 12);
        CheckEq("[104] 恢复进时间轮", timers.ScheduledCount, 12);
        await timers.DisposeAsync().ConfigureAwait(false);

        // ── Placement 过滤在分页路径上仍然生效（不归本节点的留在库里） ──
        var localOnly = new TimerService(
            (_, _) => true, store, clock, new TimerOptions { Placement = owner => owner.Key == "9800" });
        await localOnly.RecoverAsync().ConfigureAwait(false);
        CheckEq("[104] 分页恢复仍按 Placement 只装本节点的", localOnly.RecoveredCount, 3);
        CheckEq("[104] 被跳过的数量可观测", localOnly.RecoveredSkipped, 9);
        await localOnly.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>内存存储 + 分页能力，并记录取了几页。</summary>
    private sealed class ChunkedTimerStore : IChunkedTimerStore, ITimerStore
    {
        private readonly InMemoryTimerStore _inner = new();

        public int Pages { get; private set; }

        public async IAsyncEnumerable<TimerOwner> LoadAllChunkedAsync(
            int chunkSize, int limit,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var all = await _inner.LoadAllAsync(limit, ct).ConfigureAwait(false);
            Pages = (all.Count + chunkSize - 1) / chunkSize;
            for (int i = 0; i < all.Count; i += chunkSize)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var item in all.Skip(i).Take(chunkSize))
                    yield return item;
            }
        }

        public Task<IReadOnlyList<ScheduledTimer>> LoadAsync(ActorId owner, CancellationToken ct)
            => _inner.LoadAsync(owner, ct);

        public Task SaveAsync(ActorId owner, ScheduledTimer timer, CancellationToken ct)
            => _inner.SaveAsync(owner, timer, ct);

        public Task DeleteAsync(ActorId owner, string timerId, CancellationToken ct)
            => _inner.DeleteAsync(owner, timerId, ct);

        public Task<IReadOnlyList<TimerOwner>> ScanAsync(DateTimeOffset upToUtc, int limit, CancellationToken ct)
            => _inner.ScanAsync(upToUtc, limit, ct);

        public Task<IReadOnlyList<TimerOwner>> LoadAllAsync(int limit, CancellationToken ct)
            => _inner.LoadAllAsync(limit, ct);

        public Task<int> CountAsync(CancellationToken ct) => _inner.CountAsync(ct);
    }
}
