using System;
using System.Threading;
using System.Threading.Tasks;

namespace NexTs.Transport;

/// <summary>一条已建立的连接。SendAsync 的 data 必须在返回前用完（实现方会同步拷贝）。</summary>
public interface IConnection
{
    long Id { get; }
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
