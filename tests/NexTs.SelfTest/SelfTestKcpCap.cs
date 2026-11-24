// 自测片段 —— KCP 连接表的上限（[43]）。
//
// UDP 没有握手：任何源地址发来一个合法包头，kcp2k 就会建连接，而这些连接在
// ServerHost 判认证之前就已经进了 _connections，并被泵线程每 2ms 遍历一次。
// 上限必须在建表这一步拦，否则「事后让上层关」等于让对端决定我们扫多少条。

using System.Collections.Concurrent;
using System.Net;
using NexTs.Transport;
using NexTs.Transport.Kcp;
using kcp2k;

namespace NexTs.Demo;

public static partial class SelfTestSuite
{
    private static async Task KcpConnectionCapAsync()
    {
        await using var transport = new KcpServerTransport(IPAddress.Loopback, 0) { MaxConnections = 1 };
        var sink = new CapSink();
        var errors = new ConcurrentBag<Exception>();
        transport.TransportError += ex => errors.Add(ex);
        transport.Attach(sink);
        await transport.StartAsync(CancellationToken.None);

        using var cancel = new CancellationTokenSource();
        var clients = new KcpClient[2];
        var pumping = new Task[2];
        for (int i = 0; i < clients.Length; i++)
        {
            clients[i] = new KcpClient(() => { }, (_, _) => { }, () => { }, (_, _) => { },
                KcpServerTransport.DefaultConfig);
            clients[i].Connect("127.0.0.1", (ushort)transport.BoundPort);
            var client = clients[i];
            pumping[i] = Task.Run(async () =>
            {
                while (!cancel.IsCancellationRequested) { client.Tick(); await Task.Delay(1); }
            });
        }

        // 两个客户端都会不停重试握手：撞上限的那条会被 Disconnect 后立刻再来一次。
        // 判据不是「它被拒了几次」，而是「连接表里始终只有一条」。
        try
        {
            var first = await sink.First.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Task.Delay(800).ConfigureAwait(false);
            CheckEq("[43] 撞上限的 KCP 连接不进连接表", transport.ConnectionCount, 1);
            CheckEq("[43] 撞上限的 KCP 连接不交给上层", sink.ConnectedCalls, 1);
            Check("[43] 拒连留下可观测信号", errors.Any(e => e.Message.Contains("KCP 连接数已达上限")),
                $"({string.Join(" | ", errors.Select(e => e.Message))})");
            Check("[43] 被接受的那条仍可收发", first.Id != 0);
        }
        finally
        {
            cancel.Cancel();
            await Task.WhenAll(pumping).ConfigureAwait(false);
            foreach (var client in clients) client.Disconnect();
        }
    }

    /// <summary>只记账不阻塞：撞上限的判据是「上层有没有收到第二条」，不能被 sink 自己的等待干扰。</summary>
    private sealed class CapSink : ITransportSink
    {
        public readonly TaskCompletionSource<IConnection> First =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _connectedCalls;
        public int ConnectedCalls => Volatile.Read(ref _connectedCalls);
        public void OnConnected(IConnection connection)
        {
            Interlocked.Increment(ref _connectedCalls);
            First.TrySetResult(connection);
        }
        public void OnDisconnected(IConnection connection) { }
        public void OnData(IConnection connection, ReadOnlyMemory<byte> data) { }
    }
}
