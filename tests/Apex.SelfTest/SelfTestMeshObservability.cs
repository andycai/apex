using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Apex.Diagnostics;
using Apex.Distribution;
using Apex.Hosting;
using Apex.Server;
using Apex.Transport.Tcp;

namespace Apex.Demo;

/// <summary>
/// [117] 跨服通道的观测：断连有没有人记录、四个数有没有出现在 /healthz 与 /metrics 上。
/// <para>
/// 为什么值得一组断言：`CrossServerNode` 早就暴露了 `ConnectionClosed` / `FrameRejects` /
/// `LiveConnections`，但宿主一条都没订阅——「对端说连不上，本端一点动静都没有」，
/// 而 `frameRejects` 是安全信号（非零意味着有人能往这条链路写字节）。
/// </para>
/// </summary>
internal static class SelfTestMeshObservability
{
    /// <summary>一个既能转发、又能「断链路」的假转发表。</summary>
    private sealed class FakeMesh : ICrossServerForwarder, IMeshObservability
    {
        public MeshStats Stats = MeshStats.Empty;
        public int Subscribers { get; private set; }
        public event Action<string, string>? LinkClosed
        {
            add { Subscribers++; _closed += value; }
            remove { Subscribers--; _closed -= value; }
        }

        private Action<string, string>? _closed;

        public void Raise(string node, string reason) => _closed?.Invoke(node, reason);

        public Task<ForwardedReply> ForwardAsync(
            string targetNode, int msgId, long idemToken, ReadOnlyMemory<byte> payload, long uid, CancellationToken ct)
            => Task.FromResult(ForwardedReply.Failure("测试桩不转发"));

        public MeshStats Snapshot() => Stats;
    }

