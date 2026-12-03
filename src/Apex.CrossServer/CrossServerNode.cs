using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Apex.Distribution;
using Apex.Protocol;
using Apex.Sessions;
using Apex.Time;
using Apex.Transport;
using Apex.Transport.Tcp;

namespace Apex.CrossServer;

/// <summary>跨服通道的配置。两端（逻辑服与跨服服）共用一个形状，各自只用自己那几项。</summary>
public sealed class CrossServerOptions
{
    /// <summary>本节点名。握手时交给对端，对端的归属表按它做路由。</summary>
    public string NodeId { get; init; } = "node-1";

    /// <summary>
    /// 共享密钥。<b>空字符串会让 <see cref="CrossServerNode"/> 拒绝启动</b>——
    /// 一个没有鉴权的内部端口等于给所有人开了写别人玩家状态的后门，
    /// 而"上线前再配"这种计划从来没兑现过。
    /// </summary>
    public string Secret { get; init; } = string.Empty;

    /// <summary>监听端口，0 = 任意可用端口（测试用）。</summary>
    public int Port { get; init; }

    /// <summary>监听地址。<c>null</c> = <see cref="IPAddress.Loopback"/>：跨服端口默认不出本机。</summary>
    public IPAddress? ListenAddress { get; init; }

    /// <summary>
    /// 在非环回地址上明文监听前必填的声明。
    ///
    /// <para>
    /// 跨服通道做了逐帧 HMAC（完整性、来源认证、防重放），但<b>没有加密</b>：
    /// 载荷与 uid 在链路上可读。绑到内网地址的前提是「这一跳不会经过不可信网络」，
    /// 而那件事代码看不见，只能由部署方承认。
    /// 注意逐帧密钥与 <see cref="Secret"/> 同源：攻击者拿到密钥就能同时伪造任意节点。
    /// </para>
    /// </summary>
    public bool AllowPlaintextPublicBind { get; init; }

    public int MaxFrameSize { get; init; } = FrameCodec.DefaultMaxFrameSize;

    /// <summary>握手超时。未认证的连接最多活这么久。</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>单次跨服调用超时。超时后调用方拿到 Error，而不是一直等。</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>发起连接的超时。默认 TCP 连接超时是分钟级，跨服最怕「不知道对端死了」。</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>时间源。必须注入：连接年龄与握手超时都要可被测试推进，否则超时逻辑只能靠 sleep 验。</summary>
    public IClock Clock { get; init; } = SystemClock.Instance;

    /// <summary>单条连接允许积压的入站帧数。满了就断链，而不是让内存跟着对端的发送速度涨。</summary>
    public int InboxCapacity { get; init; } = 1024;

