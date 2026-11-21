using NexTs.Actors;
using NexTs.Persistence;
using NexTs.Time;

namespace NexTs.Demo;

internal static partial class Program
{
    private static async Task ActorLifecycleAsync()
    {
        var repo = new LifecycleRepository();
        var actor = new PlayerActor(ActorId.Player(12345), repo, SystemClock.Instance,
            persistInterval: TimeSpan.FromHours(1));
        var profile = await actor.AskAsync<ProfileDto>(new GetProfile());
        CheckEq("[31] 派生构造完成后才激活", profile.Uid, 12345L);
        await actor.AskAsync<CoinsDto>(new AddCoins(7));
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
        await using var recovering = new ActorSystem((key, c) => new PlayerActor(key, recoverRepo, c,
            persistInterval: TimeSpan.FromHours(1)));
        await recovering.AskAsync<CoinsDto>(id, new AddCoins(11));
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
            return new PlayerActor(key, idleRepo, c, persistInterval: TimeSpan.FromHours(1));
        }, TimeSpan.FromSeconds(1), idleClock))
        {
            idleSystem.ActorError += (_, _) => idleError.TrySetResult();
            await idleSystem.AskAsync<CoinsDto>(id, new AddCoins(13));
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
        public ValueTask TellAsync(object message, CancellationToken ct) => ValueTask.CompletedTask;
        public async ValueTask<T> AskAsync<T>(object message, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 2) BothEntered.TrySetResult();
            await Release.Task;
            return (T)message;
        }
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class LifecycleRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();
        public bool Fail;
        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);
        public Task<long> SaveAsync(StateKey key, PlayerState state, long version, CancellationToken ct)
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
        public ValueTask TellAsync(object message, CancellationToken ct) => ValueTask.CompletedTask;
        public ValueTask<T> AskAsync<T>(object message, TimeSpan? timeout = null, CancellationToken ct = default)
            => ValueTask.FromResult((T)(object)_number);
        public async Task StopAsync()
        { if (_number == 1) { _entered.TrySetResult(); await _release.Task; } }
    }
}
