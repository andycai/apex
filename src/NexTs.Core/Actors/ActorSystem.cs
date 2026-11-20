using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace NexTs.Actors;

/// <summary>
/// Actor 容器：按 ActorId 保证「一个 Id 一个邮箱」。用 Lazy 避免并发 GetOrAdd 造出多个实例。
/// 空闲超时会 flush 后回收；进程退出 / StopAsync 会把所有 Actor 完整落库。
/// </summary>
public sealed class ActorSystem : IAsyncDisposable
{
    private readonly Func<ActorId, IActor> _factory;
    private readonly ConcurrentDictionary<ActorId, Lazy<IActor>> _actors = new();
    private readonly TimeSpan _idleTimeout;
    private readonly Task _sweeper;
    private readonly CancellationTokenSource _stopCts = new();
    private int _disposed;

    public event Action<ActorId, Exception>? ActorError;

    public int Count => _actors.Count;

    public ActorSystem(Func<ActorId, IActor> factory, TimeSpan? idleTimeout = null)
    {
        _factory = factory;
        _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(10);
        _sweeper = SweepLoopAsync(_stopCts.Token);
    }

    private IActor GetOrCreate(ActorId id)
    {
        var lazy = _actors.GetOrAdd(
            id,
            key => new Lazy<IActor>(
                () => _factory(key),
                LazyThreadSafetyMode.ExecutionAndPublication));
        return lazy.Value;
    }

    public ValueTask TellAsync(ActorId id, object message, CancellationToken ct = default)
        => GetOrCreate(id).TellAsync(message, ct);

    public ValueTask<TResp> AskAsync<TResp>(
        ActorId id, object message, TimeSpan? timeout = null, CancellationToken ct = default)
        => GetOrCreate(id).AskAsync<TResp>(message, timeout, ct);

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromTicks(Math.Max(
            TimeSpan.FromSeconds(5).Ticks, _idleTimeout.Ticks / 2));
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var now = DateTime.UtcNow;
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
