using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Apex.Distribution;
using Apex.Diagnostics;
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
/// <para>
/// 最后一组用**真节点接真宿主**：早先所有断言都发生在「假转发表」上，而生产里那个
/// 假对象（既转发又观测）根本不存在——于是「装上了观测源」这件事本身没被测过。
/// </para>
/// </summary>
internal static class SelfTestMeshObservability
{
    /// <summary>一个既能转发、又能「断链路」的假观测源。</summary>
    private sealed class FakeMesh : ICrossServerForwarder, IMeshObservability
    {
        private Action<string, string>? _closed;

        /// <summary>被投递出去的关闭次数（用来断言「只订阅一次」）。</summary>
        public int Delivered;

        public MeshStats Stats = MeshStats.Empty;

        public int Subscribers { get; private set; }

        public event Action<string, string>? LinkClosed
        {
            add { Subscribers++; _closed += value; }
            remove { Subscribers--; _closed -= value; }
        }

        /// <summary>
        /// 模拟对端断连。**同时改 Stats**：不这样的话，「没有订阅者时也计数」那条断言
        /// 会对着一个从不变化的对象做比较——删掉实现也不会红。
        /// </summary>
        public void Raise(string node, string reason)
        {
            Stats = Stats with { Closes = Stats.Closes + 1 };
            var handler = _closed;
            if (handler is null) return;
            Delivered++;
            handler(node, reason);
        }

        public Task<ForwardedReply> ForwardAsync(
            string targetNode, int msgId, long idemToken, ReadOnlyMemory<byte> payload, long uid, CancellationToken ct)
            => Task.FromResult(ForwardedReply.Failure("测试桩不转发"));

        public MeshStats Snapshot() => Stats;
    }

    public static async Task RunAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var server = new ServerHost(transport, new ServerOptions());
        server.Serializers.RegisterAll();
        await server.StartAsync().ConfigureAwait(false);

        var notices = new List<string>();
        server.Notice += notices.Add;
        int pushes = 0;
        server.MeshLinkClosed += (_, _) => Interlocked.Increment(ref pushes);

        // ── ① 装在宿主上之后：断连要进日志、进计数、进事件 ──
        var mesh = new FakeMesh();
        server.MeshObservability = mesh;
        SelfTestSuite.Check("[117] 装上观测源后宿主的字段指向它", ReferenceEquals(server.MeshObservability, mesh));

        mesh.Raise("logic-b", "对端已关闭连接");
        SelfTestSuite.Check("[117] 断连进日志（含对端名与原因）",
            notices.Exists(n => n.Contains("与节点「logic-b」的链路关闭：对端已关闭连接", StringComparison.Ordinal)));
        SelfTestSuite.CheckEq("[117] 断连进计数", server.MeshClosesObserved, 1);
        SelfTestSuite.CheckEq("[117] 断连进宿主事件", Volatile.Read(ref pushes), 1);

        // 握手前进来的连接没有节点名：日志里不能是空引号
        mesh.Raise("", "握手超时");
        SelfTestSuite.Check("[117] 没报节点名的对端在日志里有替代说法",
            notices.Exists(n => n.Contains("（未报名的对端）", StringComparison.Ordinal)));

        // ── ② 快照把四个数（以及「装没装」）贴到 ServerCounters 上 ──
        mesh.Stats = new MeshStats(Links: 3, FrameRejects: 2, Closes: 9, CloseHandlerFaults: 1);
        var counters = server.Snapshot();
        SelfTestSuite.CheckEq("[117] /healthz 的计数带跨服链路数", counters.MeshLinks, 3);
        SelfTestSuite.CheckEq("[117] 计数带验签拒绝数（安全信号）", counters.MeshFrameRejects, 2);
        SelfTestSuite.CheckEq("[117] 计数带关闭数", counters.MeshCloses, 9);
        SelfTestSuite.CheckEq("[117] 计数带订阅者故障数", counters.MeshCloseFaults, 1);
        SelfTestSuite.Check("[117] 计数里有『装没装观测源』这一位", counters.MeshAttached);

        string health = HealthProbe.Json(counters, transport.BoundPort, draining: false);
        SelfTestSuite.Check("[117] /healthz 出现 meshHealth 段",
            health.Contains("\"meshHealth\":{\"links\":3,\"closes\":9,\"frameRejects\":2,\"closeHandlerFaults\":1}",
                StringComparison.Ordinal), health);

