using Apex.Actors;
using Apex.Persistence;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>
    /// 仓储韧性：瞬时故障要重试，版本冲突不许重试，存储真死了要熔断而不是让每个 Actor 各自等超时。
    /// 这三条以前一条都没有——2000 个 Actor × 每 5s 一次落库，打满 Mongo 池时
    /// 产生了 12,748 条 MongoWaitQueueFullException，而外面一个字都看不到。
    /// </summary>
    private static async Task PersistenceResilienceAsync()
    {
        var key = StateKey.Of(ActorId.Player(9921));

        // ① 抖动：前两次抛 IO，第三次成功 → 业务看到的是成功，代价是两次退避
        var flaky = new ResilienceProbeRepository { SucceedOnAttempt = 3 };
        var resilient = new ResilientStateRepository<PlayerState>(flaky, Fast);
        long version = await resilient.SaveAsync(key, new PlayerState { Coins = 5 }, 0, CancellationToken.None)
            .ConfigureAwait(false);
        CheckEq("[90] 瞬时故障重试后写入成功", version, 1L);
        CheckEq("[90] 尝试次数等于成功所需次数", flaky.Attempts, 3);
        CheckEq("[90] 重试次数可观测", resilient.Retries, 2L);

        // ② 版本冲突是永久失败：重试它只会把「谁写错了」掩盖成「存储慢」
        var conflict = new ResilienceProbeRepository { Conflict = true };
        var noRetry = new ResilientStateRepository<PlayerState>(conflict, Fast);
        bool conflicted = false;
        try
        {
            await noRetry.SaveAsync(key, new PlayerState { Coins = 6 }, 0, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StateConflictException) { conflicted = true; }
        Check("[90] 版本冲突不重试", conflicted && conflict.Attempts == 1 && noRetry.Retries == 0L);

        // ③ 熔断：连续失败到阈值之后，窗口内的调用直接失败，不再打存储
        var dead = new ResilienceProbeRepository { FailAlways = true };
        var breaker = new ResilientStateRepository<PlayerState>(dead, new PersistenceResilienceOptions
        {
            MaxAttempts = 1,
            BaseDelay = TimeSpan.Zero,
            MaxDelay = TimeSpan.Zero,
            Jitter = 0,
            CircuitFailureThreshold = 2,
            CircuitBreakDuration = TimeSpan.FromSeconds(30),
        });

        for (int i = 0; i < 2; i++)
        {
            try { await breaker.LoadAsync(key, CancellationToken.None).ConfigureAwait(false); }
            catch (IOException) { }
        }
        int attemptsWhenOpened = dead.Attempts;

        bool fastFailed = false;
        try { await breaker.LoadAsync(key, CancellationToken.None).ConfigureAwait(false); }
        catch (RepositoryUnavailableException) { fastFailed = true; }
        Check("[90] 熔断窗口内直接拒绝，不再打存储", fastFailed && dead.Attempts == attemptsWhenOpened);
        CheckEq("[90] 熔断拒绝次数可观测", breaker.CircuitRejections, 1L);

        // ④ 窗口到期后放一次探针：存储恢复 → 熔断自动合上
        var recovering = new ResilienceProbeRepository();
        var shortBreak = new ResilientStateRepository<PlayerState>(recovering, new PersistenceResilienceOptions
        {
            MaxAttempts = 1,
            BaseDelay = TimeSpan.Zero,
            MaxDelay = TimeSpan.Zero,
            Jitter = 0,
            CircuitFailureThreshold = 1,
            CircuitBreakDuration = TimeSpan.FromMilliseconds(30),
        });
        try { await shortBreak.LoadAsync(key, CancellationToken.None).ConfigureAwait(false); } catch (IOException) { }
        await Task.Delay(60).ConfigureAwait(false);
        bool closed = true;
        try { await shortBreak.LoadAsync(key, CancellationToken.None).ConfigureAwait(false); }
        catch (RepositoryUnavailableException) { closed = false; }
        Check("[90] 熔断窗口到期后自动放探针（不需要人工重置）", closed);
    }

    private static readonly PersistenceResilienceOptions Fast = new()
    {
        MaxAttempts = 3,
        BaseDelay = TimeSpan.FromMilliseconds(5),
        MaxDelay = TimeSpan.FromMilliseconds(20),
        Jitter = 0,
    };

    /// <summary>可编程的假仓储：按开关抛 IO / 抛版本冲突 / 第 N 次才成功。</summary>
    private sealed class ResilienceProbeRepository : IStateRepository<PlayerState>
    {
        public int SucceedOnAttempt { get; init; } = 1;
        public bool Conflict { get; init; }
        public bool FailAlways { get; init; }
        public int Attempts;

        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
        {
            int n = Interlocked.Increment(ref Attempts);
            if (FailAlways) return Task.FromException<StateEnvelope<PlayerState>?>(new IOException("injected load failure"));
            return Task.FromResult<StateEnvelope<PlayerState>?>(null);
        }

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, long? fence, CancellationToken ct)
        {
            int n = Interlocked.Increment(ref Attempts);
            if (Conflict) return Task.FromException<long>(new StateConflictException(key, expectedVersion, expectedVersion + 1));
            if (n < SucceedOnAttempt) return Task.FromException<long>(new IOException("injected save failure"));
            return Task.FromResult(expectedVersion + 1);
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => Task.CompletedTask;
    }
}
