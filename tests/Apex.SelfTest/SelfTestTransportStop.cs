// 自测片段 —— 传输停止不能因为接入循环的失败而失败（[RTStop]）。
//
// 宿主只在传输停成功之后才置「输入已关」。接入循环的任何失败只要能从 StopAsync 冒出去，
// 每次停机重试就会再 await 同一个已失败的任务，永远走不到 Actor 的最终落库——
// 最近一个落库周期的改动全部丢掉，退出码还是 DrainTimeout。
//
// 两条路径：
//   ① 订阅方（AcceptError 的处理者）自己抛异常：样例宿主的订阅方是 Console.WriteLine，
//      stdout 管道一关它就抛 IOException；
//   ② 监听器已停、取消信号还没到时 Accept 抛 InvalidOperationException（TCP 与 WS 都有）。
using System.Net;
using System.Net.Sockets;
using Apex.Transport.Tcp;
using Apex.Transport.WebSocket;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task TransportStopAsync()
    {
        await SafeRaiseSwallowsSubscriberFailureAsync().ConfigureAwait(false);
        await TcpStopSurvivesFailingSubscriberAsync().ConfigureAwait(false);
        await WsStopSurvivesFailingSubscriberAsync().ConfigureAwait(false);
        await TcpStopSurvivesListenerRaceAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 订阅方抛异常不能逃回去——这是唯一能确定区分修复前后的点（.NET 10 上 Accept 在监听器停掉后
    /// 抛的是已兜住的 ObjectDisposedException，靠停机竞态造不出红）。修复前异常直接从事件触发里
    /// 冒出去，接入循环与 StopAsync 一起带塌；修复后逐个接住、计数、写一行 stderr。
    /// </summary>
    private static Task SafeRaiseSwallowsSubscriberFailureAsync()
    {
        long before = Apex.Transport.TransportEvents.SubscriberFailures;
        int delivered = 0;
        Action<Exception> handlers = _ => throw new IOException("订阅方自己抛了（stdout 管道关了）");
        handlers += _ => Interlocked.Increment(ref delivered);   // 前一个抛了，后一个仍要收到
        Exception? escaped = null;
        try { Apex.Transport.TransportEvents.Raise(handlers, new SocketException()); }
        catch (Exception ex) { escaped = ex; }
        Check("[RTStop] 订阅方抛异常不会从事件触发里逃出去", escaped is null, escaped?.GetType().Name ?? "ok");
        CheckEq("[RTStop] 一个订阅方抛异常不影响其它订阅方收到事件", Volatile.Read(ref delivered), 1);
        Check("[RTStop] 订阅方抛异常被计数（诊断可见）",
            Apex.Transport.TransportEvents.SubscriberFailures > before,
            "failures=" + Apex.Transport.TransportEvents.SubscriberFailures);

        Exception? nullHandlers = null;
        try { Apex.Transport.TransportEvents.Raise(null, new SocketException()); }
        catch (Exception ex) { nullHandlers = ex; }
        Check("[RTStop] 没有订阅方时触发是空操作", nullHandlers is null);
        return Task.CompletedTask;
    }

    /// <summary>TCP：订阅方一抛就让接入循环带着异常结束，StopAsync 随后每次都再抛一遍。</summary>
    private static async Task TcpStopSurvivesFailingSubscriberAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        transport.Attach(new NullSink());
        transport.AcceptError += _ => throw new IOException("订阅方自己抛了（stdout 管道关了）");
        await transport.StartAsync(CancellationToken.None).ConfigureAwait(false);

        // 让接入循环撞一次 Accept 失败：直接把监听器关掉，下一次 Accept 抛 SocketException/ObjectDisposed
        Exception? first = await StopFailureOrNullAsync(transport).ConfigureAwait(false);
        Exception? second = await StopFailureOrNullAsync(transport).ConfigureAwait(false);
        Check("[RTStop] TCP：订阅方抛异常时 StopAsync 仍然成功（第一次）", first is null,
            first?.GetType().Name ?? "ok");
        Check("[RTStop] TCP：订阅方抛异常时 StopAsync 重试也成功（第二次）", second is null,
            second?.GetType().Name ?? "ok");
    }

    /// <summary>WS：同上。</summary>
    private static async Task WsStopSurvivesFailingSubscriberAsync()
    {
        var transport = new WebSocketServerTransport(IPAddress.Loopback, 0);
        transport.Attach(new NullSink());
        transport.AcceptError += _ => throw new IOException("订阅方自己抛了（stdout 管道关了）");
        await transport.StartAsync(CancellationToken.None).ConfigureAwait(false);

        // 握手失败会走 AcceptError：发一个坏请求把订阅方触发一次
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, transport.BoundPort).ConfigureAwait(false);
            await client.GetStream().WriteAsync("GET /ws/ HTTP/1.1\r\n\r\n"u8.ToArray()).ConfigureAwait(false);
            await Task.Delay(150).ConfigureAwait(false);
        }

        Exception? first = await StopFailureOrNullAsync(transport).ConfigureAwait(false);
        Exception? second = await StopFailureOrNullAsync(transport).ConfigureAwait(false);
        Check("[RTStop] WS：订阅方抛异常时 StopAsync 仍然成功（第一次）", first is null,
            first?.GetType().Name ?? "ok");
        Check("[RTStop] WS：订阅方抛异常时 StopAsync 重试也成功（第二次）", second is null,
            second?.GetType().Name ?? "ok");
    }

    /// <summary>
    /// TCP：监听器在接入循环检查完取消、调用 Accept 之前被停掉——Accept 抛 InvalidOperationException。
    /// 以前只有 WS 兜了这一条，TCP 没有（next 默认 <c>--transport all</c>，两个都在）。
    /// </summary>
    private static async Task TcpStopSurvivesListenerRaceAsync()
    {
        int ok = 0, failed = 0;
        for (int i = 0; i < 30; i++)
        {
            var transport = new TcpServerTransport(IPAddress.Loopback, 0);
            transport.Attach(new NullSink());
            await transport.StartAsync(CancellationToken.None).ConfigureAwait(false);
            // 不等接入循环跑起来就停：把「刚过取消检查、还没 Accept」的窗口反复撞
            Exception? error = await StopFailureOrNullAsync(transport).ConfigureAwait(false);
            if (error is null) ok++; else failed++;
        }
        Check("[RTStop] TCP：启动后立刻停止 30 次，StopAsync 都不失败", failed == 0, $"成功 {ok} / 失败 {failed}");
    }

    private static async Task<Exception?> StopFailureOrNullAsync(Apex.Transport.ITransport transport)
    {
        try { await transport.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); return null; }
        catch (Exception ex) { return ex; }
    }

    private sealed class NullSink : Apex.Transport.ITransportSink
    {
        public void OnConnected(Apex.Transport.IConnection connection) { }
        public void OnDisconnected(Apex.Transport.IConnection connection) { }
        public void OnData(Apex.Transport.IConnection connection, ReadOnlyMemory<byte> data) { }
    }
}
