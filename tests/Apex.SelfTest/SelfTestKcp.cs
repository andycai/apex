using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Apex.Transport;
using Apex.Transport.Kcp;
using kcp2k;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task KcpLifecycleAsync()
    {
        foreach (bool disposeFirst in new[] { false, true })
        {
            await using var terminal = new KcpServerTransport(IPAddress.Loopback, 0);
            if (disposeFirst) await terminal.DisposeAsync(); else await terminal.StopAsync();
            Exception? restarted = null;
            try { await terminal.StartAsync(CancellationToken.None); }
            catch (Exception ex) { restarted = ex; }
            Check($"[32] {(disposeFirst ? "释放" : "停止")}未启动实例后拒绝启动且不绑定端口",
                restarted is InvalidOperationException && terminal.BoundPort == 0);
        }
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
        int probeReceived = 0;
        var client = new KcpClient(() => { }, (data, _) =>
            {
                int value = BitConverter.ToInt32(data);
                received.TryAdd(value, 0);
                if (value == -1) Interlocked.Increment(ref probeReceived);
            },
            () => { }, (_, _) => { }, KcpServerTransport.DefaultConfig);
        client.Connect("127.0.0.1", (ushort)transport.BoundPort);
        using var cancel = new CancellationTokenSource();
        var pumping = Task.Run(async () =>
        {
            while (!cancel.IsCancellationRequested) { client.Tick(); await Task.Delay(1); }
        });
        var connection = await sink.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // OnConnected is deliberately held on the pump thread. Send must queue instead of touching KCP here.
        // Freeze client ACKs during saturation so the per-peer budget is exercised deterministically.
        cancel.Cancel(); await pumping;
        var firstPayload = new byte[1200];
        BitConverter.GetBytes(-1).CopyTo(firstPayload, 0);
        var held = connection.SendAsync(firstPayload, CancellationToken.None).AsTask();
        await Task.Delay(30);
        Check("[32] 发送等待泵线程消费", !held.IsCompleted);
        var queued = Enumerable.Range(0, 1023).Select(_ => connection.SendAsync(BitConverter.GetBytes(-1), CancellationToken.None).AsTask()).ToArray();
        Exception? overflow = null;
        try { await connection.SendAsync(new byte[4], CancellationToken.None); } catch (Exception ex) { overflow = ex; }
        Check("[32] 发送命令队列满时明确失败", overflow is IOException);
        sink.Release.Set();
        var saturated = queued.Append(held).ToArray();
        try { await Task.WhenAll(saturated).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (IOException) { /* The bounded KCP backlog must reject excess commands explicitly. */ }
        int accepted = saturated.Count(task => task.IsCompletedSuccessfully);
        int rejected = saturated.Count(task => task.IsFaulted && task.Exception!.InnerExceptions.Count == 1
            && task.Exception.InnerException is IOException { Message: "KCP 对端发送积压超过分片预算" });
        Check("[32] 饱和发送全部终结且只允许明确的分片预算拒绝",
            held.IsCompletedSuccessfully && accepted > 0 && rejected > 0 && accepted + rejected == saturated.Length);
        using var backlogCancel = new CancellationTokenSource();
        pumping = Task.Run(async () =>
        {
            while (!backlogCancel.IsCancellationRequested) { client.Tick(); await Task.Delay(1); }
        });
        // Let every accepted probe message reach the peer before the throughput check.
        var backlogDeadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref probeReceived) != accepted && DateTime.UtcNow < backlogDeadline) await Task.Delay(5);
        CheckEq("[32] 饱和阶段已接受消息全部到达", Volatile.Read(ref probeReceived), accepted);
        // A received message precedes its ACK arriving back at the server by another pump tick.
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
        backlogCancel.Cancel(); await pumping; client.Disconnect();
        Exception? closed = null;
        try { await connection.SendAsync(new byte[4], CancellationToken.None); } catch (Exception ex) { closed = ex; }
        Check("[32] 已关闭发送明确失败", closed is not null);

        await using var stopping = new KcpServerTransport(IPAddress.Loopback, 0);
        var stopSink = new KcpProbeSink { ThrowOnDisconnected = true };
        int reported = 0;
        stopping.TransportError += _ => throw new IOException("injected error subscriber failure");
        stopping.TransportError += _ => Interlocked.Increment(ref reported);
        stopping.Attach(stopSink); await stopping.StartAsync(CancellationToken.None);
        var stopClient = new KcpClient(() => { }, (_, _) => { }, () => { }, (_, _) => { }, KcpServerTransport.DefaultConfig);
        stopClient.Connect("127.0.0.1", (ushort)stopping.BoundPort);
        using var stopClientCancel = new CancellationTokenSource();
        var stopClientPump = Task.Run(async () => { while (!stopClientCancel.IsCancellationRequested) { stopClient.Tick(); await Task.Delay(1); } });
        var stoppingConnection = await stopSink.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // 先记下端口：停止之后要拿它证明套接字真的释放了。
        int stoppingPort = stopping.BoundPort;
        var pending = stoppingConnection.SendAsync(new byte[4], CancellationToken.None).AsTask();
        var stopped = stopping.StopAsync();
        await Task.Delay(30);
        Check("[32] 停止等待泵退出而不并发拆除", !stopped.IsCompleted);
        stopSink.Release.Set();
        Exception? stopFailure = null;
        try { await stopped.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception ex) { stopFailure = ex; }
        Check("[32] 断开回调与错误订阅抛错不打断停止清理", stopFailure is null && reported == 1
            && stopping.ConnectionCount == 0);
        Exception? pendingFailure = null;
        try { await pending.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception ex) { pendingFailure = ex; }
        Check("[32] 停止使未消费发送失败", pendingFailure is IOException);

        // 泵线程是局部变量，外部 Join 不到；能观测的等价事实是「UDP 端口已经还给系统」——
        // 套接字不在泵线程里关掉，这里就绑不上。它同时证明停止是终结态，不是「停一半」。
        await using (var rebound = new KcpServerTransport(IPAddress.Loopback, stoppingPort))
        {
            Exception? reboundFailure = null;
            try { await rebound.StartAsync(CancellationToken.None); }
            catch (Exception ex) { reboundFailure = ex; }
            Check("[32] 停止后 UDP 端口已释放", reboundFailure is null && rebound.BoundPort == stoppingPort);
        }
        stopClientCancel.Cancel(); await stopClientPump; stopClient.Disconnect();
    }

    private static async Task KcpPumpAsync()
    {
        // 预算 0 不会丢消息，它会让发送队列永远不动——必须在启动时就拒，而不是等业务发现「发送不返回」。
        await using var zeroBudget = new KcpServerTransport(IPAddress.Loopback, 0) { SendBudgetPerTick = 0 };
        Exception? zeroBudgetError = null;
        try { await zeroBudget.StartAsync(CancellationToken.None); } catch (Exception ex) { zeroBudgetError = ex; }
        Check("[110] 预算 0 在启动时被拒，而不是让发送队列静默停摆", zeroBudgetError is ArgumentOutOfRangeException);

        await using var negativeInterval = new KcpServerTransport(IPAddress.Loopback, 0) { PumpIntervalMs = -1 };
        Exception? negativeIntervalError = null;
        try { await negativeInterval.StartAsync(CancellationToken.None); } catch (Exception ex) { negativeIntervalError = ex; }
        Check("[110] 负的泵间隔在启动时被拒", negativeIntervalError is ArgumentOutOfRangeException);

        // 预算 1 = 每个 tick 只发一条。慢是允许的，丢和乱序不是。
        await using var transport = new KcpServerTransport(IPAddress.Loopback, 0)
        {
            SendBudgetPerTick = 1,
            PumpIntervalMs = 1,
        };
        var sink = new KcpProbeSink();
        transport.Attach(sink);
        await transport.StartAsync(CancellationToken.None);
        var order = new ConcurrentQueue<int>();
        var client = new KcpClient(() => { },
            (data, _) => order.Enqueue(BitConverter.ToInt32(data)),
            () => { }, (_, _) => { }, KcpServerTransport.DefaultConfig);
        client.Connect("127.0.0.1", (ushort)transport.BoundPort);
        using var cancel = new CancellationTokenSource();
        var pumping = Task.Run(async () =>
        {
            while (!cancel.IsCancellationRequested) { client.Tick(); await Task.Delay(1); }
        });
        sink.Release.Set();
        var connection = await sink.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 8; i++) await connection.SendAsync(BitConverter.GetBytes(i), CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (order.Count < 8 && DateTime.UtcNow < deadline) await Task.Delay(5);
        Check("[110] 预算 1 时投放顺序与完整性不变", order.SequenceEqual(Enumerable.Range(0, 8)));
        cancel.Cancel(); await pumping;
        client.Disconnect();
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
        public bool ThrowOnDisconnected;
        public void OnConnected(IConnection connection)
        {
            Connected.TrySetResult(connection);
            if (!Release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("probe release timeout");
        }
        public void OnDisconnected(IConnection connection)
        { if (ThrowOnDisconnected) throw new IOException("injected sink disconnect failure"); }
        public void OnData(IConnection connection, ReadOnlyMemory<byte> data) { }
    }
}
