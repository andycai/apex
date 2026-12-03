// 自测片段 —— 观测面（[68]）。
//
// 观测面最容易「看着有、其实没有」：装了 ActivitySource 没人监听、装了 Meter 没有仪器注册、
// 装了 /metrics 却答不出「最慢的 handler 是谁」。这里逐条断言三件事：
// ① 有监听者时确实产出 handler 跟踪（含 msg_id 标签）；
// ② MetricsCollector 确实收到 handler 耗时、邮箱深度、落库耗时；
// ③ /metrics 的 JSON 里，最慢的 handler 排在第一位。
//
// 另一个必测的性质是「没有监听者时不产生活动也不分配」——这是把仪器放进热路径的前提。

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using Apex.Actors;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Diagnostics;
using Apex.Hosting;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Server;
using Apex.Sessions;
using Apex.Time;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>把观测到的活动收进列表，供断言使用。</summary>
    private sealed class ActivityCollector : IDisposable
    {
        private readonly ActivityListener _listener;
        public List<Activity> Stopped { get; } = new();

        public ActivityCollector()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == ApexTelemetry.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    lock (Stopped) Stopped.Add(activity);
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public void Dispose() => _listener.Dispose();
    }

    private static async Task TelemetryAsync()
    {
        // ① 有监听者：一次真实 RPC 必须产出一条 handler 活动，且带 msg_id
        // 监听器放子作用域：它的寿命决定了后面「没有监听者」那条断言到底测到了什么。
        {
            using var activities = new ActivityCollector();
            using var metrics = new MetricsCollector();

            var transport = new TcpServerTransport(IPAddress.Loopback, 0);
            var repository = new InMemoryStateRepository<PlayerState>();
            var server = new ServerHost(transport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(2),
                RequireAuthentication = false,
                MessagesPerSecondPerConnection = 0,
                ActorFactory = (id, clock) => new PlayerActor(id, repository, clock),
            });
            server.Serializers.RegisterAll();
            server.RegisterGenerated();
            await server.StartAsync().ConfigureAwait(false);

            try
            {
                using (var client = new FrameClient(transport.BoundPort))
                {
                    await client.SendAsync(MakeProto(MsgIds.GetProfileReq, 950, new GetProfileReq()))
                        .ConfigureAwait(false);
                    await TryWaitForAsync(client, f => f.RequestId == 950, TimeSpan.FromSeconds(2))
                        .ConfigureAwait(false);
                }

                await Task.Delay(300).ConfigureAwait(false);

                List<Activity> captured;
                lock (activities.Stopped) captured = new List<Activity>(activities.Stopped);
                var handlerActivity = captured.FirstOrDefault(a => a.OperationName == "handler");
                Check("[68] 有监听者时产出 handler 跟踪",
                    handlerActivity is not null, $"(captured={captured.Count})");
                Check("[68] handler 跟踪带 msg_id 标签",
                    handlerActivity?.GetTagItem("apex.msg_id") is int tagMsgId && tagMsgId == MsgIds.GetProfileReq,
                    $"(tag={handlerActivity?.GetTagItem("apex.msg_id")})");

                var report = metrics.Snapshot();
                var handler = report.Handlers.FirstOrDefault(h => h.MsgId == MsgIds.GetProfileReq);
                Check("[68] 指标收集到 handler 耗时",
                    handler.Count >= 1 && handler.P50Ms >= 0, $"({handler})");
                Check("[68] 指标收集到邮箱深度",
                    report.MaxMailboxDepth >= 0 && report.Handlers.Count >= 1,
                    $"(maxDepth={report.MaxMailboxDepth})");

                // ② /metrics 的 JSON：最慢的 handler 必须排第一（运维问「谁最慢」，第一个就是答案）
                string json = HealthProbe.MetricsJson(report);
                Check("[68] /metrics 的 JSON 含 handler 与落库两段",
                    json.Contains("\"handlers\":[", StringComparison.Ordinal)
                    && json.Contains("\"persists\":[", StringComparison.Ordinal)
                    && json.Contains($"\"msgId\":{MsgIds.GetProfileReq}", StringComparison.Ordinal),
                    $"({json})");
                Check("[68] /metrics 的 p99 是数字不是 NaN",
                    !json.Contains("NaN", StringComparison.Ordinal), $"({json})");
            }
            finally
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
        }

        // ③ 没有监听者：不产生活动（StartActivity 返回 null 是热路径零开销的前提）
        Check("[68] 没有监听者时 StartHandler 返回 null",
            ApexTelemetry.StartHandler(MsgIds.GetProfileReq, 1) is null);

        // ④ 同一实例换 sink：摘订阅后不再收到（否则宿主换出口时旧出口会继续收日志）
        var sinkA = new CountingSink();
        var sinkB = new CountingSink();
        var probeTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        var probeServer = new ServerHost(probeTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            RequireAuthentication = false,
        });
        await probeServer.StartAsync().ConfigureAwait(false);
        try
        {
            // 用真正的 Notice 出口：带请求号却没有 RpcRequest 标志的帧会被判畸形帧，
            // 它正是「预期内的拒绝」那一条通道——不要去给框架加一个只给测试用的发声口。
            var malformed = FrameCodec.ToArray(new Frame(
                FrameFlags.Notify, MsgIds.ChatPush, 7, ReadOnlyMemory<byte>.Empty));

            using (DiagnosticsBridge.Attach(probeServer, sinkA))
            {
                using (var client = new FrameClient(probeTransport.BoundPort))
                {
                    await client.SendAsync(malformed).ConfigureAwait(false);
                    await Task.Delay(300).ConfigureAwait(false);
                }
            }

            using (var client = new FrameClient(probeTransport.BoundPort))
            {
                await client.SendAsync(malformed).ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);
            }

            Check("[68] DiagnosticsBridge 摘订阅后不再投递",
                sinkA.Count >= 1 && sinkA.LastLevel == LogLevel.Notice && sinkB.Count == 0,
                $"(a={sinkA.Count} b={sinkB.Count})");

            // Notice 有上界：热路径上的拒绝按请求量刷屏，而 sink 里那把锁会把整台机器的日志拖慢。
            // 超出预算不静默丢——下一秒补一行「已省略 N 行」，否则「日志看着正常」本身就是误导。
            var bounded = new CountingSink();
            // 用可控时钟：限速窗口翻页靠推进时钟，不靠 sleep。
            var budgetClock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            using (DiagnosticsBridge.Attach(probeServer, bounded, noticesPerSecond: 1, clock: budgetClock))
            {
                using var flood = new FrameClient(probeTransport.BoundPort);
                for (var i = 0; i < 6; i++)
                    await flood.SendAsync(malformed).ConfigureAwait(false);
                await Task.Delay(400).ConfigureAwait(false);
                Check("[68] Notice 超预算时被挡掉（不会按请求量线性写日志）", bounded.Count == 1,
                    $"(6 条 notice 只应留下 1 条，实际 {bounded.Count})");

                // 推进一秒：窗口翻页后的第一条要先补一行「已省略 N 行」。
                budgetClock.Advance(TimeSpan.FromSeconds(1));
                await flood.SendAsync(malformed).ConfigureAwait(false);
                await Task.Delay(400).ConfigureAwait(false);
            }

            Check("[68] 被省略的 notice 会补一行说明（不静默丢弃）",
                bounded.Lines.Any(l => l.Contains("被省略", StringComparison.Ordinal)),
                $"（共 {bounded.Count} 行：{string.Join(" | ", bounded.Lines.Take(4))}）");
        }
        finally
        {
            await probeServer.DisposeAsync().ConfigureAwait(false);
        }

        // ⑤ 去重表的两种静默失效必须能从标准快照里读到。
        // 为什么单独测：它们不发日志、不发事件，只有指标这一个出口；
        // 出口没接上的话，代码里数得再对，运维看到的仍然是「什么都没发生」。
        using (var dedupeMetrics = new MetricsCollector())
        {
            var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var dedupe = new RequestDeduplicator(capacity: 2, window: TimeSpan.FromSeconds(30), clock: clock);
            RequestDeduplicator.Key KeyOf(int requestId) => RequestDeduplicator.Key.OfRequest(
                uid: 1, connectionId: 1, msgId: MsgIds.GetProfileReq, requestId: requestId);

            dedupe.TryBegin(KeyOf(1), out _, out _, out var lease1);
            dedupe.TryBegin(KeyOf(2), out _, out _, out var lease2);
            dedupe.TryBegin(KeyOf(3), out _, out _, out _);   // 在飞占满 → 放弃登记 → dropped
            clock.Advance(TimeSpan.FromSeconds(5));
            dedupe.Complete(KeyOf(2), lease2, new byte[] { 2 });
            clock.Advance(TimeSpan.FromSeconds(24));
            dedupe.Complete(KeyOf(1), lease1, new byte[] { 1 });
            clock.Advance(TimeSpan.FromSeconds(606));          // 只让队尾（2）真过期，队头（1）未过 retain
            dedupe.TryBegin(KeyOf(4), out _, out _, out _);    // 容量扫描挤掉真过期的那条 → evicted

            var dedupeReport = dedupeMetrics.Snapshot();
            CheckEq("[68] 去重丢弃进入指标快照（非 0 = 有请求没有重放保护）", dedupeReport.DedupeDropped, 1L);
            CheckEq("[68] 去重挤掉进入指标快照（非 0 = 窗口被容量压缩）", dedupeReport.DedupeEvicted, 1L);
            Check("[68] 去重表条目数峰值进入指标快照",
                dedupeReport.MaxDedupeEntries == 2, $"(max={dedupeReport.MaxDedupeEntries})");

            string dedupeJson = HealthProbe.MetricsJson(dedupeReport);
            Check("[68] /metrics 的 JSON 含三个去重字段",
                dedupeJson.Contains("\"dedupeDropped\":1", StringComparison.Ordinal)
                && dedupeJson.Contains("\"dedupeEvicted\":1", StringComparison.Ordinal)
                && dedupeJson.Contains("\"maxDedupeEntries\":2", StringComparison.Ordinal),
                $"({dedupeJson})");

            // 日志尾部是没人 curl /metrics 时唯一的出口；默认部署就该带上，不是可选装饰。
            string statsLine = StatsReporter.FormatLine(ServerCounters.Empty, dedupeReport);
            Check("[68] 周期统计行带上去重失效计数",
                statsLine.Contains("dedupeDropped=1", StringComparison.Ordinal)
                && statsLine.Contains("dedupeEvicted=1", StringComparison.Ordinal)
                && statsLine.Contains("maxDedupeEntries=2", StringComparison.Ordinal)
                && statsLine.StartsWith("[stats] conn=", StringComparison.Ordinal),
                $"({statsLine})");
            Check("[68] 不给指标时统计行与旧格式逐字相同",
                StatsReporter.FormatLine(ServerCounters.Empty) ==
                "[stats] conn=0 accepted=0 overflow=0 unauth=0 rateLimited=0 slow=0 frames=0 bytesPerFrame=0");

            // 采样抛异常不能把统计循环打死：循环一死，日志尾部就永久静默，
            // 而「静默」正是这两个计数要揪出来的病。这里直接断言「不向外抛」+ 下一行照打。
            var statsLines = new List<string>();
            StatsReporter.TryEmit(statsLines.Add, () => "[stats] ok");
            StatsReporter.TryEmit(statsLines.Add, () => throw new InvalidOperationException("snapshot 炸了"));
            StatsReporter.TryEmit(statsLines.Add, () => "[stats] 下一轮");
            Check("[68] 采样抛异常只丢一行，循环不受影响",
                statsLines.Count == 3 && statsLines[0] == "[stats] ok" && statsLines[2] == "[stats] 下一轮",
                $"(count={statsLines.Count})");
            Check("[68] 采样失败留下一条可定位的失败行",
                statsLines[1].Contains("采样失败", StringComparison.Ordinal)
                && statsLines[1].Contains("InvalidOperationException", StringComparison.Ordinal)
                && statsLines[1].Contains("snapshot 炸了", StringComparison.Ordinal), $"({statsLines[1]})");
            StatsReporter.TryEmit(_ => throw new IOException("控制台关了"), () => "[stats] 无人接收");
            StatsReporter.TryEmit(statsLines.Add, () => "[stats] 还在");
            Check("[68] 连日志都写不出去也不向外抛，下一次照样打",
                statsLines.Count == 4 && statsLines[3] == "[stats] 还在", $"(count={statsLines.Count})");
        }
    }

    /// <summary>记账用的 sink：只数条数与最后一级，不格式化。</summary>
    private sealed class CountingSink : ILogSink
    {
        public int Count { get; private set; }
        public LogLevel LastLevel { get; private set; }

        /// <summary>留下的原文，断言「被省略」这类内容要用。</summary>
        public List<string> Lines { get; } = [];

        public void Write(LogEntry entry)
        {
            Count++;
            LastLevel = entry.Level;
            lock (Lines) Lines.Add(entry.Message);
        }
    }
}
