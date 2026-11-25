using System;
using NextBattle;
using NexTs.Battle;
using NexTs.Demo.Proto;
using NexTs.Diagnostics;

namespace NexTs.Demo;

/// <summary>
/// 演示用的战斗规则表：3v3，双方各三个单位，数值由 <c>stage_id</c> 决定。
///
/// <para>
/// 真实项目这里读 Luban 配置表（`BenchCatalog` 走的 <c>BENCH_REAL_CONFIG</c> 那条路），
/// 而演示仓没有表，所以用公式生成——**重点是这份表必须两端一致**：Unity 侧
/// <c>Game.HotUpdate</c> 直接编译同一个 <c>NextBattle.Core</c>，规则常量就只能有一份。
/// 一旦这里出现「客户端读表、服务端读另一份表」，摘要永远对不上，而排查方向会
/// 被误导到定点数实现上去。
/// </para>
/// </summary>
public static class DemoBattleRules
{
    /// <summary>
    /// 规则版本。数值策划改表 = 改战斗行为，必须跟着涨——
    /// 老录像用老版本回放，否则三个月后回头看录像会得到一份"当时并不存在"的战报。
    /// </summary>
    public const int RuleVersion = 1;

    /// <summary>奖励：赢 100、输/平 20。走 <see cref="PlayerActor"/> 的 AddCoins，幂等键用 battleId。</summary>
    public const long WinReward = 100;
    public const long LoseReward = 20;

    /// <summary>
    /// battleId → stageId。客户端与服务端必须用**同一个映射**：两端各自“算一下”
    /// 就是两处待漂移的常量，而漂了之后的表现是“摘要永远对不上”，排查方向会被带到定点上去。
    /// </summary>
    public static int StageOf(long battleId) => (int)(battleId % 1000 + 1);

    public static BattleUnitDef[] UnitsFor(int stageId)
    {
        // stageId 只用来做一点点数值浮动，让不同关卡不是同一场战斗；
        // 幅度刻意很小，业务上没有"某个关卡特别难"的语义。
        var bump = Math.Abs(stageId) % 40;
        return new[]
        {
            Unit(1, 0, 1200 + bump, 140, 40, 22),
            Unit(2, 0, 900 + bump, 180, 20, 18),
            Unit(3, 0, 700 + bump, 90, 80, 30),
            Unit(4, 1, 1500, 120 + bump / 2, 60, 20),
            Unit(5, 1, 800, 200, 10, 26),
            Unit(6, 1, 1000, 110, 45, 16),
        };
    }

    private static BattleUnitDef Unit(int id, int side, int hp, int attack, int defense, int speed)
        => new BattleUnitDef(id, side, Fix.FromInt(hp), Fix.FromInt(attack), Fix.FromInt(defense),
            Fix.FromInt(speed), 150);
}

/// <summary>服务端对一个战斗上报的裁定。</summary>
public readonly record struct BattleVerdict(
    bool Accepted,
    int Code,
    string Reason,
    ulong ServerHash,
    int Ticks,
    int Actions,
    int WinnerSide,
    long Coins,
    int RuleVersion = 0,
    NextBattle.BattleSetup? Setup = null);

/// <summary>
/// 把客户端上报的「种子 + 输入流 + 摘要」重新算一遍，与它给的结论比对。
///
/// <para>
/// 三条纪律，破一条整套校验就退化成形式主义：
/// </para>
/// <list type="number">
/// <item>种子来自服务端签发的票——客户端自带种子等于自带开局。</item>
/// <item>票兑换一次即作废——否则同一场战斗可以交两份结果，挑一份有利的。</item>
/// <item>比的是**摘要**而不是"胜负对不对"——只看胜负的话，改了伤害公式但恰好还是赢，
/// 校验会放行，而那正是最需要发现的一类改动。</item>
/// </list>
/// </summary>
public static class DemoBattleVerifier
{
    /// <summary>业务错误码。与 <c>Handlers.cs</c> 里其他 handler 的口径一致（400 参数 / 401 未登录 / 422 校验不过）。</summary>
    public const int CodeOk = 0;
    public const int CodeNotLoggedIn = 401;
    public const int CodeBadRequest = 400;
    public const int CodeTicketRejected = 409;
    public const int CodeMismatch = 422;

    public static BattleVerdict Verify(BattleTicketStore tickets, BattleReportReq req, long uid)
    {
        if (uid == 0)
            return Reject(CodeNotLoggedIn, "未登录");

        if (req.BattleId <= 0)
            return Reject(CodeBadRequest, "battle_id 非法");

        // 兑换放在解析指令流之前：坏数据也要把票用掉，
        // 否则客户端可以拿同一张票反复试探，直到"恰好"构造出一份能通过的数据。
        if (!tickets.TryRedeem(req.BattleId, uid, out var ticket))
            return Reject(CodeTicketRejected, "战斗票不存在、已兑换或已过期");

        BattleCommand[] commands;
        try
        {
            commands = BattleCommandCodec.Decode(req.CommandStream.Span);
        }
        catch (ArgumentException ex)
        {
            return Reject(CodeBadRequest, $"指令流无法解析：{ex.Message}");
        }

        BattleOutcome outcome;
        BattleSetup? computed = null;
        try
        {
            var setup = new BattleSetup(ticket.RuleVersion, ticket.Seed,
                DemoBattleRules.UnitsFor(DemoBattleRules.StageOf(req.BattleId)), commands);
            outcome = BattleEngine.Run(setup);
            computed = setup;
        }
        catch (ArgumentException ex)
        {
            // 指令引用了不存在的单位/目标、或 tick 超范围：这是客户端数据问题，不是服务端错误。
            return Reject(CodeBadRequest, $"战斗无法重算：{ex.Message}");
        }

        if (outcome.Hash64 != req.ResultHash)
        {
            NexTsTelemetry.BattleMismatch.Add(1);
            // 不一致也带上 setup：这条录像正是申诉时要看的那一条。
            return new BattleVerdict(false, CodeMismatch,
                $"摘要不一致（客户端 {req.ResultHash:x16}，服务端 {outcome.Hash64:x16}）",
                outcome.Hash64, outcome.Ticks, outcome.Actions, outcome.WinnerSide, 0,
                ticket.RuleVersion, computed);
        }

        // 摘要一致就够了，后面两个字段只是"客户端自报的元数据"：
        // 不拿它们做判据，但对着日志看一眼能立刻区分「数值改了」与「只是元数据算错了」。
        var coins = outcome.WinnerSide == 0 ? DemoBattleRules.WinReward : DemoBattleRules.LoseReward;
        return new BattleVerdict(true, CodeOk, string.Empty, outcome.Hash64,
            outcome.Ticks, outcome.Actions, outcome.WinnerSide, coins,
            ticket.RuleVersion, computed);
    }

    private static BattleVerdict Reject(int code, string reason)
        => new BattleVerdict(false, code, reason, 0, 0, 0, -1, 0);
}
