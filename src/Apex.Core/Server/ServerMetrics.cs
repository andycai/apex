using System.Threading;

namespace Apex.Server;

/// <summary>
/// 服务端的计数快照：某一刻的连接数与各类拒绝的累计次数。
/// <para>
/// 为什么要有它：连接数、名额拒绝、429、慢消费者过去只活在 <see cref="ServerHost.Notice"/> 的日志行里。
/// 出事时要 grep，而且 grep 出来的和「现在」不是同一个时刻；多实例时还要跨机器对数。
/// 这里给一个可以随时读、可以贴进告警的时刻切片。
/// </para>
/// <para>
/// 只读：能读不能改。写计数只发生在服务端自己的代码路径里——指标不是控制面，
/// 谁都能改的计数器等于没有计数器。
/// </para>
/// </summary>
/// <param name="Connections">此刻活着的连接数（含未认证）。</param>
/// <param name="Accepted">累计接入的连接数；减去当前连接数就是累计断开数。</param>
/// <param name="RejectedOverflow">因 <see cref="ServerOptions.MaxConnections"/> 用满而拒掉的连接。</param>
/// <param name="RejectedUnauthenticated">因未认证名额用满而拒掉的连接（扫描器、半开 TCP 的典型症状）。</param>
/// <param name="RateLimited">发给客户端的 429 次数（令牌桶 + handler 抛出的限速都算）。</param>
/// <param name="SlowConsumerDropped">因入站队列帧数/字节超限被判为慢消费者并断开的次数。</param>
public sealed record ServerCounters(
    int Connections,
    long Accepted,
    long RejectedOverflow,
    long RejectedUnauthenticated,
    long RateLimited,
    long SlowConsumerDropped,
    long Frames = 0,
    long AllocatedBytes = 0,
    /// <summary>被节点级在途上限（<see cref="ServerOptions.MaxConcurrentHandlers"/>）挡回去的请求数。</summary>
    long Shed = 0,
    /// <summary>被协议版本闸挡回去的请求数（426）。</summary>
    long ProtocolRejected = 0,
    /// <summary>成功转给 owner 节点的请求数（本节点不负责该玩家）。</summary>
    long Forwarded = 0,
    /// <summary>转发失败的请求数；与 <see cref="Forwarded"/> 对照才知道转发链路是否可用。</summary>
    long ForwardFailed = 0,
    /// <summary>跨服通道此刻已认证的连接数；没有跨服通道时恒为 0。</summary>
    int MeshLinks = 0,
    /// <summary>累计关闭的跨服连接数（含没有订阅者时的关闭）。</summary>
    long MeshCloses = 0,
    /// <summary>
    /// 累计被拒的跨服入站帧（验签失败 + 拆帧失败）。<b>安全信号</b>：正常恒为 0，
    /// 非零意味着有人能往这条链路写字节，或两端密钥已经不一致。
    /// </summary>
    long MeshFrameRejects = 0,
    /// <summary>订阅跨服关闭事件的处理器自己抛出的异常数（非零说明日志链路有 bug）。</summary>
    long MeshCloseFaults = 0,
    long MeshConnectionRejects = 0,
    /// <summary>
    /// 宿主到底装没装跨服观测源。
    /// <para>
    /// 为什么要这个位：光看上面四个数分不出「没装通道」与「装了、对端还没连上来」——
    /// 两种情况都是四个 0，而它们的处置完全相反（前者正常，后者说明对端挂了）。
    /// </para>
    /// </summary>
    bool MeshAttached = false)
{
    /// <summary>全零快照，给「还没启动」或测试用。</summary>
    public static ServerCounters Empty { get; } = new(0, 0, 0, 0, 0, 0);

    /// <summary>
    /// 每帧分配多少字节（进程内累计分配 / 已处理帧数）。为 0 时表示还没有帧。
    /// 这是**整个服务进程**的分配，不是「每帧常量」的同义词：里面混着 GC、日志与其它路径。
    /// </summary>
    public double BytesPerFrame => Frames == 0 ? 0 : (double)AllocatedBytes / Frames;
}

