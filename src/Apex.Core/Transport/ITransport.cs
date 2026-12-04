
namespace Apex.Transport;

/// <summary>一条已建立的连接。SendAsync 的 data 必须在返回前用完（实现方会同步拷贝）。</summary>
public interface IConnection
{
    long Id { get; }

    /// <summary>
    /// 这条连接能整条承载的最大帧字节数（含帧头）。字节流传输没有单帧上限，返回 <see cref="int.MaxValue"/>；
    /// 数据报传输返回它的可靠消息上限（如 kcp2k 的 <c>reliableMax</c>，远小于 1 MB 的默认帧上限）。
    /// <para>
    /// 会话按「<c>ServerOptions.MaxFrameSize</c> 与它取小者」在写入侧拒发。不取小者的后果：
    /// 一条 500 KB 的帧在 KCP 上会被传输层拒掉，错误里既没有 msgId 也没有两个数字，
    /// 排查时只能看到「推了一条消息，对端没收到」。
    /// </para>
    /// </summary>
    int MaxFrameSize { get; }

    /// <summary>
    /// 对端是否按「一条传输消息 = 一帧」来解（KCP、WebSocket 为 true；TCP 字节流为 false）。
    /// <para>
    /// 为 true 时发送方不能把多帧拼进一次 <see cref="SendAsync"/>：字节流靠组帧器切分，拼多少帧都切得开；
    /// 消息型传输的客户端（Unity 的 KCP、WebGL 的 WebSocket）把整条消息当一帧解，
    /// 拼进去的第二帧起全部变成「长度不符」被丢掉——服务端看来发送成功，玩家那边推送凭空少了。
    /// </para>
    /// </summary>
    bool PreservesMessageBoundaries => false;

    /// <summary>
    /// 这条连接的写失败计数（各传输统一到这一个口径）。未实现统一计数的连接返回 null，
    /// 让读者看得见「这条传输不报账」，而不是把「没记」当成「零失败」。
    /// <para>
    /// 三套传输写失败时的行为本来就不同，契约只统一**记账口径**，不统一失败语义：
    /// TCP 与 WebSocket 把异常吞掉（<see cref="SendAsync"/> 返回成功），KCP 把失败交给
    /// 返回的任务（调用方能看到异常）。两者都必须调 <see cref="WriteFailureCounter.Record"/>，
    /// 否则「多少帧没送出去」在三套传输上又是三个答案。
    /// </para>
    /// <para>
    /// 计入的是「确定没送到」的写：连接已关闭而跳过（最常见——慢消费者被踢之后才排到的回包）、
    /// 写抛异常、发送队列满或超传输上限被拒收。它不表示需要重试，也不改变任何现有成员的行为。
    /// </para>
    /// </summary>
    WriteFailureCounter? WriteFailures => null;

    ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
    void Close();
}

/// <summary>
/// 传输层回调。OnData 传出的内存由传输层复用，实现方必须「同步消费完」（FrameAssembler 会拷贝）。
/// 换 WS / KCP / UDP 时只需另写一个 ITransport，上层零改动。
/// </summary>
public interface ITransportSink
{
    void OnConnected(IConnection connection);
    void OnDisconnected(IConnection connection);
    void OnData(IConnection connection, ReadOnlyMemory<byte> data);
}

public interface ITransport : IAsyncDisposable
{
    void Attach(ITransportSink sink);
    Task StartAsync(CancellationToken ct);
    Task StopAsync();
}
