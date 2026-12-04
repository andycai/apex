using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Apex.Transport;

namespace Apex.Transport.WebSocket;

/// <summary>
/// WebSocket 传输：<see cref="TcpListener"/> 接入 + 自己完成 HTTP 升级握手 +
/// <see cref="System.Net.WebSockets.WebSocket.CreateFromStream(Stream, WebSocketCreationOptions)"/>。
///
/// <para>
/// 存在理由：客户端（Unity）只能跑 WebSocket —— 浏览器与 WebGL 上没有裸 TCP 可用，
/// 而同一份客户端代码在编辑器和真机上都要能连。帧格式不变，换的只是字节的搬运方式：
/// 一条 WS 二进制消息 = 一个 <c>FrameCodec</c> 帧，与 TCP 上的字节流逐字节相同。
/// </para>
/// <para>
/// 为什么不用 HttpListener：它按 Host 头匹配前缀，前缀里只能写监听地址——客户端用域名连进来，
/// 或经过保留 Host 头的七层代理，一律回 404（实测：绑 127.0.0.1 时 <c>Host: localhost</c> 就是 404）。
/// 改成通配前缀（<c>+</c>）又会绑到所有网卡，等于绕过了配置的绑定地址。自己握手：绑定地址就是配置的那个，
/// 不挑 Host 头；握手并发执行、有超时与在途上限，一个慢客户端拖不住别人的接入。
/// 不引 ASP.NET Core：零外部依赖的基底约束。
/// </para>
/// </summary>
public sealed class WebSocketServerTransport : ITransport
{
    /// <summary>
    /// 升级请求头的上限。浏览器与 Unity 的升级请求通常几百字节；超了回 431。
    /// 静默关连接的话，客户端只看到「连上又断了」，而运维看不到任何提示。
    /// </summary>
    private const int MaxHandshakeBytes = 16 * 1024;

    /// <summary>同时在握手的连接上限：超了直接关，免得「只连不说话」的连接把握手名额占满。</summary>
    private const int MaxPendingHandshakes = 256;

    /// <summary>握手必须在这么长时间内完成。</summary>
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>RFC 6455 规定的握手常量。</summary>
    private const string AcceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly IPEndPoint _endPoint;
    private readonly string _path;
    private readonly bool _allowPlaintextPublicBind;
    private readonly ConcurrentDictionary<long, WsConnection> _connections = new();
    private TcpListener? _listener;
    private ITransportSink? _sink;

    /// <summary>写失败统一计数（TCP / WS / KCP 同一个类型，见 <see cref="WriteFailureCounter"/>）。</summary>
    public WriteFailureCounter WriteFailures { get; } = new("ws");
    private CancellationTokenSource? _stopCts;
    private Task? _acceptLoop;
    private long _nextId;
    private int _pendingHandshakes;

    /// <param name="address">监听地址，自测用环回。</param>
    /// <param name="port">端口；传 0 由系统分配，启动后读 <see cref="BoundPort"/>。</param>
    /// <param name="path">握手路径，默认 <c>/ws/</c>；客户端端点形如 <c>ws://127.0.0.1:PORT/ws/</c>。</param>
    /// <param name="allowPlaintextPublicBind">
    /// 在非环回地址上明文监听前必填的声明。这一层只说 <c>ws://</c>：生产里的 TLS 由前置代理终止，
    /// 而「前面那跳真的做了 TLS」这件事代码里看不见。
    /// </param>
    public WebSocketServerTransport(
        IPAddress address, int port, string path = "/ws/", bool allowPlaintextPublicBind = false)
    {
        _endPoint = new IPEndPoint(address, port);
        _path = path.EndsWith('/') ? path : path + "/";
        _allowPlaintextPublicBind = allowPlaintextPublicBind;
    }

    /// <summary>单次接受/握手失败时抛出，供宿主记录；不影响继续接受连接。</summary>
    public event Action<Exception>? AcceptError;

    /// <summary>实际监听端口。port 传 0 时由系统分配，但 <see cref="StartAsync"/> 之后才有值。</summary>
    public int BoundPort { get; private set; }

    /// <summary>当前在线连接数。与 <c>KcpServerTransport</c> / <c>CompositeTransport</c> 同名同义：诊断与自测用。</summary>
    public int ConnectionCount => _connections.Count;

    public void Attach(ITransportSink sink) => _sink = sink;

