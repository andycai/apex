using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using NexTs.Transport;

namespace NexTs.Transport.Tcp;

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
    private CancellationTokenSource? _stopCts;
    private Task? _acceptLoop;
    private long _nextId;

    /// <param name="tls">null = 明文。生产部署必须给值，理由见 <see cref="TlsServerOptions"/>。</param>
    public TcpServerTransport(IPAddress address, int port, TlsServerOptions? tls = null)
    {
        _endPoint = new IPEndPoint(address, port);
        _tls = tls;
    }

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
        _stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _listener = new TcpListener(_endPoint);
        _listener.Start();
        _acceptLoop = AcceptLoopAsync(_stopCts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _stopCts?.Cancel();
        _listener?.Stop();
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
            catch (SocketException ex)
            {
                // try 包住整个 while 的话，一次 EMFILE / ECONNABORTED 就让服务端
                // 永久不再接受连接（进程活着、端口在听，但没人 accept），且静默：
                // 这里只让当前这次失败退出，退避后继续。
                AcceptError?.Invoke(ex);
                try { await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            long id = Interlocked.Increment(ref _nextId);
            // TLS 下 Start 里先握手、成功后才 OnConnected：业务层永远看不到一条
            // 还没加密的连接，握手期间也不占业务层的连接名额。
            var conn = new TcpConnection(id, client, _sink!, OnClosed, _tls,
                ex => HandshakeError?.Invoke(ex));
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
            TlsServerOptions? tls, Action<Exception> onHandshakeError)
        {
            Id = id;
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

        public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            // 连接已经关了：对端收不到，写进去只会抛 ObjectDisposedException。
            // 这种写入是「断开之后才排到的回包」（慢消费者被踢时最常见），
            // 属于预期内的事件——不该进错误通道把生产告警刷爆。
            if (Volatile.Read(ref _closed)) return;
            try
            {
                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try { await _stream.WriteAsync(data, ct).ConfigureAwait(false); }
                finally { _writeGate.Release(); }
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (SocketException) { }
        }

        public void Close()
        {
            Volatile.Write(ref _closed, true);
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            try { _client.Close(); } catch (Exception) { }
        }
    }
}
