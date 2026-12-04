using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Apex.Transport;

namespace Apex.Transport.Tcp;

/// <summary>
/// 最小 TCP 传输：TcpListener + NetworkStream + 每连接一个读循环。
/// 换成 WebSocket / KCP / LiteNetLib 时，只改这个文件（实现 ITransport + IConnection）。
/// </summary>
public sealed class TcpServerTransport : ITransport
{
    private readonly IPEndPoint _endPoint;
    private readonly TlsServerOptions? _tls;
    private readonly ConcurrentDictionary<long, TcpConnection> _connections = new();
    private TcpListener? _listener;
    private ITransportSink? _sink;

    /// <summary>写失败统一计数（TCP / WS / KCP 同一个类型，见 <see cref="WriteFailureCounter"/>）。</summary>
    public WriteFailureCounter WriteFailures { get; } = new("tcp");
    private CancellationTokenSource? _stopCts;
    private Task? _acceptLoop;
    private long _nextId;

    /// <summary>
    /// <c>listen</c> 的挂起连接队列长度。
    ///
    /// <para>
    /// 默认的 512 是给「几千连接、逐步上涨」用的；<b>万连接级必须显式抬到
    /// 目标连接数同量级</b>，而且要同时抬内核上限（Linux <c>net.core.somaxconn</c>，
    /// macOS <c>kern.ipc.somaxconn</c>）。两边只抬一个没有用：内核取两者较小值。
    /// </para>
    /// <para>
    /// 这个值设小的症状很隐蔽：不是「连不上」，而是**客户端 connect 在 SYN 队列里
    /// 等到自己超时**，服务端日志一片正常。实测 2000 条并发连接、默认 backlog 与
    /// macOS <c>somaxconn=128</c> 下，5 秒超时的批次会把 136 秒花在等内核上。
    /// </para>
    /// </summary>
    public const int DefaultBacklog = 512;

    /// <param name="tls">null = 明文。生产部署必须给值，理由见 <see cref="TlsServerOptions"/>。</param>
    /// <param name="socketBufferBytes">
    /// 已接受连接的收发缓冲区，0 = 用系统默认。
    ///
    /// <para>
    /// 这不是吞吐旋钮，是<b>每连接的内核内存预算</b>。系统的默认缓冲区（Linux 常见
    /// 128 KB 以上、按需自动调大）在几千条连接时就吃掉大量内核网络内存，而在
    /// 手机游戏里一条闲置连接的实际需求只有几 KB。
    /// </para>
    /// <para>
    /// 代价要写清楚：缓冲区就是滑动窗口的上限，压到 8 KB 之后单条连接的理论吞吐
    /// 上限 ≈ 8 KB / RTT，公网 50 ms 下一秒最多 160 KB。所以它是给「大量弱连接」
    /// 场景用的，不是万能调优，默认不动。
    /// </para>
    /// </param>
    public TcpServerTransport(IPAddress address, int port, TlsServerOptions? tls = null, int backlog = DefaultBacklog, int socketBufferBytes = 0, bool allowPlaintextPublicBind = false)
    {
        if (backlog <= 0)
            throw new ArgumentOutOfRangeException(nameof(backlog), backlog, "listen backlog 必须为正数");
        if (socketBufferBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(socketBufferBytes), socketBufferBytes, "socket 缓冲区不能为负（0 = 用系统默认）");
        _endPoint = new IPEndPoint(address, port);
        _tls = tls;
        _backlog = backlog;
        _socketBufferBytes = socketBufferBytes;
        _allowPlaintextPublicBind = allowPlaintextPublicBind;
    }

    private readonly int _backlog;
    private readonly int _socketBufferBytes;
    private readonly bool _allowPlaintextPublicBind;

    /// <summary>单次 accept 失败（EMFILE / ECONNABORTED 等）时抛出，供宿主记录；不影响继续接受连接。</summary>
    public event Action<Exception>? AcceptError;

    /// <summary>
    /// 握手失败（明文客户端连到 TLS 端口、证书校验不过、超时）。
    /// 这类连接不会进入业务层，也就不会留给它一条 Notice，所以必须在这里留痕。
    /// </summary>
    public event Action<Exception>? HandshakeError;

    /// <summary>port 传 0 时由系统分配，启动后读这个属性拿实际端口（自测用）。</summary>
    public int BoundPort => _listener is null ? 0 : ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Attach(ITransportSink sink) => _sink = sink;

