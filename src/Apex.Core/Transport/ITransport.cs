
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
