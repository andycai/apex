using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using kcp2k;
using Apex.Protocol;
using Apex.Transport.Kcp;

namespace Apex.Demo;

/// <summary>
/// 客户端侧的传输选择。服务端用 <c>--ws</c>/<c>--kcp</c> 换的是「字节怎么搬」，
/// 帧格式不变；客户端必须跟着换，否则连的是另一个协议在听的端口。
/// </summary>
public enum FrameTransport
{
    Tcp,
    Ws,
    Kcp,
}

/// <summary>
/// 与传输无关的帧客户端：一帧一帧地发、一帧一帧地收，调用方不需要知道字节是怎么搬的。
///
/// 存在的理由：主自测的 11 处客户端连的是「由命令行选出来的那条传输」，而自测文件里
/// 另有一批客户端连的是它们自己新建的 TCP 服务器。前者要跟着 <c>--ws</c>/<c>--kcp</c> 变，
/// 后者必须钉死 TCP —— 所以选择权在构造处，不在全局。
/// </summary>
internal sealed class FrameClient : IDisposable
{
    private readonly IFrameChannel _channel;
    private readonly FrameAssembler _assembler = new();
    private readonly byte[] _buffer = new byte[8192];

    public FrameClient(int port) : this(new TcpFrameChannel(port, pinCertificate: null)) { }

    /// <param name="pinCertificate">
    /// 给了就说明这条连接必须加密，而且只认这张证书（客户端侧固定公钥）。
    /// 自测用自签名证书，所以不能交给系统的信任链去判。
    /// </param>
    public FrameClient(int port, X509Certificate2? pinCertificate)
        : this(new TcpFrameChannel(port, pinCertificate)) { }

    private FrameClient(IFrameChannel channel) => _channel = channel;

    /// <summary>按服务端选的传输建客户端。TCP 之外的传输没有「固定公钥」这一层，证书走系统信任链。</summary>
    public static FrameClient For(int port, FrameTransport transport) => transport switch
    {
        FrameTransport.Ws => new FrameClient(new WsFrameChannel(port)),
        FrameTransport.Kcp => new FrameClient(new KcpFrameChannel(port)),
        _ => new FrameClient(port),
    };

    /// <summary>自测用的自签名证书：只信自己造的那张，不碰系统信任链。</summary>
    public static X509Certificate2 CreateSelfSigned(string commonName)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={commonName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
        using var created = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        // 重新导入一次：Windows 上 CreateSelfSigned 产出的私钥有时不可用于 SslStream
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), password: null);
    }

    public async Task SendAsync(byte[] data, CancellationToken ct = default)
        => await _channel.SendAsync(data, ct).ConfigureAwait(false);

    /// <summary>按消息收发的通道上，一条消息不是正好一帧的次数。真客户端会把这种消息整条丢掉。</summary>
    public int BoundaryViolations { get; private set; }

    private static bool IsExactlyOneFrame(ReadOnlySpan<byte> message)
        => message.Length >= FrameCodec.LengthPrefixSize
           && FrameCodec.LengthPrefixSize + System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(message) == message.Length;

    public async Task<Frame> ReadAsync(CancellationToken ct = default)
    {
        while (true)
        {
            if (_assembler.TryRead(out var frame))
                return new Frame(frame.Flags, frame.MsgId, frame.RequestId, frame.Payload.ToArray());
            int n = await _channel.ReadBytesAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("连接已关闭");
            // 自测客户端用组帧器能把一条消息里的多帧切开，真客户端不能：Unity 的 KCP 与 WebGL 的
            // WebSocket 把一条消息当一帧解，多出来的整条丢掉。只计数不抛：让违规以一行 FAIL 出现。
            if (_channel.MessageOriented && !IsExactlyOneFrame(_buffer.AsSpan(0, n))) BoundaryViolations++;
            _assembler.Append(_buffer.AsSpan(0, n));
        }
    }

    /// <summary>被跳过的帧留在这里：下一条等待相同的帧时还能拿到，而不是凭空消失。</summary>
    private readonly List<Frame> _backlog = [];

    public async Task<Frame> WaitForAsync(
        Func<Frame, bool> predicate, string label, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // 3 秒在满载机器上不够：验证装置会在同一条命令里连跑三种传输，
        // 自测本身还并发建连。超时放宽靠环境变量，而不是把阈值改大到掩盖真实卡死。
        int timeoutMs = int.TryParse(Environment.GetEnvironmentVariable("APEX_WAIT_MS"), out var ms) ? ms : 3000;
        cts.CancelAfter(timeoutMs);
        int skipped = 0;
        long lastMsgId = 0;

        // 跳过 ≠ 丢弃：等「回包」时先到的推送会被跳过，若直接扔掉，后面那条「等推送」就永远等不到
        // （帧已经从 socket 读走，不会再出现第二次）。谁先到取决于服务端两条写路径谁先拿到闸门，
        // 满负载下会翻面——这是 [70] 偶发超时的真正成因，不是服务端漏发。
        for (int i = 0; i < _backlog.Count; i++)
        {
            if (!predicate(_backlog[i])) continue;
            var hit = _backlog[i];
            _backlog.RemoveAt(i);
            return hit;
        }

        try
        {
            while (true)
            {
                var frame = await ReadAsync(cts.Token).ConfigureAwait(false);
                if (predicate(frame)) return frame;
                skipped++;
                lastMsgId = frame.MsgId;
                _backlog.Add(frame);
                Console.WriteLine($"   (跳过) 0x{frame.MsgId:X} reqId={frame.RequestId} flags={frame.Flags}");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 异常**类型**不能变：调用方靠 OperationCanceledException 判定「等到超时为止」
            // （[1] 等待超时以取消结束而不是崩连接 就是这样用的），换成别的类型等于改契约。
            // 能换的只有消息：裸的 “The operation was canceled.” 不说超时的是哪一条，
            // 栈顶又落在 FrameClient 里，看日志的人得自己找调用方。
            throw new OperationCanceledException(
                $"等待「{label}」超时（{timeoutMs}ms）：期间跳过 {skipped} 帧"
                + (skipped == 0 ? "，一帧都没收到（服务端没回 / 连接已断）" : $"，最后一帧 0x{lastMsgId:X}")
                + "。机器满载时可设 APEX_WAIT_MS 放大阈值。",
                cts.Token);
        }
    }

    public void Dispose() => _channel.Dispose();
}