        // 装了、但四个数还全零（刚启动、对端没连上来）——这一段必须出现，
        // 否则运维分不出「没装通道」与「装了但连不上」。
        string fresh = HealthProbe.Json(server.Snapshot() with
        { MeshLinks = 0, MeshCloses = 0, MeshFrameRejects = 0, MeshCloseFaults = 0 }, transport.BoundPort, draining: false);
        SelfTestSuite.Check("[117] 装了但还没连上时 meshHealth 照样出现（四个 0）",
            fresh.Contains("\"meshHealth\":{\"links\":0,\"closes\":0,\"frameRejects\":0,\"closeHandlerFaults\":0}",
                StringComparison.Ordinal), fresh);

        // 单服：一个字节都不许多（脚本按固定字段解析 /healthz）
        string single = HealthProbe.Json(server.Snapshot() with { MeshAttached = false }, transport.BoundPort, draining: false);
        SelfTestSuite.Check("[117] 没装观测源时 /healthz 不出现 meshHealth",
            !single.Contains("meshHealth", StringComparison.Ordinal), single);
        SelfTestSuite.Check("[117] 没装观测源时周期日志没有 mesh 字段",
            !StatsReporter.FormatLine(counters with { MeshAttached = false }).Contains("meshLinks", StringComparison.Ordinal));
        SelfTestSuite.Check("[117] 装了观测源时周期日志有 mesh 字段",
            StatsReporter.FormatLine(counters).Contains("meshCloses=9", StringComparison.Ordinal));

        // ── ③ /metrics：装没装是可断言的（Gauge 恒在，值是 0/1） ──
        var report = Report();
        string text = PrometheusText.Write(report, counters);
        SelfTestSuite.Check("[117] Prometheus 文本带 apex_mesh_links", text.Contains("apex_mesh_links 3", StringComparison.Ordinal), text);
        SelfTestSuite.Check("[117] Prometheus 文本带 apex_mesh_frame_rejects_total",
            text.Contains("apex_mesh_frame_rejects_total 2", StringComparison.Ordinal), text);
        SelfTestSuite.Check("[117] Prometheus 用 apex_mesh_installed 声明装没装",
            text.Contains("apex_mesh_installed 1", StringComparison.Ordinal), text);
        SelfTestSuite.Check("[117] 没装观测源时 apex_mesh_installed 是 0",
            PrometheusText.Write(report, counters with { MeshAttached = false })
                .Contains("apex_mesh_installed 0", StringComparison.Ordinal));
        SelfTestSuite.Check("[117] /metrics 的 JSON 形态不带跨服（它归 /healthz）",
            !HealthProbe.MetricsJson(report).Contains("meshFrameRejects", StringComparison.Ordinal));

        // ── ④ 换观测源：旧的不再被订阅，新的被订阅，同一个对象设两次不会投递两次 ──
        var second = new FakeMesh();
        server.MeshObservability = second;
        SelfTestSuite.CheckEq("[117] 换掉旧源后旧源不再有订阅者", mesh.Subscribers, 0);
        SelfTestSuite.CheckEq("[117] 新源有且只有一个订阅者", second.Subscribers, 1);

        long before = server.MeshClosesObserved;
        mesh.Raise("logic-c", "旧源不该再触发");
        SelfTestSuite.CheckEq("[117] 旧源断连不再被宿主看到", server.MeshClosesObserved, before);

        // 同一个对象设两次：若订阅了两次，这一次关闭会被投递两次
        server.MeshObservability = second;
        second.Delivered = 0;
        second.Raise("logic-c2", "重复设置之后");
        SelfTestSuite.CheckEq("[117] 同一个对象设两次也只投递一次", second.Delivered, 1);
        SelfTestSuite.CheckEq("[117] 同一个对象设两次只计一次", server.MeshClosesObserved, before + 1);
        SelfTestSuite.CheckEq("[117] 同一个对象设两次不会让订阅者数翻倍", second.Subscribers, 1);

        // ── ⑤ 订阅者抛异常不影响断连语义；计数照走 ──
        server.MeshLinkClosed += (_, _) => throw new InvalidOperationException("订阅者炸了");
        long beforeThrow = server.MeshClosesObserved;
        second.Raise("logic-d", "对端消失");
        SelfTestSuite.CheckEq("[117] 订阅者抛异常时计数照走", server.MeshClosesObserved, beforeThrow + 1);
        SelfTestSuite.Check("[117] 订阅者抛异常会进日志（不是静默吞掉）",
            notices.Exists(n => n.Contains("宿主订阅者处理「logic-d」断连时抛出异常", StringComparison.Ordinal)),
            string.Join(" | ", notices));

