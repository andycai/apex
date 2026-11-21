using System.Collections.Concurrent;
using System.Net;
using NexTs.Transport;
using kcp2k;

namespace NexTs.Transport.Kcp;

/// <summary>
/// KCP 传输：一条 UDP 套接字上跑 N 条可靠连接。
///
/// 与 <see cref="Tcp.TcpServerTransport"/> 的三处结构性差别：
///
/// 一、没有「每连接一个读循环」。UDP 无法阻塞读，kcp2k 的全部收发都由
///    <c>KcpServer.Tick()</c> 推进，所以这里常驻一个泵线程。整个框架只有这一处
///    自带线程，理由就是上面的物理事实；上层（Session / 路由 / Actor）依然是
///    「每连接一个 Channel 单读者」的异步模型，不受影响。
///
/// 二、一条 KCP 消息就是一条完整帧。帧边界由 KCP 保证，所以 <see cref="Sessions.Session"/>
///    收到的每段数据都是完整的一帧 —— 这正好也是 <c>FrameCodec</c> 需要的语义。
///    代价是单条消息有上限（MTU × 接收窗口，约 300 KB），超过
///    <c>FrameCodec.DefaultMaxFrameSize</c> 的 1 MB 时发送会失败并说明原因。
///
/// 三、断开是「发一条断开消息」而不是关套接字，所以 <see cref="Close"/> 只是把
///    连接 id 排进待断队列，由泵线程在安全时机处理 —— kcp2k 的连接表不是线程安全的。
/// </summary>
public sealed class KcpServerTransport : ITransport
{
    /// <summary>
    /// KCP 参数，与客户端的 <c>Next.Network.KcpTransport</c> 必须一致：
    /// MTU 与窗口决定单条消息上限，两边不一致时大消息会在一侧被拒、另一侧以为发成功了。
    /// </summary>
    public static KcpConfig DefaultConfig { get; } = new KcpConfig(
        DualMode: false,
        Mtu: 1200,
        NoDelay: true,
        Interval: 10,
        FastResend: 0,
        CongestionWindow: false,
        SendWindowSize: 128,
        ReceiveWindowSize: 128);

    private readonly IPEndPoint _endPoint;
    private readonly KcpConfig _config;
    private readonly ConcurrentDictionary<int, KcpConnection> _connections = new();
    private readonly ConcurrentQueue<int> _pendingDisconnect = new();
    private KcpServer? _server;
    private ITransportSink? _sink;
    private Thread? _pump;
    private CancellationTokenSource? _stopCts;

    public KcpServerTransport(IPAddress address, int port, KcpConfig? config = null)
    {
        _endPoint = new IPEndPoint(address, port);
        _config = config ?? DefaultConfig;
    }

    /// <summary>单次收发失败时抛出，供宿主记录；不影响继续服务其他连接。</summary>
    public event Action<Exception>? TransportError;

    /// <summary>port 传 0 时由系统分配，启动后读这个属性拿实际端口。</summary>
    public int BoundPort { get; private set; }

    /// <summary>当前连接数，供自测断言（例如断开后连接表要回落）。</summary>
    public int ConnectionCount => _connections.Count;

    public void Attach(ITransportSink sink) => _sink = sink;

    public Task StartAsync(CancellationToken ct)
    {
        _stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _server = new KcpServer(
            OnConnected,
            OnData,
            OnDisconnected,
            OnError,
            _config);

        _server.Start((ushort)_endPoint.Port);
        BoundPort = ((IPEndPoint)_server.LocalEndPoint!).Port;

        _pump = new Thread(PumpLoop) { IsBackground = true, Name = "kcp-transport-pump" };
        _pump.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        _stopCts?.Cancel();

        if (_pump is not null && _pump.IsAlive && _pump != Thread.CurrentThread)
        {
            _pump.Join(1000);
        }

        _pump = null;
        _server?.Stop();
        _server = null;

        foreach (KcpConnection connection in _connections.Values)
        {
            connection.MarkClosed();
        }

        _connections.Clear();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stopCts?.Dispose();
    }