/// <summary>字节通道：只负责搬字节，不认帧边界。读返回 0 表示对端关闭。</summary>
internal interface IFrameChannel : IDisposable
{
    Task SendAsync(byte[] data, CancellationToken ct);
    Task<int> ReadBytesAsync(Memory<byte> buffer, CancellationToken ct);

    /// <summary>每次读取恰好是一整条传输消息（KCP、WebSocket）：真客户端按一条消息一帧解。</summary>
    bool MessageOriented => false;
}

/// <summary>裸 TCP（可选 TLS）。</summary>
internal sealed class TcpFrameChannel : IFrameChannel
{
    private readonly TcpClient _client;
    private readonly Stream _stream;

    public TcpFrameChannel(int port, X509Certificate2? pinCertificate)
    {
        _client = new TcpClient();
        _client.Connect(IPAddress.Loopback, port);
        if (pinCertificate is null)
        {
            _stream = _client.GetStream();
            return;
        }

        var expected = pinCertificate.GetCertHashString(HashAlgorithmName.SHA256);
        var ssl = new SslStream(_client.GetStream(), leaveInnerStreamOpen: false,
            (_, cert, _, _) => cert is not null
                && cert.GetCertHashString(HashAlgorithmName.SHA256) == expected);
        ssl.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12
                | System.Security.Authentication.SslProtocols.Tls13,
        });
        _stream = ssl;
    }

    public Task SendAsync(byte[] data, CancellationToken ct)
        => _stream.WriteAsync(data.AsMemory(), ct).AsTask();

    public async Task<int> ReadBytesAsync(Memory<byte> buffer, CancellationToken ct)
        => await _stream.ReadAsync(buffer, ct).ConfigureAwait(false);

    // Stream.WriteAsync(Memory<byte>, CancellationToken) 返回 ValueTask，接口要 Task。

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// WebSocket。服务端把每次收到的二进制消息追加进自己的分帧器，所以这里一条消息装一帧、
/// 半包按多片继续收。
/// </summary>
internal sealed class WsFrameChannel : IFrameChannel
{
    public bool MessageOriented => true;

    private readonly ClientWebSocket _socket = new();
    private readonly byte[] _receive = new byte[8192];
    private byte[] _pending = Array.Empty<byte>();
    private int _pendingOffset;
    // 已经发出去、还没收到结果的那次接收。取消只作用在「等」这一层（见 ReadBytesAsync），
    // 所以超时之后还得接着等同一个任务。
    private Task<ValueWebSocketReceiveResult>? _inflight;

    public WsFrameChannel(int port)
    {
        // 路径必须与服务端的握手路径一致（WebSocketServerTransport 默认 /ws/）
        _socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/"), CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    public Task SendAsync(byte[] data, CancellationToken ct)
        => _socket.SendAsync(data, WebSocketMessageType.Binary, endOfMessage: true, ct);

    public async Task<int> ReadBytesAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_pendingOffset < _pending.Length)
            return Drain(buffer);

