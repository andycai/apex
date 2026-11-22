using System.Collections.Concurrent;
using NexTs.Time;

namespace NexTs.Actors;

/// <summary>按 ActorId 持有唯一实例，直到停止和最终落库成功后才释放所有权。</summary>
public sealed class ActorSystem : IAsyncDisposable
{
    private sealed class Slot
    {
        public readonly Lazy<IActor> Actor;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
        public TaskCompletionSource Idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Slot(Func<IActor> factory) { Actor = new Lazy<IActor>(factory); Idle.SetResult(); }
    }

    private readonly Func<ActorId, IClock, IActor> _factory;
    private readonly ConcurrentDictionary<ActorId, Slot> _actors = new();
    private readonly TimeSpan _idleTimeout;
    private readonly IClock _clock;
    private readonly Task _sweeper;
    private readonly CancellationTokenSource _stopCts = new();
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private readonly object _admission = new();
    private bool _stopping;
    private bool _disposed;
    private bool _disposeComplete;

    public event Action<ActorId, Exception>? ActorError;
    public int Count => _actors.Count;

    public ActorSystem(Func<ActorId, IClock, IActor> factory, TimeSpan? idleTimeout = null, IClock? clock = null)
    {
        _factory = factory;
        _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(10);
        _clock = clock ?? SystemClock.Instance;
        _sweeper = SweepLoopAsync(_stopCts.Token);
    }

    public async ValueTask TellAsync(ActorId id, object message, CancellationToken ct = default)
        => await RunAsync<bool>(id, async actor =>
        {
            await actor.TellAsync(message, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

    public ValueTask<TResp> AskAsync<TResp>(
        ActorId id, object message, TimeSpan? timeout = null, CancellationToken ct = default)
        => RunAsync(id, actor => actor.AskAsync<TResp>(message, timeout, ct), ct);

    private async ValueTask<TResult> RunAsync<TResult>(
        ActorId id, Func<IActor, ValueTask<TResult>> operation, CancellationToken ct)
    {
        while (true)
        {
            Slot slot;
            lock (_admission)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_stopping) throw new InvalidOperationException("Actor 容器正在停止");
                slot = _actors.GetOrAdd(id, key => new Slot(() => _factory(key, _clock)));
            }
            await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
            IActor actor;
            TaskCompletionSource idle;
            try
            {
                lock (_admission)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_stopping) throw new InvalidOperationException("Actor 容器正在停止");
                    if (!_actors.TryGetValue(id, out var current) || !ReferenceEquals(current, slot)) continue;
                    actor = slot.Actor.Value;
                    if (Interlocked.Increment(ref slot.Users) == 1)
                        slot.Idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    idle = slot.Idle;
                }
            }
            finally { slot.Gate.Release(); }

            // 生命周期门只保护准入；业务等待期间不持锁，跨 Actor 调用仍可前进。
            try { return await operation(actor).ConfigureAwait(false); }
            finally
            {
                if (Interlocked.Decrement(ref slot.Users) == 0)
                {
                    idle.TrySetResult();
                    // 提交失败的实例同样必须换掉：它的内存状态可能落后于库，
                    // 留着复用就是让下一笔扣款建在错的那份余额上。
                    if (actor.ActivationError is not null || actor.CommitError is not null)
                    {
                        // 清理和新准入共用锁；最后一次退出后，可能已有新调用占用同一槽位。
                        var retired = false;
                        lock (_admission)
                            if (Volatile.Read(ref slot.Users) == 0)
                                retired = _actors.TryRemove(new KeyValuePair<ActorId, Slot>(id, slot));
                        // 掩出字典只是不再复用它，不等于它已经停下：它的主循环和 PeriodicTimer
                        // 还在跑，会把那份「不确定」的内存状态在库恢复后写回去，而且是背着容器写的。
                        // StopAsync 会 await 主循环，所以不能放在 _admission 里。
                        if (retired)
                        {
                            try { await actor.StopAsync().ConfigureAwait(false); }
                            catch (Exception ex) { ActorError?.Invoke(id, ex); }
                        }
                    }
                }
            }
        }
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(5).Ticks, _idleTimeout.Ticks / 2));
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                foreach (var kv in _actors)
                {
                    var slot = kv.Value;
                    if (!slot.Actor.IsValueCreated || !await slot.Gate.WaitAsync(0, ct).ConfigureAwait(false)) continue;
                    try
                    {
                        if (Volatile.Read(ref slot.Users) != 0) continue;
                        if (_clock.UtcNow.UtcDateTime - slot.Actor.Value.LastActiveUtc < _idleTimeout) continue;
                        await slot.Actor.Value.StopAsync().ConfigureAwait(false);
                        _actors.TryRemove(new KeyValuePair<ActorId, Slot>(kv.Key, slot));
                    }
                    catch (Exception ex) { ActorError?.Invoke(kv.Key, ex); }
                    finally { slot.Gate.Release(); }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async Task StopAllAsync()
    {
        await _stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_admission) _stopping = true;
            var errors = new List<Exception>();
            foreach (var kv in _actors)
            {
                var slot = kv.Value;
                await slot.Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await slot.Idle.Task.ConfigureAwait(false);
                    if (slot.Actor.IsValueCreated) await slot.Actor.Value.StopAsync().ConfigureAwait(false);
                    _actors.TryRemove(new KeyValuePair<ActorId, Slot>(kv.Key, slot));
                }
                catch (Exception ex) { errors.Add(ex); ActorError?.Invoke(kv.Key, ex); }
                finally { slot.Gate.Release(); }
            }
            if (errors.Count != 0) throw new AggregateException("Actor 最终落库失败，保留实例以便重试", errors);
        }
        finally
        {
            lock (_admission) _stopping = false;
            _stopGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_admission)
        {
            if (_disposeComplete) return;
            _disposed = true;
        }
        // StopAll 后容器仍可复用，只有 Dispose 才终止空闲回收循环。
        _stopCts.Cancel();
        await _sweeper.ConfigureAwait(false);
        // 失败不会标成完成；调用方修复仓储后可再次 Dispose/StopAll 重试。
        await StopAllAsync().ConfigureAwait(false);
        lock (_admission) _disposeComplete = true;
    }
}