    public Task StartAsync(CancellationToken ct)
    {
        // 明文 + 非环回 = 生产入口全裸，必须由部署方显式承认。理由见 PlaintextBinding。
        PlaintextBinding.EnsureAllowed(
            _endPoint, encrypted: false, _allowPlaintextPublicBind, "WebSocket 传输",
            "把它放在终止 TLS 的代理后面，并传 allowPlaintextPublicBind: true；" +
            "示例宿主的自签证书与环回监听是联调配置，不能当生产入口。");

        _stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _listener = new TcpListener(_endPoint);
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync(_stopCts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _stopCts?.Cancel();
        try { _listener?.Stop(); } catch (Exception) { }
        foreach (var conn in _connections.Values) conn.Close();
        if (_acceptLoop is not null)
        {
            // 接入循环的任何失败都不能让停止失败：宿主只在传输停成功后才置「输入已关」，
            // 这里一抛，每次停机重试都会再 await 同一个已失败的任务，永远走不到 Actor 的最终落库。
            // 出错这件事交给 AcceptError 报（订阅方自己记日志）。
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (Exception ex) { TransportEvents.Raise(AcceptError, ex); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stopCts?.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            // 监听器已停但取消信号还没到（StopAsync 先 Stop 再等循环）：正常停机，不是故障。
            catch (InvalidOperationException) when (ct.IsCancellationRequested) { return; }
            catch (SocketException) when (ct.IsCancellationRequested) { return; }
            catch (SocketException ex)
            {
                // 文件句柄耗尽之类：报出去，退避一下继续接，而不是让接入循环永久停掉。
                TransportEvents.Raise(AcceptError, ex);
                try { await Task.Delay(100, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            if (Interlocked.Increment(ref _pendingHandshakes) > MaxPendingHandshakes)
            {
                Interlocked.Decrement(ref _pendingHandshakes);
                client.Dispose();
                continue;
            }

            // 握手不在接入循环里等：一个慢客户端（或扫描器）不能拖住后面所有人的接入。
            _ = HandshakeAsync(client, ct);
        }
    }

    private async Task HandshakeAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HandshakeTimeout);

            var (head, tooLarge) = await ReadRequestHeadAsync(stream, timeout.Token).ConfigureAwait(false);
            if (tooLarge)
            {
                await WriteStatusAsync(stream, 431, timeout.Token).ConfigureAwait(false);
                client.Dispose();
                return;
            }
            if (head is null)
            {
                client.Dispose();
                return;
            }

            var (status, key) = Validate(head);
            if (status != 101)
            {
                await WriteStatusAsync(stream, status, timeout.Token).ConfigureAwait(false);
                client.Dispose();
                return;
            }

            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + AcceptGuid)));
            byte[] response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
            await stream.WriteAsync(response, timeout.Token).ConfigureAwait(false);

            var socket = System.Net.WebSockets.WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.FromSeconds(30),
            });
            long id = Interlocked.Increment(ref _nextId);
            var conn = new WsConnection(id, socket, client, _sink!, OnClosed, WriteFailures);
            _connections[id] = conn;
            try
            {
                _sink!.OnConnected(conn);
            }
            catch (Exception)
            {
                // 订阅方拒收这条连接：把它从在线表摘掉再关。留着的话它已经算「在线」，
                // 而读循环还没启动、没人会消费它——下一次广播就往一个黑洞里写。
                _connections.TryRemove(id, out _);
                conn.Close();
                throw;
            }
            conn.Start();
        }
        catch (OperationCanceledException)
        {
            // 握手超时或停机：关掉即可，不算错误（扫描器与半截连接都会走到这里）。
            client.Dispose();
        }
        catch (Exception ex)
        {
            client.Dispose();
            TransportEvents.Raise(AcceptError, ex);
        }
        finally
        {
            Interlocked.Decrement(ref _pendingHandshakes);
        }
    }

    /// <summary>
    /// 读升级请求头（到空行为止）。超长、提前断开、或者在收到 101 之前就跟着发了数据，都返回 null：
    /// 合规的客户端在握手完成之前不会发任何 WebSocket 帧。
    /// </summary>
    private static async Task<(string? Head, bool TooLarge)> ReadRequestHeadAsync(
        NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[MaxHandshakeBytes];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0) return (null, false);
            length += read;
            int end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end < 0) continue;
            return (end + 4 == length ? Encoding.ASCII.GetString(buffer, 0, end) : null, false);
        }
        // 填满了还没看到空行：光靠请求头就超限了。
        return (null, true);
    }

    /// <summary>按 RFC 6455 第 4.2.1 节核对升级请求：返回状态码（101 = 可以升级）与客户端给的 Key。</summary>
    private (int Status, string Key) Validate(string head)
    {
        string[] lines = head.Split("\r\n");
        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3 || requestLine[0] != "GET" || !requestLine[2].StartsWith("HTTP/1.1", StringComparison.Ordinal))
            return (400, "");

        string target = requestLine[1];
        int query = target.IndexOf('?');
        string path = query < 0 ? target : target[..query];
        if (path != _path && path + "/" != _path) return (404, "");

        string? upgrade = null, connection = null, version = null, key = null;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();
            if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)) upgrade = value;
            else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase)) connection = value;
            else if (name.Equals("Sec-WebSocket-Version", StringComparison.OrdinalIgnoreCase)) version = value;
            else if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase)) key = value;
        }

        bool isUpgrade = upgrade is not null && upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase)
            && connection is not null && connection.Contains("upgrade", StringComparison.OrdinalIgnoreCase);
        if (!isUpgrade) return (400, "");
        // RFC 6455 §4.2.2：版本不支持回 426，并带上服务器支持的版本，客户端才知道该降/升级到哪个。
        if (version != "13") return (426, "");
        if (!IsValidKey(key)) return (400, "");
        return (101, key!);
    }

    /// <summary>Key 必须是 16 字节随机数的 base64。</summary>
    private static bool IsValidKey(string? key)
    {
        if (key is null || key.Length != 24) return false;
        Span<byte> decoded = stackalloc byte[18];
        return Convert.TryFromBase64String(key, decoded, out int written) && written == 16;
    }

    private static async Task WriteStatusAsync(NetworkStream stream, int status, CancellationToken ct)
    {
        string reason = status switch
        {
            404 => "Not Found",
            426 => "Upgrade Required",
            431 => "Request Header Fields Too Large",
            _ => "Bad Request",
        };
        string advertise = status == 426 ? "Sec-WebSocket-Version: 13\r\n" : "";
        byte[] bytes = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\n{advertise}Content-Length: 0\r\nConnection: close\r\n\r\n");
        try { await stream.WriteAsync(bytes, ct).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private void OnClosed(long id) => _connections.TryRemove(id, out _);

    private sealed class WsConnection : IConnection
    {
        private readonly System.Net.WebSockets.WebSocket _socket;
        private readonly TcpClient _client;
        private readonly ITransportSink _sink;
        private readonly Action<long> _onClosed;
        private readonly WriteFailureCounter _failures;
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly byte[] _readBuffer = new byte[8192];
        private bool _closed;

        public long Id { get; }

        /// <summary>一次 Send 就是一条 WebSocket 消息；WebGL 客户端按一条消息一帧解。</summary>
        public bool PreservesMessageBoundaries => true;

        // WebSocket 的帧边界由底层承载，写侧没有「单条消息上限」；上限仍由会话的 MaxFrameSize 兜底。
        public int MaxFrameSize => int.MaxValue;

        public WsConnection(
            long id, System.Net.WebSockets.WebSocket socket, TcpClient client, ITransportSink sink,
            Action<long> onClosed, WriteFailureCounter failures)
        {
            Id = id;
            _socket = socket;
            _client = client;
            _sink = sink;
            _onClosed = onClosed;
            _failures = failures;
        }

        public void Start() => _ = ReadLoopAsync();

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested && _socket.State == WebSocketState.Open)
                {
                    ValueWebSocketReceiveResult result = await _socket
                        .ReceiveAsync(_readBuffer.AsMemory(), _cts.Token)
                        .ConfigureAwait(false);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        // 对端主动关：回一次关闭帧再走，否则客户端会等到超时才认为断开。
                        await CloseGracefullyAsync().ConfigureAwait(false);
                        break;
                    }

                    if (result.MessageType != WebSocketMessageType.Binary) continue;
                    if (result.Count == 0) continue;

                    // 同步消费：Session.OnData 会把字节拷进自己的 FrameAssembler。
                    // 分片消息在这里不额外拼：帧格式自带长度，装帧器本来就按字节流处理。
                    _sink.OnData(this, _readBuffer.AsMemory(0, result.Count));
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception) { /* 非法帧长度等：统一断连，避免半死连接 */ }
            finally
            {
                _sink.OnDisconnected(this);
                _onClosed(Id);
                Close();
            }
        }

        private async Task CloseGracefullyAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception) { }
        }

        public WriteFailureCounter? WriteFailures => _failures;

        public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            // 连接已经关了：这种写入是「断开之后才排到的回包」（慢消费者被踢时最常见），
            // 属于预期内的事件——不该进错误通道把生产告警刷爆，但要计数（S0-5 的统一口径）。
            if (Volatile.Read(ref _closed))
            {
                _failures.Record(data.Length);
                return;
            }
            try
            {
                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // 一条 WS 消息承载一个完整帧：分片对端要多做一次拼接，且丢了「消息边界」这个
                    // WebSocket 唯一比 TCP 多出来的东西。
                    await _socket.SendAsync(data, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                }
                finally { _writeGate.Release(); }
            }
            catch (ObjectDisposedException) { _failures.Record(data.Length); }
            catch (WebSocketException) { _failures.Record(data.Length); }
        }

        public void Close()
        {
            Volatile.Write(ref _closed, true);
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            try { _socket.Abort(); } catch (Exception) { }
            try { _socket.Dispose(); } catch (Exception) { }
            try { _client.Dispose(); } catch (Exception) { }
        }
    }
}
