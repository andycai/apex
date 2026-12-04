using System.Collections.Concurrent;

namespace Apex.Transport.Composite;

/// <summary>
/// 把多个传输挂到同一个宿主上：一条连接来自 TCP、WebSocket 还是 KCP，对上层是同一套
/// <see cref="IConnection"/>，因此 <c>PlayerSessionRegistry</c> / <c>MessageRouter</c> /
/// <c>ActorSystem</c> 只有一份。
/// <para>
/// 为什么需要它：<c>ServerHost</c> 的构造是「一个 host 一个 ITransport」，而客户端是按
/// 端点 scheme 选传输的（<c>ws://</c> 给 WebGL，<c>tcp://</c>、<c>kcp://</c> 给原生端）。
/// 起两个 host 各挂一个传输也能跑，但 <c>Players</c> / <c>Router</c> / <c>Actors</c> 都在
/// <c>ServerHost</c> 构造里 new 出来，等于两套在线表——跨传输推送找不到人。
/// </para>
/// <para>
/// 必须重映射 id：三个传输各自的计数器都从 0 涨（<c>Interlocked.Increment(ref _nextId)</c>），
/// 而 <c>ServerHost</c> 用 <c>_sessions[connection.Id]</c> 做键。不重映射的话，TCP 的 #1 会
/// 把 WS 的 #1 覆盖掉——症状是「先连上的人收不到应答」，且没有任何异常。
/// </para>
/// </summary>
public sealed class CompositeTransport : ITransport
{
    private readonly ITransport[] _children;
    private readonly ConcurrentDictionary<(int Child, long Id), CompositeConnection> _connections = new();
    private ITransportSink? _sink;
    private long _nextId;

    /// <param name="transports">子传输。端口各自绑定，互不感知。</param>
    public CompositeTransport(params ITransport[] transports)
    {
        ArgumentNullException.ThrowIfNull(transports);
        if (transports.Length == 0)
            throw new ArgumentException("至少要给一个子传输", nameof(transports));
        foreach (var t in transports)
            ArgumentNullException.ThrowIfNull(t, nameof(transports));
        _children = transports;
    }

    /// <summary>子传输本身。自测里靠它读各传输的 <c>BoundPort</c>。</summary>
    public IReadOnlyList<ITransport> Transports => _children;

    /// <summary>当前活着的连接数（跨所有子传输）。</summary>
    public int ConnectionCount => _connections.Count;

    public void Attach(ITransportSink sink) => _sink = sink;

    public async Task StartAsync(CancellationToken ct)
    {
        var sink = _sink ?? throw new InvalidOperationException("Attach 必须先于 StartAsync");
        var started = new List<ITransport>(_children.Length);
        try
        {
            for (int i = 0; i < _children.Length; i++)
            {
                // 每个子传输拿到自己的转发 sink：它只负责把子连接换算成复合层的 id。
                _children[i].Attach(new ForwardingSink(this, i, sink));
                await _children[i].StartAsync(ct).ConfigureAwait(false);
                started.Add(_children[i]);
            }
        }
        catch
        {
            // 端口被占、证书读不出来时，不能让前面已经起来的传输留在那儿听——
            // 调用方看到 StartAsync 失败就不会再调 StopAsync，那些 socket 会漏到进程退出。
            foreach (var t in started)
            {
                try { await t.StopAsync().ConfigureAwait(false); }
                catch { /* 已经在失败路径上，原始异常优先 */ }
            }
            throw;
        }
    }

    public async Task StopAsync()
    {
        Exception? first = null;
        foreach (var t in _children)
        {
            try { await t.StopAsync().ConfigureAwait(false); }
            catch (Exception ex) { first ??= ex; }
        }
        _connections.Clear();
        if (first is not null) throw first;
    }

    public async ValueTask DisposeAsync()
    {
        Exception? first = null;
        foreach (var t in _children)
        {
            try { await t.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { first ??= ex; }
        }
        _connections.Clear();
        if (first is not null) throw first;
    }

    private CompositeConnection Register(int child, IConnection inner)
    {
        // 复合层的 id 单调递增，与子传输的计数器无关：子传输重建一次（重连 storm）不会
        // 让 id 回到 0，也就不会与旧会话的键撞上。
        long id = Interlocked.Increment(ref _nextId);
        var conn = new CompositeConnection(id, inner);
        _connections[(child, inner.Id)] = conn;
        return conn;
    }

    private CompositeConnection? Find(int child, IConnection inner)
        => _connections.TryGetValue((child, inner.Id), out var conn) ? conn : null;

    private void Forget(int child, IConnection inner)
        => _connections.TryRemove((child, inner.Id), out _);

    /// <summary>
    /// 子传输 → 复合层的适配。只做三件事：换算 id、转发数据、转发关闭。
    /// 数据不拷贝：<see cref="ITransportSink.OnData"/> 的内存本来就是「同步消费」契约。
    /// </summary>
    private sealed class ForwardingSink(CompositeTransport owner, int child, ITransportSink sink) : ITransportSink
    {
        public void OnConnected(IConnection connection)
            => sink.OnConnected(owner.Register(child, connection));

        public void OnDisconnected(IConnection connection)
        {
            // 握手失败（明文客户端连 TLS 端口等）会在没有 OnConnected 的情况下直接关连接，
            // 这时这里拿不到包装对象，也没什么可通知的。
            var conn = owner.Find(child, connection);
            owner.Forget(child, connection);
            if (conn is not null) sink.OnDisconnected(conn);
        }

        public void OnData(IConnection connection, ReadOnlyMemory<byte> data)
        {
            var conn = owner.Find(child, connection);
            if (conn is not null) sink.OnData(conn, data);
        }
    }

    /// <summary>
    /// 包装一条子连接。Id 是复合层的，其余原样转发——
    /// 尤其是 <see cref="MaxFrameSize"/>：KCP 的可靠消息上限远小于 1 MB，
    /// 换成默认值就等于把「写入侧拒发」挪到传输层，错误里既没有 msgId 也没有数字。
    /// </summary>
    private sealed class CompositeConnection(long id, IConnection inner) : IConnection
    {
        public long Id { get; } = id;

        /// <summary>原始子连接，排查时用（例如想知道这条会话走的是哪条传输）。</summary>
        public IConnection Inner { get; } = inner;

        public int MaxFrameSize => Inner.MaxFrameSize;

        public bool PreservesMessageBoundaries => Inner.PreservesMessageBoundaries;

        /// <summary>原样转发子连接的写失败计数：复合层自己不写，账要记在真正发不出去的那条传输上。</summary>
        public WriteFailureCounter? WriteFailures => Inner.WriteFailures;

        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
            => Inner.SendAsync(data, ct);

        public void Close() => Inner.Close();
    }
}