        while (true)
        {
            // 取消令牌绝不能落到 ReceiveAsync 上：ClientWebSocket 一看到它取消就 Abort 整条连接，
            // 之后只能重连。这里只取消「等」这一层，连接和待收的那一帧都还留着。
            var flight = _inflight ??= _socket
                .ReceiveAsync(_receive.AsMemory(), CancellationToken.None).AsTask();
            ValueWebSocketReceiveResult result;
            try
            {
                result = await flight.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw; // _inflight 保留：下次接着等同一帧
            }
            catch
            {
                _inflight = null; // 连接已经坏了，下一次会重新发接收
                throw;
            }
            _inflight = null;

            if (result.MessageType == WebSocketMessageType.Close) return 0;
            // 服务端只发二进制；文本帧是协议外的东西，跳过而不是当成帧的一部分
            if (result.MessageType != WebSocketMessageType.Binary) continue;
            if (result.Count == 0) continue;

            _pending = _receive[..result.Count];
            _pendingOffset = 0;
            return Drain(buffer);
        }
    }

    private int Drain(Memory<byte> buffer)
    {
        int n = Math.Min(buffer.Length, _pending.Length - _pendingOffset);
        _pending.AsSpan(_pendingOffset, n).CopyTo(buffer.Span);
        _pendingOffset += n;
        return n;
    }

    public void Dispose()
    {
        try { _socket.Dispose(); } catch { /* 关闭握手失败不影响用例结论 */ }
    }
}

/// <summary>
/// KCP（UDP + 可靠重传）。与 TCP 的差别在这里必须显式承认：一个数据报一条消息，
/// 所以要自己起一个泵线程调 <c>Tick()</c>，收到的数据报进队列再交给分帧器。
/// </summary>
internal sealed class KcpFrameChannel : IFrameChannel
{
    public bool MessageOriented => true;

    private readonly KcpClient _client;
    // 有界：收到的东西没人消费时必须明确失败，而不是无声地涨内存
    private readonly Channel<byte[]> _incoming =
        Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1024)
        {
            FullMode = BoundedChannelFullMode.Wait,
        });
    private readonly TaskCompletionSource _connected =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;

    private byte[] _pending = Array.Empty<byte>();
    private int _pendingOffset;

    public KcpFrameChannel(int port)
    {
        // 与 KcpServerTransport.DefaultConfig 必须逐项一致：MTU / 窗口不一致时
        // 大消息会在一侧被拒、另一侧以为发成功了。
        _client = new KcpClient(
            () => _connected.TrySetResult(),
            (data, _) =>
            {
                // 满了说明读端跟不上；丢掉会静默错帧，所以直接让读端失败
                if (!_incoming.Writer.TryWrite(data.ToArray()))
                    _incoming.Writer.TryComplete(new IOException("KCP 接收队列已满（1024 条），读端跟不上"));
            },
            () => _incoming.Writer.TryComplete(),
            (_, reason) => _incoming.Writer.TryComplete(new IOException("KCP：" + reason)),
            KcpServerTransport.DefaultConfig);
        _client.Connect("127.0.0.1", (ushort)port);
        _pump = Task.Run(PumpAsync);

        if (!_connected.Task.Wait(TimeSpan.FromSeconds(5)))
            throw new IOException("KCP 连接 5 秒内未完成");
    }

    private async Task PumpAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { _client.Tick(); }
            catch (Exception e) { _incoming.Writer.TryComplete(e); return; }
            await Task.Delay(1, _stop.Token).ConfigureAwait(false);
        }
    }

    public Task SendAsync(byte[] data, CancellationToken ct)
    {
        // KCP 的写是同步塞进发送窗口，真正的发送在泵线程上
        if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
        _client.Send(data, KcpChannel.Reliable);
        return Task.CompletedTask;
    }

    public async Task<int> ReadBytesAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_pendingOffset < _pending.Length)
            return Drain(buffer);

        while (await _incoming.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            if (!_incoming.Reader.TryRead(out var message)) continue;
            _pending = message;
            _pendingOffset = 0;
            return Drain(buffer);
        }

        return 0;
    }

    private int Drain(Memory<byte> buffer)
    {
        int n = Math.Min(buffer.Length, _pending.Length - _pendingOffset);
        _pending.AsSpan(_pendingOffset, n).CopyTo(buffer.Span);
        _pendingOffset += n;
        return n;
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _pump.Wait(TimeSpan.FromSeconds(1)); } catch { /* 泵已按停止信号退出 */ }
        try { _client.Disconnect(); } catch { /* 对端可能已经走了 */ }
        _incoming.Writer.TryComplete();
        _stop.Dispose();
    }
}