        // ── ⑥ 真节点接真宿主：这才是生产里的形状 ──
        // 生产里 Forwarder 是 CrossServerForwarder（只包出站客户端），观测源是 CrossServerNode。
        // 早先「装转发表 = 装观测源」的写法在这里必然失效：转发表不实现观测接口，一个数都看不到。
        await using var node = new Apex.CrossServer.CrossServerNode(new Apex.CrossServer.CrossServerOptions
        {
            NodeId = "obs-node",
            Secret = "observability-test-secret",
            ListenAddress = IPAddress.Loopback,
            HandshakeTimeout = TimeSpan.FromSeconds(2),
        });
        await node.StartAsync().ConfigureAwait(false);

        var liveTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using (var live = new ServerHost(liveTransport, new ServerOptions()))
        {
            live.Serializers.RegisterAll();
            await live.StartAsync().ConfigureAwait(false);
            var liveNotices = new List<string>();
            live.Notice += liveNotices.Add;
            // 故意只装观测源、不装转发表：这正是「转发表包不到入站那一半」的写实场景。
            live.MeshObservability = (IMeshObservability)node;

            var nodeCloses = ((IMeshObservability)node).Snapshot().Closes;
            // 一条连上就断的链路：对端在这个节点上留下一次关闭。
            using (var raw = new TcpClient())
            {
                await raw.ConnectAsync(IPAddress.Loopback, node.Port).ConfigureAwait(false);
                raw.Close();
            }

            // 关闭是异步发生的（对端 close 之后本端才读到 EOF），所以这里要等，不能立刻读。
            bool counted = await WaitUntilAsync(
                () => ((IMeshObservability)node).Snapshot().Closes > nodeCloses, TimeSpan.FromSeconds(5));
            var after = ((IMeshObservability)node).Snapshot();
            SelfTestSuite.Check("[117] 握手前就断开的连接也会被节点计为一次关闭",
                counted, $"closes {nodeCloses} → {after.Closes}");
            SelfTestSuite.Check("[117] 真节点接上宿主之后宿主真的收到了关闭事件",
                await WaitUntilAsync(() => live.MeshClosesObserved > 0, TimeSpan.FromSeconds(5)),
                $"observed={live.MeshClosesObserved}");
            SelfTestSuite.Check("[117] 真节点的关闭在宿主日志里留下了一行",
                liveNotices.Exists(n => n.Contains("[mesh] 与节点", StringComparison.Ordinal)),
                string.Join(" | ", liveNotices));
            SelfTestSuite.Check("[117] 真链路下 /healthz 出现 meshHealth", 
                HealthProbe.Json(live.Snapshot(), liveTransport.BoundPort, draining: false)
                    .Contains("\"meshHealth\":{", StringComparison.Ordinal));
        }

        // ── ⑦ 宿主释放后必须退订，且之后的设置被明确拒绝 ──
        var last = new FakeMesh();
        server.MeshObservability = last;
        SelfTestSuite.CheckEq("[117] 释放之前有订阅者", last.Subscribers, 1);
        await server.DisposeAsync().ConfigureAwait(false);
        SelfTestSuite.CheckEq("[117] 释放之后订阅者被摘掉", last.Subscribers, 0);
        SelfTestSuite.Check("[117] 释放之后快照不说自己还装着观测源", !server.Snapshot().MeshAttached);

        server.MeshObservability = new FakeMesh();
        SelfTestSuite.Check("[117] 释放之后再装观测源会被明确拒绝（不是静默忽略）",
            notices.Exists(n => n.Contains("宿主已释放，不再接受观测源", StringComparison.Ordinal)),
            string.Join(" | ", notices));
    }

    /// <summary>等到条件成立或超时；返回是否成立（等待类断言必须有时限，否则挂住而不是 FAIL）。</summary>
    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50).ConfigureAwait(false);
        }
        return condition();
    }

    private static MetricsReport Report() => new(
        Handlers: Array.Empty<HandlerLatency>(), Persists: Array.Empty<PersistLatency>(),
        MaxMailboxDepth: 0, AvgMailboxDepth: 0, InFlightRpc: 0, RateLimited: 0, Kicked: 0,
        SlowConsumerDropped: 0, DedupeDropped: 0, DedupeEvicted: 0, MaxDedupeEntries: 0);
}