    public static async Task RunAsync()
    {
        var transport = new TcpServerTransport(System.Net.IPAddress.Loopback, 0);
        await using var server = new ServerHost(transport, new ServerOptions());
        server.Serializers.RegisterAll();
        await server.StartAsync().ConfigureAwait(false);

        var notices = new List<string>();
        server.Notice += notices.Add;

        // ── ① 装上转发表就订阅；断连要进日志、进计数、进事件 ──
        var mesh = new FakeMesh();
        server.Forwarder = mesh;
        SelfTestSuite.CheckEq("[117] 装上转发表后框架订阅了断连事件", mesh.Subscribers, 1);

        string? closedNode = null;
        string? closedReason = null;
        server.MeshLinkClosed += (node, reason) => { closedNode = node; closedReason = reason; };

        mesh.Raise("logic-b", "对端已关闭连接");
        SelfTestSuite.CheckEq("[117] 断连进日志（含对端名与原因）",
            notices.Exists(n => n.Contains("与节点「logic-b」的链路关闭：对端已关闭连接", StringComparison.Ordinal)) ? 1 : 0, 1);
        SelfTestSuite.CheckEq("[117] 断连进计数", server.MeshClosesObserved, 1);
        SelfTestSuite.Check("[117] 断连进宿主事件", closedNode == "logic-b" && closedReason == "对端已关闭连接");

        // 握手前进来的连接没有节点名：日志里不能是空引号
        mesh.Raise("", "握手超时");
        SelfTestSuite.CheckEq("[117] 没报节点名的对端在日志里有替代说法",
            notices.Exists(n => n.Contains("（未报名的对端）", StringComparison.Ordinal)) ? 1 : 0, 1);

        // ── ② 快照把四个数贴到 ServerCounters 上 ──
        mesh.Stats = new MeshStats(Links: 3, FrameRejects: 2, Closes: 9, CloseHandlerFaults: 1);
        var counters = server.Snapshot();
        SelfTestSuite.CheckEq("[117] /healthz 的计数带跨服链路数", counters.MeshLinks, 3);
        SelfTestSuite.CheckEq("[117] 计数带验签拒绝数（安全信号）", counters.MeshFrameRejects, 2);
        SelfTestSuite.CheckEq("[117] 计数带关闭数", counters.MeshCloses, 9);
        SelfTestSuite.CheckEq("[117] 计数带订阅者故障数", counters.MeshCloseFaults, 1);

        string health = HealthProbe.Json(counters, transport.BoundPort, draining: false);
        SelfTestSuite.Check("[117] /healthz 出现 meshHealth 段",
            health.Contains("\"meshHealth\":{\"links\":3,\"closes\":9,\"frameRejects\":2,\"closeHandlerFaults\":1}",
                StringComparison.Ordinal), health);

        // 单服部署：四个数全 0 时一个字节都不许变（脚本按固定字段解析 /healthz）
        string single = HealthProbe.Json(server.Snapshot() with
        { MeshLinks = 0, MeshCloses = 0, MeshFrameRejects = 0, MeshCloseFaults = 0 }, transport.BoundPort, draining: false);
        SelfTestSuite.Check("[117] 没有跨服通道时 /healthz 不出现 meshHealth",
            !single.Contains("meshHealth", StringComparison.Ordinal), single);

        // ── ③ /metrics 的两种形态都要有这四个数 ──
        var report = new MetricsReport(
            Handlers: Array.Empty<HandlerLatency>(), Persists: Array.Empty<PersistLatency>(),
            MaxMailboxDepth: 0, AvgMailboxDepth: 0, InFlightRpc: 0, RateLimited: 0, Kicked: 0,
            SlowConsumerDropped: 0, DedupeDropped: 0, DedupeEvicted: 0, MaxDedupeEntries: 0);
        string text = PrometheusText.Write(report, counters);
        SelfTestSuite.Check("[117] Prometheus 文本带 apex_mesh_links", text.Contains("apex_mesh_links 3", StringComparison.Ordinal), text);
        SelfTestSuite.Check("[117] Prometheus 文本带 apex_mesh_frame_rejects_total",
            text.Contains("apex_mesh_frame_rejects_total 2", StringComparison.Ordinal), text);
        string json = HealthProbe.MetricsJson(report);
        SelfTestSuite.Check("[117] /metrics 的 JSON 形态不带跨服（它归 /healthz）",
            !json.Contains("meshFrameRejects", StringComparison.Ordinal), json);

        // ── ④ 换转发表：旧的不再被订阅，新的被订阅，同一个对象设两次不会翻倍 ──
        var second = new FakeMesh();
        server.Forwarder = second;
        SelfTestSuite.CheckEq("[117] 换掉旧表后旧表不再有订阅者", mesh.Subscribers, 0);
        SelfTestSuite.CheckEq("[117] 新表有且只有一个订阅者", second.Subscribers, 1);
        mesh.Raise("logic-c", "旧表不该再触发");
        SelfTestSuite.CheckEq("[117] 旧表的断连不再计数", server.MeshClosesObserved, 2);

        server.Forwarder = second;
        SelfTestSuite.CheckEq("[117] 同一个对象重复设置不会重复订阅", second.Subscribers, 1);

        // ── ⑤ 订阅者抛异常不影响断连语义；计数照走 ──
        server.MeshLinkClosed += (_, _) => throw new InvalidOperationException("订阅者炸了");
        second.Raise("logic-d", "对端消失");
        SelfTestSuite.CheckEq("[117] 订阅者抛异常时计数照走", server.MeshClosesObserved, 3);
        SelfTestSuite.Check("[117] 订阅者抛异常会进日志（不是静默吞掉）",
            notices.Exists(n => n.Contains("宿主订阅者处理「logic-d」断连时抛出异常", StringComparison.Ordinal)), string.Join(" | ", notices));

        // ── ⑥ 真的 CrossServerNode 也实现了这套观测接口 ──
        await using var node = new Apex.CrossServer.CrossServerNode(new Apex.CrossServer.CrossServerOptions
        {
            NodeId = "obs-node",
            Secret = "observability-test-secret",
            ListenAddress = System.Net.IPAddress.Loopback,
        });
        await node.StartAsync().ConfigureAwait(false);
        ICrossServerForwarder? asForwarder = null;
        SelfTestSuite.Check("[117] CrossServerNode 能被当作观测源",
            node is IMeshObservability && asForwarder is null);
        var nodeStats = ((IMeshObservability)node).Snapshot();
        SelfTestSuite.Check("[117] 没有连接时四个数都是 0",
            nodeStats.Links == 0 && nodeStats.Closes == 0 && nodeStats.FrameRejects == 0 && nodeStats.CloseHandlerFaults == 0,
            nodeStats.ToString());

        // ── ⑦ 宿主释放后必须退订：留着的订阅是在回调一个已释放的 host ──
        var last = new FakeMesh();
        server.Forwarder = last;
        SelfTestSuite.CheckEq("[117] 释放之前有订阅者", last.Subscribers, 1);
        await server.DisposeAsync().ConfigureAwait(false);
        SelfTestSuite.CheckEq("[117] 释放之后订阅者被摘掉", last.Subscribers, 0);
    }
}
