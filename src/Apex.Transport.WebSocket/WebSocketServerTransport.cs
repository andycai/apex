using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Apex.Transport;

namespace Apex.Transport.WebSocket;

/// <summary>
/// 最小 WebSocket 传输：HttpListener 握手 + 每连接一个读循环。
///
/// 存在理由：客户端（Unity）只能跑 WebSocket —— 浏览器与 WebGL 上没有裸 TCP 可用，
/// 而同一份客户端代码在编辑器和真机上都要能连。帧格式不变，换的只是字节的搬运方式：
/// 一条 WS 二进制消息 = 一个 <c>FrameCodec</c> 帧，与 TCP 上的字节流逐字节相同。
///
/// 用 HttpListener 而不是 ASP.NET Core：框架不自带 Web 服务器，为了一个传输把 Kestrel
/// 拖进来，会让「零外部依赖的基底」这条约束当场失效。
/// </summary>
public sealed class WebSocketServerTransport : ITransport
{
    private readonly IPEndPoint _endPoint;
    private readonly string _path;
    private readonly ConcurrentDictionary<long, WsConnection> _connections = new();
    private HttpListener? _listener;
    private ITransportSink? _sink;
    private CancellationTokenSource? _stopCts;
    private Task? _acceptLoop;
    private long _nextId;

    /// <param name="address">监听地址，自测用环回。</param>
    /// <param name="port">端口；传 0 由系统分配，启动后读 <see cref="BoundPort"/>。</param>
    /// <param name="path">握手路径，默认 <c>/ws/</c>；客户端端点形如 <c>ws://127.0.0.1:PORT/ws/</c>。</param>
    /// <param name="allowPlaintextPublicBind">
    /// 在非环回地址上明文监听前必填的声明。WS 这一层永远只有 <c>http://</c>：
    /// HttpListener 在非 Windows 上不处理 <c>https://</c> 前缀（要靠 http.sys 与证书绑定），
    /// 所以生产里的 TLS 由前置代理终止，而「前面那跳真的做了 TLS」这件事代码里看不见。
    /// </param>
    public WebSocketServerTransport(
        IPAddress address, int port, string path = "/ws/", bool allowPlaintextPublicBind = false)
    {
        _endPoint = new IPEndPoint(address, port);
        _path = path.EndsWith('/') ? path : path + "/";
        _allowPlaintextPublicBind = allowPlaintextPublicBind;
    }

    private readonly bool _allowPlaintextPublicBind;

    /// <summary>单次握手/接受失败时抛出，供宿主记录；不影响继续接受连接。</summary>
    public event Action<Exception>? AcceptError;

    /// <summary>实际监听端口。port 传 0 时由系统分配，但 <see cref="StartAsync"/> 之后才有值。</summary>
    public int BoundPort { get; private set; }

    public void Attach(ITransportSink sink) => _sink = sink;

    public Task StartAsync(CancellationToken ct)
    {
        // 明文 + 非环回 = 生产入口全裸，必须由部署方显式承认。理由见 PlaintextBinding。
        PlaintextBinding.EnsureAllowed(
            _endPoint, encrypted: false, _allowPlaintextPublicBind, "WebSocket 传输",
            "把它放在终止 TLS 的代理后面，并传 allowPlaintextPublicBind: true；" +
            "示例宿主的自签证书与环回监听是联调配置，不能当生产入口。");

        _stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // HttpListener 的 Prefixes 不接受端口 0（它要一个能写进 URL 的字面量），
        // 所以「让系统分配」只能自己先探一个空端口再让出 —— 中间存在被抢占的窗口，
        // 抢到了 Start 会抛，宿主看得见，比随机猜一个固定端口好。
        BoundPort = _endPoint.Port == 0 ? FindFreePort(_endPoint.Address) : _endPoint.Port;

        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://{_endPoint.Address}:{BoundPort}{_path}");
        _listener.Start();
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
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stopCts?.Dispose();
    }

    private static int FindFreePort(IPAddress address)
    {
        var probe = new TcpListener(new IPEndPoint(address, 0));
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener!.GetContextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (HttpListenerException) { return; }
            catch (InvalidOperationException) { return; }

            // 握手失败不能连累后续连接：一个拿 HTTP 探端口的扫描器就足以把服务打死。
            try
            {
                await AcceptOneAsync(context).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AcceptError?.Invoke(ex);
            }
        }
    }

    private async Task AcceptOneAsync(HttpListenerContext context)
    {
        if (!context.Request.IsWebSocketRequest)
        {
            // 不是 WS 升级请求（健康检查、误连、扫描器）：回一句人话就走，不占连接表。
            context.Response.StatusCode = 400;
            context.Response.Close();
            return;
        }

        HttpListenerWebSocketContext wsContext = await context.AcceptWebSocketAsync(null).ConfigureAwait(false);
        System.Net.WebSockets.WebSocket socket = wsContext.WebSocket;

        long id = Interlocked.Increment(ref _nextId);
        var conn = new WsConnection(id, socket, _sink!, OnClosed);
        _connections[id] = conn;
        _sink!.OnConnected(conn);
        conn.Start();
    }

    private void OnClosed(long id) => _connections.TryRemove(id, out _);

    private sealed class WsConnection : IConnection
    {
        private readonly System.Net.WebSockets.WebSocket _socket;
        private readonly ITransportSink _sink;
        private readonly Action<long> _onClosed;
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly byte[] _readBuffer = new byte[8192];
        private bool _closed;

        public long Id { get; }

        /// <summary>一次 Send 就是一条 WebSocket 消息；WebGL 客户端按一条消息一帧解。</summary>
        public bool PreservesMessageBoundaries => true;

        // WebSocket 的帧边界由底层承载，写侧没有「单条消息上限」；上限仍由会话的 MaxFrameSize 兜底。
        public int MaxFrameSize => int.MaxValue;

        public WsConnection(long id, System.Net.WebSockets.WebSocket socket, ITransportSink sink, Action<long> onClosed)
        {
            Id = id;
            _socket = socket;
            _sink = sink;
            _onClosed = onClosed;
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

        public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            // 连接已经关了：这种写入是「断开之后才排到的回包」（慢消费者被踢时最常见），
            // 属于预期内的事件——不该进错误通道把生产告警刷爆。
            if (Volatile.Read(ref _closed)) return;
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
            catch (ObjectDisposedException) { }
            catch (WebSocketException) { }
        }

        public void Close()
        {
            Volatile.Write(ref _closed, true);
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            try { _socket.Abort(); } catch (Exception) { }
            try { _socket.Dispose(); } catch (Exception) { }
        }
    }
}
