using System.Threading;

namespace NexTs.Server;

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
    long SlowConsumerDropped)
{
    /// <summary>全零快照，给「还没启动」或测试用。</summary>
    public static ServerCounters Empty { get; } = new(0, 0, 0, 0, 0, 0);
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
    private long _slowConsumerDropped;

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

    public void SlowConsumerDropped() => Interlocked.Increment(ref _slowConsumerDropped);

    public ServerCounters Snapshot() => new(
        Volatile.Read(ref _connections),
        Interlocked.Read(ref _accepted),
        Interlocked.Read(ref _rejectedOverflow),
        Interlocked.Read(ref _rejectedUnauthenticated),
        Interlocked.Read(ref _rateLimited),
        Interlocked.Read(ref _slowConsumerDropped));
}
