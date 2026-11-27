using Apex.Actors;
using Apex.Persistence;
using Apex.Timers;

namespace Apex.Demo;

/// <summary>
/// 三个「不是状态仓储、但同样连数据库」的装饰器（体检 #3 的补漏）。
///
/// <para>
/// 单条状态仓储早就包了重试/退避/熔断，但实测那次事故
/// （12,748 条 <c>MongoWaitQueueFullException</c> 被静默）发生在<b>批写</b>路径上；
/// outbox 与定时器存储则处在「状态已落库、副作用还没登记」的窗口里——
/// 它们失败一次，丢的是玩家的钱或一个永不触发的行军令。
/// </para>
///
/// <para>
/// 退避时长设 0：这里测的是「会不会重试、重试几次、熔断后还打不打库」，
/// 不是「退避有多久」。用真实退避会让判据变成机器速度。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private static readonly PersistenceResilienceOptions FastRetry = new()
    {
        MaxAttempts = 3,
        BaseDelay = TimeSpan.Zero,
        MaxDelay = TimeSpan.Zero,
        Jitter = 0,
    };

    private static async Task StoreResilienceAsync()
    {
        await BatchWriterRetriesWholeBulkAsync().ConfigureAwait(false);
        await OutboxSaveIsRetriedAsync().ConfigureAwait(false);
        await TimerSaveIsRetriedAsync().ConfigureAwait(false);
        await CircuitCoversBatchWriterAsync().ConfigureAwait(false);
    }

    /// <summary>整批连不上库重试的是**整批**，不是拆成 N 次单写。</summary>
    private static async Task BatchWriterRetriesWholeBulkAsync()
    {
        var inner = new FlakyBatchWriter(failures: 2);
        var writer = new ResilientPartitionedStateBatchWriter<ProbeState>(inner, FastRetry);

        var writes = new[]
        {
            new StateWrite<ProbeState>(StateKey.Of(ActorId.Player(1)), new ProbeState(), 1, Array.Empty<StatePartition>()),
            new StateWrite<ProbeState>(StateKey.Of(ActorId.Player(2)), new ProbeState(), 1, Array.Empty<StatePartition>()),
        };
        var outcomes = await writer.SaveBatchAsync(writes, CancellationToken.None).ConfigureAwait(false);

        Check("[99] 批写抖动两次后整批成功", outcomes.Length == 2 && outcomes.All(o => o.Succeeded));
        Check("[99] 重试的是整批（一次重试含 2 条写，不是 2 次单写）",
            inner.BatchCalls == 3 && inner.TotalWrites == 6,
            $"(bulk 调用 {inner.BatchCalls} 次，累计带写 {inner.TotalWrites} 条，期望 3×2=6)");
        Check("[99] 重试次数可观测", writer.Retries == 2, $"({writer.Retries})");
    }

    /// <summary>outbox 的 Save 决定「副作用记下来没有」，失败一次就必须补上。</summary>
    private static async Task OutboxSaveIsRetriedAsync()
    {
        var inner = new FlakyOutboxStore(failures: 1);
        var store = new ResilientOutboxStore(inner, FastRetry);
        var owner = ActorId.Player(1);
        var op = new OutboxOp { Id = new OpId("1", 7), Kind = "mail.send", Payload = "payload"u8.ToArray() };

        await store.SaveAsync(owner, new[] { op }, CancellationToken.None).ConfigureAwait(false);
        var pending = await inner.LoadPendingAsync(10, CancellationToken.None).ConfigureAwait(false);

        Check("[99] outbox 登记抖动一次后仍然落下", pending.Count == 1, $"({pending.Count} 条)");
        Check("[99] outbox 只重试到成功为止", inner.SaveCalls == 2, $"({inner.SaveCalls} 次)");
    }

    /// <summary>定时器的契约是「返回即已持久化」，读超时不能把这句话变成谎话。</summary>
    private static async Task TimerSaveIsRetriedAsync()
    {
        var inner = new FlakyTimerStore(failures: 1);
        var store = new ResilientTimerStore(inner, FastRetry);
        var owner = ActorId.Player(1);
        var timer = new ScheduledTimer
        {
            TimerId = "march-1",
            DueAtUtc = DateTimeOffset.UnixEpoch.AddHours(2).UtcDateTime,
            Payload = "{}",
        };

        await store.SaveAsync(owner, timer, CancellationToken.None).ConfigureAwait(false);
        var loaded = await store.LoadAsync(owner, CancellationToken.None).ConfigureAwait(false);

        Check("[99] 定时器落库抖动一次后仍然在", loaded.Count == 1, $"({loaded.Count} 条)");
        Check("[99] 删不存在的定时器幂等（重试路径依赖它）",
            await DeleteMissingIsOkAsync(store, owner).ConfigureAwait(false));
    }

    private static async Task<bool> DeleteMissingIsOkAsync(ITimerStore store, ActorId owner)
    {
        try
        {
            await store.DeleteAsync(owner, "nope", CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>熔断打开时不该继续打库：否则「存储死了」会退化成「每个 Actor 各自超时」。</summary>
    private static async Task CircuitCoversBatchWriterAsync()
    {
        var inner = new FlakyBatchWriter(failures: int.MaxValue);
        var writer = new ResilientPartitionedStateBatchWriter<ProbeState>(inner, new PersistenceResilienceOptions
        {
            MaxAttempts = 1,                    // 不重试，纯看熔断
            BaseDelay = TimeSpan.Zero,
            MaxDelay = TimeSpan.Zero,
            CircuitFailureThreshold = 2,
            CircuitBreakDuration = TimeSpan.FromSeconds(30),
        });
        var writes = new[]
        {
            new StateWrite<ProbeState>(StateKey.Of(ActorId.Player(1)), new ProbeState(), 1, Array.Empty<StatePartition>()),
        };

        for (int i = 0; i < 2; i++)
        {
            try { await writer.SaveBatchAsync(writes, CancellationToken.None).ConfigureAwait(false); }
            catch (IOException) { /* 前两次是真实失败 */ }
        }

        int callsBefore = inner.BatchCalls;
        bool rejected = false;
        try { await writer.SaveBatchAsync(writes, CancellationToken.None).ConfigureAwait(false); }
        catch (RepositoryUnavailableException) { rejected = true; }

        Check("[99] 熔断后抛 RepositoryUnavailableException", rejected);
        Check("[99] 熔断期间一次库都不打", inner.BatchCalls == callsBefore,
            $"(inner 调用 {inner.BatchCalls} 次，熔断前 {callsBefore} 次)");
    }

    private sealed class ProbeState
    {
        public int Value { get; set; }
    }

    /// <summary>前 N 次抛 IOException（模拟「整批没连上库」），之后返回全部成功。</summary>
    private sealed class FlakyBatchWriter(int failures) : IPartitionedStateBatchWriter<ProbeState>
    {
        private int _remaining = failures;

        public int BatchCalls { get; private set; }

        /// <summary>每次调用带进来的写条数之和（含失败的那些批次）——</summary>
        /// <remarks>
        /// 只统计成功批会让这条断言永远等于「一批」：失败的重试根本不计入，
        /// 于是一个把整批拆成 N 次单写的退化成因也看不出来。
        /// </remarks>
        public int TotalWrites { get; private set; }

        public Task<StateWriteOutcome[]> SaveBatchAsync(
            IReadOnlyList<StateWrite<ProbeState>> writes, CancellationToken ct)
        {
            BatchCalls++;
            TotalWrites += writes.Count;
            if (_remaining-- > 0) throw new IOException("模拟整批连不上库");
            return Task.FromResult(writes.Select(w => StateWriteOutcome.Success(w.ExpectedVersion + 1)).ToArray());
        }

        public Task<StateEnvelope<ProbeState>?> LoadAsync(StateKey key, CancellationToken ct)
            => Task.FromResult<StateEnvelope<ProbeState>?>(null);

        public Task<long> SaveAsync(StateKey key, ProbeState state, long expectedVersion, long? fence, CancellationToken ct)
            => Task.FromResult(expectedVersion + 1);

        public Task<long> SavePartitionsAsync(
            StateKey key, ProbeState state, long expectedVersion,
            IReadOnlyList<StatePartition> dirty, CancellationToken ct)
            => Task.FromResult(expectedVersion + 1);

        public Task DeleteAsync(StateKey key, CancellationToken ct) => Task.CompletedTask;

        public Task<StateEnvelope<ProbeState>?[]> LoadManyAsync(
            IReadOnlyList<StateKey> keys, CancellationToken ct)
            => Task.FromResult<StateEnvelope<ProbeState>?[]>(new StateEnvelope<ProbeState>?[keys.Count]);
    }

    /// <summary>包一层内存储，前 N 次 Save 抛 IOException。</summary>
    private sealed class FlakyOutboxStore(int failures) : IOutboxStore
    {
        private readonly InMemoryOutboxStore _inner = new();
        private int _remaining = failures;

        public int SaveCalls { get; private set; }

        public Task SaveAsync(ActorId owner, IReadOnlyList<OutboxOp> ops, CancellationToken ct)
        {
            SaveCalls++;
            if (_remaining-- > 0) throw new IOException("模拟写超时");
            return _inner.SaveAsync(owner, ops, ct);
        }

        public Task DeleteAsync(ActorId owner, OpId id, CancellationToken ct)
            => _inner.DeleteAsync(owner, id, ct);

        public Task<IReadOnlyList<PendingOutboxOp>> LoadPendingAsync(int limit, CancellationToken ct)
            => _inner.LoadPendingAsync(limit, ct);
    }

    /// <summary>内存里存一条就够：这里测的是重试，不是存储实现。</summary>
    private sealed class FlakyTimerStore(int failures) : ITimerStore
    {
        private readonly Dictionary<string, ScheduledTimer> _timers = new(StringComparer.Ordinal);
        private int _remaining = failures;

        public Task<IReadOnlyList<ScheduledTimer>> LoadAsync(ActorId owner, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ScheduledTimer>>(_timers.Values.ToArray());

        public Task SaveAsync(ActorId owner, ScheduledTimer timer, CancellationToken ct)
        {
            if (_remaining-- > 0) throw new IOException("模拟写超时");
            lock (_timers) _timers[timer.TimerId] = timer;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(ActorId owner, string timerId, CancellationToken ct)
        {
            lock (_timers) _timers.Remove(timerId);   // 不存在也算成功
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TimerOwner>> ScanAsync(DateTimeOffset upToUtc, int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<TimerOwner>>(Array.Empty<TimerOwner>());

        public Task<IReadOnlyList<TimerOwner>> LoadAllAsync(int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<TimerOwner>>(Array.Empty<TimerOwner>());

        public Task<int> CountAsync(CancellationToken ct) => Task.FromResult(_timers.Count);
    }
}
