using System;
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Apex.Protocol;

namespace Apex.Transport.Tcp;

/// <summary>
/// 主动发起的一条 TCP 连接，按帧读取。
///
/// <para>
/// 服务端有 <see cref="TcpServerTransport"/> 就够；但「进程 A 主动去连进程 B」在传输层
/// 一直没有出口，各处只能自己 <c>new TcpClient()</c> —— 于是每个调用点都要重写一遍
/// 连接超时、半包拼装、缓冲复用、关闭顺序，而这几处写错的症状分别是「偶发卡死」
/// 「大数据帧永远收不全」「句柄泄漏」。放在传输层里只写一遍。
/// </para>
/// <para>
/// 读侧一定跑在独立任务里：调用方拿到 <see cref="ReadAsync"/> 之后按需等待，
/// 不让「对端没说话」占住任何业务线程。
/// </para>
/// </summary>
public sealed class TcpLink : IAsyncDisposable
{
    private const int ReadBufferSize = 8192;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly FrameAssembler _assembler;
    private readonly Channel<Frame> _inbound;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private Task? _reader;
    private int _disposed;

    private TcpLink(TcpClient client, int maxFrameSize)
    {
        _client = client;
        _stream = client.GetStream();
        _assembler = new FrameAssembler(maxFrameSize, ReadBufferSize);
        _inbound = Channel.CreateBounded<Frame>(new BoundedChannelOptions(256)
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>对端地址，用于日志与「连的是谁」的断言。</summary>
    public IPEndPoint? RemoteEndPoint => _client.Client.RemoteEndPoint as IPEndPoint;

    /// <summary>读侧因为对端关闭或出错而结束时完成；读取方据此区分「没消息」与「已经断了」。</summary>
    public Task Completion => _reader ?? Task.CompletedTask;

    /// <summary>
    /// 建立连接。超时必须显式给：默认的 TCP 连接超时是操作系统级的（分钟计），
    /// 而跨服调用最怕的就是「不知道对端死了，一直在等」。
    /// </summary>
    public static async Task<TcpLink> ConnectAsync(
        IPEndPoint endpoint,
        TimeSpan timeout,
        int maxFrameSize = FrameCodec.DefaultMaxFrameSize,
        int socketBufferBytes = 0,
        CancellationToken ct = default)
    {
        if (endpoint is null) throw new ArgumentNullException(nameof(endpoint));
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout), "连接超时必须为正");

        // 句柄是在构造函数里拿的，所以 ENFILE / EMFILE 会从这里抛出去 ——
        // 必须由本方法自己 dispose，否则调用方每次重试都漏一个句柄。
        var client = new TcpClient { NoDelay = true };
        try
        {
            if (socketBufferBytes > 0)
            {
                client.ReceiveBufferSize = socketBufferBytes;
                client.SendBufferSize = socketBufferBytes;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            await client.ConnectAsync(endpoint.Address, endpoint.Port, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        var link = new TcpLink(client, maxFrameSize);
        link._reader = link.ReadLoopAsync();
        return link;
    }

    /// <summary>
    /// 发一整帧。并发调用是安全的（内部串行化），但不保证到达顺序 ——
    /// 需要顺序的协议应在帧里自带序号。
    /// </summary>
    public async ValueTask SendAsync(Frame frame, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        var size = FrameCodec.EnsureFrameSize(frame);
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            FrameCodec.WriteTo(buffer.AsSpan(0, size), frame);
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(buffer.AsMemory(0, size), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 等下一条完整的帧。对端正常关闭时抛 <see cref="EndOfStreamException"/>，
    /// 而不是返回 false —— 「流结束了」和「这一轮没数据」是两件事，
    /// 混成一个返回值会让调用方在连接已断的情况下继续发请求。
    /// </summary>
    public async ValueTask<Frame> ReadAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (await _inbound.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            if (_inbound.Reader.TryRead(out var frame))
                return frame;

        throw new EndOfStreamException("对端已关闭连接");
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[ReadBufferSize];
        Exception? failure = null;
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                int read = await _stream.ReadAsync(buffer, _lifetime.Token).ConfigureAwait(false);
                if (read == 0) break;

                _assembler.Append(buffer.AsSpan(0, read));
                // 入队前拷贝：ReadAsync 的调用方可能晚很久才取，而 _assembler 的缓冲
                // 下一轮就被追加/压缩写回去。不拷贝就是把「读到的字节」交给下一个 append 覆盖。
                while (_assembler.TryRead(out var frame))
                    await _inbound.Writer.WriteAsync(frame.CopyOwned(), _lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* 主动关闭 */ }
        catch (Exception ex) { failure = ex; }
        finally
        {
            _inbound.Writer.TryComplete(failure);
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(TcpLink));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // 顺序：先取消读循环再关 socket。反过来会让 ReadAsync 抛 ObjectDisposedException，
        // 那是个"关闭导致的异常"，会和真正的协议错误混在一起。
        _lifetime.Cancel();
        try { _stream.Dispose(); } catch { /* 关闭阶段的异常没有处置价值 */ }
        try { _client.Dispose(); } catch { }
        if (_reader is not null)
            try { await _reader.ConfigureAwait(false); } catch { }

        _inbound.Writer.TryComplete();
        _writeGate.Dispose();
        _lifetime.Dispose();
    }
}
