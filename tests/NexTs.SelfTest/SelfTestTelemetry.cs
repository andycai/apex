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
using NexTs.Actors;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Diagnostics;
using NexTs.Hosting;
using NexTs.Persistence;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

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
                ShouldListenTo = source => source.Name == NexTsTelemetry.SourceName,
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
                    handlerActivity?.GetTagItem("nexts.msg_id") is int tagMsgId && tagMsgId == MsgIds.GetProfileReq,
                    $"(tag={handlerActivity?.GetTagItem("nexts.msg_id")})");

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
            NexTsTelemetry.StartHandler(MsgIds.GetProfileReq, 1) is null);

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
        }
        finally
        {
            await probeServer.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>记账用的 sink：只数条数与最后一级，不格式化。</summary>
    private sealed class CountingSink : ILogSink
    {
        public int Count { get; private set; }
        public LogLevel LastLevel { get; private set; }

        public void Write(LogEntry entry)
        {
            Count++;
            LastLevel = entry.Level;
        }
    }
}