    /// <summary>幂等窗口。跨服调用重发不会重复执行，靠的就是它。</summary>
    public TimeSpan DedupeWindow { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>幂等表容量。</summary>
    public int DedupeCapacity { get; init; } = 8192;

    public int Backlog { get; init; } = 128;
    public int SocketBufferBytes { get; init; }
    public int MaxConnections { get; init; } = 256;

    internal void EnsureNodeSide()
    {
        if (string.IsNullOrEmpty(Secret))
            throw new ArgumentException(
                "跨服节点必须配置 Secret：没有鉴权的内部端口可以被用来写任意玩家的状态", nameof(Secret));
        if (string.IsNullOrEmpty(NodeId)) throw new ArgumentException("NodeId 不能为空", nameof(NodeId));
        if (HandshakeTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(HandshakeTimeout));
        if (MaxConnections <= 0) throw new ArgumentOutOfRangeException(nameof(MaxConnections));
    }

    internal void EnsureClientSide()
    {
        if (string.IsNullOrEmpty(Secret))
            throw new ArgumentException("跨服客户端必须配置 Secret", nameof(Secret));
        if (string.IsNullOrEmpty(NodeId)) throw new ArgumentException("NodeId 不能为空", nameof(NodeId));
        if (CallTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(CallTimeout));
    }
}

/// <summary>一次跨服调用的上下文。对端 handler 看到的就是它。</summary>
public readonly record struct CrossServerCall(
    string RemoteNode,
    long Uid,
    int MsgId,
    long IdemToken,
    ReadOnlyMemory<byte> Payload);

/// <summary>
/// 跨服调用处理器。返回应答载荷；抛异常会被回成 <c>Error</c> 帧，
/// 而不是让连接静默断掉——「对端处理失败」和「对端不见了」是完全不同的处置。
/// </summary>
public delegate ValueTask<byte[]?> CrossServerHandler(CrossServerCall call, CancellationToken ct);

/// <summary>
/// 跨服服：监听内部端口，按消息号分发跨服调用。
///
/// <para>
/// 它<b>不是</b>另一个 <c>ServerHost</c>：没有会话、没有登录、没有玩家 Actor。
/// 它只做「收到请求 → 算 → 回结果」，因为跨服服唯一被允许扮演的角色是
/// <b>仲裁者</b>（战斗重算、竞技场配对），而不是第二份玩家状态的写者。
/// 一旦它开始写玩家状态，「谁是唯一写者」这条线就断了，后面所有的幂等与版本号都失去意义。
/// </para>
/// </summary>
public sealed class CrossServerNode : IMeshObservability, IAsyncDisposable
{
    private readonly CrossServerOptions _options;
    private readonly TcpServerTransport _transport;
    private readonly ConcurrentDictionary<long, ConnectionState> _connections = new();
    private readonly ConcurrentDictionary<int, CrossServerHandler> _handlers = new();
    private readonly RequestDeduplicator _dedupe;
    private readonly CancellationTokenSource _lifetime = new();
    /// <summary>握手密钥的字节形式。握手与逐帧密钥派生都要用，不必每条连接重算一遍。</summary>
    private readonly byte[] _secret;
    private Task? _sweeper;
    private long _frameRejects;
    private int _disposed;

    /// <summary>
    /// 框架事件的最小出口（换表、拒帧）。形态选 <c>Action&lt;string&gt;</c> 而不是引入日志框架：
    /// 核心库零依赖，而这一行恰恰是「对端到底收没收到」唯一能被运维看到的证据。
    /// </summary>
    public Action<string>? Log { get; set; }

    /// <summary>master 下发的运行期节点表。单节点部署时它一直是空表。</summary>
    public NodeTable Membership { get; } = new();

    /// <summary>
    /// 应用一条成员表帧。返回 false 表示丢弃（坏的或旧的），调用方只该记一行日志。
    /// <para>
    /// 单独成方法而不是塞在帧分支里：这是唯一需要「解码 + 版本比较 + 换表」的路径，
    /// 留在 switch 的分支里就只能靠整条链路去验证，而它恰恰是最容易把旧表当新表的地方。
    /// </para>
    /// </summary>
    public bool ApplyMembership(ReadOnlySpan<byte> payload)
    {
        if (!CrossServerWire.TryDecodeMembership(payload, out int version, out var entries))
            return false;
        // 同一版本重放算成功：master 启动时会再广播一次当前表，而每个节点从 --peers
        // 拿到的初值就是这个版本。把它当失败会让「推给一个已经是最新的节点」永远报错，
        // 于是真正的推送失败被淹没在噪声里。
        if (version <= Membership.Version)
            return version == Membership.Version;

        if (!Membership.TryApply(version, entries)) return false;
        // 与 master 侧「推给 N 个」对应：这一行是接收方的视角。
        // 只有发送方计数时，出问题没人能从对端证明自己收到过表。
        Log?.Invoke($"[membership] v{version} nodes={Membership.Count}");
        return true;
    }

