using System.Net.Sockets;
using Google.Protobuf;
using NexTs.Protocol;

namespace NexTs.Bench;

/// <summary>
/// 基准客户端：直连 TCP，自己收发帧。
///
/// 不复用 <c>tests/NexTs.SelfTest/FrameClient.cs</c>：那个客户端为了把断言写清楚，
/// 每读一帧都要 <c>ToArray()</c> 一次并保留历史；基准要的是「测量本身别成为瓶颈」，
/// 所以这里只做最小动作：一次 send、按 RequestId 匹配回包、记一个时间戳。
/// </summary>
internal sealed class BenchClient : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly FrameAssembler _assembler = new();
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly Dictionary<int, TaskCompletionSource<Frame>> _pending = new();
    private readonly object _gate = new();
    private readonly Task _reader;
    private int _nextRequestId;
    private volatile bool _closed;

    public long Uid { get; private set; }

    private BenchClient(TcpClient tcp)
    {
        _tcp = tcp;
        _tcp.NoDelay = true;
        _stream = tcp.GetStream();
        _reader = Task.Run(ReadLoopAsync);
    }

    public static BenchClient Connect(string host, int port)
    {
        var tcp = new TcpClient { NoDelay = true };
        tcp.Connect(host, port);
        return new BenchClient(tcp);
    }

    /// <summary>登录。失败直接抛：基准里一个连不上的客户端会让后面的数字全是错的。</summary>
    public async Task LoginAsync(string account, string password, CancellationToken ct)
    {
        var req = new NexTs.Demo.Proto.C2G_LoginRequest
        {
            Account = account,
            Password = password,
            AppVersion = "bench",
            ProtocolVersion = NexTs.Demo.MsgIds.ContractVersion,
        };
        var res = await CallAsync<NexTs.Demo.Proto.G2C_LoginResponse>(
            NexTs.Demo.MsgIds.C2G_LoginRequest, req, ct).ConfigureAwait(false);
        if (res.Error != NexTs.Demo.Proto.ErrorCode.Unspecified || res.PlayerId == 0)
            throw new InvalidOperationException($"登录失败：account={account} error={res.Error}");
        Uid = res.PlayerId;
    }

    public async Task<TResp> CallAsync<TResp>(int msgId, IMessage request, CancellationToken ct)
        where TResp : class, IMessage<TResp>, new()
    {
        var frame = await CallRawAsync(msgId, request, ct).ConfigureAwait(false);
        var resp = new TResp();
        resp.MergeFrom(frame.Payload.Span);
        return resp;
    }

    public async Task<Frame> CallRawAsync(int msgId, IMessage request, CancellationToken ct)
    {
        int reqId = Interlocked.Increment(ref _nextRequestId);
        var completion = new TaskCompletionSource<Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending[reqId] = completion;

        var bytes = FrameCodec.ToArray(new Frame(
            FrameFlags.RpcRequest, msgId, reqId, request.ToByteArray()));
        try
        {
            await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate) _pending.Remove(reqId);
            throw;
        }

        return await completion.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_closed)
            {
                int read = await _stream.ReadAsync(_buffer).ConfigureAwait(false);
                if (read == 0) break;
                _assembler.Append(_buffer.AsSpan(0, read));
                while (_assembler.TryRead(out var frame))
                {
                    TaskCompletionSource<Frame>? completion;
                    lock (_gate) _pending.Remove(frame.RequestId, out completion);
                    // 必须复制：TryRead 的 Payload 指向 _assembler 的内部缓冲，
                    // 下一轮 Append 就会覆盖它。测试端曾因此读到「半个消息」并抛
                    // InvalidProtocolBufferException: Completed reading a message while more data was available。
                    completion?.TrySetResult(new Frame(frame.Flags, frame.MsgId, frame.RequestId, frame.Payload.ToArray()));
                }
            }
        }
        catch (Exception ex)
        {
            FailAll(ex);
        }
        finally
        {
            FailAll(new IOException("连接已关闭"));
        }
    }

    private void FailAll(Exception ex)
    {
        TaskCompletionSource<Frame>[] pending;
        lock (_gate)
        {
            pending = _pending.Values.ToArray();
            _pending.Clear();
        }
        foreach (var tcs in pending) tcs.TrySetException(ex);
    }

    public ValueTask DisposeAsync()
    {
        _closed = true;
        try { _stream.Dispose(); } catch { /* 已关 */ }
        try { _tcp.Dispose(); } catch { /* 已关 */ }
        FailAll(new ObjectDisposedException(nameof(BenchClient)));
        return ValueTask.CompletedTask;
    }
}
