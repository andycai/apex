namespace Apex.Transport;

/// <summary>
/// 一个传输（TCP / WebSocket / KCP）的写失败计数。
/// <para>
/// 存在的理由：写失败落在三套传输里是三种口径——TCP 与 WebSocket 把
/// <c>ObjectDisposedException</c> / <c>IOException</c> / <c>SocketException</c> 吞掉，KCP 则把
/// <see cref="IConnection.SendAsync"/> 返回成失败任务交给调用方。两者都「对」，但线上问
/// 「有多少帧没送出去」时，TCP 与 WS 的答案是零（什么都没记），只有 KCP 有痕迹。
/// 这个计数器把三种口径统一成一句话：<b>没送到对端的写，几次、共多少字节</b>。
/// </para>
/// <para>
/// 语义边界（如实写清，免得被当成投递保证）：
/// 计数发生在「确定没送到」的时刻——连接已关闭而跳过的写（最常见：慢消费者被踢之后才排到的回包）、
/// 写抛异常、KCP 发送队列满或超上限而拒收。它<b>不</b>说明字节数对不对，也不承诺是否重试：
/// 本类只计数，不重试、不缓冲，重试与否仍是调用方的语义。
/// </para>
/// 全部计数走 <see cref="Interlocked"/>：写在各自的写线程上，读可能来自探针或自测。
/// </summary>
public sealed class WriteFailureCounter
{
    public WriteFailureCounter(string transport) => Transport = transport;

    /// <summary>传输名（<c>tcp</c> / <c>ws</c> / <c>kcp</c>），日志里要能分清是谁的账。</summary>
    public string Transport { get; }

    private long _count;
    private long _bytes;

    /// <summary>没送出去的写次数。</summary>
    public long Count => Interlocked.Read(ref _count);

    /// <summary>没送出去的写累计字节数（不含帧头之外的额外开销）。</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>记一次没送出去的写。<paramref name="bytes"/> 是这帧的字节数。</summary>
    public void Record(int bytes)
    {
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _bytes, bytes);
    }

    public override string ToString() => $"{Transport}: 写失败 {Count} 次 / {Bytes} 字节";
}
