// 自测片段 —— 去重账本分片（S0-6）与 D1「窗口外一律拒绝」。
// 两条判据分开写：分片是「一片满只伤一片、而且看得见」，D1 是「出窗口的同键重发
// 不重放、不重新执行，回可重试错误」。

using System.Net;
using Apex.Actors;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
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
}
