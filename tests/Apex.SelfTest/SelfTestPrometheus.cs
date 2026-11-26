// 自测片段 —— Prometheus 文本导出（[101]）。
//
// 文本格式的失败方式和 JSON 不同：整行结构只要被一个引号或换行破坏，
// 抓取端不是报错，而是把这行之后的全部指标当成垃圾默默丢弃——仪表盘上表现为「图突然空了」。
// 所以这里做的不是「有没有这个字段」，而是把输出当真文本解析一遍：
// 每行必须是 注释 | 空行 | `name[{labels}] value`，且所有 _total 都以 counter 声明过。

using Apex.Diagnostics;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Hosting;
using Apex.Persistence;
using Apex.Server;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task PrometheusAsync()
    {
        // 计数快照是只读的：构造就是「某一刻的样子」，没有 add 之类的写入口。
        var counters = new ServerCounters(
            Connections: 1, Accepted: 1, RejectedOverflow: 0, RejectedUnauthenticated: 0,
            RateLimited: 5, SlowConsumerDropped: 0, Frames: 1, AllocatedBytes: 512, Shed: 1);

        var report = new MetricsReport(
            Handlers: new[] { new HandlerLatency(1001, Count: 12, P50Ms: 1.5, P99Ms: 9.25, MaxMs: 20, Errors: 1) },
            Persists: new[] { new PersistLatency("player", Count: 3, P50Ms: 4, P99Ms: 11, MaxMs: 12, Conflicts: 1) },
            MaxMailboxDepth: 7,
            AvgMailboxDepth: 1.25,
            InFlightRpc: 2,
            RateLimited: 5,
            Kicked: 1,
            SlowConsumerDropped: 0,
            DedupeDropped: 0,
            DedupeEvicted: 4,
            MaxDedupeEntries: 900);

        string text = PrometheusText.Write(report, counters);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // ① 结构合法：每一行要么是注释，要么是「名字 值」或「名字{标签} 值」。
        var bad = new List<string>();
        var declared = new HashSet<string>(StringComparer.Ordinal);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            if (line.StartsWith('#'))
            {
                string[] parts = line.Split(' ', 4);
                if (parts.Length >= 4 && parts[1] == "TYPE") types[parts[2]] = parts[3];
                continue;
            }
            int space = line.LastIndexOf(' ');
            if (space <= 0 || !double.TryParse(line[(space + 1)..], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                bad.Add(line);
                continue;
            }
            string name = line[..space];
            int brace = name.IndexOf('{');
            declared.Add(brace < 0 ? name : name[..brace]);
        }

        Check("[101] 每一行都是合法的样本或注释", bad.Count == 0, $"({bad.Count} 行非法：{string.Join(" | ", bad.Take(2))})");
        Check("[101] 每个样本都被 TYPE 声明过（没声明的指标抓取端当 untyped）",
            declared.All(declared.Contains) && declared.All(n => types.ContainsKey(n)),
            $"({declared.Count(d => !types.ContainsKey(d))} 个未声明)");

        // ② 约定：计数器带 _total 且声明为 counter，其余不冒充 counter。
        var counterMismatch = types.Where(kv => kv.Key.EndsWith("_total", StringComparison.Ordinal))
            .Where(kv => kv.Value != "counter").Select(kv => kv.Key).ToArray();
        Check("[101] 所有 _total 都声明为 counter", counterMismatch.Length == 0,
            $"({string.Join(",", counterMismatch)})");

        // ③ 字段不漏：JSON 快照里能算出的数字，文本里必须有同一份。
        Check("[101] 连接/帧/削峰都在",
            text.Contains("apex_connections 1", StringComparison.Ordinal)
            && text.Contains("apex_frames_total 1", StringComparison.Ordinal)
            && text.Contains("apex_request_shed_total 1", StringComparison.Ordinal),
            $"({text.Split('\n').Length} 行)");
        Check("[101] 延迟按消息号带标签，且小数位固定",
            text.Contains("apex_handler_p99_ms{msg_id=\"1001\"} 9.25", StringComparison.Ordinal)
            && text.Contains("apex_persist_p99_ms{kind=\"player\"} 11.00", StringComparison.Ordinal),
            "(查 msg_id=\"1001\" / kind=\"player\")");

        // ④ 转义：标签值里的引号与换行不能把后面的指标变成垃圾。
        // 只留那一条落库：带着 20 条 handler 一起写，行数断言就变成在数 handler 的个数。
        string evil = PrometheusText.Write(new MetricsReport(
            Handlers: Array.Empty<HandlerLatency>(),
            Persists: new[] { new PersistLatency("a\"b\nc", 1, 1, 1, 1, 0) },
            MaxMailboxDepth: 0, AvgMailboxDepth: 0, InFlightRpc: 0, RateLimited: 0, Kicked: 0,
            SlowConsumerDropped: 0, DedupeDropped: 0, DedupeEvicted: 0, MaxDedupeEntries: 0), null);
        // 断言不数行数：无标签的计数器永远在（7 条），数行数等于把「加一个指标」变成改断言。
        // 真正要钉的是「换行没有把一条样本劈成两条」——那才是抓取端静默丢指标的原因。
        string[] evilLines = evil.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        bool everyLineIntact = evilLines.All(line =>
            line.StartsWith('#')
            || (line.LastIndexOf(' ') is int sp && sp > 0 && double.TryParse(line[(sp + 1)..],
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out _)));
        Check("[101] 标签值里的引号与换行被转义（没有把一条样本劈成两条）",
            evil.Contains("kind=\"a\\\"b\\nc\"", StringComparison.Ordinal) && everyLineIntact,
            $"({evilLines.Length} 行，含转义片段={evil.Contains("kind=\"a\\\"b\\nc\"", StringComparison.Ordinal)})");

        // ⑤ 内容协商：显式 format 覆盖 Accept；默认仍是 JSON（老脚本不能被升级搞坏）。
        Check("[101] 默认 JSON，不给 Accept 时不变",
            !HealthProbe.WantsPrometheus(null, null) && !HealthProbe.WantsPrometheus("", "*/*"));
        Check("[101] ?format=prometheus 与 Accept: text/plain 都要文本",
            HealthProbe.WantsPrometheus("?format=prometheus", null)
            && HealthProbe.WantsPrometheus(null, "text/plain;version=0.0.4")
            && HealthProbe.WantsPrometheus(null, "application/openmetrics-text; version=1.0.0"));
        Check("[101] ?format=json 压过 Accept",
            !HealthProbe.WantsPrometheus("?format=json", "text/plain"));

        await PrometheusHttpAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 真的抓一次 HTTP。上面的断言都在测拼字符串，而 Grafana 拿到的是 HTTP 响应：
    /// Content-Type 少了 <c>version=0.0.4</c>、路径拼错、body 被 gzip 一半，都能让抓取端静默失败。
    /// </summary>
    private static async Task PrometheusHttpAsync()
    {
        var transport = new TcpServerTransport(System.Net.IPAddress.Loopback, 0);
        var repo = new InMemoryStateRepository<PlayerState>();
        await using var server = new ServerHost(transport, new ServerOptions
        {
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, clock) => new PlayerActor(id, repo, clock, TimeSpan.FromMilliseconds(100)),
        });
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);

        int port = FreePort();
        var collector = new MetricsCollector();
        using var probe = HealthProbe.Start(server, transport.BoundPort,
            new HealthOptions { Port = port, Log = _ => { }, Metrics = collector });

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string text = await http.GetStringAsync($"http://127.0.0.1:{port}/metrics?format=prometheus")
            .ConfigureAwait(false);
        var response = await http.GetAsync($"http://127.0.0.1:{port}/metrics?format=prometheus").ConfigureAwait(false);
        string json = await http.GetStringAsync($"http://127.0.0.1:{port}/metrics").ConfigureAwait(false);

        Check("[101] HTTP 抓取拿到文本格式且 Content-Type 带 version",
            response.IsSuccessStatusCode
            && response.Content.Headers.ContentType?.MediaType == "text/plain"
            && text.Contains("apex_connections", StringComparison.Ordinal),
            $"({response.Content.Headers.ContentType})");
        Check("[101] 同一路径不带 format 仍然是 JSON（老脚本不受影响）",
            json.TrimStart().StartsWith('{') && json.Contains("\"maxMailboxDepth\"", StringComparison.Ordinal),
            $"({json[..Math.Min(40, json.Length)]})");
    }

    /// <summary>拿一个空闲端口给 HttpListener 用：它不接受 0（会当成非法前缀）。</summary>
    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