    private void PumpLoop()
    {
        CancellationToken token = _stopCts!.Token;

        while (!token.IsCancellationRequested)
        {
            try
            {
                _server?.Tick();

                // 断开请求来自任意线程，集中在这里处理：kcp2k 的连接表不是线程安全的
                while (_pendingDisconnect.TryDequeue(out int connectionId))
                {
                    _server?.Disconnect(connectionId);
                }
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception e)
            {
                TransportError?.Invoke(e);
            }

            // 2ms 一档：帧间隔通常在 10-16ms，更细没有意义，更粗会推迟 KCP 的重传与 flush
            Thread.Sleep(2);
        }
    }

    private void OnConnected(int connectionId)
    {
        KcpServer? server = _server;
        ITransportSink? sink = _sink;
        if (server is null || sink is null)
        {
            return;
        }

        // 连接 id 由 kcp2k 按对端端点哈希分配，会复用；框架侧另发一个单调递增的 id，
        // 这样「旧连接的迟到回调」永远不会打在新连接上。
        var connection = new KcpConnection(Interlocked.Increment(ref _nextId), connectionId, this, sink);
        _connections[connectionId] = connection;
        sink.OnConnected(connection);
    }

    private long _nextId;

    private void OnData(int connectionId, ArraySegment<byte> segment, KcpChannel channel)
    {
        if (!_connections.TryGetValue(connectionId, out KcpConnection? connection))
        {
            return;
        }

        // segment 指向 kcp2k 的复用缓冲，Tick 返回后就会被覆写；这里拷出来再交给上层。
        // 上层（Session.OnData）虽然也同步拷，但依赖那一点会让「传输契约」变成
        // 「上层必须同步消费」——那是隐性约束，不如在这里付一次拷贝。
        byte[] frame = segment.ToArray();
        connection.Sink.OnData(connection, frame);
    }

    private void OnDisconnected(int connectionId)
    {
        if (_connections.TryRemove(connectionId, out KcpConnection? connection))
        {
            connection.Sink.OnDisconnected(connection);
            connection.MarkClosed();
        }
    }

    private void OnError(int connectionId, ErrorCode code, string message)
    {
        // kcp2k 把协议级错误（握手失败、非法包）送到这里。连接会被它自己关掉，
        // 我们只负责上报：静默吞掉的话，线上只会看到「客户端连不上」而没有任何线索。
        TransportError?.Invoke(new InvalidOperationException(
            $"KCP 连接 {connectionId} 出错（{code}）：{message}"));
    }

    internal void RequestDisconnect(int connectionId) => _pendingDisconnect.Enqueue(connectionId);

    internal void SendRaw(int connectionId, ReadOnlyMemory<byte> data)
    {
        KcpServer? server = _server;
        if (server is null)
        {
            throw new InvalidOperationException("传输已停止，无法发送");
        }

        if (data.Length > server.connections[connectionId].reliableMax)
        {
            throw new InvalidOperationException(
                $"帧超过 KCP 单条消息上限（上限 {server.connections[connectionId].reliableMax} 字节，当前 {data.Length} 字节）："
                + "调大 MTU / 接收窗口，或者把大消息拆成多条业务消息");
        }

        server.Send(connectionId, data.ToArray(), KcpChannel.Reliable);
    }

    private sealed class KcpConnection : IConnection
    {
        private readonly KcpServerTransport _owner;
        private readonly int _kcpId;
        private int _closed;

        public KcpConnection(long id, int kcpId, KcpServerTransport owner, ITransportSink sink)
        {
            Id = id;
            _kcpId = kcpId;
            _owner = owner;
            Sink = sink;
        }

        public long Id { get; }

        public ITransportSink Sink { get; }

        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                // 与 TCP 传输同一条理由：断开之后才排到的回包属于预期内事件，不该进错误通道
                return ValueTask.CompletedTask;
            }

            _owner.SendRaw(_kcpId, data);
            return ValueTask.CompletedTask;
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            _owner.RequestDisconnect(_kcpId);
        }

        public void MarkClosed() => Volatile.Write(ref _closed, 1);
    }
}
