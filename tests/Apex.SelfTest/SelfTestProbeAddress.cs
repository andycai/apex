// 自测片段 —— 探针监听地址（[107]）。
//
// 这条测试守的是一个只在集群里才炸的缺陷：探针默认绑回环，而 kubelet 从节点侧连 Pod IP。
// Pod 起来了、日志说 healthz 在监听、地址看起来完全正常 —— 探针却一直失败、然后被反复重启。
// 所以断言两件事：
// ① 默认仍然绑回环（诊断端点不该默认对整个网段开放，这是安全默认值，不能为了集群方便改掉）；
// ② 配成 Any 时前缀真的变成通配（`+` 而不是 `0.0.0.0`：后者在 .NET 的 HttpListener 上不成立）。

using System.Net;
using Apex.Hosting;
using Apex.Server;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task ProbeAddressAsync()
    {
        // HealthOptions 是 class：`default(HealthOptions)` 是 null，取 .Address 直接 NRE（第一次就这么崩的）。
        Check("[107] 探针默认绑回环", Equals(new HealthOptions().Address, IPAddress.Loopback));

        var log = new List<string>();
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var host = new ServerHost(transport, new ServerOptions { NodeId = null });
        await host.StartAsync().ConfigureAwait(false);

        int port = FreeTcpPort();
        using IDisposable probe = HealthProbe.Start(host, 17001, new HealthOptions
        {
            Port = port,
            Address = IPAddress.Any,
            Log = line => log.Add(line),
        });

        string joined = string.Join("\n", log);
        Check("[107] 配成 Any 时日志里的前缀是通配 +",
            joined.Contains($"http://+:{port}/healthz", StringComparison.Ordinal));
        Check("[107] 配成 Any 后仍能连上",
            joined.Contains(port.ToString(), StringComparison.Ordinal));

        // 通配绑定同时覆盖回环：本机抓一次，确认前缀没把监听搞坏（通配写法错的表现是完全连不上）。
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string body = await http.GetStringAsync($"http://127.0.0.1:{port}/healthz").ConfigureAwait(false);
        Check("[107] 通配绑定下 /healthz 仍返回 ok", body.Contains("\"ok\":true", StringComparison.Ordinal));
    }

    private static int FreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
