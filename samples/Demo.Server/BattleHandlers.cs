using System;
using System.Security.Cryptography;
using NexTs.Actors;
using NexTs.Battle;
using NexTs.Demo.Proto;
using NexTs.Routing;
using NexTs.Sessions;

namespace NexTs.Demo;

/// <summary>
/// 开一场战斗：发种子。
///
/// <para>
/// 种子必须由服务端出，而且必须是密码学随机的——用 <c>Random</c> 或时间戳的话，
/// 客户端能根据 battle_id 反推出下一个种子，挑一个暴击率最高的开局。
/// </para>
/// <para>
/// 也不要把种子落库：票在内存里、5 分钟过期，重启后客户端重开一场即可。
/// 为"每场战斗一次写"付存储代价，换来的只是省一次重开。
/// </para>
/// </summary>
[MessageHandler(MsgIds.BattleStartReq)]
public sealed class BattleStartHandler : MessageHandlerBase<BattleStartReq, BattleStartRes>
{
    private readonly BattleTicketStore _tickets;

    public BattleStartHandler(BattleTicketStore tickets) => _tickets = tickets;

    public override ValueTask<BattleStartRes> HandleAsync(
        Session session, BattleStartReq req, CancellationToken ct)
    {
        long uid = session.UserId;
        if (uid == 0)
            return ValueTask.FromResult(new BattleStartRes { Code = DemoBattleVerifier.CodeNotLoggedIn });

        Span<byte> seedBytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(seedBytes);
        var seed = BitConverter.ToUInt64(seedBytes);
        // 全零是 xorshift 的不动点，抽到了就换一个——概率 2^-64，但"不会发生"这种论证
        // 在线上会以最难看的方式被推翻。
        if (seed == 0) seed = 0x9E3779B97F4A7C15UL;

        var ticket = _tickets.Issue(uid, seed, DemoBattleRules.RuleVersion);
        return ValueTask.FromResult(new BattleStartRes
        {
            Code = DemoBattleVerifier.CodeOk,
            BattleId = ticket.BattleId,
            Seed = ticket.Seed,
            RuleVersion = ticket.RuleVersion,
        });
    }
}

/// <summary>
/// 提交战斗并领奖。
///
/// <para>
/// 顺序不可颠倒：先重算校验、再发奖。反过来"先发奖、再校验、不一致再扣回"会留下
/// 一段时间窗，客户端在这段时间里已经把奖励花掉了（换成资源、再换成别的资源）。
/// </para>
/// <para>
/// 奖励发给 Actor 而不是直接改状态：玩家状态的唯一写者是 Actor，绕过它就会
/// 与落库版本号打架，而那种错误在单机测试里永远看不到。
/// </para>
/// </summary>
[MessageHandler(MsgIds.BattleReportReq)]
public sealed class BattleReportHandler : MessageHandlerBase<BattleReportReq, BattleReportRes>
{
    private readonly BattleTicketStore _tickets;
    private readonly ActorSystem _actors;

    public BattleReportHandler(BattleTicketStore tickets, ActorSystem actors)
    {
        _tickets = tickets;
        _actors = actors;
    }

    public override async ValueTask<BattleReportRes> HandleAsync(
        Session session, BattleReportReq req, CancellationToken ct)
    {
        long uid = session.UserId;
        if (uid == 0)
            return new BattleReportRes { Code = DemoBattleVerifier.CodeNotLoggedIn };

        var verdict = DemoBattleVerifier.Verify(_tickets, req, uid);
        if (!verdict.Accepted)
        {
            // 不一致时不发奖，但把服务端算出的摘要原样给出：
            // 排查"是数值改了还是定点实现漂了"时，两个哈希并排就是全部信息。
            return new BattleReportRes
            {
                Code = verdict.Code,
                Accepted = false,
                ServerHash = verdict.ServerHash,
                Coins = 0,
            };
        }

        // 幂等键复用 battleId：票已经保证一个 battleId 只能兑换一次，
        // 这里再叠一层是给"票表重启丢了、客户端重发"这种情况兜底。
        var idemKey = $"battle:{req.BattleId}";
        var result = await _actors
            .AskAsync<CoinsDto>(ActorId.Player(uid), new AddCoins(verdict.Coins, idemKey), ct: ct)
            .ConfigureAwait(false);

        return new BattleReportRes
        {
            Code = DemoBattleVerifier.CodeOk,
            Accepted = true,
            ServerHash = verdict.ServerHash,
            Coins = result.Coins,
        };
    }
}
