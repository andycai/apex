using System.Net;
using System.Text;
using Apex.Actors;
using Apex.Diagnostics;
using Apex.Server;

namespace Apex.Hosting;

/// <summary>探针端口的落点。<c>Port = 0</c> 表示不开探针。</summary>
public sealed class HealthOptions
{
    /// <summary>探针监听端口。0 = 不开。</summary>
    public int Port { get; init; }

    /// <summary>
    /// 探针监听的地址，默认回环。
    ///
    /// <para>
    /// 默认回环是因为 <c>/metrics</c> 与 <c>/debug/*</c> 会透露「哪台机器上有几个 Actor、
    /// 谁在忙」这类情报，不该默认对整个网段开放。
    /// </para>
    /// <para>
    /// 但**容器里必须改成 <see cref="IPAddress.Any"/>**：k8s 的 httpGet 探针从节点侧
    /// 连 Pod IP，而回环只有 Pod 自己连得到。默认值直接搬进集群的表现是
    /// 「Pod 起来了、日志说 healthz 在监听、探针一直失败、然后被反复重启」——
    /// 日志里的地址是 127.0.0.1，看起来完全正常。
    /// </para>
    /// </summary>
    public IPAddress Address { get; init; } = IPAddress.Loopback;

    /// <summary>日志出口，通常跟 <see cref="HostOptions.Log"/> 是同一个。</summary>
    public Action<string> Log { get; init; } = Console.WriteLine;

    /// <summary>
    /// 「这台机器现在不该接流量」的额外判据，除了 <c>IsDraining</c> 之外。
    /// <para>
    /// 存在的理由很具体：失去归属租约的节点仍然活着，会回 503 但**不会**自己从负载均衡里消失——
    /// 只有 <c>/healthz</c> 的状态码变了，LB 才会把它摘掉。少了这个钩子，
    /// 「关闸」只挡住请求，不挡住新连接的分配。
    /// </para>
    /// </summary>
    public Func<bool>? Unready { get; init; }

    /// <summary>
    /// 指标收集器。给了就额外开 <c>/metrics</c>；不给就只有 <c>/healthz</c>。
    /// 分开是因为两者的消费者不同：<c>/healthz</c> 给负载均衡（每秒可能数十次），
    /// <c>/metrics</c> 给人（偶尔 curl 一次），后者的计算量不该压在前者身上。
    /// </summary>
    public MetricsCollector? Metrics { get; init; }

    /// <summary>
    /// 生效配置的投影，给了就开 <c>/debug/config</c>。
    ///
    /// <para>
    /// 框架不知道宿主的配置长什么样，也不该知道：这里收的是宿主自己算好的键值对
    /// （端口、拓扑、节点名、连的是哪个库……）。**值会被过一遍 <see cref="ConfigProbe.Redact"/>**，
    /// 因为「随手把配置打印出来」最常见的后果是把密码打进日志系统的历史里。
    /// </para>
    /// </summary>
    public Func<IReadOnlyList<KeyValuePair<string, string>>>? Config { get; init; }

    /// <summary>
    /// 跨节点健康快照，给了就把 <c>mesh</c> 段并进 <c>/healthz</c>。
    /// <para>
    /// 典型实现是 <c>() =&gt; client.Health().Select(p =&gt; new MeshPeer(p.Node, p.Connected, p.BackoffRemainingMs)).ToArray()</c>
    /// ——投影写在这里而不是直接吃 <c>CrossServerClient</c>，是为了让宿主层不反向依赖集群层：
    /// 探针只认得「节点名 + 通不通」，认不认得跨服协议是别人的事。单服不给，响应体就与以前完全一致。
    /// </para>
    /// <para>
    /// 它只影响响应体，<b>不影响状态码</b>：单个对端不可达不该让本节点被负载均衡摘掉，
    /// 否则集群降级时摘掉的正是还活着的那部分容量。要不要因此报警由告警规则决定（读 <c>mesh.down</c>），
    /// 不由探针替运维拍板。
    /// </para>
    /// </summary>
    public Func<IReadOnlyList<MeshPeer>>? Mesh { get; init; }