    public CrossServerNode(CrossServerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        options.EnsureNodeSide();
        _secret = System.Text.Encoding.UTF8.GetBytes(options.Secret);
        _dedupe = new RequestDeduplicator(options.DedupeCapacity, options.DedupeWindow, options.Clock);
        _transport = new TcpServerTransport(
            options.ListenAddress ?? IPAddress.Loopback,
            options.Port,
            tls: null,
            backlog: options.Backlog,
            socketBufferBytes: options.SocketBufferBytes,
            allowPlaintextPublicBind: options.AllowPlaintextPublicBind);
        _transport.Attach(new Sink(this));
    }

    /// <summary>
    /// 某条连接被关闭。`reason` 是关闭原因，`remoteNode` 是它对端自报的节点名
    /// （握手前进来的连接可能为空）。
    /// <para>
    /// 事件而不是日志行：这一层不知道宿主怎么记录。但一定要有人记录——
    /// 「对端说连不上，本端一点动静都没有」是跨服排障里最常见的僵局。
    /// </para>
    /// </summary>
    public event Action<string, string>? ConnectionClosed;

    /// <summary>与 <see cref="ConnectionClosed"/> 是同一个事件：<see cref="IMeshObservability"/> 的入口。</summary>
    event Action<string, string>? IMeshObservability.LinkClosed
    {
        add => ConnectionClosed += value;
        remove => ConnectionClosed -= value;
    }

    /// <summary>
    /// 快照。四个数各自读，不是同一瞬间的原子切片——但每个数本身都准。
    /// </summary>
    public MeshStats Snapshot() => new(
        LiveConnections,
        FrameRejects,
        Interlocked.Read(ref _closes),
        CloseHandlerFaults,
        ConnectionRejects);

    /// <summary>当前已认证的连接数（用于「杀掉对端后本端连接确实清掉了」这类断言）。</summary>
    public int Port => _transport.BoundPort;

    /// <summary>
    /// 当前**已认证**的连接数：对端至少发过一条逐帧校验通过的帧。
    /// 注意不是「握手完成」——发完 HelloAck 就停在那儿的连接不算（它也拿不到
    /// <see cref="LiveConnections"/> 的席位之外的任何东西：收不到帧，只会被握手超时回收）。
    /// </summary>
    public int LiveConnections
    {
        get
        {
            var n = 0;
            foreach (var pair in _connections) if (pair.Value.Authenticated) n++;
            return n;
        }
    }

    /// <summary>
    /// 被拒掉的入站帧数，两个来源都算：逐帧校验失败（MAC/序号），以及拆帧层读不出合法帧。
    /// 这个数是<b>安全信号</b>：正常情况下它永远是 0，非零就意味着有人能往这条链路上写字节、
    /// 两端密钥已经不一致，或者对端在发一段连帧头都不成立的字节。
    /// </summary>
    public long FrameRejects => Interlocked.Read(ref _frameRejects);

    /// <summary>
    /// 因为连接数超过 <c>MaxConnections</c> 而被立刻关掉的入站连接数。
    /// 它和 <see cref="FrameRejects"/> 是两种病：一个是「对端发的东西不对」，一个是「本端坐满了」。
    /// </summary>
    public long ConnectionRejects => Interlocked.Read(ref _connectionRejects);

    /// <summary>
    /// 关闭事件出口。<see cref="ConnectionState.Close"/> 在传输回调里调用，
    /// 所以订阅方抛异常不能反过来把连接处理流程带崩：记下并继续。
    /// </summary>
    private void RaiseConnectionClosed(ConnectionState state, string reason)
    {
        // 先计数再判订阅者：没有订阅者的关闭也是关闭。顺序反过来的话，
        // 「没人订阅」和「没有断连」在快照里长得一模一样。
        Interlocked.Increment(ref _closes);
        var handler = ConnectionClosed;
        if (handler is null) return;
        // 逐个订阅者调用：多播委托整体 try 的话，第一个订阅者抛异常，后面所有订阅者
        // 一个都收不到——而这段代码的全部价值就是「每个订阅者都能看到」，不是「至少一个看到」。
        foreach (var one in handler.GetInvocationList())
        {
            try
            {
                ((Action<string, string>)one)(state.RemoteNode, reason);
            }
            catch
            {
                // 日志订阅者自己写日志失败不该影响别的订阅者，更不该影响断连收尾。
                // 这里没有 ILogSink，唯一能做的是把例外数记进一个可读的计数器。
                Interlocked.Increment(ref _closeHandlerFaults);
            }
        }
    }

