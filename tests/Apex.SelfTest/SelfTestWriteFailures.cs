// 自测片段 —— 三套传输的写失败统一计数（[S0-5]）。
//
// 过去 TCP/WS 把写失败静默吞掉（`catch (...) { }`），KCP 把它交回调用方：同样一句
// 「多少帧没送出去」，三套传输给出三个答案，其中两个永远是零。这里锁的是账本口径一致：
// 不管传输怎么处置失败（吞 / 抛），都必须记在同一本账上，并且带上字节数。
using System.Net;
using Apex.Transport;
using Apex.Transport.Composite;
using Apex.Transport.Kcp;
using Apex.Transport.Tcp;
using Apex.Transport.WebSocket;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>
    /// 真传输 + 真客户端：连上之后先把服务端那条连接关掉，再写一帧。
    /// 这一帧对端确定收不到（最常见的就是慢消费者被踢之后才排到的回包），必须计数。
    /// </summary>
    private static async Task WriteFailuresAreCountedAsync()
    {
        foreach (var kind in new[] { FrameTransport.Tcp, FrameTransport.Ws, FrameTransport.Kcp })
        {
            ITransport transport;
            WriteFailureCounter counter;
            Func<int> port;
            switch (kind)
            {
                case FrameTransport.Ws:
                    var ws = new WebSocketServerTransport(IPAddress.Loopback, 0);
                    transport = ws; counter = ws.WriteFailures; port = () => ws.BoundPort;
                    break;
                case FrameTransport.Kcp:
                    var kcp = new KcpServerTransport(IPAddress.Loopback, 0);
                    transport = kcp; counter = kcp.WriteFailures; port = () => kcp.BoundPort;
                    break;
                default:
                    var tcp = new TcpServerTransport(IPAddress.Loopback, 0);
                    transport = tcp; counter = tcp.WriteFailures; port = () => tcp.BoundPort;
                    break;
            }

            var sink = new CaptureSink();
            transport.Attach(sink);
            await transport.StartAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                long countBefore = counter.Count;
                long bytesBefore = counter.Bytes;
                // 端口要等 StartAsync 之后才有效（传 0 由系统分配）。
                using var client = FrameClient.For(port(), kind);
                var connection = await sink.First.Task.WaitAsync(TimeSpan.FromSeconds(10))
                    .ConfigureAwait(false);

                connection.Close();
                await Task.Delay(50).ConfigureAwait(false); // 让 Close 在传输层落地

                const int payload = 123;
                try
                {
                    await connection.SendAsync(new byte[payload], CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception) { } // KCP 会把失败交回调用方；这里只验记账，不验异常语义

                Check($"[S0-5] {kind} 关闭连接上的写进了同一本账", counter.Count > countBefore,
                    $"({counter})");
                Check($"[S0-5] {kind} 记账带上字节数（{payload} 字节这一帧）",
                    counter.Bytes - bytesBefore >= payload, $"({counter})");
            }
            finally
            {
                await transport.StopAsync().ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>只要第一条连接；数据回调不关心。</summary>
    private sealed class CaptureSink : ITransportSink
    {
        public TaskCompletionSource<IConnection> First { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnConnected(IConnection connection) => First.TrySetResult(connection);
        public void OnDisconnected(IConnection connection) { }
        public void OnData(IConnection connection, ReadOnlyMemory<byte> data) { }
    }
}
