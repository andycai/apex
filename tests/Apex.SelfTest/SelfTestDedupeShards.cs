// 自测片段 —— 去重账本分片（S0-6）与 D1「窗口外一律拒绝」。
// 两条判据分开写：分片是「一片满只伤一片、而且看得见」，D1 是「出窗口的同键重发
// 不重放、不重新执行，回可重试错误」。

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
    private static Task DedupeShardsAsync()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        // ── ① 分片：一片满只伤一片，而且满得看得见 ──
        var sharded = new RequestDeduplicator(capacity: 1024, window: TimeSpan.FromSeconds(30), clock: clock);
        CheckEq("[S0-6] 1024 条切成 16 片（每片 64 条）", sharded.ShardCount, 16);

        const long hot = 7;
        var hotShard = sharded.ShardOfConnection(hot);
        for (int requestId = 1; requestId <= 64; requestId++)
        {
            sharded.TryBegin(
                RequestDeduplicator.Key.OfRequest(uid: 1, connectionId: hot, msgId: MsgIds.AddCoinsReq, requestId: requestId),
                out _);
        }

        CheckEq("[S0-6] 塞满后条目数停在该片容量（硬上限没被撑破）", sharded.Count, 64);
        Check("[S0-6] 片满之后的新请求仍然被执行（只是不进表）",
            sharded.TryBegin(
                RequestDeduplicator.Key.OfRequest(1, hot, MsgIds.AddCoinsReq, 65), out _, out var fullOutcome)
            && fullOutcome == DedupeOutcome.Unregistered,
            $"(outcome={fullOutcome})");
        CheckEq("[S0-6] 满载这一片自己看得见（ShardDropped）", sharded.ShardDropped(hotShard), 1L);
        CheckEq("[S0-6] 满过一片就算一片（FullShardCount），不再静默", sharded.FullShardCount, 1);

        long cold = -1;
        for (long candidate = 100; candidate < 5000 && cold < 0; candidate++)
        {
            if (sharded.ShardOfConnection(candidate) != hotShard) cold = candidate;
        }
        Check("[S0-6] 找得到另一条落在别的分片上的连接", cold > 0, $"(hot 片 {hotShard}，cold 连接 {cold})");
        Check("[S0-6] 别的分片照常登记（一片满不牵连其他连接）",
            sharded.TryBegin(
                RequestDeduplicator.Key.OfRequest(1, cold, MsgIds.AddCoinsReq, 1), out _, out var coldOutcome)
            && coldOutcome == DedupeOutcome.First,
            $"(outcome={coldOutcome})");
        CheckEq("[S0-6] 别的分片没有被记成满",
            cold > 0 ? sharded.ShardDropped(sharded.ShardOfConnection(cold)) : -1L, 0L);
        CheckEq("[S0-6] FullShardCount 不会因为别处登记而虚增", sharded.FullShardCount, 1);
        CheckEq("[S0-6] 条目总数按分片汇总（64 + 1）", sharded.Count, 65);

        // ── ② D1：窗口外的同键重发 = 拒绝，不是「照旧执行」 ──
        var dedupe = new RequestDeduplicator(capacity: 8, window: TimeSpan.FromSeconds(30), clock: clock);
        var key = RequestDeduplicator.Key.OfRequest(
            uid: 1, connectionId: 1, msgId: MsgIds.AddCoinsReq, requestId: 9);
        Check("[S0-6] 第一次照常执行",
            dedupe.TryBegin(key, out _, out var firstOutcome) && firstOutcome == DedupeOutcome.First,
            $"(outcome={firstOutcome})");
        dedupe.Complete(key, new byte[] { 1, 2, 3 });
        Check("[S0-6] 窗口内的重放仍是重放（D1 只改了窗口外的语义）",
            !dedupe.TryBegin(key, out var cached, out var replayOutcome)
            && replayOutcome == DedupeOutcome.Replay && cached is { Length: 3 },
            $"(outcome={replayOutcome})");

        clock.Advance(TimeSpan.FromSeconds(31));
        var started = dedupe.TryBegin(key, out var afterWindow, out var windowOutcome);
        Check("[S0-6] 窗口外的同键重发被拒（不重放、也不重新执行）",
            !started && windowOutcome == DedupeOutcome.Expired && afterWindow is null,
            $"(started={started}, outcome={windowOutcome})");
        CheckEq("[S0-6] 窗口外拒绝有独立计数", dedupe.Expired, 1L);
        CheckEq("[S0-6] 窗口外拒绝不算「放弃登记」", dedupe.Dropped, 0L);

        // 迟到的释放：ServerHost 有三处 ForgetDedupeAsync（在途满了 shed、handler 回了错误帧、
        // handler 抛非 OutcomeUnknown 异常），都带着原租约。若它们能删掉过期条目，
        // 同一个令牌立刻变回「第一次见」——下一次重发就会再执行一次（双扣）。
        dedupe.Forget(key);
        Check("[S0-6] 窗口外的迟到 Forget 不删墓碑（再发仍是 Expired，不是 First）",
            !dedupe.TryBegin(key, out _, out var afterForgetOutcome)
            && afterForgetOutcome == DedupeOutcome.Expired,
            $"(outcome={afterForgetOutcome})");
        var inWindow = RequestDeduplicator.Key.OfRequest(
            uid: 1, connectionId: 2, msgId: MsgIds.AddCoinsReq, requestId: 10);
        dedupe.TryBegin(inWindow, out _, out _);
        dedupe.Forget(inWindow);
        Check("[S0-6] 窗口内的 Forget 照旧释放（只拦窗口外那一段）",
            dedupe.TryBegin(inWindow, out _, out var inWindowOutcome)
            && inWindowOutcome == DedupeOutcome.First, $"(outcome={inWindowOutcome})");

        // ── ③ 满表放弃登记：次数可读（ShardDropped / FullShardCount），日志每个分片一行原文 ──
        var log = new StringWriter();
        var previousError = Console.Error;
        Console.SetError(log);
        try
        {
            var loud = new RequestDeduplicator(capacity: 1024, window: TimeSpan.FromSeconds(30), clock: clock);
            for (int requestId = 1; requestId <= 64; requestId++)
                loud.TryBegin(RequestDeduplicator.Key.OfRequest(1, hot, MsgIds.AddCoinsReq, requestId), out _);
            loud.TryBegin(RequestDeduplicator.Key.OfRequest(1, hot, MsgIds.AddCoinsReq, 65), out _, out _);
            loud.TryBegin(RequestDeduplicator.Key.OfRequest(1, hot, MsgIds.AddCoinsReq, 66), out _, out _);

            string[] lines = log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            CheckEq("[S0-6] 满表日志每个分片只打一行（不是每丢一条刷一行）",
                lines.Count(l => l.Contains("[dedupe] 分片", StringComparison.Ordinal)), 1);
            Check("[S0-6] 日志原文能定位分片与在飞条数",
                log.ToString().Contains($"[dedupe] 分片 {hotShard}/16 已满（在飞 64 条 ≥ 64）", StringComparison.Ordinal),
                $"({log.ToString().Trim()})");
            CheckEq("[S0-6] 同一个分片两次放弃登记都数得出来（ShardDropped）",
                loud.ShardDropped(hotShard), 2L);
            CheckEq("[S0-6] 满过一片就算一片（FullShardCount 不因丢两次而虚增）", loud.FullShardCount, 1);
        }
        finally
        {
            Console.SetError(previousError);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// D1 走完整条管线：出窗口的同键重发必须拿到可重试的错误码，而不是又执行一次。
    /// 只断言去重表自己的返回值不够——真正会伤到玩家的是「服务端照旧执行了」。
    /// </summary>
    private static async Task ExpiredIdemTokenIsRejectedAsync()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var repo = new InMemoryStateRepository<PlayerState>();
        var server = new ServerHost(transport, new ServerOptions
        {
            Clock = clock,
            // RpcTimeout 要足够大：下面会把时钟整段推进 31 秒，超时判定不能因此误伤。
            RpcTimeout = TimeSpan.FromMinutes(10),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            RequestDeduplicationWindow = TimeSpan.FromSeconds(30),
            ActorFactory = (id, c) => new PlayerActor(id, repo, c, TimeSpan.FromMilliseconds(60)),
        });
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);

        const long token = 8801;
        long uid;
        using (var client = new FrameClient(transport.BoundPort))
        {
            await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("expired-token")))
                .ConfigureAwait(false);
            var login = await client.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "expired login").ConfigureAwait(false);
            uid = G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId;

            await client.SendAsync(MakeProtoWithToken(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 }, token))
                .ConfigureAwait(false);
            var first = await client.WaitForAsync(
                f => f.RequestId == 2 && f.MsgId == MsgIds.AddCoinsRes, "expired first add").ConfigureAwait(false);
            CheckEq("[S0-6] 窗口内第一次照常执行",
                AddCoinsRes.Parser.ParseFrom(first.Payload.ToArray()).Coins, 1L);

            // 出了幂等窗口之后，同一个幂等键重发：必须被拒，且服务端没有再加一次币。
            clock.Advance(TimeSpan.FromSeconds(31));
            await client.SendAsync(MakeProtoWithToken(MsgIds.AddCoinsReq, 3, new AddCoinsReq { Delta = 1 }, token))
                .ConfigureAwait(false);
            var rejected = await client.WaitForAsync(f => f.RequestId == 3, "expired replay").ConfigureAwait(false);
            Check("[S0-6] 窗口外的重发回的是错误帧（不重新执行）",
                rejected.IsError, $"(msg={rejected.MsgId}, flags={rejected.Flags})");
            CheckEq("[S0-6] 错误码是可重试的那一档（503，客户端该退避后换键重试）",
                ErrorPayload.Decode(rejected.Payload.Span).Code, ErrorCodes.Unavailable);
        }

        await server.DisposeAsync().ConfigureAwait(false);
        await Task.Delay(150).ConfigureAwait(false); // 等最后一次落库
        var final = await repo.LoadAsync(StateKey.Of(ActorId.Player(uid)), CancellationToken.None).ConfigureAwait(false);
        CheckEq("[S0-6] 被拒的那次没有加币（账目没变）", final?.State.Coins ?? -1, 1L);
    }

    /// <summary>
    /// 连接级去重（没带 IdemToken，键是 uid + connectionId + msgId + requestId）也必须走 D1：
    /// 窗口外同号重发回可重试错误帧，而不是再执行一次。
    /// 只测玩家级那条路不够——两条分支的键不同、拒绝分支也是各写一遍，漏一条就是一条双扣通道。
    /// </summary>
    private static async Task ExpiredRequestIdIsRejectedAsync()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var repo = new InMemoryStateRepository<PlayerState>();
        // 读数出口：与探针/统计行走的是同一个 MeterListener。既然报告里拿 dedupeExpired
        // 当「有多少客户端在拿窗口外的键重试」的唯一信号，就得有人证明这条线是通的。
        using var metrics = new MetricsCollector();
        var server = new ServerHost(transport, new ServerOptions
        {
            Clock = clock,
            RpcTimeout = TimeSpan.FromMinutes(10),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            RequestDeduplicationWindow = TimeSpan.FromSeconds(30),
            ActorFactory = (id, c) => new PlayerActor(id, repo, c, TimeSpan.FromMilliseconds(60)),
        });
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);

        long uid;
        using (var client = new FrameClient(transport.BoundPort))
        {
            await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("expired-request-id")))
                .ConfigureAwait(false);
            var login = await client.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "request-id login").ConfigureAwait(false);
            uid = G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId;

            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 }))
                .ConfigureAwait(false);
            var first = await client.WaitForAsync(
                f => f.RequestId == 2 && f.MsgId == MsgIds.AddCoinsRes, "request-id first add").ConfigureAwait(false);
            CheckEq("[S0-6] 连接级：窗口内第一次照常执行",
                AddCoinsRes.Parser.ParseFrom(first.Payload.ToArray()).Coins, 1L);

            // 出窗口后同一个 RequestId 重发：键还是同一个，必须被拒。
            long expiredBaseline = metrics.Snapshot().DedupeExpired;
            clock.Advance(TimeSpan.FromSeconds(31));
            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 }))
                .ConfigureAwait(false);
            var rejected = await client.WaitForAsync(f => f.RequestId == 2, "request-id expired replay")
                .ConfigureAwait(false);
            Check("[S0-6] 连接级：窗口外的同号重发回错误帧（不重新执行）", rejected.IsError,
                $"(msg={rejected.MsgId}, flags={rejected.Flags})");
            CheckEq("[S0-6] 连接级：错误码同样是可重试的 503",
                ErrorPayload.Decode(rejected.Payload.Span).Code, ErrorCodes.Unavailable);

            // 接线了 ≠ 验过了：拒绝动作必须真的落到读数出口上，运维才看得见「客户端在窗口外重试」。
            long expiredCount = metrics.Snapshot().DedupeExpired;
            CheckEq("[S0-6] 窗口外被拒让 dedupeExpired 计数 +1（由读数出口读到，不看内部字段）",
                expiredCount - expiredBaseline, 1L);
            string metricsJson = HealthProbe.MetricsJson(metrics.Snapshot());
            Check("[S0-6] /metrics 的 JSON 里 dedupeExpired 是 1（一次窗口外拒绝只记一次，编码也通了）",
                metricsJson.Contains("\"dedupeExpired\":1", StringComparison.Ordinal),
                $"(读数={expiredCount}, {metricsJson})");
            // 三个出口都读 report.DedupeExpired：快照、JSON、Prometheus。少接一个，
            // 「客户端在窗口外重试」这件事就会在某个出口上恒为 0（这次真的接漏了一处）。
            string prometheus = PrometheusText.Write(metrics.Snapshot());
            Check("[S0-6] Prometheus 文本里的 apex_dedupe_expired_total 是 1",
                prometheus.Contains("apex_dedupe_expired_total 1", StringComparison.Ordinal),
                $"(读数={expiredCount}, {prometheus.Split('\n').FirstOrDefault(l => l.StartsWith("apex_dedupe_expired_total", StringComparison.Ordinal))})");

            // 新请求号 = 新幂等键（本连接上）= 照常执行，这证明「拒绝」不是把整条连接关死。
            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 3, new AddCoinsReq { Delta = 1 }))
                .ConfigureAwait(false);
            var fresh = await client.WaitForAsync(
                f => f.RequestId == 3 && f.MsgId == MsgIds.AddCoinsRes, "request-id new key").ConfigureAwait(false);
            CheckEq("[S0-6] 连接级：换个新键重提成功（只成功这一次）",
                AddCoinsRes.Parser.ParseFrom(fresh.Payload.ToArray()).Coins, 2L);
        }

        await server.DisposeAsync().ConfigureAwait(false);
        await Task.Delay(150).ConfigureAwait(false);
        var final = await repo.LoadAsync(StateKey.Of(ActorId.Player(uid)), CancellationToken.None).ConfigureAwait(false);
        CheckEq("[S0-6] 连接级：被拒的那次没有加币（1 + 新键的 1）", final?.State.Coins ?? -1, 2L);
    }
}
