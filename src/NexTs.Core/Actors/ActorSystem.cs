using System.Collections.Concurrent;
using NexTs.Time;

namespace NexTs.Actors;

/// <summary>
/// Actor 容器：按 ActorId 保证「一个 Id 一个邮箱」。用 Lazy 避免并发 GetOrAdd 造出多个实例。
/// 空闲超时会 flush 后回收；进程退出 / StopAsync 会把所有 Actor 完整落库。
/// </summary>
public sealed class ActorSystem : IAsyncDisposable
{
    private readonly Func<ActorId, IClock, IActor> _factory;
    private readonly ConcurrentDictionary<ActorId, Lazy<IActor>> _actors = new();
    private readonly TimeSpan _idleTimeout;
    private readonly IClock _clock;
    private readonly Task _sweeper;
    private readonly CancellationTokenSource _stopCts = new();
    private int _disposed;

    public event Action<ActorId, Exception>? ActorError;

    public int Count => _actors.Count;

    public ActorSystem(Func<ActorId, IClock, IActor> factory, TimeSpan? idleTimeout = null, IClock? clock = null)
    {
        _factory = factory;
        _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(10);
        // 空闲判定用注入的时钟：sweeper 拿它算「多久没动」，Actor 拿它盖 LastActiveUtc。
        // 两边同源不是靠注释维持的：时钟是工厂的必填参数（见 GetOrCreate），
        // 宿主拿不到它就构造不出 Actor，所以不存在「忘了传，静默回落系统钟」这条路径。
        _clock = clock ?? SystemClock.Instance;
        _sweeper = SweepLoopAsync(_stopCts.Token);
    }

    private IActor GetOrCreate(ActorId id)
    {
        // 停服后不能再造新 Actor：否则排空完成后到进程退出之间进来的请求会凭空造出
        // 一个永远不会被落库的实例，把状态写入黑洞。
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var lazy = _actors.GetOrAdd(
            id,
            key => new Lazy<IActor>(
                () => _factory(key, _clock),
                LazyThreadSafetyMode.ExecutionAndPublication));
        return lazy.Value;
    }

    public async ValueTask TellAsync(ActorId id, object message, CancellationToken ct = default)
        => await RunAsync<bool>(id, async actor =>
        {
            await actor.TellAsync(message, ct).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);

    public ValueTask<TResp> AskAsync<TResp>(
        ActorId id, object message, TimeSpan? timeout = null, CancellationToken ct = default)
        => RunAsync(id, actor => actor.AskAsync<TResp>(message, timeout, ct));

    /// <summary>
    /// 跑一次并检查实例是否已废：激活失败的 Actor 会永久失败，留在字典里就是「这个 uid 再也用不了」，
    /// 所以一旦确认为废就当场移出去，下一个请求重新构造、重新尝试加载状态。
    /// </summary>
    private async ValueTask<TResult> RunAsync<TResult>(
        ActorId id, Func<IActor, ValueTask<TResult>> operation)
    {
        var actor = GetOrCreate(id);
        try
        {
            return await operation(actor).ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (actor.ActivationError is not null) Evict(id, actor);
            throw;
        }
    }

    /// <summary>只踢掉「字典里那个实例正好是它」的条目；并发下可能已经被别人换掉了。</summary>
    private void Evict(ActorId id, IActor actor)
    {
        if (!_actors.TryGetValue(id, out var lazy)) return;
        try
        {
            if (!lazy.IsValueCreated || !ReferenceEquals(lazy.Value, actor)) return;
        }
        catch (Exception) { return; }
        // 必须拿字典里那个 lazy 实例去比：TryRemove 用引用相等，new 一个一模一样的也删不掉
        _actors.TryRemove(new KeyValuePair<ActorId, Lazy<IActor>>(id, lazy));
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromTicks(Math.Max(
            TimeSpan.FromSeconds(5).Ticks, _idleTimeout.Ticks / 2));
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var now = _clock.UtcNow.UtcDateTime;
                foreach (var kv in _actors)
                {
                    if (!kv.Value.IsValueCreated) continue;
                    if (now - kv.Value.Value.LastActiveUtc < _idleTimeout) continue;
                    if (!_actors.TryRemove(kv.Key, out var removed)) continue;
                    try { await removed.Value.StopAsync().ConfigureAwait(false); }
                    catch (Exception ex) { ActorError?.Invoke(kv.Key, ex); }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async Task StopAllAsync()
    {
        _stopCts.Cancel();
        try { await _sweeper.ConfigureAwait(false); }
        catch (OperationCanceledException) { }

        foreach (var kv in _actors)
        {
            if (!kv.Value.IsValueCreated) continue;
            try { await kv.Value.Value.StopAsync().ConfigureAwait(false); }
            catch (Exception ex) { ActorError?.Invoke(kv.Key, ex); }
        }
        _actors.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAllAsync().ConfigureAwait(false);
        _stopCts.Dispose();
    }
}
