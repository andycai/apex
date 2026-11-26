using System;
using Apex.Time;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Apex.Distribution;
using Apex.Protocol;
using Apex.Transport.Tcp;

namespace Apex.CrossServer;

/// <summary>
/// 跨服调用客户端：按节点名解析地址、握手、请求/应答。
///
/// <para>
/// 失败**一律返回带 <see cref="CrossServerReply.Error"/> 的应答**，不抛异常。
/// 理由是调用点几乎总是在一个已经开始的业务动作里（结算、配对、发奖），
/// 抛异常会逼每个调用点写 try/catch，而写漏一处就是「一次跨服超时把整条业务链打成 500」。
/// 返回 Error 让调用方自己决定是重试、降级还是如实告诉玩家。
/// </para>
/// <para>
/// 链路是懒建的、按目标节点缓存。断了一条就丢一条，下次调用重连——
/// 跨服调用的失败几乎都是「对端重启了」，此时任何重连退避策略都比「立刻重连一次」更差。
/// </para>
/// </summary>
public sealed class CrossServerClient : ICrossServerCall, IAsyncDisposable
{
    private readonly CrossServerOptions _options;
    private readonly IEndpointResolver _resolver;
    private readonly byte[] _secretBytes;
    private readonly ConcurrentDictionary<string, Link> _links = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connectGates = new();

    /// <summary>
    /// 每个节点「到什么时候为止别再连」。值是 <see cref="MonotonicTimer.GetTimestamp"/> 的时间戳（不是毫秒）。
    /// <para>
    /// 为什么需要：对端进程挂了之后，每一次跨节点调用都要付一次 <c>ConnectTimeout</c>（默认 2s）
    /// 才会失败。一次战斗里对同一个死节点发 200 条消息，就是 200 次 2s——比直接拒绝慢两个数量级。
    /// 这里只做「短时间记住它不通」，不做熔断计数：跨节点调用本身有业务级重试，多一层计数只会互相掩盖。
    /// </para>
    /// </summary>
    private readonly ConcurrentDictionary<string, long> _downUntil = new();

    /// <summary>失败后多久内不再尝试连接。取 2s：比一次 <c>ConnectTimeout</c> 略长，快速失败才划算。</summary>
    private const long UnreachableBackoffMs = 2000;
    private int _disposed;

