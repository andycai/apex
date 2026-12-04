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
                out _, out _, out _);
        }

        CheckEq("[S0-6] 塞满后条目数停在该片容量（硬上限没被撑破）", sharded.Count, 64);
        Check("[S0-6] 片满之后的新请求仍然被执行（只是不进表）",
            sharded.TryBegin(
            RequestDeduplicator.Key.OfRequest(1, hot, MsgIds.AddCoinsReq, 65), out _, out var fullOutcome, out _)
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
                RequestDeduplicator.Key.OfRequest(1, cold, MsgIds.AddCoinsReq, 1), out _, out var coldOutcome, out _)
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
            dedupe.TryBegin(key, out _, out var firstOutcome, out var keyLease) && firstOutcome == DedupeOutcome.First,
            $"(outcome={firstOutcome})");
        dedupe.Complete(key, keyLease, new byte[] { 1, 2, 3 });
        Check("[S0-6] 窗口内的重放仍是重放（D1 只改了窗口外的语义）",
            !dedupe.TryBegin(key, out var cached, out var replayOutcome, out _)
            && replayOutcome == DedupeOutcome.Replay && cached is { Length: 3 },
            $"(outcome={replayOutcome})");

        clock.Advance(TimeSpan.FromSeconds(31));
        var started = dedupe.TryBegin(key, out var afterWindow, out var windowOutcome, out _);
        Check("[S0-6] 窗口外的同键重发被拒（不重放、也不重新执行）",
            !started && windowOutcome == DedupeOutcome.Expired && afterWindow is null,
            $"(started={started}, outcome={windowOutcome})");
        CheckEq("[S0-6] 窗口外拒绝有独立计数", dedupe.Expired, 1L);
        CheckEq("[S0-6] 窗口外拒绝不算「放弃登记」", dedupe.Dropped, 0L);

        // 迟到的释放：ServerHost 有三处 ForgetDedupeAsync（在途满了 shed、handler 回了错误帧、
        // handler 抛非 OutcomeUnknown 异常），都带着原租约。若它们能删掉过期条目，
        // 同一个令牌立刻变回「第一次见」——下一次重发就会再执行一次（双扣）。
        dedupe.Forget(key, keyLease);
        Check("[S0-6] 窗口外的迟到 Forget 不删墓碑（再发仍是 Expired，不是 First）",
            !dedupe.TryBegin(key, out _, out var afterForgetOutcome, out _)
            && afterForgetOutcome == DedupeOutcome.Expired,
            $"(outcome={afterForgetOutcome})");
        var inWindow = RequestDeduplicator.Key.OfRequest(
            uid: 1, connectionId: 2, msgId: MsgIds.AddCoinsReq, requestId: 10);
        dedupe.TryBegin(inWindow, out _, out _, out var inWindowLease);
        dedupe.Forget(inWindow, inWindowLease);
        Check("[S0-6] 窗口内的 Forget 照旧释放（只拦窗口外那一段）",
            dedupe.TryBegin(inWindow, out _, out var inWindowOutcome, out _)
            && inWindowOutcome == DedupeOutcome.First, $"(outcome={inWindowOutcome})");

        // ── ③ 满表放弃登记：次数可读（ShardDropped / FullShardCount），日志每个分片一行原文 ──
        var log = new StringWriter();
        var previousError = Console.Error;
        Console.SetError(log);
        try
        {
            var loud = new RequestDeduplicator(capacity: 1024, window: TimeSpan.FromSeconds(30), clock: clock);
            for (int requestId = 1; requestId <= 64; requestId++)
                loud.TryBegin(RequestDeduplicator.Key.OfRequest(1, hot, MsgIds.AddCoinsReq, requestId), out _, out _, out _);
            loud.TryBegin(RequestDeduplicator.Key.OfRequest(1, hot, MsgIds.AddCoinsReq, 65), out _, out _, out _);
            loud.TryBegin(RequestDeduplicator.Key.OfRequest(1, hot, MsgIds.AddCoinsReq, 66), out _, out _, out _);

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

    /// <summary>
    /// B3 五项（可控时钟）：进程内条目过期后是墓碑，且写入必须带代号。
    /// 旧实现里 Sweep 会删掉「执行中且已过期」的条目，于是同键重试重新登记成 First、
    /// 旧执行迟到的 Complete 还能把新执行的帧冲掉——⑥ 正是这一条。
    /// ① 执行中过窗口：同键重试 Expired，执行次数恒 1；
    /// ② 过窗口后迟到 Complete：Expired，且读不到旧帧；
    /// ③ 过窗口后 Forget：Expired；
    /// ④ 旧代号写不进新条目：B 写完 FRAME-B，A 用旧代号写 FRAME-A-LATE 必须 no-op；
    /// ⑤ 分片塞满「未过 retain 的墓碑」：新请求 Unregistered，墓碑仍在，同键仍 Expired；
    /// ⑥ 旧代号 CompleteWithoutReply 不得把重登记后的在飞条目改成「无事可回」；
    /// ⑦ 旧代号 Forget 不得删掉重登记后的新条目；
    /// ⑧ [G1-B3-P3] 淘汰队列里的陈旧位（同一个键重新登记后留下的旧位置）不得挡住 Sweep 回收后面的真墓碑。
    /// </summary>
    private static Task DedupeExpiryAndGenerationAsync()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        static RequestDeduplicator.Key KeyOf(int requestId) => RequestDeduplicator.Key.OfRequest(
            uid: 1, connectionId: 1, msgId: MsgIds.AddCoinsReq, requestId: requestId);

        // ① TryBegin → 窗口过期 → 同键 TryBegin = Expired，执行次数恒 1（旧代码会 First 并执行第 2 次）。
        {
            var d = new RequestDeduplicator(capacity: 8, window: TimeSpan.FromSeconds(30), clock: clock);
            var key = KeyOf(101);
            int executions = 0;
            if (d.TryBegin(key, out _, out var first, out _) && first == DedupeOutcome.First) executions++;
            clock.Advance(TimeSpan.FromSeconds(31));
            bool started = d.TryBegin(key, out var frame, out var outcome, out _);
            if (started) executions++;
            Check("[G1-B3] ① 执行中过窗口：同键重试 Expired，执行次数恒 1",
                !started && outcome == DedupeOutcome.Expired && frame is null && executions == 1,
                $"(started={started}, outcome={outcome}, executions={executions})");
        }

        // ② 过窗口后迟到 Complete(旧帧)：不得复活墓碑，也不得把旧帧写回去。
        {
            var d = new RequestDeduplicator(capacity: 8, window: TimeSpan.FromSeconds(30), clock: clock);
            var key = KeyOf(102);
            d.TryBegin(key, out _, out _, out var leaseA);
            clock.Advance(TimeSpan.FromSeconds(31));
            byte[] stale = "G1-STALE"u8.ToArray();
            d.Complete(key, leaseA, stale);
            bool started = d.TryBegin(key, out var frame, out var outcome, out _);
            Check("[G1-B3] ② 迟到完成不复活墓碑：仍是 Expired，且读不到旧帧 G1-STALE",
                !started && outcome == DedupeOutcome.Expired
                && (frame is null || !frame.AsSpan().SequenceEqual(stale)),
                $"(started={started}, outcome={outcome}, frame={(frame is null ? "null" : Convert.ToHexString(frame))})");
        }

        // ③ TryBegin → 过窗口 → Forget → 同键 TryBegin = Expired（旧代码会把执行中的墓碑删掉）。
        {
            var d = new RequestDeduplicator(capacity: 8, window: TimeSpan.FromSeconds(30), clock: clock);
            var key = KeyOf(103);
            d.TryBegin(key, out _, out _, out var leaseA);
            clock.Advance(TimeSpan.FromSeconds(31));
            d.Forget(key, leaseA);
            bool started = d.TryBegin(key, out _, out var outcome, out _);
            Check("[G1-B3] ③ 过窗口后的迟到 Forget 不删执行中的墓碑（再发仍是 Expired）",
                !started && outcome == DedupeOutcome.Expired,
                $"(started={started}, outcome={outcome})");
        }

        // ④ 两个执行者的帧打架（⑥）：B 先写 FRAME-B，A 用旧代号迟到写 FRAME-A-LATE，
        //    同键重放必须还是 FRAME-B。旧代码没有代号，迟到的 A 一定会把 B 冲掉。
        {
            var d = new RequestDeduplicator(capacity: 8, window: TimeSpan.FromSeconds(30), clock: clock);
            var key = KeyOf(104);
            d.TryBegin(key, out _, out _, out var leaseA);   // A 登记（旧执行）
            // 过 window + retain：只有过了这条界，B 才允许重新登记（与 Redis 键 TTL 同界）。
            clock.Advance(TimeSpan.FromSeconds(31) + RequestDeduplicator.DefaultExpiryRetention);
            bool bStarted = d.TryBegin(key, out _, out var bOutcome, out var leaseB);   // B 成为新执行者
            byte[] frameB = "FRAME-B"u8.ToArray();
            byte[] frameALate = "FRAME-A-LATE"u8.ToArray();
            if (bStarted && bOutcome == DedupeOutcome.First) d.Complete(key, leaseB, frameB);
            d.Complete(key, leaseA, frameALate);              // A 用旧代号迟到写入 → 必须 no-op
            bool replayed = d.TryBegin(key, out var frame, out var outcome, out _);
            Check("[G1-B3] ④ 旧执行迟到的帧冲不掉新执行的帧（重放仍是 FRAME-B）",
                bStarted && bOutcome == DedupeOutcome.First && !replayed
                && outcome == DedupeOutcome.Replay && frame is not null && frame.AsSpan().SequenceEqual(frameB),
                $"(bStarted={bStarted}, bOutcome={bOutcome}, outcome={outcome}, frame={(frame is null ? "null" : System.Text.Encoding.ASCII.GetString(frame))})");
        }

        // ⑤ 容量淘汰只许淘汰「now >= expires + retain」的条目；塞满未过 retain 的墓碑时放弃登记。
        {
            var d = new RequestDeduplicator(capacity: 2, window: TimeSpan.FromSeconds(30), clock: clock);
            d.TryBegin(KeyOf(105), out _, out _, out _);
            d.TryBegin(KeyOf(106), out _, out _, out _);
            clock.Advance(TimeSpan.FromSeconds(31));   // 两条都过期，但远未过 retain
            bool started = d.TryBegin(KeyOf(107), out _, out var outcome, out _);
            Check("[G1-B3] ⑤ 满片全是未过 retain 的墓碑：新请求 Unregistered，墓碑不挤掉",
                started && outcome == DedupeOutcome.Unregistered && d.Count == 2 && d.Dropped == 1,
                $"(started={started}, outcome={outcome}, count={d.Count}, dropped={d.Dropped})");
            bool replayed = d.TryBegin(KeyOf(105), out _, out var tombstone, out _);
            Check("[G1-B3] ⑤ 放弃登记后墓碑仍在：同键仍是 Expired",
                !replayed && tombstone == DedupeOutcome.Expired,
                $"(replayed={replayed}, outcome={tombstone})");
        }

        // ⑥ CompleteWithoutReply 也带代号：旧执行迟到的「无事可回」不许覆盖重登记后的新条目。
        //    B 还在执行（Frame is null）时 A 用旧代号写空帧——没有代号比对的话，条目会从
        //    InFlight 变成「已完成、空帧」并续期，紧接着的重发就成了 Replay(空帧)：
        //    客户端拿不到结果只能一直重试。判别点是 A 迟到写之后、B 完成之前的这一次 TryBegin。
        {
            var d = new RequestDeduplicator(capacity: 8, window: TimeSpan.FromSeconds(30), clock: clock);
            var key = KeyOf(108);
            d.TryBegin(key, out _, out _, out var leaseA);
            clock.Advance(TimeSpan.FromSeconds(31) + RequestDeduplicator.DefaultExpiryRetention);
            bool bStarted = d.TryBegin(key, out _, out var bOutcome, out var leaseB);   // B 成为新执行者
            d.CompleteWithoutReply(key, leaseA);                 // 旧代号迟到 → 必须 no-op
            bool replayed = d.TryBegin(key, out var early, out var outcome, out _);
            byte[] frameB = "FRAME-B"u8.ToArray();
            if (bStarted && bOutcome == DedupeOutcome.First) d.Complete(key, leaseB, frameB);
            bool replayAfterB = d.TryBegin(key, out var frame, out var afterB, out _);
            Check("[G1-B3] ⑥ 旧代号 CompleteWithoutReply 不改在飞条目、也挡不住 B 的帧（先 InFlight，B 写完是 FRAME-B）",
                bStarted && bOutcome == DedupeOutcome.First
                && !replayed && outcome == DedupeOutcome.InFlight && early is null
                && !replayAfterB && afterB == DedupeOutcome.Replay
                && frame is not null && frame.AsSpan().SequenceEqual(frameB),
                $"(bStarted={bStarted}, bOutcome={bOutcome}, afterLate={outcome}, "
                + $"early={(early is null ? "null" : $"{early.Length} 字节")}, replay={afterB}, "
                + $"frame={(frame is null ? "null" : System.Text.Encoding.ASCII.GetString(frame))})");
        }

        // ⑦ Forget 也带代号：旧执行的迟到释放不许删掉重登记后的新条目。
        //    没有代号比对的话 A 的 Forget 会把 B 的条目整条删掉，同键重发立刻变回 First（再执行一次）。
        {
            var d = new RequestDeduplicator(capacity: 8, window: TimeSpan.FromSeconds(30), clock: clock);
            var key = KeyOf(109);
            d.TryBegin(key, out _, out _, out var leaseA);
            clock.Advance(TimeSpan.FromSeconds(31) + RequestDeduplicator.DefaultExpiryRetention);
            bool bStarted = d.TryBegin(key, out _, out var bOutcome, out var leaseB);   // 同键重新登记 B
            d.Forget(key, leaseA);                                // 旧代号迟到 → 必须 no-op
            bool replayed = d.TryBegin(key, out _, out var outcome, out _);
            byte[] frameB = "FRAME-B"u8.ToArray();
            if (bStarted && bOutcome == DedupeOutcome.First) d.Complete(key, leaseB, frameB);   // B 的代号仍有效
            bool replayAfterB = d.TryBegin(key, out var frame, out var afterB, out _);
            Check("[G1-B3] ⑦ 旧代号 Forget 不删重登记后的新条目（同键仍是 InFlight，B 的代号仍能写帧）",
                bStarted && bOutcome == DedupeOutcome.First
                && !replayed && outcome == DedupeOutcome.InFlight && d.Count == 1
                && !replayAfterB && afterB == DedupeOutcome.Replay
                && frame is not null && frame.AsSpan().SequenceEqual(frameB),
                $"(bStarted={bStarted}, bOutcome={bOutcome}, afterLate={outcome}, count={d.Count}, replay={afterB}, "
                + $"frame={(frame is null ? "null" : System.Text.Encoding.ASCII.GetString(frame))})");
        }

        // ⑧ [G1-B3-P3] 队列位带代号：同一个键过期后重新登记会在队列里留下两个位置（旧位作废、
        //    新位有效）。旧实现只看键：Sweep 弹到作废位、查到的是新条目（离过期还远）就 return，
        //    排在它后面的真墓碑再也扫不到 → 墓碑回收停滞 → 表更容易满 → Dropped 提前出现。
        //    队头先被一个活着的条目挡住（否则重新登记那一步的 Sweep 会顺手清掉旧位），随后只释放
        //    队头条目的**条目**、留位置——它同时演练「字典里查不到 → 丢位置继续」与
        //    「条目代号不符 → 丢位置继续」两条路。
        {
            var d = new RequestDeduplicator(capacity: 8, window: TimeSpan.FromSeconds(30),
                clock: clock, expiryRetention: TimeSpan.FromSeconds(1));
            var head = KeyOf(110);
            var key = KeyOf(111);
            var garbage = new[] { KeyOf(112), KeyOf(113), KeyOf(114) };

            d.TryBegin(head, out _, out _, out var headLease);
            d.TryBegin(key, out _, out _, out _);                            // 位置 A1
            clock.Advance(TimeSpan.FromSeconds(20));
            foreach (var g in garbage) d.TryBegin(g, out _, out _, out _);    // 垃圾条目：t0+50 过期
            clock.Advance(TimeSpan.FromSeconds(9));                          // t0+29
            d.Complete(head, headLease, new byte[] { 9 });                   // 队头条目续到 t0+59，挡住 Sweep
            clock.Advance(TimeSpan.FromSeconds(2));                          // t0+31：key 已过 窗口30s + 墓碑期1s
            bool reStarted = d.TryBegin(key, out _, out var reOutcome, out var leaseB);   // 位置 A2，A1 作废
            d.Forget(head, headLease);                                        // 释放队头条目，只留位置 H1
            clock.Advance(TimeSpan.FromSeconds(21));                          // t0+52：垃圾条目越过墓碑期

            long droppedBefore = d.Dropped;
            long expiredBefore = d.Expired;
            int countBefore = d.Count;
            bool triggered = d.TryBegin(key, out _, out var sweepOutcome, out _);   // 触发 Sweep；A2 在飞
            CheckEq("[G1-B3-P3] ① 陈旧队列位后面的真墓碑仍被扫掉（条目数回落到只剩在飞的 A2）", d.Count, 1);
            Check("[G1-B3-P3] ② 回收墓碑没有提前产生 Dropped/Unregistered（与触发前同值）",
                d.Dropped == droppedBefore && d.Expired == expiredBefore
                && sweepOutcome == DedupeOutcome.InFlight,
                $"(dropped={d.Dropped}/{droppedBefore}, expired={d.Expired}/{expiredBefore}, outcome={sweepOutcome})");

            byte[] frameB = "P3-FRAME"u8.ToArray();
            d.Complete(key, leaseB, frameB);                                 // 新条目的代号仍然有效
            bool replayed = d.TryBegin(key, out var frame, out var replayOutcome, out _);
            Check("[G1-B3-P3] ③ 重新登记的新条目没被误删：仍能 Complete 并重放同一帧",
                reStarted && reOutcome == DedupeOutcome.First && leaseB is not null
                && !replayed && replayOutcome == DedupeOutcome.Replay
                && frame is not null && frame.AsSpan().SequenceEqual(frameB),
                $"(reStarted={reStarted}, reOutcome={reOutcome}, triggered={triggered}, countBefore={countBefore}, "
                + $"after={replayOutcome}, frame={(frame is null ? "null" : System.Text.Encoding.ASCII.GetString(frame))})");
        }

        return Task.CompletedTask;
    }
}
