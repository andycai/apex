// 自测片段 —— 跨节点健康并进 /healthz（[100]）。
//
// 这里能出错的地方全在「怎么算坏」上：
// ① 把「没调用过的对端」报成 down —— 刚启动时探针对着空图报警，人学会忽略它；
// ② 让对端不可达影响状态码 —— 集群降级时负载均衡摘掉的正是还活着的容量；
// ③ 退避剩余时间按毫秒算 —— MonotonicTimer 的时间戳单位是 Stopwatch.Frequency，
//    直接相减再加毫秒数会让「还在退避」瞬间变成「可以重试」。
// 所以断言分三层：单服的响应体形状不变、投影后的字段对、状态码只跟 draining 走。

using Apex.CrossServer;
using Apex.Distribution;
using Apex.Hosting;
using Apex.Server;
using Apex.Time;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static Task MeshHealthAsync()
    {
        var zero = ServerCounters.Empty;

        // ① 单服：一个字节都不该变，否则所有既有探针解析器都要跟着改。
        string single = HealthProbe.Json(zero, 1234, draining: false);
        Check("[100] 单服时没有 mesh 段", !single.Contains("\"mesh\"", StringComparison.Ordinal), $"({single})");

        // ② 一个通、一个断在退避里、一个没碰过。
        var peers = new[]
        {
            new MeshPeer("a", Connected: true, BackoffMs: 0),
            new MeshPeer("b", Connected: false, BackoffMs: 1500),
            new MeshPeer("c", Connected: false, BackoffMs: 0),
        };
        string mesh = HealthProbe.Json(zero, 1234, draining: false, peers);
        Check("[100] 只数「连不上且还在退避」的：没碰过的不算坏",
            mesh.Contains("\"peers\":3", StringComparison.Ordinal)
            && mesh.Contains("\"up\":2", StringComparison.Ordinal)
            && mesh.Contains("\"down\":1", StringComparison.Ordinal)
            && mesh.Contains("\"degraded\":true", StringComparison.Ordinal),
            $"({mesh})");
        Check("[100] 每个对端的字段都在",
            mesh.Contains("{\"node\":\"a\",\"connected\":true,\"backoffMs\":0}", StringComparison.Ordinal)
            && mesh.Contains("{\"node\":\"b\",\"connected\":false,\"backoffMs\":1500}", StringComparison.Ordinal),
            $"({mesh})");

        // ③ 对端全挂也不改状态码：摘掉本节点等于在降级时再砍一刀。
        var allDown = new[] { new MeshPeer("b", Connected: false, BackoffMs: 900) };
        string hurt = HealthProbe.Json(zero, 1234, draining: false, allDown);
        Check("[100] 对端全挂时状态码仍然是 200（只有 draining 才 503）",
            HealthProbe.StatusFor(draining: false) == 200
            && hurt.Contains("\"degraded\":true", StringComparison.Ordinal),
            $"({hurt})");

        // ④ 真客户端：连过的节点在快照里，退避剩余时间是「正数毫秒」而不是频次。
        return ClientHealthAsync();
    }

    private static async Task ClientHealthAsync()
    {
        var clock = new ManualClock();
        await using var node = new CrossServerNode(new CrossServerOptions
        {
            NodeId = "peer",
            Secret = "mesh-health-secret-0123456789",
            Port = 0,
            Clock = clock,
        });
        await node.StartAsync().ConfigureAwait(false);

        var table = new NodeTable();
        table.TryApply(1, new[] { new KeyValuePair<string, EndpointAddress>("peer", new EndpointAddress("127.0.0.1", node.Port)) });
        await using var client = new CrossServerClient(
            new CrossServerOptions { NodeId = "self", Secret = "mesh-health-secret-0123456789", Clock = clock }, table);

        Check("[100] 没碰过的节点不出现（既不 up 也不 down）", client.Health().Count == 0);

        await client.CallAsync(new CrossServerRequest("peer", 1001, 1, "x"u8.ToArray())).ConfigureAwait(false);
        var health = client.Health();
        Check("[100] 调过一次之后有且只有那一个对端",
            health.Count == 1 && health[0].Node == "peer" && health[0].Connected && health[0].BackoffRemainingMs == 0,
            $"({health.Count} 条：{(health.Count > 0 ? $"{health[0].Node} connected={health[0].Connected} backoff={health[0].BackoffRemainingMs}" : "空")})");
    }
}
