using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using NexTs.Transport;
using NexTs.Transport.Kcp;
using kcp2k;

namespace NexTs.Demo;

internal static partial class Program
{
    private static async Task KcpLifecycleAsync()
    {
        var budgetProbe = new KcpBudgetServer();
        bool receiveEscaped = false;
        try { budgetProbe.TickIncoming(); } catch (InvalidOperationException) { receiveEscaped = true; }
        Check("[32] 单次泵接收与未认证分配有界", !receiveEscaped && budgetProbe.Reads == 256 && budgetProbe.Created == 16);
        await using var transport = new KcpServerTransport(IPAddress.Loopback, 0);
        var sink = new KcpProbeSink();
        transport.Attach(sink);
        await transport.StartAsync(CancellationToken.None);
        // 读取真正套接字的端点，避免 macOS 未配置 127.0.0.2 的假红。
        var serverField = typeof(KcpServerTransport).GetField("_server",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var underlying = (KcpServer)serverField.GetValue(transport)!;
        CheckEq("[32] KCP 尊重指定监听地址", ((IPEndPoint)underlying.LocalEndPoint).Address, IPAddress.Loopback);

        var received = new ConcurrentDictionary<int, byte>();
        var client = new KcpClient(() => { }, (data, _) => received.TryAdd(BitConverter.ToInt32(data), 0),
            () => { }, (_, _) => { }, KcpServerTransport.DefaultConfig);
        client.Connect("127.0.0.1", (ushort)transport.BoundPort);
        using var cancel = new CancellationTokenSource();
        var pumping = Task.Run(async () =>
        {
            while (!cancel.IsCancellationRequested) { client.Tick(); await Task.Delay(1); }
        });
        var connection = await sink.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // OnConnected is deliberately held on the pump thread. Send must queue instead of touching KCP here.
        var held = connection.SendAsync(BitConverter.GetBytes(-1), CancellationToken.None).AsTask();
        await Task.Delay(30);
        Check("[32] 发送等待泵线程消费", !held.IsCompleted);
        var queued = Enumerable.Range(0, 1023).Select(_ => connection.SendAsync(BitConverter.GetBytes(-1), CancellationToken.None).AsTask()).ToArray();
        Exception? overflow = null;
        try { await connection.SendAsync(new byte[4], CancellationToken.None); } catch (Exception ex) { overflow = ex; }
        Check("[32] 发送命令队列满时明确失败", overflow is IOException);
        sink.Release.Set();
        await Task.WhenAll(queued.Append(held)).WaitAsync(TimeSpan.FromSeconds(5));
        // Let the deliberately saturated probe backlog be acknowledged before the throughput check.
        await Task.Delay(500);
        var sends = Enumerable.Range(0, 200).Select(i => Task.Run(async () =>
            await connection.SendAsync(BitConverter.GetBytes(i), CancellationToken.None))).ToArray();
        await Task.WhenAll(sends).WaitAsync(TimeSpan.FromSeconds(5));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (received.Count != 201 && DateTime.UtcNow < deadline) await Task.Delay(5);
        CheckEq("[32] 并发发送可靠到达且不污染", received.Count, 201);
        connection.Close();
        await Task.WhenAll(transport.StopAsync(), transport.StopAsync()).WaitAsync(TimeSpan.FromSeconds(5));
        CheckEq("[32] 并发停止归还连接", transport.ConnectionCount, 0);
        cancel.Cancel(); await pumping; client.Disconnect();
        Exception? closed = null;
        try { await connection.SendAsync(new byte[4], CancellationToken.None); } catch (Exception ex) { closed = ex; }
        Check("[32] 已关闭发送明确失败", closed is not null);

        await using var stopping = new KcpServerTransport(IPAddress.Loopback, 0);
        var stopSink = new KcpProbeSink();
        stopping.Attach(stopSink); await stopping.StartAsync(CancellationToken.None);
        var stopClient = new KcpClient(() => { }, (_, _) => { }, () => { }, (_, _) => { }, KcpServerTransport.DefaultConfig);
        stopClient.Connect("127.0.0.1", (ushort)stopping.BoundPort);
        using var stopClientCancel = new CancellationTokenSource();
        var stopClientPump = Task.Run(async () => { while (!stopClientCancel.IsCancellationRequested) { stopClient.Tick(); await Task.Delay(1); } });
        var stoppingConnection = await stopSink.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = stoppingConnection.SendAsync(new byte[4], CancellationToken.None).AsTask();
        var stopped = stopping.StopAsync();
        await Task.Delay(30);
        Check("[32] 停止等待泵退出而不并发拆除", !stopped.IsCompleted);
        stopSink.Release.Set();
        await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        Exception? pendingFailure = null;
        try { await pending; } catch (Exception ex) { pendingFailure = ex; }
        Check("[32] 停止使未消费发送失败", pendingFailure is IOException);
        stopClientCancel.Cancel(); await stopClientPump; stopClient.Disconnect();
    }

    private sealed class KcpBudgetServer : KcpServer
    {
        public int Reads, Created;
        public KcpBudgetServer() : base(_ => { }, (_, _, _) => { }, _ => { }, (_, _, _) => { }, KcpServerTransport.DefaultConfig) { }
        protected override bool RawReceiveFrom(out ArraySegment<byte> segment, out int connectionId)
        {
            if (++Reads > 300) throw new InvalidOperationException("receive budget exceeded");
            segment = new ArraySegment<byte>(Array.Empty<byte>()); connectionId = Reads;
            return true;
        }
        protected override KcpServerConnection CreateConnection(int connectionId)
        { Created++; return base.CreateConnection(connectionId); }
    }

    private sealed class KcpProbeSink : ITransportSink
    {
        public readonly TaskCompletionSource<IConnection> Connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Release = new();
        public void OnConnected(IConnection connection)
        {
            Connected.TrySetResult(connection);
            if (!Release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("probe release timeout");
        }
        public void OnDisconnected(IConnection connection) { }
        public void OnData(IConnection connection, ReadOnlyMemory<byte> data) { }
    }
}