    /// <summary>
    /// Actor 快照，给了就开 <c>/debug/actors</c>。
    /// <para>
    /// 单独一个开关而不是并进 <c>/healthz</c>：这个端点会遍历所有 Actor，
    /// 给负载均衡每秒打几十次是没必要的开销；它属于「人在排查」的那一类。
    /// </para>
    /// </summary>
    public Func<int, IReadOnlyList<ActorSnapshot>>? Actors { get; init; }
}

/// <summary>
/// 一个对端在探针里的样子。<see cref="BackoffMs"/> 是「还要等多久才重试」，0 = 不等。
/// <para>
/// 只带两个字段是刻意的：探针要回答的是「我的对端通不通」，不是「跨服协议怎么实现」。
/// </para>
/// </summary>
/// <param name="Node">对端节点名。</param>
/// <param name="Connected">此刻有一条已握手的活链路。</param>
/// <param name="BackoffMs">退避剩余毫秒，0 = 可以立刻重试。</param>
public readonly record struct MeshPeer(string Node, bool Connected, long BackoffMs)
{
    /// <summary>连得上，或者虽然断了但已过退避窗口（下次调用会真的去连）。</summary>
    public bool Usable => Connected || BackoffMs == 0;
}

/// <summary>
/// <c>/healthz</c>：给运维、负载均衡与告警用的只读计数快照。
///
/// 只回一行 JSON，不含时间戳（时钟属于调用方），不含任何可写操作。
/// 端口冲突不阻断服务：探针坏了不该让游戏服起不来，打一行日志继续跑。
/// </summary>
public static class HealthProbe
{
    /// <summary>
    /// 起一个只读 HTTP 探针。<paramref name="gamePort"/> 会被原样报出去——
    /// 探针的用途是「这个进程在哪、它好吗」，不含端口的探针等于要人再查一次。
    /// </summary>
    public static IDisposable Start(ServerHost host, int gamePort, HealthOptions? options = null)
    {
        var opts = options ?? new HealthOptions();
        if (opts.Port is <= 0 or > 65535) return new Noop();

        int port = opts.Port;
        Action<string> log = opts.Log;
        var listener = new HttpListener();
        // 通配前缀在 .NET 的 HttpListener 里写 "+"：写 0.0.0.0 只在部分平台成立。
        var hostPart = Equals(opts.Address, IPAddress.Any) ? "+" : opts.Address.ToString();
        listener.Prefixes.Add($"http://{hostPart}:{port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            log($"[healthz] 端口 {port} 起不来（{ex.Message}），只留周期日志");
            listener.Close();
            return new Noop();
        }

        log($"[healthz] http://{hostPart}:{port}/healthz");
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

                bool healthPath = ctx.Request.Url?.AbsolutePath == "/healthz";
                bool actorsPath = opts.Actors is not null && ctx.Request.Url?.AbsolutePath == "/debug/actors";
                bool metricsPath = opts.Metrics is not null && ctx.Request.Url?.AbsolutePath == "/metrics";
                bool configPath = opts.Config is not null && ctx.Request.Url?.AbsolutePath == "/debug/config";
                bool found = healthPath || metricsPath || actorsPath || configPath;
                // 摘流中必须在响应上看得见：负载均衡看的是状态码，人看的是 draining 字段。
                // 只给 200 + 一个字段等于没通知——大多数探针不解析 body。
                bool draining = host.IsDraining;
                // 摘流与「不健康」对 LB 是同一件事：都不是 200。人的区分留在 body 里。
                bool unready = IsUnready(draining, opts.Unready);
                // 同一个 /metrics 出两种形态：抓取端要文本，人和脚本要 JSON。
                // 用内容协商而不是两个路径——两个路径就是两份真相，加一个字段要改两处。
                bool prometheus = metricsPath && WantsPrometheus(
                    ctx.Request.Url?.Query, ctx.Request.Headers["Accept"]);
                var body = configPath
                    ? ConfigProbe.Json(opts.Config!())
                    : actorsPath
                    ? ActorsJson(opts.Actors!(Limit(ctx.Request.Url?.Query)))
                    : healthPath
                    ? Json(host.Snapshot(), gamePort, draining, opts.Mesh?.Invoke(), unready)
                    : metricsPath
                        ? prometheus
                            ? PrometheusText.Write(opts.Metrics!.Snapshot(), host.Snapshot())
                            : MetricsJson(opts.Metrics!.Snapshot())
                        : "{\"error\":\"not found\"}";
                var bytes = Encoding.UTF8.GetBytes(body);
                try
                {
                    // 只让 /healthz 表达「不健康」：/metrics 与 /debug/* 是排障入口，
            // 失去租约或排空时正是最需要它们保持可抓取的时候。做 503 会让监控与排障同时失明。
            ctx.Response.StatusCode = ResponseStatus(found, healthPath, unready);
                    ctx.Response.ContentType = prometheus ? PrometheusText.ContentType : "application/json";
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

    /// <summary>
    /// 这次 <c>/metrics</c> 要文本还是 JSON。
    /// <para>
    /// 三种说法都认：<c>?format=prometheus</c>、<c>?format=json</c>、以及 <c>Accept</c> 里带
    /// <c>text/plain</c> 或 <c>application/openmetrics-text</c>。默认 JSON —— 改了既有默认
    /// 会让所有写死解析 JSON 的脚本一起坏掉，而它们不会因为升级框架就知道要改。
    /// </para>
    /// <para>
    /// 显式的 <c>format</c> 优先于 <c>Accept</c>：curl 默认就发 <c>Accept: */*</c>，
    /// 但真有人调 <c>?format=json</c> 时，他的意图比浏览器的头更明确。
    /// </para>
    /// </summary>
    public static bool WantsPrometheus(string? query, string? accept)
    {
        if (query is not null)
        {
            if (query.Contains("format=prometheus", StringComparison.OrdinalIgnoreCase)) return true;
            if (query.Contains("format=json", StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (string.IsNullOrEmpty(accept)) return false;
        return accept.Contains("text/plain", StringComparison.OrdinalIgnoreCase)
            || accept.Contains("openmetrics-text", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <c>/debug/actors?limit=N</c> 的 limit。默认 200，硬上限 <see cref="MaxActorLimit"/>。
    /// <para>
    /// 上限存在的理由不是省钱，是防呆：<c>?limit=100000</c> 会把 2000 个 Actor 的每一行
    /// 都变成一次字符串拼接，而排查的人真正需要的永远是「最不正常的那几个」。
    /// </para>
    /// </summary>
    public static int Limit(string? query)
    {
        const int Default = 200;
        if (query is null) return Default;
        int at = query.IndexOf("limit=", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return Default;
        int start = at + "limit=".Length;
        int end = start;
        while (end < query.Length && char.IsAsciiDigit(query[end])) end++;
        if (end == start) return Default;
        return int.TryParse(query.AsSpan(start, end - start), out int limit)
            ? Math.Clamp(limit, 1, MaxActorLimit)
            : Default;
    }

    /// <summary>一次诊断最多回报的 Actor 数。超过它的问题该用 <c>/metrics</c> 的聚合数字看趋势。</summary>
    public const int MaxActorLimit = 1000;

    /// <summary>
    /// <c>/debug/actors</c> 的响应体：一行一个 Actor，按「跑了多久」降序。
    /// <para>
    /// 不含状态本身（见 <see cref="ActorSnapshot"/> 的注释）：诊断端点能读状态，
    /// 就等于给了一个没有审计的读接口。
    /// </para>
    /// </summary>
    public static string ActorsJson(IReadOnlyList<ActorSnapshot> rows)
    {
        var sb = new StringBuilder(256 + rows.Count * 96);
        sb.Append("{\"count\":").Append(rows.Count).Append(",\"actors\":[");
        for (int i = 0; i < rows.Count; i++)
        {
            if (i != 0) sb.Append(',');
            var a = rows[i];
            sb.Append("{\"kind\":\"").Append(Escape(a.Id.Kind)).Append('"')
              .Append(",\"key\":\"").Append(Escape(a.Id.Key)).Append('"')
              .Append(",\"users\":").Append(a.Users)
              .Append(",\"mailbox\":").Append(a.MailboxDepth)
              // -1 是「这个仓储没实现」，0 是「真的空的」：仪表盘把两者画成同一个数，
              // 于是接入 Prometheus 之后「内存全都很省」这个假象能一直活下去。
              .Append(",\"stateBytes\":").Append(a.StateBytes)
              .Append(",\"stateUnknown\":").Append(a.StateBytes < 0 ? "true" : "false")
              .Append(",\"inFlightMs\":").Append(a.InFlightMs);
            if (a.InFlightMessage is { } msg)
                sb.Append(",\"message\":\"").Append(Escape(msg)).Append('"');
            if (a.ActivationError is { } act)
                sb.Append(",\"activationError\":\"").Append(Escape(act)).Append('"');
            if (a.CommitError is { } commit)
                sb.Append(",\"commitError\":\"").Append(Escape(commit)).Append('"');
            sb.Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    /// <summary>摘流 → 503，否则 200。单独暴露是为了能直接断言这个映射。</summary>
    public static int StatusFor(bool draining) => draining ? 503 : 200;

    /// <summary>
    /// 探针入口的状态码。只有 <c>/healthz</c> 表达「不健康」：排空或失去租约那一刻正是
    /// 最需要 <c>/metrics</c> 与 <c>/debug/*</c> 的时刻，跟着回 503 等于监控与排障同时失明
    /// （抓取端只看状态码，503 的 body 直接丢）。
    /// </summary>
    public static int ResponseStatus(bool found, bool healthPath, bool unready)
        => !found ? 404 : healthPath ? StatusFor(unready) : 200;

    /// <summary>
    /// 这台机器现在该不该接新流量。<paramref name="draining"/> 是自己要摘，
    /// <paramref name="unreadyHook"/> 是「外部授权没了」（例如归属租约被别人接手）。
    /// <para>
    /// 两者对负载均衡是同一件事，所以合成一个判据；分开保留是因为 body 里还要说明是哪一种。
    /// </para>
    /// </summary>
    public static bool IsUnready(bool draining, Func<bool>? unreadyHook)
        => draining || unreadyHook?.Invoke() == true;

    /// <summary>探针响应体。字段顺序固定，方便测试做字符串比较。</summary>
    /// <param name="c">服务端计数。</param>
    /// <param name="gamePort">游戏端口，原样报出去。</param>
    /// <param name="draining">是否在摘流。</param>
    /// <param name="mesh">跨节点快照；null 表示单服，<c>mesh</c> 段整个不出现。</param>
    /// <param name="unready">
    /// 是否因外部授权失效而不该接流量（例如失去归属租约）。状态码与 body 必须一致——
    /// 只把状态码改成 503、body 还写着 ok:true，看 body 的探针和告警会以为一切正常。
    /// </param>
    public static string Json(
        ServerCounters c, int gamePort, bool draining, IReadOnlyList<MeshPeer>? mesh = null, bool unready = false)
    {
        var sb = new StringBuilder(320);
        sb.Append("{\"ok\":").Append(draining || unready ? "false" : "true");
        sb.Append(",\"draining\":").Append(draining ? "true" : "false");
        sb.Append(",\"ready\":").Append(draining || unready ? "false" : "true");
        sb.Append(",\"gamePort\":").Append(gamePort);
        sb.Append(",\"connections\":").Append(c.Connections).Append(",\"accepted\":").Append(c.Accepted);
        sb.Append(",\"rejectedOverflow\":").Append(c.RejectedOverflow)
          .Append(",\"rejectedUnauthenticated\":").Append(c.RejectedUnauthenticated);
        sb.Append(",\"rateLimited\":").Append(c.RateLimited)
          .Append(",\"slowConsumerDropped\":").Append(c.SlowConsumerDropped);
        // frames 与 allocatedBytes 给分配归因用：服务端在另一个进程里跑时，只有这一处能读到它的数字
        sb.Append(",\"frames\":").Append(c.Frames).Append(",\"allocatedBytes\":").Append(c.AllocatedBytes);
        if (mesh is not null)
        {
            // down 只数「连不上且还在退避」的：一个从没被调用过的对端不算坏（见 PeerHealth 的注释）。
            int down = 0;
            for (int i = 0; i < mesh.Count; i++) if (!mesh[i].Usable) down++;
            sb.Append(",\"mesh\":{\"peers\":").Append(mesh.Count)
              .Append(",\"up\":").Append(mesh.Count - down)
              .Append(",\"down\":").Append(down)
              .Append(",\"degraded\":").Append(down > 0 ? "true" : "false")
              .Append(",\"links\":[");
            for (int i = 0; i < mesh.Count; i++)
            {
                if (i != 0) sb.Append(',');
                var p = mesh[i];
                sb.Append("{\"node\":\"").Append(Escape(p.Node)).Append("\"")
                  .Append(",\"connected\":").Append(p.Connected ? "true" : "false")
                  .Append(",\"backoffMs\":").Append(p.BackoffMs).Append('}');
            }
            sb.Append("]}");
        }
        // 跨服通道的健康：四个数只在真的装了跨服转发表时才有意义，所以有值才出现，
        // 单服部署的 /healthz 一个字节都不变（那些脚本按固定字段解析）。
        // 装没装观测源由 MeshAttached 说，不看四个数是否非零：
        // 装了而四个数全零（刚启动、对端还没连上来）与没装是两种相反的处境，不能长得一样。
        if (c.MeshAttached)
        {
            sb.Append(",\"meshHealth\":{\"links\":").Append(c.MeshLinks)
              .Append(",\"closes\":").Append(c.MeshCloses)
              .Append(",\"frameRejects\":").Append(c.MeshFrameRejects)
              .Append(",\"closeHandlerFaults\":").Append(c.MeshCloseFaults)
              .Append(",\"connectionRejects\":").Append(c.MeshConnectionRejects)
              .Append('}');
        }
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>节点名来自配置，理论上干净；探针输出是给人看的 JSON，坏一个引号就整段不可解析。</summary>
    private static string Escape(string value)
    {
        if (value.AsSpan().IndexOfAny('"', '\\') < 0) return value;
        return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    /// <summary>指标尾部。按 p99 降序，第一个就是「最慢的那个」。</summary>
    public static string MetricsJson(MetricsReport report)
    {
        var sb = new StringBuilder(512);
        sb.Append("{\"maxMailboxDepth\":").Append(report.MaxMailboxDepth);
        sb.Append(",\"avgMailboxDepth\":").Append(report.AvgMailboxDepth.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"inFlightRpc\":").Append(report.InFlightRpc);
        sb.Append(",\"rateLimited\":").Append(report.RateLimited);
        sb.Append(",\"kicked\":").Append(report.Kicked);
        sb.Append(",\"slowConsumerDropped\":").Append(report.SlowConsumerDropped);
        // 去重表的三种数放一处：dropped 非 0 是缺陷（无重放保护），
        // evicted 非 0 只是窗口被压缩，maxEntries 对着容量看余量。
        sb.Append(",\"dedupeDropped\":").Append(report.DedupeDropped);
        sb.Append(",\"dedupeEvicted\":").Append(report.DedupeEvicted);
        sb.Append(",\"dedupeExpired\":").Append(report.DedupeExpired);
        sb.Append(",\"maxDedupeEntries\":").Append(report.MaxDedupeEntries);
        sb.Append(",\"handlers\":[");
        for (int i = 0; i < report.Handlers.Count; i++)
        {
            var h = report.Handlers[i];
            if (i != 0) sb.Append(',');
            sb.Append("{\"msgId\":").Append(h.MsgId)
              .Append(",\"count\":").Append(h.Count)
              .Append(",\"p50ms\":").Append(h.P50Ms.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"p99ms\":").Append(h.P99Ms.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"maxMs\":").Append(h.MaxMs.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"errors\":").Append(h.Errors).Append('}');
        }
        sb.Append("],\"persists\":[");
        for (int i = 0; i < report.Persists.Count; i++)
        {
            var p = report.Persists[i];
            if (i != 0) sb.Append(',');
            sb.Append("{\"kind\":\"").Append(p.Kind).Append("\"")
              .Append(",\"count\":").Append(p.Count)
              .Append(",\"p50ms\":").Append(p.P50Ms.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"p99ms\":").Append(p.P99Ms.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"conflicts\":").Append(p.Conflicts).Append('}');
        }
        return sb.Append("]}").ToString();
    }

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
            try { _listener.Close(); } catch (ObjectDisposedException) { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
            _cts.Dispose();
        }
    }
}

/// <summary>
/// 周期统计行。存在的理由：出事时没人会想到去 curl <c>/healthz</c>，
/// 但所有人都会看日志尾部；趋势比瞬时值有用，而趋势只能靠周期性行看出来。
/// </summary>
public static class StatsReporter
{
    /// <summary>按 <paramref name="period"/> 打一行计数快照；传 <see cref="TimeSpan.Zero"/> 或者不调用本方法都可以关掉。</summary>
    /// <param name="metrics">可选：/metrics 已经收着的指标。传了就把去重表的两个失效计数挂到同一行。</param>
    public static IDisposable Start(ServerHost host, Action<string> log, TimeSpan period, Func<MetricsReport>? metrics = null)
    {
        if (period <= TimeSpan.Zero) return new Noop();
        var cts = new CancellationTokenSource();
        var loop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(period, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                TryEmit(log, () => FormatLine(host.Snapshot(), metrics?.Invoke()));
            }
        });

        return new Stopper(cts, loop);
    }

    /// <summary>
    /// 一行趋势的格式。拆出来是为了能直接断言，不必为了一行日志起一个服务器。
    /// 去重表的两个失效计数（放弃登记 = 没进表，挤掉 = 窗口被压短）默认不出现在任何日志里，
    /// 只挂在 /metrics 上的话，没人 curl 的部署里「偶发双扣」就永远没有前兆可看。
    /// </summary>
    public static string FormatLine(ServerCounters c, MetricsReport? metrics = null)
    {
        string line = $"[stats] conn={c.Connections} accepted={c.Accepted} overflow={c.RejectedOverflow} " +
                      $"unauth={c.RejectedUnauthenticated} rateLimited={c.RateLimited} slow={c.SlowConsumerDropped} " +
                      $"frames={c.Frames} bytesPerFrame={(long)c.BytesPerFrame}";
        // 跨服那一段只在装了通道时出现：单服部署的这行日志一个字节都不变。
        // frameRejects 非 0 是安全信号，放进周期日志里才有前兆可看（没人 curl 的部署里
        // 只挂在 /healthz 上等于没有）。
        if (c.MeshAttached)
        {
            // 字段名与 /healthz 对齐（同一个数在两个地方叫两个名字，排障时最费时间的
            // 就是确认"这两个是不是同一个东西"）。超限拒绝与验签拒绝分开印：
            // 前者是"本端坐满了"，后者是"对端发的东西不对"，处置完全不同。
            line += $" meshLinks={c.MeshLinks} meshCloses={c.MeshCloses}"
                    + $" meshFrameRejects={c.MeshFrameRejects}"
                    + (c.MeshConnectionRejects != 0 ? $" meshConnectionRejects={c.MeshConnectionRejects}" : string.Empty)
                    + (c.MeshCloseFaults != 0 ? $" meshCloseFaults={c.MeshCloseFaults}" : string.Empty);
        }
        // 不传指标就不加字段：老调用方看到的行与以前逐字相同。
        return metrics is { } m
            ? line + $" dedupeDropped={m.DedupeDropped} dedupeEvicted={m.DedupeEvicted}"
                    + $" dedupeExpired={m.DedupeExpired} maxDedupeEntries={m.MaxDedupeEntries}"
            : line;
    }

    /// <summary>
    /// 采样并打一行。任何异常都只丢这一行，不向上传。
    /// 统计线是卫生检查，不是业务：它自己抛异常把循环打死，日志尾部就永久静默了——
    /// 而「静默」正是这两个去重计数要发现的东西，不能由统计线自己制造。
    /// </summary>
    public static void TryEmit(Action<string> log, Func<string> build)
    {
        try
        {
            log(build());
        }
        catch (Exception ex)
        {
            // 带上类型与消息：只写「采样失败」的话，采样器真坏了（而不是日志管道断了）时，
            // 运维看到的是一行无限重复的中文，无法定位。栈不在这里打：它是固定的一条调用链，
            // 每次周期都完整打一遍只会把日志尾部变成噪声。
            // 写日志本身失败（管道断了、控制台关了）也只能放弃：再试一次没有意义。
            try { log($"[stats] 采样失败（下一轮继续）：{ex.GetType().Name}: {ex.Message}"); } catch (Exception) { }
        }
    }

    private sealed class Noop : IDisposable
    {
        public void Dispose() { }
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
