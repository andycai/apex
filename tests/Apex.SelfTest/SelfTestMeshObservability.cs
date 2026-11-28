using System;
using System.Collections.Generic;
using System.Linq;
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

        /// <summary>被退订过几次（与 Subscribers 一起才能分辨「退订了」和「订阅了两个又退了一个」）。</summary>
        public int Removed;

        public event Action<string, string>? LinkClosed
        {
            add { Subscribers++; _closed += value; }
            remove { Subscribers--; Removed++; _closed -= value; }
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
            health.Contains("\"meshHealth\":{\"links\":3,\"closes\":9,\"frameRejects\":2,\"closeHandlerFaults\":1,\"connectionRejects\":0}",
                StringComparison.Ordinal), health);

        // 装了、但四个数还全零（刚启动、对端没连上来）——这一段必须出现，
        // 否则运维分不出「没装通道」与「装了但连不上」。
        string fresh = HealthProbe.Json(server.Snapshot() with
        { MeshLinks = 0, MeshCloses = 0, MeshFrameRejects = 0, MeshCloseFaults = 0, MeshConnectionRejects = 0 },
            transport.BoundPort, draining: false);
        SelfTestSuite.Check("[117] 装了但还没连上时 meshHealth 照样出现（四个 0）",
            fresh.Contains("\"meshHealth\":{\"links\":0,\"closes\":0,\"frameRejects\":0,\"closeHandlerFaults\":0,\"connectionRejects\":0}",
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
        // 与 /healthz 同一口径：没装就一个跨服家族都不印，印 0 会让人去查「这些数是不是坏了」。
        string noMesh = PrometheusText.Write(report, counters with { MeshAttached = false });
        SelfTestSuite.Check("[117] 没装观测源时 /metrics 不出现跨服家族（只有 installed 这一行声明没装）",
            !noMesh.Contains("apex_mesh_links", StringComparison.Ordinal)
            && !noMesh.Contains("apex_mesh_closes_total", StringComparison.Ordinal)
            && !noMesh.Contains("apex_mesh_connection_rejects_total", StringComparison.Ordinal),
            noMesh);
        SelfTestSuite.Check("[117] 装了就出现超限拒绝这个家族（本端坐满与对端发错分开报）",
            text.Contains("apex_mesh_connection_rejects_total", StringComparison.Ordinal), text);
        // 「MetricsJson 里没有 mesh」这条断言是**同义反复**：那个入口根本不接受 mesh 字段，
        // 删掉实现它也不会红。换成有判别力的一条——加观测不许改动别的指标：
        // 装与不装两种输入下，除了跨服那几个家族，文本逐行相同。
        var withoutMesh = PrometheusText.Write(report, counters with { MeshAttached = false })
            // 用 Contains 而不是 StartsWith：`# HELP apex_mesh_...` / `# TYPE apex_mesh_...`
            // 这两行也属于跨服家族，只过滤值行会让两个数组差出 HELP/TYPE 的条数。
            .Split('\n').Where(l => !l.Contains("apex_mesh_", StringComparison.Ordinal)).ToArray();
        var withMesh = text.Split('\n').Where(l => !l.Contains("apex_mesh_", StringComparison.Ordinal)).ToArray();
        SelfTestSuite.Check("[117] 加观测不改动其它任何指标（除 apex_mesh_* 外逐行相同）",
            withoutMesh.Length == withMesh.Length && withoutMesh.SequenceEqual(withMesh),
            $"{withoutMesh.Length} vs {withMesh.Length}");

        // ── ④ 换观测源：旧的不再被订阅，新的被订阅，同一个对象设两次不会投递两次 ──
        var second = new FakeMesh();
        server.MeshObservability = second;
        SelfTestSuite.CheckEq("[117] 换掉旧源后旧源不再有订阅者", mesh.Subscribers, 0);
        SelfTestSuite.CheckEq("[117] 换源真的走了退订（不是靠订阅者自己消失）", mesh.Removed, 1);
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

        // ── ⑤a Notice 的订阅者也可能是坏的：日志通道炸了不能把计数和事件一起带走 ──
        // 这是审查点名的顺序问题：原来 Notice 在 try 之外、在计数之前，
        // 订阅者一抛就同时丢「这次断连的账」和所有 MeshLinkClosed 订阅者。
        var sawLinkClosed = 0;
        server.MeshLinkClosed += (_, _) => Interlocked.Increment(ref sawLinkClosed);
        // 用有名字的局部函数而不是 lambda：跑完要退订，否则后面任何一次 Notice 都会炸（实测过）。
        void BadNotice(string _) => throw new IOException("日志管道坏了");
        server.Notice += BadNotice;
        long beforeNoticeThrow = server.MeshClosesObserved;
        second.Raise("logic-e", "日志管道坏掉时的断连");
        SelfTestSuite.CheckEq("[117] 日志订阅者抛异常时计数照走", server.MeshClosesObserved, beforeNoticeThrow + 1);
        SelfTestSuite.CheckEq("[117] 日志订阅者抛异常时其它订阅者仍收到事件", sawLinkClosed, 1);
        server.Notice -= BadNotice;

        // ── ⑤b 连接数超上限：静默丢弃过是本次审查点名的 P1 —— 它必须是可数的 ──
        var tightLines = new List<string>();
        await using (var tight = new Apex.CrossServer.CrossServerNode(new Apex.CrossServer.CrossServerOptions
        {
            NodeId = "tight-node",
            Secret = "observability-test-secret",
            ListenAddress = IPAddress.Loopback,
            MaxConnections = 1,
            HandshakeTimeout = TimeSpan.FromSeconds(5),
        }))
        {
            tight.Log = tightLines.Add;
            await tight.StartAsync().ConfigureAwait(false);
            // 占满那一个名额：连上就握手，握手成功即占位。
            using var first = new TcpClient();
            await first.ConnectAsync(IPAddress.Loopback, tight.Port).ConfigureAwait(false);
            await Task.Delay(200).ConfigureAwait(false);
            using var overflow = new TcpClient();
            await overflow.ConnectAsync(IPAddress.Loopback, tight.Port).ConfigureAwait(false);
            bool rejected = await WaitUntilAsync(() => tight.ConnectionRejects > 0, TimeSpan.FromSeconds(5));
            SelfTestSuite.Check("[117] 超过 MaxConnections 的入站连接被计数（不是静默丢掉）", rejected,
                $"connectionRejects={tight.ConnectionRejects} links={tight.LiveConnections}");
            SelfTestSuite.Check("[117] 超限拒绝会进日志（运维要知道本端坐满了）",
                tightLines.Exists(l => l.Contains("入站连接数已达上限", StringComparison.Ordinal)),
                string.Join(" | ", tightLines));
            var tightStats = ((IMeshObservability)tight).Snapshot();
            SelfTestSuite.Check("[117] 超限拒绝进了快照的 connectionRejects，且与验签拒绝分开",
                tightStats.ConnectionRejects > 0 && tightStats.FrameRejects == 0,
                $"connectionRejects={tightStats.ConnectionRejects} frameRejects={tightStats.FrameRejects}");
        }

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