/// <summary>
/// 计数器本体：<see cref="ServerHost"/> 内部改，外部只通过 <see cref="Snapshot"/> 读。
/// 全部用 <see cref="Interlocked"/>：这些路径都在不同线程上跑，普通 ++ 在连接风暴里会丢数。
/// </summary>
internal sealed class ServerMetrics
{
    private int _connections;
    private long _accepted;
    private long _rejectedOverflow;
    private long _rejectedUnauthenticated;
    private long _rateLimited;
    private long _shed;
    private long _protocolRejected;
    private long _forwarded;
    private long _forwardFailed;
    private long _slowConsumerDropped;
    private long _frames;

    /// <summary>
    /// 原子地占一个连接名额：+1 之后仍在上限内才算接入，否则回滚也不留占用。
    /// 先读 Count 再判断会有窗口——多条连接可以同时看到「还有空位」。
    /// </summary>
    public bool TryOpen(int maxConnections)
    {
        if (Interlocked.Increment(ref _connections) <= maxConnections)
        {
            Interlocked.Increment(ref _accepted);
            return true;
        }

        Interlocked.Decrement(ref _connections);
        return false;
    }

    public void ConnectionClosed() => Interlocked.Decrement(ref _connections);

    public void RejectedOverflow() => Interlocked.Increment(ref _rejectedOverflow);

    public void RejectedUnauthenticated() => Interlocked.Increment(ref _rejectedUnauthenticated);

    public void RateLimited() => Interlocked.Increment(ref _rateLimited);

    /// <summary>
    /// 记一次「在途已满，直接回 503」。
    /// 和 <see cref="RateLimited"/> 分开：429 是「你太快」，503 是「我这边满了」，
    /// 前者该退避重试，后者该换节点或等扩容——合在一起就分不清该调谁了。
    /// </summary>
    public void Shed() => Interlocked.Increment(ref _shed);

    /// <summary>
    /// 记一次「客户端的协议版本理解不了这条消息」（426）。
    /// 独立计数而不是并进 429/400：这个数字只在灰度窗口里非零，
    /// 一旦它长期在涨，说明有一批客户端停在老版本——持续在涨的 400 里根本看不出这件事。
    /// </summary>
    public void ProtocolRejected() => Interlocked.Increment(ref _protocolRejected);

    /// <summary>成功转给 owner 节点的请求数。与 <see cref="ForwardFailed"/> 一起看才有意义：只有失败数没有成功数，
    /// 分不清「没配转发」和「配了但全失败」。</summary>
    public void Forwarded() => Interlocked.Increment(ref _forwarded);

    public void ForwardFailed() => Interlocked.Increment(ref _forwardFailed);

    public void SlowConsumerDropped() => Interlocked.Increment(ref _slowConsumerDropped);

    /// <summary>每处理一帧加一。分配归因的分母，没有它就只能看总量猜。</summary>
    public void Frame() => Interlocked.Increment(ref _frames);

    public ServerCounters Snapshot() => new(
        Volatile.Read(ref _connections),
        Interlocked.Read(ref _accepted),
        Interlocked.Read(ref _rejectedOverflow),
        Interlocked.Read(ref _rejectedUnauthenticated),
        Interlocked.Read(ref _rateLimited),
        Interlocked.Read(ref _slowConsumerDropped),
        Interlocked.Read(ref _frames),
        // 累计分配（含已经回收的垃圾）：栈上/池上的复用不改这个数字，所以它能看清「每帧造了多少垃圾」。
        // precise: true 是精确的托管分配计数，代价远小于一次 GC，但也不适合每帧调——只在快照时读。
        GC.GetTotalAllocatedBytes(precise: true),
        Interlocked.Read(ref _shed),
        Interlocked.Read(ref _protocolRejected),
        Interlocked.Read(ref _forwarded),
        Interlocked.Read(ref _forwardFailed));
}