    public CrossServerClient(CrossServerOptions options, IEndpointResolver resolver)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        options.EnsureClientSide();
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _secretBytes = System.Text.Encoding.UTF8.GetBytes(options.Secret);
    }

    /// <summary>当前缓存的链路数。断链后应回到 0，用于「本地不受影响、跨服连接确实清掉了」这类断言。</summary>
    public int LinkCount => _links.Count;

    /// <summary>
    /// 一个对端此刻的样子。<see cref="BackoffRemainingMs"/> 为 0 表示没在退避窗口里。
    /// </summary>
    /// <param name="Node">对端节点名。</param>
    /// <param name="Connected">此刻有一条活着（已握手、读循环未结束）的链路。</param>
    /// <param name="BackoffRemainingMs">还要等多久才会再试连，0 = 不等待。</param>
    public readonly record struct PeerHealth(string Node, bool Connected, long BackoffRemainingMs)
    {
        /// <summary>可以立刻把请求交给它（不必付一次连接失败）。</summary>
        public bool Usable => Connected || BackoffRemainingMs == 0;
    }

    /// <summary>
    /// 本进程此刻对每个对端的连接状态，按节点名排序（顺序固定，方便断言与肉眼比对）。
    /// <para>
    /// 只报「已经被碰过」的节点：没调用过的节点在这里既不 up 也不 down——它只是没被用过，
    /// 把「没连过」报成「坏了」会让健康检查在刚启动时对着空图报警。
    /// </para>
    /// </summary>
    public IReadOnlyList<PeerHealth> Health()
    {
        long now = MonotonicTimer.GetTimestamp();
        var nodes = new SortedSet<string>(StringComparer.Ordinal);
        nodes.UnionWith(_links.Keys);
        nodes.UnionWith(_downUntil.Keys);

        var result = new List<PeerHealth>(nodes.Count);
        foreach (string node in nodes)
        {
            bool connected = _links.TryGetValue(node, out var link) && link.IsAlive;
            long remaining = 0;
            if (_downUntil.TryGetValue(node, out long until) && until > now)
                remaining = (long)Math.Ceiling((until - now) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            result.Add(new PeerHealth(node, connected, remaining));
        }
        return result;
    }

    public async ValueTask<CrossServerReply> CallAsync(
        CrossServerRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (string.IsNullOrEmpty(request.TargetNode))
            return Fail(request.MsgId, "跨服请求没有指定目标节点");

        if (!_resolver.TryResolve(request.TargetNode, out var address) || !address.IsValid)
            return Fail(request.MsgId,
                $"解不出节点「{request.TargetNode}」的地址（单服部署或服务发现未配置）");

        Link link;
        try
        {
            link = await GetOrConnectAsync(request.TargetNode, address, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 连不上就是连不上：不退回本机、不排队重试。
            // 退回本机会拿本地的另一份状态给远端玩家结算，比失败糟得多。
            return Fail(request.MsgId, $"连接节点「{request.TargetNode}」失败：{ex.Message}");
        }

        var requestId = Interlocked.Increment(ref link.NextRequestId);
        var tcs = new TaskCompletionSource<CrossServerReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        link.Pending[requestId] = tcs;

        try
        {
            var frame = new Frame(
                FrameFlags.RpcRequest,
                CrossServerWire.CallMsgId,
                requestId,
                CrossServerWire.EncodeCall(request));

            await link.SendAsync(frame, ct).ConfigureAwait(false);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_options.CallTimeout);
            return await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Fail(request.MsgId,
                $"调用节点「{request.TargetNode}」超过 {_options.CallTimeout.TotalSeconds:0.#}s 没有应答");
        }
        catch (Exception ex)
        {
            return Fail(request.MsgId, $"调用节点「{request.TargetNode}」失败：{ex.Message}");
        }
        finally
        {
            link.Pending.TryRemove(requestId, out _);
        }
    }

    private async Task<Link> GetOrConnectAsync(string node, EndpointAddress address, CancellationToken ct)
    {
        if (_links.TryGetValue(node, out var existing) && existing.IsAlive) return existing;

        if (_downUntil.TryGetValue(node, out long until))
        {
            long now = MonotonicTimer.GetTimestamp();
            if (now < until)
                throw new IOException(
                    $"节点「{node}」{UnreachableBackoffMs}ms 内刚失败过，跳过重连（退避中）");
            _downUntil.TryRemove(node, out _);
        }

        // 同一条链路只允许一个调用者执行握手：两个调用同时握手会让对端收到两次 Hello，
        // 后一个被当成「已认证后又发握手」而断链，症状是"并发第一调用偶发失败"。
        var gate = _connectGates.GetOrAdd(node, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_links.TryGetValue(node, out existing) && existing.IsAlive) return existing;
            if (existing is not null) _links.TryRemove(node, out _);

            try
            {
                var link = await Link.ConnectAsync(_options, _secretBytes, address, this, node, ct)
                    .ConfigureAwait(false);
                _links[node] = link;
                _downUntil.TryRemove(node, out _);
                return link;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 只有「连不上/握不上手」才记退避；连上后发送失败由链路自身关闭处理，
                // 把它也算进退避会让一次网络抖动封掉一个健康节点 2s。
                _downUntil[node] = MonotonicTimer.GetTimestamp()
                    + (long)(UnreachableBackoffMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static CrossServerReply Fail(int msgId, string error)
        => new CrossServerReply(msgId, ReadOnlyMemory<byte>.Empty, error);

    /// <summary>一条到某个节点的链路：一个读循环 + 一张待应答表。</summary>
    private sealed class Link
    {
        private readonly CrossServerClient _owner;
        private readonly string _node;

        /// <summary>封帧的闸门。逐帧序号必须与写出顺序一致，否则接收端会把合法帧判成重放。</summary>
        private readonly SemaphoreSlim _sendGate = new(1, 1);

        private Link(CrossServerClient owner, string node, TcpLink transport, CrossServerSeal seal)
        {
            _owner = owner;
            _node = node;
            Transport = transport;
            Seal = seal;
        }

        public TcpLink Transport { get; }

        /// <summary>握手时派生的会话密钥。只在这一层持有，不外泄给调用方。</summary>
        public CrossServerSeal Seal { get; }

        /// <summary>封帧 + 发送。序号在闸门内取，保证「先取的序号先写出」。</summary>
        public async ValueTask SendAsync(Frame frame, CancellationToken ct)
        {
            await _sendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await Transport.SendAsync(Seal.Seal(frame), ct).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }
        public ConcurrentDictionary<int, TaskCompletionSource<CrossServerReply>> Pending { get; } = new();
        public int NextRequestId;
        public bool IsAlive => !_reader.IsCompleted;

        private Task _reader = Task.CompletedTask;

        public static async Task<Link> ConnectAsync(
            CrossServerOptions options, byte[] secret, EndpointAddress address,
            CrossServerClient owner, string node, CancellationToken ct)
        {
            var endpoint = await ResolveAsync(address).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(options.ConnectTimeout);
            var transport = await TcpLink.ConnectAsync(
                endpoint, options.ConnectTimeout, options.MaxFrameSize + CrossServerSeal.Overhead,
                options.SocketBufferBytes, cts.Token)
                .ConfigureAwait(false);

            CrossServerSeal seal;
            try
            {
                var nonce = NewNonce();
                await transport.SendAsync(
                    new Frame(FrameFlags.Notify, CrossServerWire.HelloMsgId, 0,
                        CrossServerWire.EncodeHello(options.NodeId, nonce, secret)),
                    cts.Token).ConfigureAwait(false);

                // 握手的应答必须在这里等到，否则第一个业务调用会把 HelloAck 当成自己的应答。
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshake.CancelAfter(options.HandshakeTimeout);
                var ack = await transport.ReadAsync(handshake.Token).ConfigureAwait(false);
                if (ack.MsgId != CrossServerWire.HelloAckMsgId)
                    throw new InvalidOperationException($"握手被拒（对端回 0x{ack.MsgId:X8}）");

                // 应答必须验摘要。不验的话「对端到底持不持有 secret」在客户端这边从未被确认过：
                // 一个只回 8 字节 nonce 的假节点，就能让本端乖乖按派生密钥发帧，
                // 而它只需要截下 Hello 里的 nonce 就能自己算出同一把密钥。
                if (!CrossServerWire.TryDecodeHelloAck(ack.Payload.Span, nonce, secret, out var serverNonce))
                    throw new InvalidOperationException("握手应答摘要不匹配（对端不持有密钥，或中间人改写了应答）");

                seal = new CrossServerSeal(CrossServerWire.DeriveFrameKey(secret, nonce, serverNonce));
            }
            catch
            {
                await transport.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var link = new Link(owner, node, transport, seal);
            link._reader = link.ReadLoopAsync();
            return link;
        }

        private static async Task<IPEndPoint> ResolveAsync(EndpointAddress address)
        {
            if (IPAddress.TryParse(address.Host, out var literal)) return new IPEndPoint(literal, address.Port);

            IPAddress[] resolved;
            try
            {
                resolved = await Dns.GetHostAddressesAsync(address.Host).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                throw new InvalidOperationException($"节点地址「{address.Host}」解析失败：{ex.Message}", ex);
            }

            foreach (var candidate in resolved)
                if (candidate.AddressFamily == AddressFamily.InterNetwork)
                    return new IPEndPoint(candidate, address.Port);
            if (resolved.Length > 0) return new IPEndPoint(resolved[0], address.Port);

            throw new InvalidOperationException($"节点地址「{address.Host}」没有可用的 IP");
        }

        private static ulong NewNonce() => CrossServerWire.NewNonce();

        private async Task ReadLoopAsync()
        {
            try
            {
                while (true)
                {
                    var frame = await Transport.ReadAsync().ConfigureAwait(false);

                    // 逐帧校验失败不「跳过继续读」：序号一旦对不上，这条连接上
                    // 后续每一帧都可能是攻击者挑过的。断掉，让上层重连，重连会换一把新密钥。
                    if (!Seal.TryOpen(frame, out var opened, out var reason))
                        throw new InvalidOperationException($"逐帧校验失败：{reason}");

                    frame = opened;
                    if (frame.MsgId != CrossServerWire.CallReplyMsgId) continue;
                    if (!Pending.TryRemove(frame.RequestId, out var tcs)) continue;

                    if ((frame.Flags & FrameFlags.Error) != 0)
                    {
                        var error = ErrorPayload.Decode(frame.Payload.Span);
                        tcs.TrySetResult(new CrossServerReply(frame.RequestId, ReadOnlyMemory<byte>.Empty, error.Message));
                    }
                    else
                    {
                        tcs.TrySetResult(new CrossServerReply(frame.RequestId, frame.Payload.ToArray(), null));
                    }
                }
            }
            catch (Exception ex)
            {
                // 链路断了：所有在飞的调用都必须立刻失败。留在表里等超时，
                // 表现就是「对端已经重启、本端还要等满 2s」——而那 2s 里调用方什么都做不了。
                foreach (var pair in Pending)
                    pair.Value.TrySetResult(new CrossServerReply(pair.Key, ReadOnlyMemory<byte>.Empty,
                        $"与节点「{_node}」的连接已断开：{ex.Message}"));
                Pending.Clear();
                _owner._links.TryRemove(new KeyValuePair<string, Link>(_node, this));
                await Transport.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        foreach (var pair in _links)
        {
            foreach (var pending in pair.Value.Pending)
                pending.Value.TrySetResult(new CrossServerReply(pending.Key, ReadOnlyMemory<byte>.Empty, "客户端正在关闭"));
            await pair.Value.Transport.DisposeAsync().ConfigureAwait(false);
        }
        _links.Clear();

        foreach (var gate in _connectGates.Values) gate.Dispose();
        _connectGates.Clear();
    }
}
