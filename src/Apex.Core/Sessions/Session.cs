using System.Buffers;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Apex.Diagnostics;
using Apex.Protocol;
using Apex.Rpc;
using Apex.Server;
using Apex.Time;
using Apex.Transport;

namespace Apex.Sessions;

/// <summary>
/// 一帧已拆好的入站消息。<see cref="Payload"/> 通常指向 <see cref="ArrayPool{T}.Shared"/> 里租来的一段：
/// 它只覆盖真正的载荷长度，不含池子里多出来的尾巴（拿整个数组去解析会读到上一任的残留字节）。
/// <para>
/// ⚠ 这是一个**带所有权的句柄**，不是值：拷贝结构体等于拷贝所有权，只能由接管者
/// <see cref="Release"/> 一次。框架内的接管点只有 <see cref="Session"/> 的四处——
/// 响应快通路、字节闸拒绝、入队失败、消费循环的 finally。归还两次会让两条连接拿到同一块
/// 缓冲，症状是「偶尔有一帧解析出别人的数据」，几乎无法复现。
/// </para>
/// </summary>
public struct InboundFrame
{
    private byte[]? _pooled;

    public InboundFrame(
        FrameFlags flags, int msgId, int requestId, ReadOnlyMemory<byte> payload,
        byte[]? pooled = null, long idemToken = 0)
    {
        Flags = flags;
        MsgId = msgId;
        RequestId = requestId;
        Payload = payload;
        IdemToken = idemToken;
        _pooled = pooled;
    }

    public FrameFlags Flags { get; }
    public int MsgId { get; }
    public int RequestId { get; }
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>客户端分配的幂等键，0 表示没带（见 <see cref="Frame.IdemToken"/>）。</summary>
    public long IdemToken { get; }

    /// <summary>本帧的载荷长度（不是池里那块的容量）。</summary>
    public int PayloadLength => Payload.Length;

    /// <summary>把池化缓冲还给池子。重复调用是空操作，但「拷贝后两边各调一次」仍会还两次。</summary>
    public void Release()
    {
        var buffer = _pooled;
        if (buffer is null) return;
        _pooled = null;
        ArrayPool<byte>.Shared.Return(buffer);
    }
}

/// <summary>入站队列溢出的原因。<see cref="Frames"/> = 处理得比收得慢，<see cref="Bytes"/> = 帧很大且积压很多。</summary>
public enum SessionOverflowReason
{
    /// <summary>排队帧数达到 <c>InboundQueueCapacity</c>。</summary>
    Frames,
    /// <summary>排队字节数超过 <c>InboundQueueBytes</c>。</summary>
    Bytes,
}

/// <summary>
/// 一条连接的上下文。每个 Session 一条 Channel，单 reader 顺序消费：
/// 连接之间并行，同一连接内消息严格有序（登录包一定先于业务包处理）。
/// </summary>
public sealed class Session
{
    private readonly IConnection _connection;
    private readonly IMessageSerializer _serializer;
    private readonly RpcManager _rpc = new();
    private readonly IClock _clock;
    private readonly TimeSpan _defaultRpcTimeout;
    private readonly Func<Session, InboundFrame, ValueTask> _onFrame;
    private readonly Channel<InboundFrame> _inbound;
    private readonly int _inboundCapacity;
    private readonly long _maxInboundBytes;
    /// <summary>已排队但还没处理完的帧字节数；与 Channel 的计数分开维护，因为 Channel 只数条数。</summary>
    private long _queuedBytes;
    private readonly FrameAssembler _assembler;
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    /// <summary>
    /// 写入侧的帧长度上限：<c>ServerOptions.MaxFrameSize</c> 与连接自己声明的
    /// <see cref="IConnection.MaxFrameSize"/> 取小者。
    /// 不取小者的后果是「帧发出去了，对端按非法帧长度断连」或者「KCP 传输层拒掉，
    /// 错误里没有 msgId 也没有两个数字」——两种都查不到是哪次发送。
    /// </summary>
    private readonly int _maxFrameSize;

    /// <summary>
    /// 一帧「交给传输」这件事本身的截止时间。<c>TimeSpan.Zero</c> = 不给（只认调用方的 ct）。
    /// 没有它，一个只连不读的对端（TCP 窗口满）会让 <c>SendAsync</c> 永远不返回，
    /// 而 <c>_sendGate</c> 一直被这个写者占着——广播方、心跳回包、错误回包全都排在它后面，
    /// 于是一条死连接能拖住整台服务器的推送。
    /// </summary>
    private readonly TimeSpan _sendTimeout;

