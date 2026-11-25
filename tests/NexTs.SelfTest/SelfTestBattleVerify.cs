using System;
using System.Collections.Generic;
using System.Net;
using NextBattle;
using NexTs.Battle;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Persistence;
using NexTs.Server;
using NexTs.Time;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

/// <summary>
/// [79] 战斗校验：种子由服务端签发、票一次性、摘要必须重算一致。
///
/// <para>
/// 这组断言守的不是"战斗算得对"（那是 [78] 的事），而是<b>校验机制本身不能形同虚设</b>。
/// 三个最容易写错成"看起来在防、其实没防"的地方：
/// </para>
/// <list type="number">
/// <item>客户端能自己挑种子 —— 于是它可以挑开局暴击的种子，然后交一份真实的重算过程。</item>
/// <item>票能兑换两次 —— 于是同一场战斗可以交两份结果，挑有利的那份领奖。</item>
/// <item>只比"胜负对不对"而不是比摘要 —— 于是改了伤害公式但恰好还是赢，校验放行。</item>
/// </list>
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task BattleVerifyAsync()
    {
        TicketStoreRules();
        CommandStreamCodec();
        RulesAreShared();
        await BattleEndToEndAsync().ConfigureAwait(false);
    }

    /// <summary>票表自身的纪律：一次性、归属、过期、种子非零。</summary>
    private static void TicketStoreRules()
    {
        var clock = new ManualClock();
        var store = new BattleTicketStore(clock, capacity: 64, ttl: TimeSpan.FromMinutes(5));

        var ticket = store.Issue(uid: 77, seed: 12345, ruleVersion: 1);
        Check("[79] 签发的票带非零战斗号与种子", ticket.BattleId > 0 && ticket.Seed == 12345);

        Check("[79] 第一次兑换成功", store.TryRedeem(ticket.BattleId, 77, out var redeemed));
        CheckEq("[79] 兑换出的种子与签发的一致", redeemed.Seed, 12345UL);
        Check("[79] 同一个战斗号不能兑换第二次（否则可以交两份结果挑有利的）",
            !store.TryRedeem(ticket.BattleId, 77, out _));

        var foreign = store.Issue(uid: 77, seed: 999, ruleVersion: 1);
        Check("[79] 别人的 uid 兑换不了（别人的战斗号猜中了也没用）",
            !store.TryRedeem(foreign.BattleId, uid: 88, out _));
        Check("[79] 被冒领过的票不会因为归属不符而留在表里再被真主人兑换",
            !store.TryRedeem(foreign.BattleId, 77, out _));

        var expiring = store.Issue(uid: 77, seed: 555, ruleVersion: 1);
        clock.Advance(TimeSpan.FromMinutes(6));
        Check("[79] 过期的票兑换不了", !store.TryRedeem(expiring.BattleId, 77, out _));

        CheckEq("[79] 兑换被拒的次数被计数（拒绝静默就等于没有防护）", store.Rejected, 4L);
        CheckEq("[79] 成功兑换次数被计数", store.Redeemed, 1L);

        var zeroSeed = false;
        try { _ = store.Issue(uid: 77, seed: 0, ruleVersion: 1); }
        catch (ArgumentOutOfRangeException) { zeroSeed = true; }
        Check("[79] 种子 0 在签发期被拒（全零是 xorshift 的不动点）", zeroSeed);

        var anonymous = false;
        try { _ = store.Issue(uid: 0, seed: 1, ruleVersion: 1); }
        catch (ArgumentOutOfRangeException) { anonymous = true; }
        Check("[79] 未登录会话拿不到战斗票", anonymous);

        var overflow = false;
        var tiny = new BattleTicketStore(new ManualClock(), capacity: 2);
        try
        {
            for (var i = 0; i < 8; i++) tiny.Issue(77, (ulong)(i + 1), 1);
        }
        catch (InvalidOperationException) { overflow = true; }
        Check("[79] 票表满了抛错而不是静默丢票（丢票 = 玩家白打一场）", overflow);
    }

    /// <summary>指令流是两端共享的字节格式，编解码必须对称且拒绝坏数据。</summary>
    private static void CommandStreamCodec()
    {
        var commands = new[]
        {
            new BattleCommand(1, 1, 4),
            new BattleCommand(2, 3, 6),
            new BattleCommand(600, 2, 5),
        };
        var encoded = BattleCommandCodec.Encode(commands);
        CheckEq("[79] 每条指令 12 字节", encoded.Length, 36);

        var decoded = BattleCommandCodec.Decode(encoded);
        var same = decoded.Length == commands.Length;
        for (var i = 0; same && i < commands.Length; i++)
        {
            same = decoded[i].Tick == commands[i].Tick
                && decoded[i].UnitId == commands[i].UnitId
                && decoded[i].TargetId == commands[i].TargetId;
        }
        Check("[79] 指令流往返逐字段一致", same);

        var badLength = false;
        try { _ = BattleCommandCodec.Decode(new byte[13]); }
        catch (ArgumentException) { badLength = true; }
        Check("[79] 长度不是 12 的整数倍被拒（悄悄截尾会变成另一场战斗）", badLength);

        var tooMany = false;
        try { _ = BattleCommandCodec.Decode(new byte[BattleCommandCodec.MaxCommands * 12 + 12]); }
        catch (ArgumentException) { tooMany = true; }
        Check("[79] 指令条数超上限被拒", tooMany);

        var empty = BattleCommandCodec.Decode(ReadOnlySpan<byte>.Empty);
        CheckEq("[79] 空指令流解出 0 条（纯普攻战斗是合法的）", empty.Length, 0);
    }

    /// <summary>规则表两端必须同源：同一 battleId 解出同一份单位，跑出同一份摘要。</summary>
    private static void RulesAreShared()
    {
        const long battleId = 4242;
        var stage = DemoBattleRules.StageOf(battleId);
        var first = BattleEngine.Run(new BattleSetup(DemoBattleRules.RuleVersion, 777,
            DemoBattleRules.UnitsFor(stage)));
        var second = BattleEngine.Run(new BattleSetup(DemoBattleRules.RuleVersion, 777,
            DemoBattleRules.UnitsFor(stage)));
        Check("[79] 同一关卡的规则表两次构造完全一致（表是算出来的，不是随机生成的）",
            first.Hash64 == second.Hash64);
        Check("[79] 不同关卡给出不同战斗",
            BattleEngine.Run(new BattleSetup(DemoBattleRules.RuleVersion, 777,
                DemoBattleRules.UnitsFor(stage + 37))).Hash64 != first.Hash64);
    }

    /// <summary>端到端：开战 → 客户端重算 → 上报 → 领奖；篡改与重放各自被拒。</summary>
    private static async Task BattleEndToEndAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var repo = new InMemoryStateRepository<PlayerState>();
        var server = new ServerHost(transport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(5),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, clock) => new PlayerActor(id, repo, clock, TimeSpan.FromMilliseconds(60)),
        });
        server.Serializers.RegisterAll();
        // 录像端是业务侧依赖：框架不认识战斗模型，所以由宿主登记。
        var recordings = new InMemoryBattleRecordingSink(capacity: 64);
        server.Services.Add<IBattleRecordingSink>(recordings);
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);

        try
        {
            using var client = new FrameClient(transport.BoundPort);
            await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("battle-verify")))
                .ConfigureAwait(false);
            await client.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "battle login")
                .ConfigureAwait(false);

            // ① 正常一场：客户端用服务端给的种子自己算，摘要与服务端一致 → 领奖
            var start = await StartBattleAsync(client, requestId: 2).ConfigureAwait(false);
            Check("[79] 开战返回非零种子（种子必须由服务端出）",
                start.Seed != 0 && start.BattleId > 0, $"(seed={start.Seed} id={start.BattleId})");

            var clientOutcome = SimulateClientBattle(start);
            var accepted = await ReportAsync(client, requestId: 3, start, clientOutcome, tamperHash: false)
                .ConfigureAwait(false);
            Check("[79] 摘要一致时被接受", accepted.Accepted);
            // 奖励要按**客户端自己算出的胜方**对账，而不是写死“应该给 100”：
            // 这套演示数值下 1 号阵营更强，写死一个数只会把“改数值”变成“改测试”。
            var expectedCoins = clientOutcome.WinnerSide == 0
                ? DemoBattleRules.WinReward
                : DemoBattleRules.LoseReward;
            CheckEq("[79] 奖励按胜方下发（与客户端算出的胜方一致）", accepted.Coins, expectedCoins);
            CheckEq("[79] 服务端算出的摘要与客户端一致", accepted.ServerHash, clientOutcome.Hash64);

            // 录像：一场通过的战斗也要留证据（申诉时"当时打了什么"只能从录像回答）
            var recorded = recordings.Find(start.BattleId);
            Check("[79] 通过的战斗留下录像", recorded is not null);
            if (recorded is not null)
            {
                Check("[79] 录像里记的是「客户端摘要与服务端一致」", recorded.Matched);
                CheckEq("[79] 录像存的是服务端种子", recorded.Seed, start.Seed);
                CheckEq("[79] 录像带着当时的规则版本", recorded.RuleVersion, start.RuleVersion);
                Check("[79] 录像重算出的摘要与当时一致（回放链路可用）",
                    BattleReplay.Matches(recorded));
            }

            // ② 同一个战斗号再报一次：票已兑换，不能再领一次奖
            var replayed = await ReportAsync(client, requestId: 4, start, clientOutcome, tamperHash: false)
                .ConfigureAwait(false);
            Check("[79] 同一个战斗号重报被拒（不能交两份结果挑有利的）",
                !replayed.Accepted && replayed.Code == DemoBattleVerifier.CodeTicketRejected);
            CheckEq("[79] 被拒时没有发奖", replayed.Coins, 0L);

            // ③ 篡改摘要：开一场新的，把哈希改掉
            var tamperedRun = await StartBattleAsync(client, requestId: 5).ConfigureAwait(false);
            var tamperedOutcome = SimulateClientBattle(tamperedRun);
            var mismatched = await ReportAsync(client, requestId: 6, tamperedRun, tamperedOutcome, tamperHash: true)
                .ConfigureAwait(false);
            Check("[79] 摘要不一致被拒（只比胜负会漏掉「改了公式但恰好还赢」）",
                !mismatched.Accepted && mismatched.Code == DemoBattleVerifier.CodeMismatch);
            Check("[79] 不一致时把服务端算出的摘要原样给出（排查数值漂移全靠它）",
                mismatched.ServerHash == tamperedOutcome.Hash64);
            CheckEq("[79] 校验不过时不发奖", mismatched.Coins, 0L);

            // 不一致的录像最值钱：它是申诉与作弊分析的唯一原始证据，必须也留下来
            var badRecording = recordings.Find(tamperedRun.BattleId);
            Check("[79] 摘要不一致的战斗同样留下录像（这是申诉时唯一能看的证据）",
                badRecording is not null && !badRecording.Matched);
            if (badRecording is not null)
            {
                // 存的是客户端给的哈希，所以"重算后与它不一致"正是它存在的意义
                Check("[79] 不一致的录像重算后仍然对不上（能复现当时的争议）",
                    !BattleReplay.Matches(badRecording));
            }

            // ④ 非法指令流：开一场新的，交一段长度不对的字节
            var badRun = await StartBattleAsync(client, requestId: 7).ConfigureAwait(false);
            var badReport = new BattleReportReq
            {
                BattleId = badRun.BattleId,
                CommandStream = Google.Protobuf.ByteString.CopyFrom(new byte[7]),
                ResultHash = 1,
            };
            await client.SendAsync(MakeProto(MsgIds.BattleReportReq, 8, badReport)).ConfigureAwait(false);
            var badRes = await client.WaitForAsync(
                f => f.MsgId == MsgIds.BattleReportRes && f.RequestId == 8, "battle bad stream")
                .ConfigureAwait(false);
            var bad = BattleReportRes.Parser.ParseFrom(badRes.Payload.ToArray());
            CheckEq("[79] 畸形指令流被当成参数错误拒掉", bad.Code, DemoBattleVerifier.CodeBadRequest);

            // ⑤ 猜一个没签发过的战斗号
            var guessed = new BattleReportReq { BattleId = 999_999, ResultHash = 1 };
            await client.SendAsync(MakeProto(MsgIds.BattleReportReq, 9, guessed)).ConfigureAwait(false);
            var guessedRes = await client.WaitForAsync(
                f => f.MsgId == MsgIds.BattleReportRes && f.RequestId == 9, "battle guessed id")
                .ConfigureAwait(false);
            CheckEq("[79] 没签发过的战斗号被拒（不能凭空造一场战斗领奖）",
                BattleReportRes.Parser.ParseFrom(guessedRes.Payload.ToArray()).Code,
                DemoBattleVerifier.CodeTicketRejected);
        }
        finally
        {
            await server.StopAsync().ConfigureAwait(false);
        }
    }

    private static async Task<BattleStartRes> StartBattleAsync(FrameClient client, int requestId)
    {
        await client.SendAsync(MakeProto(MsgIds.BattleStartReq, requestId, new BattleStartReq { StageId = 1 }))
            .ConfigureAwait(false);
        var frame = await client.WaitForAsync(
            f => f.MsgId == MsgIds.BattleStartRes && f.RequestId == requestId, "battle start")
            .ConfigureAwait(false);
        return BattleStartRes.Parser.ParseFrom(frame.Payload.ToArray());
    }

    private static async Task<BattleReportRes> ReportAsync(
        FrameClient client, int requestId, BattleStartRes start, BattleOutcome outcome, bool tamperHash)
    {
        // 客户端手里只有指令流与种子，没有"服务端算好的结果"。
        // 这里用到的指令与 DemoBattleRules 是同源的（同一份 NextBattle.Core），
        // 正是判据 4 要的形状：上报输入，不报结论。
        var report = new BattleReportReq
        {
            BattleId = start.BattleId,
            CommandStream = Google.Protobuf.ByteString.CopyFrom(
                BattleCommandCodec.Encode(DemoBattleCommands())),
            ResultHash = tamperHash ? outcome.Hash64 ^ 0xFFUL : outcome.Hash64,
            Ticks = outcome.Ticks,
            Actions = outcome.Actions,
            WinnerSide = outcome.WinnerSide,
        };
        await client.SendAsync(MakeProto(MsgIds.BattleReportReq, requestId, report)).ConfigureAwait(false);
        var frame = await client.WaitForAsync(
            f => f.MsgId == MsgIds.BattleReportRes && f.RequestId == requestId, "battle report")
            .ConfigureAwait(false);
        return BattleReportRes.Parser.ParseFrom(frame.Payload.ToArray());
    }

    /// <summary>客户端侧的重算：只用种子 + 规则表 + 指令流，与服务端走的是同一段代码。</summary>
    private static BattleOutcome SimulateClientBattle(BattleStartRes start)
        => BattleEngine.Run(new BattleSetup(
            start.RuleVersion,
            start.Seed,
            DemoBattleRules.UnitsFor(DemoBattleRules.StageOf(start.BattleId)),
            DemoBattleCommands()));

    private static BattleCommand[] DemoBattleCommands() => new[]
    {
        new BattleCommand(1, 1, 4),
        new BattleCommand(1, 2, 5),
        new BattleCommand(2, 3, 6),
        new BattleCommand(2, 4, 2),
    };
}