    private long _closeHandlerFaults;
    private long _closes;
    private long _connectionRejects;

    /// <summary>订阅 <see cref="ConnectionClosed"/> 的处理器自己抛出的异常数（>0 说明日志链路有 bug）。</summary>
    public long CloseHandlerFaults => Interlocked.Read(ref _closeHandlerFaults);

    /// <summary>注册一个消息号的处理器。重复注册直接抛：静默覆盖会让后注册的那个永远收不到消息，而两端都不会报错。</summary>
    public void Map(int msgId, CrossServerHandler handler)
    {
        // 判据是「不是控制号」而不是「≥ 业务号段下界」：转发（CrossServerForwarder）把客户端
        // 发来的消息号原样带过去，那个号和本端业务号是同一个——要求它 ≥0x30000000 等于要求
        // 两侧各维护一张翻译表，而翻译表错位的症状是「对端说没注册处理器」。
        if (msgId <= 0 || CrossServerWire.IsControlMsgId(msgId))
            throw new ArgumentOutOfRangeException(nameof(msgId),
                $"跨服处理器不能注册控制帧消息号 0x{msgId:X8}（握手/调用/应答由节点自己处理）");
        if (!_handlers.TryAdd(msgId, handler))
            throw new InvalidOperationException($"消息号 0x{msgId:X8} 已注册过处理器");
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var started = _transport.StartAsync(ct);
        _sweeper = SweepHandshakesAsync();
        return started;
    }

    public async Task StopAsync()
    {
        await _transport.StopAsync().ConfigureAwait(false);
        _lifetime.Cancel();
        if (_sweeper is not null)
            try { await _sweeper.ConfigureAwait(false); } catch { }
    }