    /// <summary>
    /// 发送超时用的 CTS，<b>每条连接复用一只</b>：串包闸门保证同一时刻只有一个写者，
    /// 所以超时器不需要每帧新建。实测每帧新建一只 CTS 是 144 B——占框架侧分配的一半以上，
    /// 而它携带的信息量是 0（超时值对每条连接是常量）。
    /// </summary>
    private CancellationTokenSource? _sendTimeoutSource;
    /// <summary>出站推送队列的容量（帧数）；0 = 不建队列（该连接的推送直发）。</summary>
    private readonly int _pushQueueCapacity;
    /// <summary>一次合并写的字节上限。</summary>
    private readonly int _pushBatchBytes;
    private OutboundQueue? _pushQueue;
    private readonly ConcurrentDictionary<string, object> _state = new();
    private int _protocolVersion;
    private readonly double _ratePerSecond;
    private readonly double _burst;
    private readonly object _rateGate = new();
    private double _tokens;
    private long _lastRefillTicks;
    private long _throttledCount;
    /// <summary>
    /// 这条连接声明的协议版本；0 = 还没声明。
    ///
    /// 0 不是「版本 0」，而是「这条连接没告诉过我们它是谁」——框架对 0 不做任何
    /// 版本判断。灰度期间老客户端就是这种状态：它不会发声明，也不该因此被挡住。
    /// </summary>
    public int ProtocolVersion => Volatile.Read(ref _protocolVersion);

    /// <summary>
    /// 声明这条连接的协议版本，并对照服务端支持区间做闸门。
    ///
    /// <para>
    /// 只允许声明一次：同一条连接前后两条消息按不同契约解释，正是灰度里最难查的错
    /// （HTTP 里表现为「首包协商成功、后续请求按新格式发」）。要么一开始就声明，
    /// 要么保持 0。
    /// </para>
    /// </summary>
    /// <exception cref="ProtocolVersionRejectedException">版本不在 <see cref="ServerOptions.Protocol"/> 区间内。</exception>
    public void SetProtocolVersion(int version)
    {
        if (version < 1)
            throw new ArgumentOutOfRangeException(nameof(version), version,
                "协议版本从 1 起；0 表示「还没声明」，不能主动声明成 0");

        if (Server.Options.Protocol is { } supported && !supported.Contains(version))
            throw new ProtocolVersionRejectedException(version, supported);

        int previous = Interlocked.CompareExchange(ref _protocolVersion, version, 0);
        if (previous != 0 && previous != version)
            throw new InvalidOperationException(
                $"这条连接已声明协议 v{previous}，不能再改成 v{version}：同一条连接的两条消息按不同契约解释，是灰度里最难查的错");
    }

    /// <summary>连接建立时刻；未认证截止时间从这里算起。</summary>
    private readonly DateTime _createdUtc;
    /// <summary>半包停留起点：拆包器里还有残渣时，最近一次收到字节的时刻。</summary>
    private DateTime? _stalledSinceUtc;
    /// <summary>在飞请求的起始时刻（UTC ticks）；0 = 目前没有在处理的帧。</summary>
    private long _inFlightSinceTicks;
    private int _inFlightCount;

    // 并发 lane：只读类请求在这个连接上并行跑，写类请求仍与之串行。
    // 判据不是「吞吐变高」，而是「一个慢查询不再把后面的请求全堵住」。
    private readonly List<Task> _laneTasks = new();
    private int _laneInFlight;
    private readonly int _maxLaneConcurrency;
    private readonly IReadOnlySet<int>? _concurrentLaneMsgIds;

    // 按用途配额：每个受影响的消息一条独立令牌桶，懒创建（没配额的消息一分钱不花）。
    private Dictionary<int, QuotaBucket>? _quotaBucketsField;
    private readonly object _quotaGate = new();
    private long _quotaRejected;

    /// <summary>
    /// 宿主引用，只给框架内部用（RPC 响应回填等）。
    /// 故意不放出去：handler 要什么写在构造参数上，由 <see cref="Server.ServerServices"/> 注入；
    /// 一旦这条属性能被 handler 拿到，"能认证、能踢人、能停服"就顺带给了每个处理器。
    /// </summary>
    internal ServerHost Server { get; }

    public long Id => _connection.Id;
    /// <summary>入站队列容量，慢消费者报错时带上这个数。</summary>
    public int InboundCapacity => _inboundCapacity;

    /// <summary>当前已排队待处理的字节数。</summary>
    public long QueuedBytes => Interlocked.Read(ref _queuedBytes);

    /// <summary>入站队列字节上限。正在处理的那一帧不计入（取出时即扣减）。</summary>
    public long InboundByteLimit => _maxInboundBytes;
    public IConnection Connection => _connection;
    public ConcurrentDictionary<string, object> State => _state;
    public DateTime LastActiveUtc { get; private set; }

    /// <summary>连接建立时刻（来自 <see cref="IClock"/>，可被手动推进）。</summary>
    public DateTime CreatedUtc => _createdUtc;

