using System.Collections.Concurrent;
using System.Net;
using Apex.Transport;
using kcp2k;

namespace Apex.Transport.Kcp;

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
///    单条消息上限由 MTU 和接收窗口决定，超出时发送明确失败。
///
/// 三、发送经有界命令队列交给泵；断开只设置标记，由泵处理。
///    停止完成表示泵已经离开 KCP 并释放套接字。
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
    private readonly bool _allowPlaintextPublicBind;
    private readonly ConcurrentDictionary<int, KcpConnection> _connections = new();
    private readonly object _gate = new();
    private readonly Queue<SendCommand> _sends = new();
    private int _queuedBytes;
    private const int MaxQueuedSends = 1024;
    private const int MaxQueuedBytes = 8 * 1024 * 1024;
    private TaskCompletionSource? _stopped;
    private bool _stopping;
    private sealed record SendCommand(KcpConnection Connection, byte[] Data, CancellationToken Token,
        TaskCompletionSource Completion);
    private static int PumpIntervalFromEnvironment()
    {
        string? text = Environment.GetEnvironmentVariable("APEX_KCP_PUMP_MS");
        if (string.IsNullOrWhiteSpace(text)) return 2;
        return int.TryParse(text, out int ms) && ms >= 0 && ms <= 100 ? ms : 2;
    }

    private KcpServer? _server;
    private ITransportSink? _sink;

    /// <summary>写失败统一计数（TCP / WS / KCP 同一个类型，见 <see cref="WriteFailureCounter"/>）。</summary>
    public WriteFailureCounter WriteFailures { get; } = new("kcp");
    private CancellationTokenSource? _stopCts;

    /// <summary>
    /// 同时在线的 KCP 连接上限。<see cref="int.MaxValue"/> = 不限（旧行为）。
    ///
    /// TCP 那条路有 ServerHost.MaxConnections 兜着，KCP 没有：UDP 没有握手，
    /// 任何源地址发来一个合法包头就会在 kcp2k 里建出连接，而这些连接在
    /// 上层「认证」之前就已经进了 <c>_connections</c>，并被 <see cref="PumpLoop"/>
    /// 每 2ms 遍历一次。上限必须在建表这一步就拦，不能等 ServerHost 事后关。
    /// </summary>
    public int MaxConnections { get; init; } = 1024;

    /// <summary>
    /// 一个 tick 最多发出多少条待发命令（默认 256）。
    /// 原值是写死的常量：它同时是「公平性」与「单 tick 上限」两件事，
    /// 调大只影响单 tick 的工作量，不影响投递顺序。
    /// </summary>
    public int SendBudgetPerTick { get; init; } = 256;

    /// <summary>
    /// 每一轮泵之后的睡眠毫秒数（默认 2，可用环境变量 APEX_KCP_PUMP_MS 覆盖，0 = 不睡）。
    /// 这个睡眠是负载整形而不是省 CPU：泵线程与线程池抢同一个核，
    /// 去掉它会让 Tick 轮询独占一个核。要更高吞吐应当分片多泵，而不是让单泵空转。
    /// </summary>
    public int PumpIntervalMs { get; init; } = PumpIntervalFromEnvironment();

    public KcpServerTransport(IPAddress address, int port, KcpConfig? config = null, bool allowPlaintextPublicBind = false)
    {
        _endPoint = new IPEndPoint(address, port);
        _config = config ?? DefaultConfig;
        _allowPlaintextPublicBind = allowPlaintextPublicBind;
        if ((_config.DualMode && address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            || (!_config.DualMode && address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork))
            throw new ArgumentException("监听地址族必须与 KCP DualMode 配置一致", nameof(address));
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
        // KCP 没有任何内建加密（既不是 DTLS 也不是 Noise），非环回监听必须显式承认。
        PlaintextBinding.EnsureAllowed(
            _endPoint, encrypted: false, _allowPlaintextPublicBind, "KCP 传输",
            "KCP 没有内建加密：放到受控内网或加密隧道（WireGuard 等）里，并传 allowPlaintextPublicBind: true；" +
            "需要公网直连就用 TCP 加 TLS。");

        lock (_gate)
        {
            if (_server is not null) throw new InvalidOperationException("KCP 传输已启动");
            if (_stopping || _stopped is not null) throw new InvalidOperationException("已停止的 KCP 传输不能重新启动");
            if (SendBudgetPerTick < 1)
                throw new ArgumentOutOfRangeException(nameof(SendBudgetPerTick), SendBudgetPerTick,
                    "每个 tick 至少要发一条：预算 0 会让发送队列永远不动（看着像卡死，其实是配置）");
            if (PumpIntervalMs < 0)
                throw new ArgumentOutOfRangeException(nameof(PumpIntervalMs), PumpIntervalMs, "泵间隔不能为负");
            _stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _server = new KcpServer(OnConnected, OnData, OnDisconnected, OnError, _config);
            _server.Start(_endPoint);
            BoundPort = ((IPEndPoint)_server.LocalEndPoint!).Port;
            _stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pump = new Thread(PumpLoop) { IsBackground = true, Name = "kcp-transport-pump" };
            pump.Start();
            return Task.CompletedTask;
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            _stopCts?.Cancel();
            return _stopped?.Task ?? Task.CompletedTask;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private void PumpLoop()
    {
        try
        {
            while (!_stopCts!.IsCancellationRequested)
            {
                try
                {
                    // Tick / Send / Disconnect / Stop all belong to this thread.
                    _server!.Tick();
                    if (_stopCts!.IsCancellationRequested) break;
                    foreach (var connection in _connections.Values)
                        if (connection.IsClosed) _server.Disconnect(connection.KcpId);
                    int budget = SendBudgetPerTick;
                    while (budget-- > 0)
                    {
                        SendCommand command;
                        lock (_gate)
                        {
                            if (_sends.Count == 0) break;
                            command = _sends.Dequeue();
                            _queuedBytes -= command.Data.Length;
                        }
                        try
                        {
                            command.Token.ThrowIfCancellationRequested();
                            if (command.Connection.IsClosed || !_connections.TryGetValue(command.Connection.KcpId, out var current)
                                || !ReferenceEquals(current, command.Connection))
                                throw new IOException("KCP 连接已关闭");
                            var peer = _server.connections[command.Connection.KcpId];
                            // The transport queue budget must not merely move an unbounded backlog into KCP.
                            int segments = 1 + command.Data.Length / Math.Max(1, _config.Mtu - 64);
                            if (peer.SendQueueCount + peer.SendBufferCount + segments > 1024)
                                throw new IOException("KCP 对端发送积压超过分片预算");
                            _server.Send(command.Connection.KcpId, command.Data, KcpChannel.Reliable);
                            command.Completion.TrySetResult();
                        }
                        catch (Exception ex)
                        {
                            // 与前两条口径一致：KCP 把失败交给调用方（不像 TCP/WS 吞掉），
                            // 但「没送出去」这件事必须记在同一本账上（S0-5）。
                            WriteFailures.Record(command.Data.Length);
                            command.Completion.TrySetException(ex);
                        }
                    }
                    // 这个睡眠是负载整形，不是省 CPU：去掉它 Tick 轮询会独占一个核。
                    if (PumpIntervalMs > 0) Thread.Sleep(PumpIntervalMs);
                }
                catch (Exception ex) { ReportError(ex); }
            }
        }
        finally
        {
            Exception? cleanupError = null;
            try { _server?.Stop(); }
            catch (Exception ex) { cleanupError = ex; ReportError(ex); }
            finally
            {
                // User callbacks must not prevent other connections or queued sends from settling.
                foreach (var connection in _connections.Values) OnDisconnected(connection.KcpId);
                lock (_gate)
                {
                    _server = null;
                    while (_sends.TryDequeue(out var command))
                    {
                        WriteFailures.Record(command.Data.Length);
                        command.Completion.TrySetException(new IOException("KCP 传输已停止"));
                    }
                    _queuedBytes = 0;
                    _stopCts!.Dispose();
                    _stopCts = null;
                }
                if (cleanupError is null) _stopped!.TrySetResult();
                else _stopped!.TrySetException(cleanupError);
            }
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
        // 建表之前判上限：进了 _connections 就已经开始吃每 2ms 一次的遍历，
        // 「先收下再让上层关」等于让对端决定我们扫多少条。
        if (_connections.Count >= MaxConnections)
        {
            server.Disconnect(connectionId);
            TransportError?.Invoke(new InvalidOperationException(
                $"KCP 连接数已达上限 {MaxConnections}，拒绝连接 {connectionId}"));
            return;
        }
        var connection = new KcpConnection(Interlocked.Increment(ref _nextId), connectionId, server.connections[connectionId].reliableMax, this, sink);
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
            connection.MarkClosed();
            try { connection.Sink.OnDisconnected(connection); }
            catch (Exception ex) { ReportError(ex); }
        }
    }

    private void OnError(int connectionId, ErrorCode code, string message)
    {
        // kcp2k 把协议级错误（握手失败、非法包）送到这里。连接会被它自己关掉，
        // 我们只负责上报：静默吞掉的话，线上只会看到「客户端连不上」而没有任何线索。
        ReportError(new InvalidOperationException(
            $"KCP 连接 {connectionId} 出错（{code}）：{message}"));
    }

    private void ReportError(Exception error)
    {
        if (TransportError is not { } handlers) return;
        foreach (Action<Exception> handler in handlers.GetInvocationList())
        {
            try { handler(error); }
            catch { /* Diagnostics cannot take down the transport pump or its cleanup. */ }
        }
    }

    // Completion means the pump copied the frame into KCP, not that the peer acknowledged it.
    private ValueTask QueueSend(KcpConnection connection, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_stopping || connection.IsClosed || _server is null)
            {
                WriteFailures.Record(data.Length);
                return ValueTask.FromException(new IOException("KCP 连接已关闭"));
            }
            if (data.IsEmpty)
                return ValueTask.FromException(new InvalidOperationException("帧为空"));
            // 两个数字都要给：只有「超过 KCP 单条消息上限」这一句，运维拿不到「谁超过、差多少」，
            // 而这条消息来自传输层，本来就没有 msgId 可带。
            if (data.Length > connection.MaxMessageSize)
            {
                WriteFailures.Record(data.Length);
                return ValueTask.FromException(new InvalidOperationException(
                    $"帧 {data.Length} 字节超过 KCP 单条消息上限 {connection.MaxMessageSize} 字节"));
            }
            if (_sends.Count >= MaxQueuedSends || data.Length > MaxQueuedBytes - _queuedBytes)
            {
                WriteFailures.Record(data.Length);
                return ValueTask.FromException(new IOException("KCP 发送队列已满"));
            }
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _sends.Enqueue(new SendCommand(connection, data.ToArray(), ct, completion));
            _queuedBytes += data.Length;
            return new ValueTask(completion.Task);
        }
    }

    private sealed class KcpConnection : IConnection
    {
        private readonly KcpServerTransport _owner;
        private readonly int _kcpId;
        private int _closed;

        /// <summary>一次 Send 就是一条 KCP 消息，客户端按一条消息一帧解。</summary>
        public bool PreservesMessageBoundaries => true;

        public KcpConnection(long id, int kcpId, int maxMessageSize, KcpServerTransport owner, ITransportSink sink)
        {
            Id = id;
            _kcpId = kcpId;
            MaxMessageSize = maxMessageSize;
            _owner = owner;
            Sink = sink;
        }

        public long Id { get; }
        public int KcpId => _kcpId;
        /// <summary>
        /// KCP 可靠消息的上限（kcp2k 的 <c>reliableMax</c>，默认配置下约 148 KB）。
        /// 会话按它与 <c>ServerOptions.MaxFrameSize</c> 取小者拒发，而不是等这里抛一个不带 msgId 的异常。
        /// </summary>
        public int MaxFrameSize => MaxMessageSize;

        public int MaxMessageSize { get; }
        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        public ITransportSink Sink { get; }

        public WriteFailureCounter? WriteFailures => _owner.WriteFailures;

        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
            => _owner.QueueSend(this, data, ct);

        public void Close() => Interlocked.Exchange(ref _closed, 1);

        public void MarkClosed() => Volatile.Write(ref _closed, 1);
    }
}