    /// <summary>
    /// 未认证的连接不能靠客户端自己守规矩：连上来不说话就是白占一个句柄。
    /// 每 250ms 扫一遍，比给每条连接挂一个定时器省得多（跨服连接数是个位数到几十）。
    /// </summary>
    private async Task SweepHandshakesAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
            {
                var now = _options.Clock.TimestampMs;
                foreach (var pair in _connections)
                {
                    var state = pair.Value;
                    if (!state.Authenticated && now - state.CreatedAtMs >= (long)_options.HandshakeTimeout.TotalMilliseconds)
                    {
                        // 区分两种握手超时：连 Hello 都没来的，与 Hello 之后一条封帧都没发的。
                        // 前者是网络/配置问题，后者是被重放的 Hello 或是半死的进程——排查方向完全不同。
                        state.Close(state.Seal is null
                            ? "握手超时：连 Hello 都没发来"
                            : "握手超时：收到了 Hello 但没发过逐帧校验通过的帧");
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private sealed class ConnectionState
    {
        public required CrossServerNode Owner { get; init; }
        public required IConnection Connection { get; init; }
        public required long CreatedAtMs { get; init; }
        public required FrameAssembler Assembler { get; init; }
        public required Channel<Frame> Inbox { get; init; }
        public string RemoteNode { get; set; } = string.Empty;

        /// <summary>
        /// 收到过一条逐帧校验通过的帧。由处理循环写、超时扫描读，所以是 volatile。
        /// 注意它与「握手完成」（<see cref="Seal"/> 非空）不是一件事。
        /// </summary>
        public volatile bool Authenticated;

        /// <summary>握手完成后才有值；null 期间只允许收 Hello。</summary>
        public CrossServerSeal? Seal { get; set; }
        public Task? Pump { get; set; }
        private int _closed;

        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        public void Close(string reason)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            Inbox.Writer.TryComplete();
            Connection.Close();
            // 原因不在这一层打日志（这里没有 ILogSink），但也不能丢掉：
            // 「连接莫名断了」是最难查的一类故障，而断连时刻只有这里有全部上下文。
            Owner.RaiseConnectionClosed(this, reason);
        }
    }

    private sealed class Sink : ITransportSink
    {
        private readonly CrossServerNode _node;

        public Sink(CrossServerNode node) => _node = node;

        public void OnConnected(IConnection connection)
        {
            if (_node._connections.Count >= _node._options.MaxConnections)
            {
                // 静默丢弃过的连接等于「本端坐满了却没有任何人知道」：对端只能看到一条
                // 连结上就断的链路，而运维在 /healthz 上看到 links 还是满的、closes 也不动。
                Interlocked.Increment(ref _node._connectionRejects);
                _node.Log?.Invoke(
                    $"[mesh] 入站连接数已达上限 {_node._options.MaxConnections}，拒绝了一条新连接" +
                    "（要么扩容，要么查对端为什么一直在重连）");
                connection.Close();
                return;
            }

            var state = new ConnectionState
            {
                Owner = _node,
                Connection = connection,
                CreatedAtMs = _node._options.Clock.TimestampMs,
                // 帧长上限要加上逐帧开销：封帧在载荷前又添了序号与 MAC，
                // 按裸载荷上限卡就会把本来合法的边界帧判成非法长度而断链。
                Assembler = new FrameAssembler(_node._options.MaxFrameSize + CrossServerSeal.Overhead),
                // 有界是硬要求：入站队列唯一的写者是传输层的读循环，
                // 无界的话「对端发了 100 万个调用、本端处理不过来」会让内存跟着对端的速度涨。
                // 满了就断掉这条连接——对端是可以重连的逻辑服，不是必须无损的终端玩家。
                Inbox = Channel.CreateBounded<Frame>(new BoundedChannelOptions(_node._options.InboxCapacity)
                {
                    SingleReader = true,
                    SingleWriter = true,
                    FullMode = BoundedChannelFullMode.Wait,
                    AllowSynchronousContinuations = false,
                }),
            };
            _node._connections[connection.Id] = state;
            state.Pump = _node.PumpAsync(state);
        }

        public void OnDisconnected(IConnection connection)
        {
            // TryRemove 而不是 TryGetValue：断开可能先于 OnConnected 的登记被观察到，
            // 那种情况下这里什么也不该做。
            if (_node._connections.TryRemove(connection.Id, out var state))
                state.Close("对端断开");
        }

        public void OnData(IConnection connection, ReadOnlyMemory<byte> data)
        {
            if (!_node._connections.TryGetValue(connection.Id, out var state)) return;

            try
            {
                state.Assembler.Append(data.Span);
                while (state.Assembler.TryRead(out var frame))
                {
                    // 入队的帧必须是「自己的内存」：拆包器的缓冲下一次 Append 就被复写，
                    // 而入队到 Pump 处理完之间隔着一段队列等待。不拷贝的话，忙的时候
                    // 对端连发的下一帧会把上一帧的载荷盖掉，验签失败/参数乱跳，偶发且难查。
                    if (!state.Inbox.Writer.TryWrite(frame.CopyOwned()))
                    {
                        // TryWrite 失败有两种原因：已关闭，或满了。两种都必须断链——
                        // 静默丢一帧会让「这个 RequestId 永远等不到应答」，而调用方只能等到超时。
                        state.Close(state.IsClosed ? "入站队列已关闭" : "入站队列积压超限");
                        return;
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                // 非法帧长度在拆帧层就炸了，走不到逐帧验签那一步。这里不计数的话，
                // FrameRejects「恒为 0」就不再等于「没人向这条链路发脏东西」。
                Interlocked.Increment(ref _node._frameRejects);
                state.Close($"帧格式非法：{ex.Message}");
            }
        }
    }

    /// <summary>单条连接的处理循环：串行处理，保住「同一个 uid 的调用不交错」这条顺序保证。</summary>
    private async Task PumpAsync(ConnectionState state)
    {
        try
        {
            await foreach (var frame in state.Inbox.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
            {
                var seal = state.Seal;
                if (seal is null)
                {
                    if (!await HandleHelloAsync(state, frame).ConfigureAwait(false)) return;
                    continue;
                }

                if (!seal.TryOpen(frame, out var opened, out var reason))
                {
                    // 已握手的连接上出现验不过的帧：要么被改过，要么序号不对（重放/串线），
                    // 要么对端版本不同。三种情况的正确反应都是断链——
                    // 继续读下去等于让一个可能被篡改的对端继续代表玩家说话。
                    Interlocked.Increment(ref _frameRejects);
                    state.Close($"逐帧校验失败：{reason}");
                    return;
                }

                // 走到这里才算真的认证：对端证明了自己持有密钥。
                state.Authenticated = true;
                await HandleCallAsync(state, opened).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            // 读循环里的异常意味着这条连接已经不可用；清掉它，让调用方在下一次调用时重连。
        }
        finally
        {
            state.Close("处理循环结束");
        }
    }

    private async Task<bool> HandleHelloAsync(ConnectionState state, Frame frame)
    {
        if (frame.MsgId != CrossServerWire.HelloMsgId)
        {
            state.Close("未握手就发了业务帧");
            return false;
        }

        if (!CrossServerWire.TryDecodeHello(frame.Payload.Span, _secret, out var nodeId, out var clientNonce))
        {
            // 不区分「密钥错」与「格式错」：说清楚哪一步失败，等于把爆破的提示交给对方。
            state.Close("握手校验失败");
            return false;
        }

        // 双方 nonce 一起派生逐帧密钥：单靠 secret 的话，同一对节点之间的所有连接共用一把密钥，
        // 在一条连接上抓到的一帧就能搬到另一条连接上重放。
        var serverNonce = CrossServerWire.NewNonce();
        state.Seal = new CrossServerSeal(CrossServerWire.DeriveFrameKey(_secret, clientNonce, serverNonce));
        state.RemoteNode = nodeId;

        try
        {
            // 先发应答再标记已认证：顺序反过来的话，应答还没出去就已经允许处理调用，
            // 对端可能在本端发出应答之前就收到一条「已认证但还没确认密钥」的帧。
            await state.Connection.SendAsync(
                    FrameCodec.ToArray(
                        new Frame(FrameFlags.Notify, CrossServerWire.HelloAckMsgId, 0,
                            CrossServerWire.EncodeHelloAck(clientNonce, serverNonce, _secret)),
                        _options.MaxFrameSize + CrossServerSeal.Overhead),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // 应答发不出去说明这条连接已经不可用；不标记认证，让超时/断开流程收尾。
            state.Close("握手应答发送失败");
            return false;
        }

        // 不在这里标记已认证：握手应答的摘要谁都能重放（抓一条旧 Hello 就能骗到一份新的应答），
        // 只有第一条 MAC 校验通过的帧才证明对端真的持有密钥。在那之前连接仍受握手超时约束，
        // 否则重放一条 Hello 就能换到一个永久占用的槽位，256 个槽位足以把正常节点挡在外面。
        return true;
    }

    private async Task HandleCallAsync(ConnectionState state, Frame frame)
    {
        // 成员表走内部号段：它是框架帧，不进业务路由表。（进路由表的表现是
        // 「没有为消息号 0x20000005 注册处理器」，然后运维以为是自己漏了注册。）
        if (frame.MsgId == CrossServerWire.MembershipMsgId)
        {
            if (!ApplyMembership(frame.Payload.Span))
                state.Close($"成员表帧被拒（版本不新或载荷损坏），当前 v{Membership.Version}");
            return;
        }

        if (frame.MsgId != CrossServerWire.CallMsgId)
        {
            // 已认证的对端发来未知帧：可能是版本不一致。断掉比静默丢弃好，
            // 因为静默丢弃的表现是「调用方等超时」，排查会从网络开始而不是从版本开始。
            state.Close($"未知的跨服帧 0x{frame.MsgId:X8}");
            return;
        }

        if (!CrossServerWire.TryDecodeCall(frame.Payload.Span, out var request))
        {
            await ReplyErrorAsync(state, frame.RequestId, "跨服请求载荷无法解析").ConfigureAwait(false);
            return;
        }

        // 成员表也走调用帧：客户端只有一条「请求→应答」的发送路径，
        // 另开一条顶层帧通道意味着两份握手、两份超时、两份重连逻辑。
        // 走到这里说明对端把控制号段当成业务消息发了，必须先于「非法消息号」分支拦下。
        if (request.MsgId == CrossServerWire.MembershipMsgId)
        {
            if (!ApplyMembership(request.Payload.Span))
            {
                await ReplyErrorAsync(state, frame.RequestId, "成员表帧被拒（版本不新或载荷损坏）").ConfigureAwait(false);
                return;
            }
            await SendReplyAsync(state, frame.RequestId, Array.Empty<byte>()).ConfigureAwait(false);
            return;
        }

        if (request.MsgId == CrossServerWire.PingMsgId)
        {
            // 只读：回表的版本号，用来证明「这条连接活着且对面是同一个网格里的节点」。
            var version = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(version, Membership.Version);
            await SendReplyAsync(state, frame.RequestId, version).ConfigureAwait(false);
            return;
        }

        if (request.MsgId == 0 || CrossServerWire.IsControlMsgId(request.MsgId))
        {
            await ReplyErrorAsync(state, frame.RequestId, $"目标消息号 0x{request.MsgId:X8} 非法").ConfigureAwait(false);
            return;
        }

        if (!_handlers.TryGetValue(request.MsgId, out var handler))
        {
            await ReplyErrorAsync(state, frame.RequestId, $"没有为消息号 0x{request.MsgId:X8} 注册跨服处理器").ConfigureAwait(false);
            return;
        }

        // 幂等：跨服调用没有客户端连接可以承载重试语义，重发完全可能发生在
        // 「对端算完、结果在回程上丢了」之后。没有这一层，一次网络抖动就是一次双倍发奖。
        var key = RequestDeduplicator.Key.OfIdemToken(request.Uid, request.MsgId, request.IdemToken);
        var dedupe = request.IdemToken != 0;
        string? lease = null;
        if (dedupe && !_dedupe.TryBegin(key, out var cached, out _, out lease))
        {
            // 按「是否为 null」而不是「长度是否大于 0」分流：空载荷也是合法应答
            // （结算类调用只回个「收到」）。按长度分流会把已完成的空应答
            // 永久报成「正在执行中」，调用方每次重试都得到同一个错误。
            if (cached is not null)
            {
                await SendReplyAsync(state, frame.RequestId, cached).ConfigureAwait(false);
            }
            else
            {
                // 同一笔请求正在执行：明确告诉调用方，而不是让它等到超时。
                await ReplyErrorAsync(state, frame.RequestId, "同一笔跨服请求正在处理中，请稍后重试").ConfigureAwait(false);
            }
            return;
        }

        var call = new CrossServerCall(state.RemoteNode, request.Uid, request.MsgId, request.IdemToken, request.Payload);
        byte[] payload;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            cts.CancelAfter(_options.CallTimeout);
            payload = await handler(call, cts.Token).ConfigureAwait(false) ?? Array.Empty<byte>();
        }
        catch (Exception ex)
        {
            // 处理器没跑完，副作用不完整，撤掉记账让重试真的重跑。
            if (dedupe) _dedupe.Forget(key, lease);
            await ReplyErrorAsync(state, frame.RequestId, ex.Message).ConfigureAwait(false);
            return;
        }

        // 应答放不进帧上限时，记账本身会变成一个陷阱：缓存里存的是「永远发不出去的东西」，
        // 对端每次重试都拿同一份同样发不出去的应答，直到幂等窗口过期，而调用方一个错误也看不到。
        // 所以尺寸要在记账之前判——处理器已经跑完（副作用已生效），能做的只有
        // 撤掉记账 + 回一个能让调用方改行为的错误：重试无意义，该查的是应答为什么这么大。
        //
        // 记账被撤掉的后果必须说清：对端若无视这条错误继续用同一个 idemToken 重试，
        // 处理器**会再执行一遍**（这在别处是对的——处理器没跑完时重试就该重跑）。
        // 这里撤账是因为没有别的状态可放：缓存只能存「要发出去的应答」，而这份应答本身发不出去。
        // 真正的防线在注册侧：处理器返回多大数据由它自己控制，别让应答超过 MaxFrameSize。
        int replySize = FrameCodec.GetFrameSize(payload.Length + CrossServerSeal.Overhead, FrameFlags.RpcResponse);
        if (replySize > _options.MaxFrameSize + CrossServerSeal.Overhead)
        {
            if (dedupe) _dedupe.Forget(key, lease);
            await ReplyErrorAsync(state, frame.RequestId,
                $"应答 {payload.Length} 字节，封帧后 {replySize} 字节，超过帧上限 " +
                $"{_options.MaxFrameSize + CrossServerSeal.Overhead}：处理器已经执行，但结果发不回去。" +
                "重试没有意义，请缩小应答或调大 CrossServerOptions.MaxFrameSize").ConfigureAwait(false);
            return;
        }

        // 先记账再回包。反过来的话，回包抛出（连接已经断了）会走到 catch 里的 Forget，
        // 于是「副作用已经执行过」被记成「没执行过」——对端的重试就会执行第二次。
        // 回包失败时保留缓存反而正确：重试拿到的是同一份应答，而不是再发一次奖。
        if (dedupe) _dedupe.Complete(key, lease, payload);
        await SendReplyAsync(state, frame.RequestId, payload).ConfigureAwait(false);
    }

    private Task SendReplyAsync(ConnectionState state, int requestId, byte[] payload)
    {
        var reply = new Frame(FrameFlags.RpcResponse, CrossServerWire.CallReplyMsgId, requestId, payload);
        return SendSealedAsync(state, reply);
    }

    private Task ReplyErrorAsync(ConnectionState state, int requestId, string message)
    {
        var reply = new Frame(
            FrameFlags.RpcResponse | FrameFlags.Error,
            CrossServerWire.CallReplyMsgId,
            requestId,
            new ErrorPayload(ErrorCodes.Internal, message).Encode());
        return SendSealedAsync(state, reply);
    }

    /// <summary>
    /// 出站统一入口。<b>所有</b>握手之后的帧都必须走这里——
    /// 留一条绕过封帧的旁路，那条旁路就是中间人唯一需要盯住的地方。
    /// </summary>
    private Task SendSealedAsync(ConnectionState state, Frame frame)
    {
        if (state.Seal is null)
        {
            state.Close("未握手就想发送业务帧");
            return Task.CompletedTask;
        }

        // 单读者（Pump）是这里唯一的发送者，序号顺序天然成立；
        // 一旦将来有第二个发送者，必须在这里补一道发送闸门，否则序号会乱。
        var sealedFrame = state.Seal.Seal(frame);
        return state.Connection
            .SendAsync(
                FrameCodec.ToArray(sealedFrame, _options.MaxFrameSize + CrossServerSeal.Overhead),
                CancellationToken.None)
            .AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync().ConfigureAwait(false);
        _lifetime.Dispose();
        await _transport.DisposeAsync().ConfigureAwait(false);
    }
}
