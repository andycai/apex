// 自测片段 —— 生效配置投影（[105]）。
//
// 这个端点的风险不在「读不到」，而在「读到太多」：配置里最值钱的几样东西
// （连接串、密钥、口令）长得和普通字段一模一样，一旦被打印出去，
// 它会长期留在日志、工单、截图和别人的剪贴板里。
//
// 所以断言分两层：
// ① 纯函数层：键名命中敏感词就 ***，普通键原样，换行被压平（一行一条的可读性）；
// ② 端到端层：真起一个 HttpListener 抓 /debug/config，确认宿主的连接串在 HTTP 上就是 ***。

using System.Text.Json;
using Apex.Hosting;
using Apex.Server;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task ConfigProbeAsync()
    {
        // ── ① 纯函数 ──
        CheckEq("[105] 键名带 secret 的值被打码", ConfigProbe.Redact("crossServerSecret", "hunter2"), "***");
        CheckEq("[105] 键名带 ConnectionString 的值被打码",
            ConfigProbe.Redact("mongoConnection", "mongodb://u:p@host/db"), "***");
        CheckEq("[105] 键名带 password 的值被打码", ConfigProbe.Redact("db_password", "x"), "***");
        CheckEq("[105] 普通键原样输出", ConfigProbe.Redact("gamePort", "7101"), "7101");
        CheckEq("[105] 换行被压平（一行一条才可读）", ConfigProbe.Redact("note", "a\nb\r\nc"), "a b  c");
        CheckEq("[105] 打码不透露长度", ConfigProbe.Redact("secret", "1234567890"), "***");

        string json = ConfigProbe.Json(
        [
            new("node", "game-1"),
            new("mysqlConnection", "Server=10.0.0.5;Password=root"),
        ]);
        using (var doc = JsonDocument.Parse(json))
        {
            CheckEq("[105] JSON 里节点名原样", doc.RootElement.GetProperty("node").GetString(), "game-1");
            CheckEq("[105] JSON 里连接串被打码",
                doc.RootElement.GetProperty("mysqlConnection").GetString(), "***");
        }
        Check("[105] 敏感值不出现在响应体的任何位置",
            !json.Contains("Password=root", StringComparison.Ordinal) && !json.Contains("10.0.0.5", StringComparison.Ordinal),
            json);

        // ── ② 端到端：宿主交给探针的键，在 HTTP 上必须已经是打码的 ──
        var transport = new TcpServerTransport(System.Net.IPAddress.Loopback, 0);
        await using var server = new ServerHost(transport, new ServerOptions());
        server.Serializers.RegisterAll();
        await server.StartAsync().ConfigureAwait(false);

        int port = FreePort();
        using var probe = HealthProbe.Start(server, transport.BoundPort, new HealthOptions
        {
            Port = port,
            Log = _ => { },
            Config = () =>
            [
                new("node", "probe"),
                new("mongoConnection", "mongodb://user:pw@127.0.0.1:27017/apex"),
            ],
        });

        string body = await HttpGetAsync($"http://127.0.0.1:{port}/debug/config").ConfigureAwait(false);
        Check("[105] /debug/config 可访问且不是 404", body.Contains("\"node\"", StringComparison.Ordinal), body);
        Check("[105] /debug/config 上凭据被打码（真 HTTP 路径）",
            body.Contains("\"mongoConnection\":\"***\"", StringComparison.Ordinal), body);

        // 没给 Config 投影时端点必须是 404：不让「配了就有、没配就空对象」混淆
        using var bare = HealthProbe.Start(server, transport.BoundPort, new HealthOptions { Port = port + 1, Log = _ => { } });
        string missing = await HttpGetAsync($"http://127.0.0.1:{port + 1}/debug/config").ConfigureAwait(false);
        Check("[105] 没配投影时 /debug/config 是 404", missing.Contains("not found", StringComparison.Ordinal), missing);
    }

    private static async Task<string> HttpGetAsync(string url)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        // 不能简写成 GetStringAsync：404 那条断言正是要看 404 的**响应体**，
        // 而 GetStringAsync 在非 2xx 上抛异常——测「404 长什么样」的用例自己崩在了这里。
        using var response = await client.GetAsync(url).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }
}
