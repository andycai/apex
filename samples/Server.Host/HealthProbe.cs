// 运营面：只读探针与周期统计。
// 放在宿主而不是库里：开不开一个 HTTP 端口、日志打到哪，是部署的时候才做的选择，
// 库只负责把数字准备好（ServerHost.Snapshot）。

using System.Net;
using System.Text;
using System.Threading;

namespace NexTs.Server;

/// <summary>
/// `/healthz`：给运维、负载均衡与告警用的只读计数快照。
/// 只回一行 JSON，不含时间戳（时钟属于调用方），不含任何可写操作。
/// 端口冲突不阻断服务：探针坏了不该让游戏服起不来，打一行日志继续跑。
/// </summary>
internal static class HealthProbe
{
    public static IDisposable Start(ServerHost host, int gamePort, Action<string> log)
    {
        int port = EnvPort("HEALTHZ_PORT", 18080);
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            log($"[healthz] 端口 {port} 起不来（{ex.Message}），只留周期日志；换端口用 HEALTHZ_PORT");
            return new Noop();
        }

        log($"[healthz] http://127.0.0.1:{port}/healthz");
        var cts = new CancellationTokenSource();
        var loop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (cts.IsCancellationRequested)
                {
                    break; // 停止时 listener.Stop() 会让挂着的 GetContext 抛异常，这是收尾而不是故障
                }
                catch (HttpListenerException)
                {
                    continue;
                }

                bool found = ctx.Request.Url?.AbsolutePath == "/healthz";
                // 摘流中必须在响应上看得见：负载均衡看的是状态码，人看的是 draining 字段。
                // 只给 200 + 一个字段等于没通知——大多数探针不解析 body。
                bool draining = host.IsDraining;
                var body = found ? Json(host.Snapshot(), gamePort, draining) : "{\"error\":\"not found\"}";
                var bytes = Encoding.UTF8.GetBytes(body);
                try
                {
                    ctx.Response.StatusCode = found ? StatusFor(draining) : 404;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 对端提前断开：探针的被探测者掉线不是探针的故障
                }
                finally
                {
                    ctx.Response.Close();
                }
            }
        });

        return new Stopper(cts, listener, loop);
    }

    internal static int StatusFor(bool draining) => draining ? 503 : 200;

    internal static string Json(ServerCounters c, int gamePort, bool draining) =>
        $"{{\"ok\":{(draining ? "false" : "true")},\"draining\":{(draining ? "true" : "false")}," +
        $"\"gamePort\":{gamePort}," +
        $"\"connections\":{c.Connections},\"accepted\":{c.Accepted}," +
        $"\"rejectedOverflow\":{c.RejectedOverflow},\"rejectedUnauthenticated\":{c.RejectedUnauthenticated}," +
        $"\"rateLimited\":{c.RateLimited},\"slowConsumerDropped\":{c.SlowConsumerDropped}," +
        // frames 与 allocatedBytes 给分配归因用：服务端在另一个进程里跑时，只有这一处能读到它的数字
        $"\"frames\":{c.Frames},\"allocatedBytes\":{c.AllocatedBytes}}}";

    private static int EnvPort(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int p) && p > 0 && p < 65536 ? p : fallback;

    private sealed class Noop : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class Stopper : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly HttpListener _listener;
        private readonly Task _loop;

        public Stopper(CancellationTokenSource cts, HttpListener listener, Task loop)
        {
            _cts = cts;
            _listener = listener;
            _loop = loop;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch (ObjectDisposedException) { }
            _listener.Close();
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
            _cts.Dispose();
        }
    }
}

/// <summary>
/// 每 10 秒一行统计。存在的理由：出事时没人会想到去 curl /healthz，
/// 但所有人都会看日志尾部；趋势比瞬时值有用，而趋势只能靠周期性行看出来。
/// </summary>
internal static class StatsReporter
{
    public static IDisposable Start(ServerHost host, Action<string> log, TimeSpan? period = null)
    {
        var every = period ?? TimeSpan.FromSeconds(10);
        var cts = new CancellationTokenSource();
        var loop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(every, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var c = host.Snapshot();
                log($"[stats] conn={c.Connections} accepted={c.Accepted} overflow={c.RejectedOverflow} " +
                    $"unauth={c.RejectedUnauthenticated} rateLimited={c.RateLimited} slow={c.SlowConsumerDropped}");
            }
        });

        return new Stopper(cts, loop);
    }

    private sealed class Stopper : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task _loop;

        public Stopper(CancellationTokenSource cts, Task loop)
        {
            _cts = cts;
            _loop = loop;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
            _cts.Dispose();
        }
    }
}
