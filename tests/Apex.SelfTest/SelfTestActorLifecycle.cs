using Apex.Actors;
using Apex.Persistence;
using Apex.Time;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task ActorLifecycleAsync()
    {
        await StuckWatchdogAsync().ConfigureAwait(false);
        var repo = new LifecycleRepository();
        var actor = new FlushProbeActor(ActorId.Player(12345), repo, SystemClock.Instance,
            persistInterval: TimeSpan.FromHours(1));
        var profile = await actor.AskAsync<ProfileDto>(new GetProfile());
        CheckEq("[31] 派生构造完成后才激活", profile.Uid, 12345L);
        await actor.AskAsync<CoinsDto>(new Deposit(7));
        repo.Fail = true;
        Exception? failure = null;
        try { await actor.StopAsync(); } catch (Exception ex) { failure = ex; }
        Check("[31] 最终落库失败阻止停止成功", failure is IOException && actor.LastPersistError is IOException);
        repo.Fail = false;
        await actor.StopAsync();
        var saved = await repo.LoadAsync(StateKey.Of(actor.Id), CancellationToken.None);
        CheckEq("[31] 再次停止重试保留的脏状态", saved?.State.Coins, 7L);

        var clock = new ManualClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int created = 0;
        await using var system = new ActorSystem((id, c) => new LifecycleGateActor(id, c,
            Interlocked.Increment(ref created), entered, release), TimeSpan.FromSeconds(1), clock);
        var id = ActorId.Player(77);
        await system.AskAsync<int>(id, 1);
        clock.Advance(TimeSpan.FromSeconds(10));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(7));
        var next = system.AskAsync<int>(id, 1).AsTask();
        await Task.Delay(50);
        Check("[31] 回收完成前不创建第二实例", created == 1 && !next.IsCompleted);
        release.SetResult();
        CheckEq("[31] 回收完成后才能建立新实例", await next.WaitAsync(TimeSpan.FromSeconds(2)), 2);

        var recoverRepo = new LifecycleRepository();
        await using var recovering = new ActorSystem((key, c) => new FlushProbeActor(key, recoverRepo, c,
            persistInterval: TimeSpan.FromHours(1)));
        await recovering.AskAsync<CoinsDto>(id, new Deposit(11));
        recoverRepo.Fail = true;
        Exception? stopFailure = null;
        try { await recovering.StopAllAsync(); } catch (Exception ex) { stopFailure = ex; }
        Check("[31] 容器停止失败保留唯一实例", stopFailure is not null && recovering.Count == 1);
        Exception? disposeFailure = null;
        try { await recovering.DisposeAsync(); } catch (Exception ex) { disposeFailure = ex; }
        Check("[31] Dispose 失败仍保留实例", disposeFailure is not null && recovering.Count == 1);
        recoverRepo.Fail = false;
        await recovering.DisposeAsync();
        CheckEq("[31] 容器重试停止后移除实例", recovering.Count, 0);
        var recovered = await recoverRepo.LoadAsync(StateKey.Of(id), CancellationToken.None);
        CheckEq("[31] 容器停止恢复后状态不丢", recovered?.State.Coins, 11L);

        var idleRepo = new LifecycleRepository();
        var idleClock = new ManualClock();
        var idleError = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int idleCreations = 0;
        await using (var idleSystem = new ActorSystem((key, c) =>
        {
            Interlocked.Increment(ref idleCreations);
            return new FlushProbeActor(key, idleRepo, c, persistInterval: TimeSpan.FromHours(1));
        }, TimeSpan.FromSeconds(1), idleClock))
        {
            idleSystem.ActorError += (_, _) => idleError.TrySetResult();
            await idleSystem.AskAsync<CoinsDto>(id, new Deposit(13));
            idleRepo.Fail = true;
            idleClock.Advance(TimeSpan.FromSeconds(10));
            await idleError.Task.WaitAsync(TimeSpan.FromSeconds(7));
            Check("[31] 空闲回收落库失败保留原实例", idleSystem.Count == 1 && idleCreations == 1);
            idleRepo.Fail = false;
            await idleSystem.StopAllAsync();
            var idleSaved = await idleRepo.LoadAsync(StateKey.Of(id), CancellationToken.None);
            CheckEq("[31] 空闲回收失败后可恢复落库", idleSaved?.State.Coins, 13L);
        }

        var concurrent = new ConcurrentAdmissionActor(ActorId.Player(88));
        await using var admission = new ActorSystem((_, _) => concurrent);
        var first = admission.AskAsync<int>(concurrent.Id, 1).AsTask();
        var second = admission.AskAsync<int>(concurrent.Id, 2).AsTask();
        bool admitted = true;
        try { await concurrent.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (TimeoutException) { admitted = false; }
        concurrent.Release.TrySetResult();
        await Task.WhenAll(first, second);
        Check("[31] 生命周期门不串行业务等待", admitted);

        using var errorRead = new ManualResetEventSlim();
        using var releaseErrorRead = new ManualResetEventSlim();
        var activeCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActiveCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int failedCreations = 0;
        await using (var activationRace = new ActorSystem((key, _) => new ActivationRemovalActor(key,
            Interlocked.Increment(ref failedCreations), errorRead, releaseErrorRead, activeCall, releaseActiveCall)))
        {
            var initial = Task.Run(async () => await activationRace.AskAsync<int>(id, 1));
            Check("[31] 激活失败清理进入受控窗口", errorRead.Wait(TimeSpan.FromSeconds(2)));
            var inFlight = Task.Run(async () => await activationRace.AskAsync<int>(id, 2));
            await activeCall.Task.WaitAsync(TimeSpan.FromSeconds(2));
            releaseErrorRead.Set();
            await initial.WaitAsync(TimeSpan.FromSeconds(2));
            await activeCall.Task.WaitAsync(TimeSpan.FromSeconds(2));
            int generation = await activationRace.AskAsync<int>(id, 3);
            releaseActiveCall.TrySetResult();
            CheckEq("[31] 激活失败清理不移除仍有在途调用的槽位",
                await inFlight.WaitAsync(TimeSpan.FromSeconds(2)), generation);
        }

        var reuseClock = new ManualClock();
        await using (var reusable = new ActorSystem((key, c) => new PlayerActor(key,
            new InMemoryStateRepository<PlayerState>(), c), TimeSpan.FromSeconds(1), reuseClock))
        {
            await reusable.AskAsync<ProfileDto>(id, new GetProfile());
            await reusable.StopAllAsync();
            await reusable.AskAsync<ProfileDto>(id, new GetProfile());
            reuseClock.Advance(TimeSpan.FromSeconds(10));
            var deadline = DateTime.UtcNow.AddSeconds(7);
            while (reusable.Count != 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            CheckEq("[31] StopAll 后复用仍会空闲回收", reusable.Count, 0);
        }

        var failedRepo = new LifecycleRepository();
        var failedClock = new ManualClock();
        await using (var failedReuse = new ActorSystem((key, c) => new FlushProbeActor(key,
            failedRepo, c, persistInterval: TimeSpan.FromHours(1)), TimeSpan.FromSeconds(1), failedClock))
        {
            await failedReuse.AskAsync<CoinsDto>(id, new Deposit(17));
            failedRepo.Fail = true;
            try { await failedReuse.StopAllAsync(); } catch (AggregateException) { }
            Exception? rejected = null;
            try { await failedReuse.AskAsync<CoinsDto>(id, new Deposit(1)); }
            catch (Exception ex) { rejected = ex; }
            Check("[31] StopAll 失败保留的实例拒绝新业务", rejected is ObjectDisposedException);
            failedRepo.Fail = false;
            await failedReuse.AskAsync<ProfileDto>(ActorId.Player(78), new GetProfile());
            failedClock.Advance(TimeSpan.FromSeconds(10));
            var deadline = DateTime.UtcNow.AddSeconds(7);
            while (failedReuse.Count != 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            CheckEq("[31] StopAll 失败后回收器仍能重试并回收新实例", failedReuse.Count, 0);
            var restored = await failedRepo.LoadAsync(StateKey.Of(id), CancellationToken.None);
            CheckEq("[31] 失败实例未执行新业务且脏状态保存", restored?.State.Coins, 17L);
        }

        // 提交失败 → 容器把实例换掉。换掉 ≠ 已经停下：那份「到底写没写进去」的内存状态
        // 若还挂在定时器上，库一恢复它就会把不确定写成确定，而且是背着容器写的。
        var zombieRepo = new ProbeRepository();
        var zombieKey = ActorId.Player(7102);
        await using (var zombies = new ActorSystem((key, c) => new PlayerActor(key, zombieRepo, c,
            persistInterval: TimeSpan.FromMilliseconds(20))))
        {
            zombieRepo.FailSaves = true;
            Exception? commitFailure = null;
            try { await zombies.AskAsync<CoinsDto>(zombieKey, new AddCoins(5, "zombie-1")); }
            catch (Exception ex) { commitFailure = ex; }
            Check("[40] 提交失败穿到调用方（结果未知，原因是 IOException）",
                commitFailure is TimeoutException && commitFailure.GetType().Name == "ActorOutcomeUnknownException"
                && commitFailure.InnerException is IOException,
                commitFailure?.GetType().Name ?? "没有抛");

            var afterFailure = Volatile.Read(ref zombieRepo.Saves);
            await Task.Delay(300);
            CheckEq("[40] 被换掉的实例不再定时重试落库", Volatile.Read(ref zombieRepo.Saves), afterFailure);

            zombieRepo.FailSaves = false;
            var reloaded = await zombies.AskAsync<CoinsDto>(zombieKey, new AddCoins(0, string.Empty));
            CheckEq("[40] 那次失败的加币没有落进库", reloaded.Coins, 0L);
        }
    }

    private sealed class ActivationRemovalActor : IActor
    {
        private readonly int _generation;
        private readonly ManualResetEventSlim _errorRead, _releaseErrorRead;
        private readonly TaskCompletionSource _activeCall, _releaseActiveCall;
        private int _errorReads;
        public ActivationRemovalActor(ActorId id, int generation, ManualResetEventSlim errorRead,
            ManualResetEventSlim releaseErrorRead, TaskCompletionSource activeCall, TaskCompletionSource releaseActiveCall)
        { Id = id; _generation = generation; _errorRead = errorRead; _releaseErrorRead = releaseErrorRead;
            _activeCall = activeCall; _releaseActiveCall = releaseActiveCall; }
        public ActorId Id { get; }
        public DateTime LastActiveUtc => DateTime.MaxValue;
        public Exception? ActivationError
        {
            get
            {
                if (_generation != 1) return null;
                if (Interlocked.Increment(ref _errorReads) == 1)
                { _errorRead.Set(); _releaseErrorRead.Wait(TimeSpan.FromSeconds(5)); }
                return new IOException("injected activation failure");
            }
        }
        public Exception? CommitError => null;
        public ValueTask TellAsync(object message, CancellationToken ct) => ValueTask.CompletedTask;
        public async ValueTask<T> AskAsync<T>(object message, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            if ((int)message == 2) { _activeCall.TrySetResult(); await _releaseActiveCall.Task; }
            return (T)(object)_generation;
        }
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class ConcurrentAdmissionActor : IActor
    {
        private int _calls;
        public readonly TaskCompletionSource BothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentAdmissionActor(ActorId id) => Id = id;
        public ActorId Id { get; }
        public DateTime LastActiveUtc => DateTime.MaxValue;
        public Exception? ActivationError => null;
        public Exception? CommitError => null;
        public ValueTask TellAsync(object message, CancellationToken ct) => ValueTask.CompletedTask;
        public async ValueTask<T> AskAsync<T>(object message, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 2) BothEntered.TrySetResult();
            await Release.Task;
            return (T)message;
        }
        public Task StopAsync() => Task.CompletedTask;
    }

    /// <summary>
    /// 只改内存 + 置脏，不提交。
    /// 这些用例考的是 <see cref="ActorBase{TState}"/> 的定时/停机 flush 这条老路径，
    /// 与经济类操作的「回包前必须落库」是两个不同契约；用 AddCoins 会把两者搅在一起，
    /// 于是落库一失败就变成「提交失败」而不是「flush 失败」，断言测的就不是它想测的东西了。
    /// </summary>
    /// <summary>
    /// 后台落库撞版本冲突：别人已经写下了更新的版本（双主、手工改库），这个实例的内存状态从此不可信。
    /// 以前只停掉周期重试、实例照常回成功，之后的改动全部写不进去，回收时才一并丢掉。
    /// 必须和行内提交失败一样封死实例，让下一次请求从库重载。
    /// </summary>
    private static async Task FlushConflictSealsInstanceAsync()
    {
        var repo = new InMemoryStateRepository<PlayerState>();
        var system = new ActorSystem((key, clock) => new FlushProbeActor(key, repo, clock, TimeSpan.FromMilliseconds(40)));
        var id = ActorId.Player(9701);
        var key = StateKey.Of(id);
        try
        {
            await system.AskAsync<CoinsDto>(id, new Deposit(5)).ConfigureAwait(false);
            Check("[RConflict] 第一次周期落库写下去了", await VersionReachesAsync(repo, key, 1).ConfigureAwait(false));

            // 另一个写者推进了版本
            var stored = (await repo.LoadAsync(key, CancellationToken.None).ConfigureAwait(false))!.Value;
            stored.State.Coins = 100;
            await repo.SaveAsync(key, stored.State, stored.Version, CancellationToken.None).ConfigureAwait(false);

            // 本实例再改一笔：下一次周期落库必然撞冲突
            await system.AskAsync<CoinsDto>(id, new Deposit(1)).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);

            long coins;
            try
            {
                coins = (await system.AskAsync<ProfileDto>(id, new GetProfile()).ConfigureAwait(false)).Coins;
            }
            catch (InvalidOperationException)
            {
                // 封死的实例当场拒绝，并被容器换掉：下一次请求从库重载
                coins = (await system.AskAsync<ProfileDto>(id, new GetProfile()).ConfigureAwait(false)).Coins;
            }
            CheckEq("[RConflict] 版本冲突之后从库重载，不再以过期内存服务（库里是 100，旧内存是 6）", coins, 100L);
        }
        finally
        {
            // 修复前，旧实例停机时还会再撞一次冲突：那是被测缺陷的症状，不能让它中断整轮自测。
            try { await system.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
    }

    private static async Task<bool> VersionReachesAsync(InMemoryStateRepository<PlayerState> repo, StateKey key, long version)
    {
        for (int i = 0; i < 100; i++)
        {
            if ((await repo.LoadAsync(key, CancellationToken.None).ConfigureAwait(false))?.Version >= version) return true;
            await Task.Delay(20).ConfigureAwait(false);
        }
        return false;
    }

    private sealed class FlushProbeActor : ActorBase<PlayerState>
    {
        public FlushProbeActor(ActorId id, IStateRepository<PlayerState> repository, IClock clock,
            TimeSpan? persistInterval = null)
            : base(id, repository, clock, persistInterval) { }

        protected override ValueTask<object?> HandleAsync(object message, CancellationToken ct) => message switch
        {
            Deposit deposit => DepositNow(deposit),
            GetProfile => new ValueTask<object?>(Profile()),
            _ => throw new InvalidOperationException($"未知探针消息: {message.GetType().Name}"),
        };

        private ValueTask<object?> DepositNow(Deposit deposit)
        {
            State.Coins += deposit.Amount;
            MarkDirty();
            return new ValueTask<object?>(new CoinsDto(State.Coins));
        }

        private ProfileDto Profile()
            => new(long.Parse(Id.Key), State.Nickname, State.Level, State.Coins, State.LoginCount);
    }

    private sealed record Deposit(long Amount);

    private sealed class LifecycleRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();
        public bool Fail;
        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);
        public Task<long> SaveAsync(StateKey key, PlayerState state, long version, long? fence, CancellationToken ct)
            => Fail ? Task.FromException<long>(new IOException("injected save failure"))
                : _inner.SaveAsync(key, state, version, ct);
        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);
    }

    private sealed class LifecycleGateActor : IActor
    {
        private readonly int _number;
        private readonly TaskCompletionSource _entered, _release;
        public LifecycleGateActor(ActorId id, IClock clock, int number,
            TaskCompletionSource entered, TaskCompletionSource release)
        { Id = id; LastActiveUtc = clock.UtcNow.UtcDateTime; _number = number; _entered = entered; _release = release; }
        public ActorId Id { get; }
        public DateTime LastActiveUtc { get; }
        public Exception? ActivationError => null;
        public Exception? CommitError => null;
        public ValueTask TellAsync(object message, CancellationToken ct) => ValueTask.CompletedTask;
        public ValueTask<T> AskAsync<T>(object message, TimeSpan? timeout = null, CancellationToken ct = default)
            => ValueTask.FromResult((T)(object)_number);
        public async Task StopAsync()
        { if (_number == 1) { _entered.TrySetResult(); await _release.Task; } }
    }


    /// <summary>
    /// 卡死看门狗：一条消息在 Actor 里住太久，必须被点名（ActorId + 消息类型 + 时长）。
    /// 没有它，「某个 handler 里一次同步等待」的唯一症状是玩家投诉，进程照常活着、CPU 也许只有 5%。
    /// </summary>
    private static async Task StuckWatchdogAsync()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource<(ActorId Id, string Message, long Elapsed)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await using var system = new ActorSystem(
            (id, c) => new StuckProbeActor(id, new InMemoryStateRepository<PlayerState>(), c, gate.Task),
            clock: SystemClock.Instance,
            stuckThreshold: TimeSpan.FromMilliseconds(100));
        system.ActorStuck += (id, message, elapsed) => reported.TrySetResult((id, message, elapsed));

        var id = ActorId.Player(9911);
        await system.TellAsync(id, new StuckMessage(), CancellationToken.None).ConfigureAwait(false);

        var hit = await reported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        CheckEq("[89] 看门狗点名的是卡住的那个 Actor", hit.Id, id);
        CheckEq("[89] 报告里带正在处理的消息类型", hit.Message, nameof(StuckMessage));
        Check($"[89] 报告里带住留时长（实测 {hit.Elapsed}ms）", hit.Elapsed >= 100);
        CheckEq("[89] 同一段卡死只报一次，不刷屏", system.StuckDetections, 1L);

        gate.TrySetResult();
    }

    private sealed record StuckMessage;

    private sealed class StuckProbeActor : ActorBase<PlayerState>
    {
        private readonly Task _gate;

        public StuckProbeActor(ActorId id, IStateRepository<PlayerState> repository, IClock clock, Task gate)
            : base(id, repository, clock)
            => _gate = gate;

        protected override async ValueTask<object?> HandleAsync(object message, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            return null;
        }
    }
}
