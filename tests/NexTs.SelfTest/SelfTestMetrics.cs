// 自测片段 —— 只读计数快照（[57]）。
//
// 计数器的价值全在「能被断言」：一个只写进日志的数字，出事时没人知道它是不是还在跳。
// 这里对四类事件各造一次真实触发，然后读 ServerHost.Snapshot() 看数字有没有动：
// 接入/断开、超限拒连、慢消费者断开、429（令牌桶与 handler 两条出口）。

using System.Net;
using NexTs.Actors;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Hosting;
using NexTs.Persistence;
using NexTs.Protocol;
using NexTs.Routing;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

public static partial class SelfTestSuite
{
    /// <summary>让目标消息直接抛限速异常：验证「handler 抛 429」这条出口也计数。</summary>
    private sealed class ThrowRateLimitMiddleware : IMessageMiddleware
    {
        private readonly int _msgId;

        public ThrowRateLimitMiddleware(int msgId) => _msgId = msgId;

        public ValueTask InvokeAsync(Session session, MessageContext ctx, MessageDelegate next, CancellationToken ct)
            => ctx.MsgId == _msgId
                ? throw new RateLimitedException("自测注入的限速")
                : next(session, ctx, ct);
    }

    private static async Task MetricsSnapshotAsync()
    {
        // ① 连接与拒绝：MaxConnections=1 + 入站队列 2 格 + 每个请求慢 200ms
        var mTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        var mServer = new ServerHost(mTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            RequireAuthentication = false,
            MaxConnections = 1,
            InboundQueueCapacity = 2,
            MessagesPerSecondPerConnection = 0, // 别让限速抢先把它断掉，这里只测计数
            ActorFactory = (id, clock) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), clock),
        });
        mServer.Middlewares.Add(new SlowMiddleware(MsgIds.GetProfileReq, TimeSpan.FromMilliseconds(200)));
        mServer.RebuildPipeline();
        mServer.Serializers.RegisterAll();
        mServer.RegisterGenerated();
        await mServer.StartAsync().ConfigureAwait(false);

        var start = mServer.Snapshot();
        Check("[57] 启动时计数全零",
            start.Connections == 0 && start.Accepted == 0 && start.RejectedOverflow == 0
            && start.RateLimited == 0 && start.SlowConsumerDropped == 0,
            $"({start})");

        // 慢消费者：8 帧灌进 2 格队列，必然触发 Overflow -> Detach
        try
        {
            using var flood = new FrameClient(mTransport.BoundPort);
            for (int i = 0; i < 8; i++)
                await flood.SendAsync(MakeProto(MsgIds.GetProfileReq, 920 + i, new GetProfileReq()))
                    .ConfigureAwait(false);
            await Task.Delay(500).ConfigureAwait(false);
        }
        catch (Exception) { /* 被踢是预期结果 */ }
        await Task.Delay(300).ConfigureAwait(false);

        var afterFlood = mServer.Snapshot();
        Check("[57] 慢消费者断开计入 slowConsumerDropped 且名额已归还",
            afterFlood.SlowConsumerDropped >= 1 && afterFlood.Connections == 0 && afterFlood.Accepted >= 1,
            $"({afterFlood})");

        // 超限拒连：先占满唯一名额，再来一条必须被拒且计入 overflow
        using var hold = new FrameClient(mTransport.BoundPort);
        await Task.Delay(200).ConfigureAwait(false);
        var held = mServer.Snapshot();
        Check("[57] 接入一条连接后 connections=1",
            held.Connections == 1 && held.Accepted >= 1, $"({held})");

        try
        {
            using var other = new FrameClient(mTransport.BoundPort);
            await other.SendAsync(MakeProto(MsgIds.GetProfileReq, 921, new GetProfileReq())).ConfigureAwait(false);
            await Task.Delay(200).ConfigureAwait(false);
        }
        catch (Exception) { /* 连上就被关 = 被拒 */ }
        await Task.Delay(200).ConfigureAwait(false);

        var capped = mServer.Snapshot();
        Check("[57] 超限拒连计入 rejectedOverflow 且 live 连接数不超上限",
            capped.RejectedOverflow >= 1 && capped.Connections == 1, $"({capped})");

        // /healthz 的响应体必须带同一份数字（探针只是读，不是另一个计数器）
        string json = HealthProbe.Json(capped, 1234, draining: mServer.IsDraining);
        Check("[57] /healthz 的 JSON 与快照一致",
            json.Contains($"\"connections\":{capped.Connections}", StringComparison.Ordinal)
            && json.Contains($"\"rejectedOverflow\":{capped.RejectedOverflow}", StringComparison.Ordinal)
            && json.Contains("\"gamePort\":1234", StringComparison.Ordinal),
            $"({json})");
        // 分配归因的两个数必须在探针上：服务端跑在别的进程里时，这是唯一能读到的地方
        Check("[57] /healthz 带帧数与累计分配",
            capped.Frames > 0 && capped.AllocatedBytes > 0
            && json.Contains($"\"frames\":{capped.Frames}", StringComparison.Ordinal)
            && json.Contains($"\"allocatedBytes\":{capped.AllocatedBytes}", StringComparison.Ordinal),
            $"(frames={capped.Frames} alloc={capped.AllocatedBytes})");

        await mServer.DisposeAsync().ConfigureAwait(false);

        // ② 429 的两条出口：令牌桶（这里）与 handler 抛异常（下一台）
        var rTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        var rServer = new ServerHost(rTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            RequireAuthentication = false,
            MessagesPerSecondPerConnection = 1,
            MessageBurst = 1,
            ActorFactory = (id, clock) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), clock),
        });
        rServer.Serializers.RegisterAll();
        rServer.RegisterGenerated();
        await rServer.StartAsync().ConfigureAwait(false);

        try
        {
            using var spam = new FrameClient(rTransport.BoundPort);
            for (int i = 0; i < 5; i++)
                await spam.SendAsync(MakeProto(MsgIds.GetProfileReq, 930 + i, new GetProfileReq()))
                    .ConfigureAwait(false);
            await Task.Delay(400).ConfigureAwait(false);
        }
        catch (Exception) { /* 被限速不影响计数 */ }

        var throttled = rServer.Snapshot();
        Check("[57] 令牌桶拒绝计入 rateLimited", throttled.RateLimited >= 1, $"({throttled})");
        await rServer.DisposeAsync().ConfigureAwait(false);

        var tTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        var tServer = new ServerHost(tTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            RequireAuthentication = false,
            MessagesPerSecondPerConnection = 0, // 只留 handler 这条出口
            ActorFactory = (id, clock) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), clock),
        });
        tServer.Middlewares.Add(new ThrowRateLimitMiddleware(MsgIds.GetProfileReq));
        tServer.RebuildPipeline();
        tServer.Serializers.RegisterAll();
        tServer.RegisterGenerated();
        await tServer.StartAsync().ConfigureAwait(false);

        Frame? errorReply = null;
        try
        {
            using var client = new FrameClient(tTransport.BoundPort);
            await client.SendAsync(MakeProto(MsgIds.GetProfileReq, 940, new GetProfileReq()))
                .ConfigureAwait(false);
            errorReply = await TryWaitForAsync(client, f => f.RequestId == 940, TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);
        }
        catch (Exception) { /* 下面的断言会给结论 */ }

        var thrown = tServer.Snapshot();
        int replyCode = errorReply is { } r2 ? ErrorPayload.Decode(r2.Payload.Span).Code : -1;
        Check("[57] handler 抛限速也计入 rateLimited（对端同时拿到 429）",
            thrown.RateLimited >= 1 && replyCode == ErrorCodes.RateLimited,
            $"({thrown}, code={replyCode})");
        await tServer.DisposeAsync().ConfigureAwait(false);
    }
}
