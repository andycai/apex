using System.Collections.Concurrent;

namespace NexTs.Rpc;

/// <summary>对端回了错误响应。<see cref="Code"/> 是稳定契约，Message 只给人看。</summary>
public sealed class RpcRemoteException : Exception
{
    public int Code { get; }

    public RpcRemoteException(int code, string message) : base(message) => Code = code;
}

/// <summary>对端回了一个 RequestId 对得上、但消息类型不对的响应。不清掉挂起项：合法响应仍可完成它。</summary>
public sealed class RpcProtocolException : Exception
{
    public RpcProtocolException(string message) : base(message) { }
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
        /// <summary>期望的响应 MsgId（由契约 @resp 推导）；0 表示调用方未声明，不校验。</summary>
        public int ExpectedMsgId;

        public void Cleanup()
        {
            Timer?.Dispose();
            CallerReg.Dispose();
        }
    }

    private readonly ConcurrentDictionary<int, Pending> _pending = new();
    private int _seq;
    private readonly object _lifecycle = new();
    private bool _disposed;

    /// <summary>RequestId 跳过 0（0 保留给 Notify / 心跳）。</summary>
    public int NextRequestId()
    {
        int id;
        do { id = Interlocked.Increment(ref _seq) & 0x7FFFFFFF; } while (id == 0);
        return id;
    }

    public Task<object> Register(
        int requestId, TimeSpan timeout, CancellationToken callerToken, int expectedMsgId = 0)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var pending = new Pending { ExpectedMsgId = expectedMsgId };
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
    }

    /// <summary>
    /// 完成一个挂起调用。msgId 必须等于注册时声明的期望响应号：
    /// 只按 RequestId 认领的话，任何一条 RpcResponse（哪怕是别的原因发来的）都能提前完成别人的调用，
    /// 调用方拿到的是类型不对的结果，而真正的响应到后因 pending 已摘除被静默丢弃。
    /// </summary>
    public bool TryComplete(int requestId, int msgId, object response)
    {
        if (!_pending.TryGetValue(requestId, out var pending)) return false;
        if (pending.ExpectedMsgId != 0 && msgId != pending.ExpectedMsgId)
            throw new RpcProtocolException(
                $"RPC 请求 {requestId} 期望响应 MsgId 0x{pending.ExpectedMsgId:X}，实际收到 0x{msgId:X}");
        if (!_pending.TryRemove(requestId, out pending)) return false;
        pending.Cleanup();
        return pending.Tcs.TrySetResult(response);
    }

    /// <summary>有人在等这个 RequestId 的应答吗。响应快通路用它决定要不要反序列化。</summary>
    public bool HasPending(int requestId) => _pending.ContainsKey(requestId);

    public bool TryFail(int requestId, Exception error)
    {
        if (!_pending.TryRemove(requestId, out var pending)) return false;
        pending.Cleanup();
        return pending.Tcs.TrySetException(error);
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
        }
        foreach (var kv in _pending)
            TryFail(kv.Key, new ObjectDisposedException(nameof(RpcManager)));
    }
}