    /// <summary>
    /// 拆包器缓冲里还没凑成一帧的字节数（半包大小）。
    /// 与 <see cref="QueuedBytes"/> 是两回事：后者是「已入队的完整帧」的载荷字节，
    /// 半包时它恒为 0——把两者搞混，告警行会写成「缓冲区 0 字节」，
    /// 看日志的人就分不清是半包还是空闲（S0-4）。
    /// </summary>
    public int BufferedBytes => _assembler.Buffered;

    /// <summary>
    /// 正在处理的请求是从什么时候开始的；null = 此刻没有在飞的帧。
    ///
    /// 存在的理由：未认证截止时间原本只看连接年龄，于是「登录首包正在算哈希」与
    /// 「连上什么都不发」在扫描器眼里一模一样，而前者被杀就是玩家看到登录无响应。
    /// 写入只在单读消费线程上发生（<see cref="RunAsync"/>），读取来自扫描线程，所以走 Volatile。
    /// </summary>
    public DateTime? InFlightSinceUtc
    {
        get
        {
            long ticks = Volatile.Read(ref _inFlightSinceTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// 半包停留起点：缓冲区里留着一帧的残渣、且最近一次收到字节就在那时。
    /// null = 现在没有半包悬着。已认证不改变它 —— 半包与身份无关。
    /// </summary>
    public DateTime? StalledSinceUtc => _stalledSinceUtc;

    /// <summary>认证后的玩家 uid；0 = 未认证。由框架持有，handler 只读。</summary>
    private long _userId;
    public long UserId => Volatile.Read(ref _userId);

    public bool IsAuthenticated => UserId != 0;

    /// <summary>设备标识长度上限。它会进日志与审计记录，太长只是噪音。</summary>
    internal const int MaxDeviceIdLength = 64;

    private string? _deviceId;

    /// <summary>
    /// 登录时上报的设备标识（null = 没报）。
    /// <para>
    /// 它只用于「踢掉某一台设备」这类运维动作，**绝不参与鉴权**：客户端可以随便填，
    /// 所以它不能成为「这是同一台设备」的证明，也不能拿来做风控判定。
    /// 真正能证明身份的是令牌，而令牌不区分设备。
    /// </para>
    /// </summary>
    public string? DeviceId => Volatile.Read(ref _deviceId);

    /// <summary>被限速丢弃的消息数；运维看这个值判断是不是有人在刷。</summary>
    public long ThrottledCount => Interlocked.Read(ref _throttledCount);
    public Task Consumption { get; }

    public event Action<Session, Exception>? HandlerError;

    /// <summary>
    /// 推送抽水循环失败（连接已写不动）。与 <see cref="HandlerError"/> 分开：
    /// 后者是「某条消息的业务代码抛了」，可以重试；本事件是「这条连接发不出去」，
    /// 处置是踢掉它，混在一起会让告警分不清是代码 bug 还是网络问题。
    /// </summary>
    public event Action<Session, Exception>? PushError;

    internal void ReportPushError(Exception error) => PushError?.Invoke(this, error);

    /// <summary>入站队列溢出：对端发得比处理快。宿主应该报错并断链，而不是让队列无限长。</summary>
    public event Action<Session, SessionOverflowReason>? Overflow;

    /// <summary>
    /// 收到一个没人在等的响应帧。正常客户端不会发这种帧；连续出现只可能是在灌伪造应答，
    /// 所以宿主应当把它当成可观测信号（计数/告警），而不是静默丢弃。
    /// </summary>
    public event Action<Session, int>? OrphanResponse;

    internal void ReportOrphanResponse(int requestId) => OrphanResponse?.Invoke(this, requestId);

    internal void ReportMalformedFrame(InboundFrame inbound) => MalformedFrame?.Invoke(this, inbound);

    /// <summary>
    /// 带 RequestId 却没有 RpcRequest 标志的帧。这类帧既不会回包也不进去重表，
    /// 等于绕过「同号只执行一次」；正常客户端不会发，直接丢。
    /// </summary>
    public event Action<Session, InboundFrame>? MalformedFrame;

    internal Session(
        ServerHost server,
        IConnection connection,
        IMessageSerializer serializer,
        IClock clock,
        Func<Session, InboundFrame, ValueTask> onFrame,
        int maxFrameSize,
        TimeSpan defaultRpcTimeout,
        TimeSpan sendTimeout,
        int inboundCapacity,
        long inboundQueueBytes = 8L * 1024 * 1024,
        double messagesPerSecond = 0,
        int messageBurst = 0,
        int pushQueueCapacity = 0,
        int pushBatchBytes = 16 * 1024,
        IReadOnlySet<int>? concurrentLaneMsgIds = null,
        int maxLaneConcurrency = 4)
    {
        Server = server;
        _connection = connection;
        _serializer = serializer;
        _clock = clock;
        LastActiveUtc = clock.UtcNow.UtcDateTime;
        _createdUtc = LastActiveUtc;
        _onFrame = onFrame;
        _defaultRpcTimeout = defaultRpcTimeout;
        _sendTimeout = sendTimeout;
        // 读与写用同一把尺子：连接承载不了的长度，既不该发出去，也不该被接进来。
        _maxFrameSize = Math.Min(maxFrameSize, connection.MaxFrameSize);
        _assembler = new FrameAssembler(_maxFrameSize);
        _pushQueueCapacity = pushQueueCapacity;
        _pushBatchBytes = pushBatchBytes;
        _concurrentLaneMsgIds = concurrentLaneMsgIds;
        if (maxLaneConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxLaneConcurrency), "并发 lane 上限必须为正数");
        _maxLaneConcurrency = maxLaneConcurrency;
        _ratePerSecond = messagesPerSecond;
        _burst = messageBurst > 0 ? messageBurst : Math.Max(1, (int)messagesPerSecond);
        _tokens = _burst;
        _lastRefillTicks = clock.TimestampMs;
        if (inboundCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(inboundCapacity), "入站队列容量必须为正数");
        _inboundCapacity = inboundCapacity;
        if (inboundQueueBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(inboundQueueBytes), "入站队列字节上限必须为正数");
        _maxInboundBytes = inboundQueueBytes;
        // 有界：慢客户端刷包时丢的是它自己的连接（上层报错），不是整台服务器的内存。
        _inbound = Channel.CreateBounded<InboundFrame>(new BoundedChannelOptions(inboundCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        Consumption = RunAsync();
    }

    private async Task RunAsync()
    {
        await foreach (var inbound in _inbound.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // 先减字节再处理：一帧一旦离开队列就不再占额度，否则「一帧处理十分钟」的连接
            // 会永久吃掉它那份预算。至多一帧在途，这个偏差可以接受。
            Interlocked.Add(ref _queuedBytes, -inbound.PayloadLength);

            // 只读类请求走并发 lane：SLG 登录后客户端常一口气发 5–8 个拉取请求，
            // 串行语义下一个慢查询会把后面全部堵住，而它们彼此没有任何顺序依赖。
            // 承不承担并发由契约声明（MsgId 白名单），不靠 handler 自己猜。
            if (_concurrentLaneMsgIds is not null
                && _concurrentLaneMsgIds.Contains(inbound.MsgId)
                && Volatile.Read(ref _laneInFlight) < _maxLaneConcurrency)
            {
                Interlocked.Increment(ref _laneInFlight);
                _laneTasks.Add(RunLaneAsync(inbound));
                continue;
            }

            // 屏障：写类请求必须看到此前所有只读请求已完成，否则「刚读到的余额」与
            // 「刚写下的余额」在同一个连接上会自己打自己。
            await DrainLaneAsync().ConfigureAwait(false);
            await ProcessOneAsync(inbound).ConfigureAwait(false);
        }

        // 连接结束时把还在跑的只读请求收干净，避免 Complete 之后还有 handler 在写 State。
        await DrainLaneAsync().ConfigureAwait(false);
    }

    private async Task ProcessOneAsync(InboundFrame inbound)
    {
        // 标记「正在处理」：扫描器据此区分「首包在算」与「连上不说话」。
        // 必须在进入 handler 之前置位、在所有出口（含异常）清除，漏一条就是新的泄漏点。
        EnterInFlight();
        try { await _onFrame(this, inbound).ConfigureAwait(false); }
        catch (Exception ex) { HandlerError?.Invoke(this, ex); }
        finally
        {
            ExitInFlight();
            // 归还必须在 handler 返回之后：载荷的池化缓冲只在本次处理期间有效。
            inbound.Release();
        }
    }

    private async Task RunLaneAsync(InboundFrame inbound)
    {
        try { await ProcessOneAsync(inbound).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _laneInFlight); }
    }

    /// <summary>
    /// 等所有在跑的只读请求结束。异常已经在 <see cref="ProcessOneAsync"/> 里走
    /// <see cref="HandlerError"/>，所以这里不会看到故障任务。
    /// </summary>
    private async ValueTask DrainLaneAsync()
    {
        while (_laneTasks.Count > 0)
        {
            var pending = Task.WhenAll(_laneTasks);
            _laneTasks.Clear();
            await pending.ConfigureAwait(false);
        }
    }

    private void EnterInFlight()
    {
        // 每一帧都刷新起点：一条持续有话可说的连接不该被「无进展」判据误杀。
        Volatile.Write(ref _inFlightSinceTicks, _clock.UtcNow.UtcDateTime.Ticks);
        Interlocked.Increment(ref _inFlightCount);
    }

    private void ExitInFlight()
    {
        // 只有最后一帧退出才清空：并发 lane 下「还有一帧在算」不能算无进展。
        if (Interlocked.Decrement(ref _inFlightCount) == 0)
            Volatile.Write(ref _inFlightSinceTicks, 0);
    }

    /// <summary>
    /// 由传输层的单读循环同步调用：拆帧后立刻把 Payload 复制出来，
    /// 避免 FrameAssembler 复用缓冲区导致脏读。
    /// </summary>
    internal void OnData(ReadOnlyMemory<byte> data)
    {
        LastActiveUtc = _clock.UtcNow.UtcDateTime;
        _assembler.Append(data.Span);
        while (_assembler.TryRead(out var frame))
        {
            var inbound = CopyFrame(frame);
            // 只完成等待，不执行 handler：否则 handler await CallAsync 会阻塞自己的应答。
            if ((frame.Flags & FrameFlags.RpcResponse) != 0)
            {
                // 响应不进队列，但必须过同一道字节闸：跳过去等于「对端可以无限灌响应帧」，
                // 每一帧都反序列化 + 派发，而 QueuedBytes 恒为 0、字节超限告警永远不响。
                // 口径与队列那条路径一致：单帧超过预算就断（响应是同步处理的，没积压可计）。
                if (Interlocked.Add(ref _queuedBytes, inbound.PayloadLength) > _maxInboundBytes)
                {
                    Interlocked.Add(ref _queuedBytes, -inbound.PayloadLength);
                    inbound.Release();
                    Overflow?.Invoke(this, SessionOverflowReason.Bytes);
                    _connection.Close();
                    return;
                }
                try { Server.ProcessRpcResponse(this, inbound); }
                finally
                {
                    // 处理完立刻把额度还回去：响应不攒在队列里，占着不放会让后续正常帧白撞闸。
                    Interlocked.Add(ref _queuedBytes, -inbound.PayloadLength);
                    inbound.Release();
                }
                continue;
            }
            // 字节闸在入队之前：先入队再判超限，那一帧已经躺在队列里，RunAsync 仍会把它
            // 交给 handler——「断开」就变成了「断开但这次照样执行」。
            if (Interlocked.Add(ref _queuedBytes, inbound.PayloadLength) > _maxInboundBytes)
            {
                Interlocked.Add(ref _queuedBytes, -inbound.PayloadLength);
                // 先归还再通知：Overflow 只拿到原因，不碰载荷；不还就是每帧漏一块池子。
                inbound.Release();
                Overflow?.Invoke(this, SessionOverflowReason.Bytes);
                _connection.Close();
                return;
            }
            if (!_inbound.Writer.TryWrite(inbound))
            {
                // 满了就是慢消费者：断链让它自己重连，而不是把内存交给对端控制。
                // 注意不能改成丢包——丢一帧会让后续请求永远等不到响应。
                Interlocked.Add(ref _queuedBytes, -inbound.PayloadLength);
                inbound.Release();
                Overflow?.Invoke(this, SessionOverflowReason.Frames);
                _connection.Close();
                return;
            }
        }
        // 半包停留计时从「最近一次收到字节」算起：每次进来都重置，凑满一帧就清空。
        // 不重置的话，一个故意每 10ms 挤一个字节的连接永远不会被判超时。
        _stalledSinceUtc = _assembler.Buffered > 0 ? _clock.UtcNow.UtcDateTime : null;
    }

    /// <summary>
    /// 从 <see cref="FrameAssembler"/> 的复用缓冲里搬出一帧。搬是必需的：assembler 的缓冲
    /// 下一帧就被覆盖，而这一帧要在 handler 里活到处理完。用池子而不是 <c>ToArray</c>，
    /// 是因为每帧一次新数组会把 GC 从「偶尔 gen0」推到「每帧 gen0」。
    /// </summary>
    private static InboundFrame CopyFrame(in Frame frame)
    {
        int length = frame.Payload.Length;
        if (length == 0)
            return new InboundFrame(
                frame.Flags, frame.MsgId, frame.RequestId, ReadOnlyMemory<byte>.Empty,
                idemToken: frame.IdemToken);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        frame.Payload.Span.CopyTo(buffer);
        return new InboundFrame(
            frame.Flags, frame.MsgId, frame.RequestId, new ReadOnlyMemory<byte>(buffer, 0, length), buffer,
            frame.IdemToken);
    }

    internal void Complete()
    {
        _inbound.Writer.TryComplete();
        _pushQueue?.Complete();
        _rpc.Dispose();
    }

    internal void CompleteRpc(InboundFrame inbound)
    {
        if ((inbound.Flags & FrameFlags.Error) != 0)
        {
            var error = ErrorPayload.Decode(inbound.Payload.Span);
            _rpc.TryFail(inbound.RequestId, new RpcRemoteException(error.Code, error.Message));
        }
        // 先确认有人在等这次应答，再反序列化：无人等待的响应帧不需要被解析。
        // 顺序反了的话，一条连接只要不断发「伪造的响应帧」就能让服务端为它解析任意载荷。
        // （字节闸现在也盖到响应帧了，在 OnData 里；这里仍是最后一道「不解析无用载荷」。）
        if (!_rpc.HasPending(inbound.RequestId))
        {
            ReportOrphanResponse(inbound.RequestId);
            return;
        }
        _rpc.TryComplete(inbound.RequestId, inbound.MsgId,
            _serializer.Deserialize(inbound.MsgId, inbound.Payload));
    }

    /// <summary>
    /// 令牌桶限速（0 = 不限）。业务消费和响应快通路共享同一额度，锁保护补充与扣除。
    /// 没有它，一条连接就能用最便宜的请求把 Actor 邮箱和数据库打满。
    /// </summary>
    internal bool TryConsumeMessage()
    {
        lock (_rateGate)
        {
            if (_ratePerSecond <= 0) return true;
            var now = _clock.TimestampMs;
            var elapsedSeconds = (now - _lastRefillTicks) / 1000.0;
            if (elapsedSeconds > 0)
            {
                _tokens = Math.Min(_burst, _tokens + elapsedSeconds * _ratePerSecond);
                _lastRefillTicks = now;
            }
            if (_tokens >= 1)
            {
                _tokens -= 1;
                return true;
            }
            _throttledCount++;
            return false;
        }
    }

    /// <summary>
    /// 按用途配额（单个消息的令牌桶）。与 <see cref="TryConsumeMessage"/> 互补：
    /// 后者是「这条连接总共能说多快」，前者是「这个玩法能被刷多快」——
    /// 小号每秒几十次完全在连接额度之内，连接级限速对它是透明的。
    /// </summary>
    internal bool TryConsumeQuota(int msgId, in MessageQuota quota)
    {
        if (!quota.IsValid) return true;
        lock (_quotaGate)
        {
            var buckets = _quotaBucketsField ??= new();
            if (!buckets.TryGetValue(msgId, out var bucket))
            {
                // 满桶起步：否则打开游戏第一秒的合法突发会被判成刷接口。
                bucket = new QuotaBucket(quota.Burst, _clock.TimestampMs);
                buckets[msgId] = bucket;
            }

            long now = _clock.TimestampMs;
            double elapsedSeconds = (now - bucket.LastRefillMs) / 1000.0;
            if (elapsedSeconds > 0)
            {
                bucket.Tokens = Math.Min(quota.Burst, bucket.Tokens + elapsedSeconds * quota.PerSecond);
                bucket.LastRefillMs = now;
            }
            if (bucket.Tokens >= 1)
            {
                bucket.Tokens -= 1;
                return true;
            }
            _quotaRejected++;
            return false;
        }
    }

    /// <summary>因按用途配额被拒的请求数。运维要能区分「整体限速」与「某个玩法被刷」。</summary>
    public long QuotaRejected => Interlocked.Read(ref _quotaRejected);

    private sealed class QuotaBucket
    {
        public double Tokens;
        public long LastRefillMs;

        public QuotaBucket(int tokens, long nowMs) { Tokens = tokens; LastRefillMs = nowMs; }
    }

    /// <summary>
    /// 认证成功。同一个 uid 重复认证是幂等的（重发登录包/刷新令牌都合法），
    /// 但换成另一个 uid 必须拒绝：先登录 A 再「补登录」成 B，会让已经按 A
    /// 授权的在途请求落到 B 的身份上。
    /// </summary>
    internal void MarkAuthenticated(long uid, string? deviceId = null)
    {
        if (uid == 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 不能为 0");
        // 设备标识先落：同一个账号重复登录时下面会早退，但设备信息仍要更新，
        // 否则重连之后「踢掉这台设备」就找不到它了。
        if (deviceId is not null)
        {
            var trimmed = deviceId.Trim();
            if (trimmed.Length == 0)
                throw new ArgumentException("设备标识不能为空白", nameof(deviceId));
            if (trimmed.Length > MaxDeviceIdLength)
                throw new ArgumentException($"设备标识最长 {MaxDeviceIdLength} 个字符", nameof(deviceId));
            foreach (var c in trimmed)
            {
                // 它会进日志与审计记录，控制字符只会把日志弄脏（包括换行注入）。
                if (char.IsControl(c))
                    throw new ArgumentException("设备标识不能包含控制字符", nameof(deviceId));
            }

            Volatile.Write(ref _deviceId, trimmed);
        }

        if (UserId == uid) return;
        if (UserId != 0)
            throw new InvalidOperationException($"连接 {Id} 已认证为 uid={UserId}，不能再改成 {uid}");
        Volatile.Write(ref _userId, uid);
        State["uid"] = uid;
        LastActiveUtc = _clock.UtcNow.UtcDateTime;
    }

    private readonly ConcurrentDictionary<string, byte> _permissions =
        new(StringComparer.Ordinal);

    /// <summary>本连接已获得的权限。空集 = 只有「登录了」这一条事实，没有任何管理权。</summary>
    public IReadOnlyCollection<string> Permissions => _permissions.Keys.ToArray();

    /// <summary>
    /// 授予权限。只能由服务端可信逻辑调用（登录处理里根据令牌 uid 查出的角色），
    /// 绝不接受客户端发来的权限名。
    /// 重连后的重登会重新授一遍，所以这是个累加集合而不是开关。
    /// </summary>
    public void GrantPermission(string permission)
    {
        if (string.IsNullOrWhiteSpace(permission))
            throw new ArgumentException("权限名不能为空", nameof(permission));
        _permissions[permission] = 1;
    }

    /// <summary>
    /// 收回权限。运营后台撤销某个管理员之后必须能立刻生效——只靠「下次登录重新授一遍」
    /// 意味着一次撤权要等到对方重连才落地，而恶意或误操作的管理员不会主动重连。
    /// </summary>
    public void RevokePermission(string permission) => _permissions.TryRemove(permission, out _);

    /// <summary>是否拥有该权限。<c>MessagePermissions</c> 的守卫用它做判定。</summary>
    public bool HasPermission(string permission) =>
        !string.IsNullOrEmpty(permission) && _permissions.ContainsKey(permission);

    /// <summary>写入侧的帧长度上限（本连接与 ServerOptions 取小者）。广播方编码一次时用它。</summary>
    internal int MaxFrameSize => _maxFrameSize;

    /// <summary>出站推送队列；未启用时为 null。</summary>
    internal OutboundQueue? PushQueue => _pushQueue;

    public ValueTask SendFrameAsync(Frame frame, CancellationToken ct = default)
    {
        // 长度校验同步举行：超限帧在调用点就能看到，而不是等 await 才炸。
        int size = FrameCodec.EnsureFrameSize(frame, _maxFrameSize);
        return SendRentedAsync(frame, size, ct);
    }

    /// <summary>
    /// 从池子租一段、编码、直发、归还。租来的数组比 <paramref name="size"/> 长，
    /// 传给传输的只能是前 <paramref name="size"/> 个字节。
    /// </summary>
    private async ValueTask SendRentedAsync(Frame frame, int size, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            FrameCodec.WriteTo(buffer.AsSpan(0, size), frame);
            await SendRawAsync(buffer.AsMemory(0, size), ct).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>发一帧已经编码好的字节（去重命中时直接回放原帧，不重新序列化）。</summary>
    internal ValueTask SendEncodedAsync(byte[] encodedFrame, CancellationToken ct = default)
    {
        // 回放的是第一次的响应，长度由当时的上限决定；上限调小之后必须在这儿拦住，
        // 否则回放会把一条已不被允许的帧重新发出去。
        if (encodedFrame.Length > _maxFrameSize)
            throw new InvalidOperationException(
                $"回放的帧超过长度上限：帧 {encodedFrame.Length} 字节，上限 {_maxFrameSize} 字节");
        return SendRawAsync(encodedFrame, ct);
    }

    /// <summary>
    /// 把一帧已编码的字节排进本连接的推送队列，<b>不等待真正写出去</b>。
    /// <para>
    /// 只给广播用（<c>Apex.Push.PushBroadcaster</c>）。RPC 响应、错误回包仍然走
    /// <see cref="SendFrameAsync"/> 直发：那些是「有人在等」的帧，丢一帧就是调用方挂死，
    /// 而推送丢一帧只是少刷一次，下一次状态全量会补上。
    /// </para>
    /// <para>
    /// 返回 <c>false</c> = 队列满，本帧被丢弃（已计入 <c>apex.push.dropped</c>）。
    /// </para>
    /// </summary>
    internal bool TryEnqueuePush(byte[] encodedFrame)
    {
        if (encodedFrame.Length > _maxFrameSize)
            throw new InvalidOperationException(
                $"推送帧超过长度上限：帧 {encodedFrame.Length} 字节，上限 {_maxFrameSize} 字节");
        var queue = _pushQueue;
        if (queue is null)
        {
            // 每条连接一条队列而不是共用：共用队列会让所有玩家的推送互相充当对方的队头。
            var created = new OutboundQueue(this, _pushQueueCapacity, _pushBatchBytes);
            queue = Interlocked.CompareExchange(ref _pushQueue, created, null) ?? created;
            if (!ReferenceEquals(queue, created)) created.Complete();
        }

        return queue.TryEnqueue(encodedFrame);
    }

    /// <summary>
    /// 把字节交给传输，并给「交给」这件事一个自己的截止时间。
    /// 超时不是「这帧慢」而是「这个对端死了」：断开它，而不是让调用方永远等下去。
    /// </summary>
    private ValueTask SendBytesAsync(byte[] bytes, CancellationToken ct) => SendRawAsync(bytes, ct);

    /// <summary>
    /// 直发一段字节。可以是一帧，也可以是若干帧拼起来的批（出站队列的合并写）。
    /// 长度上限由调用方保证：帧级上限是 <see cref="MaxFrameSize"/>，批级上限由队列控制。
    /// </summary>
    internal async ValueTask SendRawAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        // 排队等闸门不算在超时里：能停在这一行，说明上一位写者还占着闸门，
        // 而它自己的超时一到就会断连并放手。所以这里的等待天然以 _sendTimeout 为界。
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        CancellationTokenSource? linked = null;
        var token = ct;
        try
        {
            if (_sendTimeout > TimeSpan.Zero)
            {
                var timeout = _sendTimeoutSource;
                // TryReset：上一次超时已经把它打成取消态（那时连接已关），只能换一只新的。
                // 没超时的时候它只是「上一次的定时器还挂着」，重置就是拆掉那只定时器。
                if (timeout is null || !timeout.TryReset())
                    timeout = _sendTimeoutSource = new CancellationTokenSource();
                timeout.CancelAfter(_sendTimeout);
                if (ct.CanBeCanceled)
                {
                    // 调用方要求可取消时才链接：正常路径（handler 回包）传的是 default，走零分配分支。
                    linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                    token = linked.Token;
                }
                else
                {
                    token = timeout.Token;
                }
            }

            await _connection.SendAsync(bytes, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 调用方没有取消，那就是我们自己的超时开火。这条连接的发送已经无法推进，
            // 留着只会让 _sendGate 一直被占住，把广播方和心跳回包一起拖死。
            _connection.Close();
            throw new IOException(
                $"连接 {Id} 写入超过 {_sendTimeout.TotalSeconds:0.#}s 没有进展，已断开");
        }
        finally
        {
            linked?.Dispose();
            _sendGate.Release();
        }
    }

    /// <summary>单向推送，RequestId = 0，不等响应。</summary>
    public ValueTask NotifyAsync(int msgId, object message, CancellationToken ct = default)
    {
        var payload = _serializer.Serialize(msgId, message);
        return SendFrameAsync(new Frame(FrameFlags.Notify, msgId, 0, payload), ct);
    }

    /// <summary>向对端发起 RPC 并等待响应（服务端主动调用客户端 / 内部服务间调用同理）。</summary>
    /// <param name="expectedResponseMsgId">期待的响应 MsgId（由号表的 resp 推导）；传 0 则不校验。</param>
    public async ValueTask<TResp> CallAsync<TResp>(
        int msgId, object request, TimeSpan? timeout = null, CancellationToken ct = default,
        int expectedResponseMsgId = 0)
    {
        var payload = _serializer.Serialize(msgId, request);
        int requestId = _rpc.NextRequestId();
        var task = _rpc.Register(requestId, timeout ?? _defaultRpcTimeout, ct, expectedResponseMsgId);
        // 在飞计数必须在「登记之后、发出之前」加、在「拿到结果或失败」时减：
        // 减早了（发出前就减）会把最慢的那一段藏起来；减晚了（只在成功路径减）
        // 会让超时/断连的请求永远留在计数里，指标只增不减等于没用。
        ApexTelemetry.InFlightRpc.Add(1);
        try
        {
            try
            {
                await SendFrameAsync(
                    new Frame(FrameFlags.RpcRequest, msgId, requestId, payload), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _rpc.TryFail(requestId, ex);
                throw;
            }
            return (TResp)await task.ConfigureAwait(false);
        }
        finally
        {
            ApexTelemetry.InFlightRpc.Add(-1);
        }
    }

    /// <summary>处理 RpcRequest 时回包，RequestId 原样带回。</summary>
    public ValueTask ReplyAsync(int requestId, int msgId, object response, CancellationToken ct = default)
        => SendFrameAsync(BuildReply(requestId, msgId, response), ct);

    /// <summary>把回包编码成帧；去重层要缓存同一份字节。</summary>
    internal Frame BuildReply(int requestId, int msgId, object response)
        => new(FrameFlags.RpcResponse, msgId, requestId, _serializer.Serialize(msgId, response));

    internal static Frame BuildError(int requestId, int code, string message)
        => new(FrameFlags.RpcResponse | FrameFlags.Error, 0, requestId, new ErrorPayload(code, message).Encode());

    /// <summary>
    /// 回一个错误响应。<paramref name="code"/> 是稳定契约（<see cref="ErrorCodes"/>），
    /// <paramref name="message"/> 只给人看——调用方不要把内部异常文本传进来。
    /// </summary>
    public ValueTask ReplyErrorAsync(int requestId, int code, string message, CancellationToken ct = default)
        => SendFrameAsync(BuildError(requestId, code, message), ct);
}
