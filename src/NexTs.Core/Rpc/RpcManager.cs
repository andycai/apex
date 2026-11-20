using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace NexTs.Rpc;

public sealed class RpcRemoteException : Exception
{
    public RpcRemoteException(string message) : base(message) { }
}

/// <summary>
/// RequestId -> TaskCompletionSource 的等待表。用 Timer 做超时，避免为每个请求挂一个 Task.Delay。
/// TryComplete / TryFail 谁先摘掉 pending 谁生效，天然处理「响应与超时同时到达」。
/// </summary>
public sealed class RpcManager : IDisposable
{
    private sealed class Pending
    {
        public readonly TaskCompletionSource<object> Tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Timer? Timer;
        public CancellationTokenRegistration CallerReg;

        public void Cleanup()
        {
            Timer?.Dispose();
            CallerReg.Dispose();
        }
    }

    private readonly ConcurrentDictionary<int, Pending> _pending = new();
    private int _seq;

    /// <summary>RequestId 跳过 0（0 保留给 Notify / 心跳）。</summary>
    public int NextRequestId()
    {
        int id;
        do { id = Interlocked.Increment(ref _seq) & 0x7FFFFFFF; } while (id == 0);
        return id;
    }

    public Task<object> Register(int requestId, TimeSpan timeout, CancellationToken callerToken)
    {
        var pending = new Pending();
        if (!_pending.TryAdd(requestId, pending))
            throw new InvalidOperationException($"重复的 RequestId: {requestId}");

        pending.Timer = new Timer(
            static state =>
            {
                var (owner, id, _) = ((RpcManager, int, Pending))state!;
                owner.TryFail(id, new TimeoutException($"RPC 请求 {id} 超时"));
            },
            (this, requestId, pending),
            timeout,
            Timeout.InfiniteTimeSpan);

        if (callerToken.CanBeCanceled)
        {
            pending.CallerReg = callerToken.Register(
                static state =>
                {
                    var (owner, id, _) = ((RpcManager, int, Pending))state!;
                    owner.TryFail(id, new OperationCanceledException("RPC 被取消"));
                },
                (this, requestId, pending));
        }
        return pending.Tcs.Task;
    }

    public bool TryComplete(int requestId, object response)
    {
        if (!_pending.TryRemove(requestId, out var pending)) return false;
        pending.Cleanup();
        return pending.Tcs.TrySetResult(response);
    }

    public bool TryFail(int requestId, Exception error)
    {
        if (!_pending.TryRemove(requestId, out var pending)) return false;
        pending.Cleanup();
        return pending.Tcs.TrySetException(error);
    }

    public void Dispose()
    {
        foreach (var kv in _pending)
            TryFail(kv.Key, new ObjectDisposedException(nameof(RpcManager)));
    }
}
