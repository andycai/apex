using System.Collections.Generic;
using System.Globalization;

namespace NextBattle.Core;

/// <summary>
/// 跨平台一致性的黄金向量。
/// <para>
/// 「三个平台算出同一个结果」这句话要能验证，必须有一个**钉住的期望值**：
/// 每台机器跑同一组固定输入，把摘要与这个文件比。少了这一步，两端都只是
/// 「自己跑一百次一样」，那不是跨平台一致，那是各自稳定。
/// </para>
/// <para>
/// 规矩：**只许追加，不许改**。改一个已发布的向量等于改了战斗规则——那应该
/// 通过 <see cref="BattleSetup.Version"/> 走版本升级，而不是偷偷换期望值。
/// </para>
/// </summary>
public static class BattleVectors
{
    /// <summary>向量集的版本。新增向量不改它；改了已有向量的输入才需要改。</summary>
    public const int GoldVersion = 1;

    /// <summary>
    /// 一组固定输入。刻意覆盖几处容易在别的平台上分叉的地方：
    /// 溢出饱和、负数取整、除不尽的定点除法、速度相同的排序、暴击触发。
    /// </summary>
    public static IReadOnlyList<(string Name, BattleSetup Setup)> All { get; } = Build();

    /// <summary>
    /// 可逐字节比对的清单。每行：<c>名字 摘要 回合 出手 胜方</c>。
    /// 用固定宽度十六进制而不是 JSON：Unity 侧与 CI 侧都要能一行一行 diff。
    /// </summary>
    public static string[] Manifest()
    {
        var lines = new string[All.Count];
        for (int i = 0; i < All.Count; i++)
        {
            var (name, setup) = All[i];
            var outcome = BattleEngine.Run(setup);
            // netstandard2.1 没有 `string.Create(IFormatProvider, ...)` 那个插值处理器，
            // 用 string.Format：这一行会在 Unity 侧编译，不能依赖 .NET 6 的语法糖。
            lines[i] = string.Format(CultureInfo.InvariantCulture,
                "{0} {1:x16} ticks={2} actions={3} winner={4}",
                name, outcome.Hash64, outcome.Ticks, outcome.Actions, outcome.WinnerSide);
        }

        return lines;
    }

    private static (string, BattleSetup)[] Build()
    {
        static BattleUnitDef Unit(int id, int side, int hp, int attack, int defense, int speed, int crit = 0)
            => new(id, side, Fix.FromInt(hp), Fix.FromInt(attack), Fix.FromInt(defense), Fix.FromInt(speed), crit);

        static BattleCommand Cmd(int tick, int unit, int target) => new(tick, unit, target);

        return new (string, BattleSetup)[]
        {
            // 1. 最简：两个单位互砍。用来抓「每次攻击触发两次」这类规则错。
            ("v1-duel", new BattleSetup(
                version: 1, seed: 0x0000_0000_0000_0001UL,
                units: new[] { Unit(1, 0, 100, 10, 0, 10), Unit(2, 1, 100, 10, 0, 10) },
                maxTicks: 200)),

            // 2. 同速多人：排序稳定性一旦按实现变，这里立刻分叉。
            ("v1-same-speed", new BattleSetup(
                version: 1, seed: 0x1111_2222_3333_4444UL,
                units: new[]
                {
                    Unit(10, 0, 300, 25, 5, 20), Unit(11, 0, 300, 25, 5, 20), Unit(12, 0, 300, 25, 5, 20),
                    Unit(20, 1, 300, 25, 5, 20), Unit(21, 1, 300, 25, 5, 20), Unit(22, 1, 300, 25, 5, 20),
                },
                maxTicks: 200)),

            // 3. 暴击路径：随机序列必须与其他平台逐步相同。
            ("v1-crit", new BattleSetup(
                version: 1, seed: 0xDEAD_BEEF_CAFE_BABEUL,
                units: new[] { Unit(1, 0, 800, 60, 10, 18, crit: 500), Unit(2, 1, 800, 60, 10, 18, crit: 500) },
                maxTicks: 300)),

            // 4. 除不尽的定点除法 + 百分比血量比较。
            ("v1-fraction", new BattleSetup(
                version: 1, seed: 0x0F0F_0F0F_0F0F_0F0FUL,
                units: new[]
                {
                    Unit(1, 0, 333, 37, 13, 21), Unit(2, 0, 337, 37, 13, 19),
                    Unit(3, 1, 341, 37, 13, 20),
                },
                maxTicks: 400)),

            // 5. 溢出饱和：攻击远大于血量上限，伤害计算必须饱和而不是回绕。
            ("v1-saturate", new BattleSetup(
                version: 1, seed: 0xAAAA_BBBB_CCCC_DDDDUL,
                units: new[] { Unit(1, 0, 32000, 32000, 0, 30), Unit(2, 1, 32000, 32000, 0, 30) },
                maxTicks: 50)),

            // 6. 带指令流：端到端覆盖「指令先于普攻、同目标死亡后的重定向」。
            ("v1-commands", new BattleSetup(
                version: 1, seed: 0x0123_4567_89AB_CDEFUL,
                units: new[]
                {
                    Unit(1, 0, 900, 50, 20, 24), Unit(2, 0, 700, 70, 10, 16),
                    Unit(3, 1, 850, 55, 15, 22), Unit(4, 1, 950, 45, 25, 14),
                },
                commands: new[]
                {
                    Cmd(1, 1, 4), Cmd(1, 3, 2), Cmd(2, 2, 3), Cmd(3, 1, 3), Cmd(3, 4, 1), Cmd(4, 2, 4),
                },
                maxTicks: 300)),
        };
    }
}