    public Task StartAsync(CancellationToken ct)
    {
        // 明文 + 非环回 = 生产入口全裸，必须由部署方显式承认。理由见 PlaintextBinding。
        PlaintextBinding.EnsureAllowed(
            _endPoint, _tls is not null, _allowPlaintextPublicBind, "TCP 传输",
            "给它一个 TlsServerOptions（ServerTls.FromPfx 或 ServerTls.Development）；" +
            "确实要在可信代理/加密隧道后面接明文，就传 allowPlaintextPublicBind: true。");

        _stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _listener = new TcpListener(_endPoint);
        _listener.Start(_backlog);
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
            // 出错这件事交给 AcceptError 报（安全触发，订阅方抛异常也不会带塌这条路径）。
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
            catch (SocketException ex)
            {
                // try 包住整个 while 的话，一次 EMFILE / ECONNABORTED 就让服务端
                // 永久不再接受连接（进程活着、端口在听，但没人 accept），且静默：
                // 这里只让当前这次失败退出，退避后继续。
                TransportEvents.Raise(AcceptError, ex);
                try { await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            // 必须在握手前设：缓冲区大小参与窗口协商，握手之后再改只影响本地缓冲。
            if (_socketBufferBytes > 0)
            {
                try
                {
                    client.ReceiveBufferSize = _socketBufferBytes;
                    client.SendBufferSize = _socketBufferBytes;
                }
                catch (SocketException)
                {
                    // 系统拒绝缩小缓冲（少数内核会忽略），不是致命问题：退回默认值而已。
                }
            }

            long id = Interlocked.Increment(ref _nextId);
            // TLS 下 Start 里先握手、成功后才 OnConnected：业务层永远看不到一条
            // 还没加密的连接，握手期间也不占业务层的连接名额。
            var conn = new TcpConnection(id, client, _sink!, OnClosed, _tls,
                ex => TransportEvents.Raise(HandshakeError, ex), WriteFailures);
            _connections[id] = conn;
            conn.Start();
        }
    }

    private void OnClosed(long id) => _connections.TryRemove(id, out _);

    private sealed class TcpConnection : IConnection
    {
        private readonly TcpClient _client;
        private readonly TlsServerOptions? _tls;
        private readonly Action<Exception> _onHandshakeError;
        private readonly ITransportSink _sink;
        private readonly Action<long> _onClosed;
        private readonly WriteFailureCounter _failures;
        // 握手完成后换成 SslStream；SendAsync 可能来自别的线程，所以用 volatile 发布。
        private volatile Stream _stream;
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly byte[] _readBuffer = new byte[8192];
        private bool _closed;

        public long Id { get; }

        // 字节流没有单帧上限：由 FrameAssembler 的 MaxFrameSize 兜底，这里不额外设限。
        public int MaxFrameSize => int.MaxValue;

        public TcpConnection(
            long id, TcpClient client, ITransportSink sink, Action<long> onClosed,
            TlsServerOptions? tls, Action<Exception> onHandshakeError, WriteFailureCounter failures)
        {
            Id = id;
            _failures = failures;
            _client = client;
            _stream = client.GetStream();
            _sink = sink;
            _onClosed = onClosed;
            _tls = tls;
            _onHandshakeError = onHandshakeError;
        }

        public void Start() => _ = StartAsync();

        private async Task StartAsync()
        {
            if (_tls is not null && !await HandshakeAsync().ConfigureAwait(false))
            {
                // 握手失败：不交给业务层（不 OnConnected），但要走一遍断开路径，
                // 否则连接表里会留一条没人读、也没人关的僵尸。
                DropQuietly();
                return;
            }
            try
            {
                _sink.OnConnected(this);
            }
            catch (Exception ex)
            {
                _onHandshakeError(ex);
                DropQuietly();
                return;
            }
            await ReadLoopAsync().ConfigureAwait(false);
        }

        private async Task<bool> HandshakeAsync()
        {
            var ssl = new SslStream(_stream, leaveInnerStreamOpen: false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            cts.CancelAfter(_tls!.HandshakeTimeout);
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _tls.Certificate,
                    ClientCertificateRequired = _tls.RequireClientCertificate,
                    EnabledSslProtocols = _tls.Protocols,
                    // 拒绝重协商：握手完成后再要一次证书是已被用来打满 CPU 的经典手法。
                    AllowRenegotiation = false,
                }, cts.Token).ConfigureAwait(false);
                _stream = ssl;
                return true;
            }
            catch (Exception ex)
            {
                _onHandshakeError(ex);
                try { await ssl.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
                return false;
            }
        }

        /// <summary>丢弃一条没有进入业务层的连接：不发 OnDisconnected（业务层没收到 OnConnected）。</summary>
        private void DropQuietly()
        {
            _onClosed(Id);
            Close();
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    int n = await _stream.ReadAsync(_readBuffer.AsMemory(), _cts.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    // 同步消费：Session.OnData 会把字节拷进自己的 FrameAssembler
                    _sink.OnData(this, _readBuffer.AsMemory(0, n));
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (Exception) { /* 非法帧长度等：统一断连，避免半死连接 */ }
            finally
            {
                _sink.OnDisconnected(this);
                _onClosed(Id);
                Close();
            }
        }

        public WriteFailureCounter? WriteFailures => _failures;

        public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            // 连接已经关了：对端收不到，写进去只会抛 ObjectDisposedException。
            // 这种写入是「断开之后才排到的回包」（慢消费者被踢时最常见），
            // 属于预期内的事件——不该进错误通道把生产告警刷爆，但必须计数：
            // 否则「多少帧没送出去」在 TCP 上永远是零（S0-5）。
            if (Volatile.Read(ref _closed))
            {
                _failures.Record(data.Length);
                return;
            }
            try
            {
                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try { await _stream.WriteAsync(data, ct).ConfigureAwait(false); }
                finally { _writeGate.Release(); }
            }
            catch (ObjectDisposedException) { _failures.Record(data.Length); }
            catch (IOException) { _failures.Record(data.Length); }
            catch (SocketException) { _failures.Record(data.Length); }
        }

        public void Close()
        {
            Volatile.Write(ref _closed, true);
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            try { _client.Close(); } catch (Exception) { }
        }
    }
}
