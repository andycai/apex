using System;

namespace NextBattle
{
    /// <summary>
    /// 一个参战单位。<b>全部数值都是定点</b>——这里不出现 <c>float</c> 是刻意的，
    /// 因为配置表里一个 <c>1.15f</c> 就足以让两端算出不同的伤害。
    /// </summary>
    public readonly struct BattleUnitDef
    {
        /// <summary>战斗内唯一 id（不是玩家 uid，一个玩家可能有多个单位）。</summary>
        public readonly int Id;

        /// <summary>阵营。只支持两个阵营：0 与 1。</summary>
        public readonly int Side;

        /// <summary>初始血量。</summary>
        public readonly Fix MaxHp;

        /// <summary>攻击力。</summary>
        public readonly Fix Attack;

        /// <summary>防御力（减伤为防御的一半）。</summary>
        public readonly Fix Defense;

        /// <summary>速度，决定行动顺序（降序；同速按 <see cref="Id"/> 升序）。</summary>
        public readonly Fix Speed;

        /// <summary>暴击率，千分比（0–1000）。暴击伤害为 1.5 倍。</summary>
        public readonly int CritPerMille;

        /// <summary>按字段逐个构造。参数用位置顺序而不是命名参数，是因为它会被生成器批量填。</summary>
        public BattleUnitDef(int id, int side, Fix maxHp, Fix attack, Fix defense, Fix speed, int critPerMille = 0)
        {
            Id = id;
            Side = side;
            MaxHp = maxHp;
            Attack = attack;
            Defense = defense;
            Speed = speed;
            CritPerMille = critPerMille;
        }
    }

    /// <summary>
    /// 一条玩家指令：在第 <see cref="Tick"/> 回合让 <see cref="UnitId"/> 打 <see cref="TargetId"/>。
    /// 输入流就是这些指令的序列——<b>它是指令不是结果</b>，所以服务端能用它重算出同一场战斗。
    /// </summary>
    public readonly struct BattleCommand
    {
        /// <summary>生效回合并（1 起）。</summary>
        public readonly int Tick;

        /// <summary>下指令的单位。</summary>
        public readonly int UnitId;

        /// <summary>目标单位。目标已死或不存在时退回「id 最小的存活敌人」。</summary>
        public readonly int TargetId;

        /// <summary>构造一条指令。</summary>
        public BattleCommand(int tick, int unitId, int targetId)
        {
            Tick = tick;
            UnitId = unitId;
            TargetId = targetId;
        }
    }

    /// <summary>
    /// 一场战斗的完整输入：版本号 + 种子 + 双方阵容 + 指令流 + 回合上限。
    ///
    /// <para>
    /// <b>这个对象就是录像</b>。把它序列化存下来（几 KB），一年后用同一版本的规则重放，
    /// 应该得到逐位相同的 <see cref="BattleOutcome.Hash"/>。所以构造期就把数组复制一份：
    /// 让调用方在模拟中途改数组而录像没变，是确定性最难查的一类破坏。
    /// </para>
    /// </summary>
    public sealed class BattleSetup
    {
        /// <summary>默认回合上限。卡牌战斗很少超过 600 回合。</summary>
        public const int DefaultMaxTicks = 600;

        /// <summary>单位数量上限。这不是玩法限制，是防止畸形输入把内存吃爆。</summary>
        public const int MaxUnits = 1024;

        /// <summary>回合上限的硬顶。</summary>
        public const int MaxTicksLimit = 10_000;

        /// <summary>构造一场战斗的输入。会立刻校验并复制数组，无效输入在构造期就报。</summary>
        public BattleSetup(
            int version,
            ulong seed,
            BattleUnitDef[] units,
            BattleCommand[]? commands = null,
            int maxTicks = DefaultMaxTicks)
        {
            if (version <= 0)
                throw new ArgumentOutOfRangeException(nameof(version), "战斗版本号必须为正：录像回放靠它选规则");
            if (units is null || units.Length == 0)
                throw new ArgumentException("战斗至少需要一个单位", nameof(units));
            if (units.Length > MaxUnits)
                throw new ArgumentOutOfRangeException(nameof(units), $"单位数 {units.Length} 超过上限 {MaxUnits}");
            if (maxTicks <= 0 || maxTicks > MaxTicksLimit)
                throw new ArgumentOutOfRangeException(nameof(maxTicks), $"回合上限必须在 1–{MaxTicksLimit} 之间");

            Commands = commands is null || commands.Length == 0
                ? Array.Empty<BattleCommand>()
                : (BattleCommand[])commands.Clone();
            Units = (BattleUnitDef[])units.Clone();
            Version = version;
            Seed = seed;
            MaxTicks = maxTicks;

            Validate();
        }

        /// <summary>战斗规则版本号。必须与配置表版本绑定，否则老录像用新表回放会得出不同结果。</summary>
        public int Version { get; }

        /// <summary>随机种子。<b>只能由服务端生成</b>。</summary>
        public ulong Seed { get; }

        /// <summary>参战单位（已复制）。</summary>
        public BattleUnitDef[] Units { get; }

        /// <summary>指令流（已复制）。</summary>
        public BattleCommand[] Commands { get; }

        /// <summary>回合上限。</summary>
        public int MaxTicks { get; }

        private void Validate()
        {
            var sides = new int[Units.Length];
            var sideCount = 0;
            for (var i = 0; i < Units.Length; i++)
            {
                var unit = Units[i];
                if (unit.MaxHp.Raw <= 0)
                    throw new ArgumentException($"单位 {unit.Id} 的血量必须为正", nameof(Units));
                if (unit.Attack.Raw < 0 || unit.Defense.Raw < 0 || unit.Speed.Raw < 0)
                    throw new ArgumentException($"单位 {unit.Id} 的攻击/防御/速度不能为负", nameof(Units));
                if (unit.CritPerMille < 0 || unit.CritPerMille > 1000)
                    throw new ArgumentOutOfRangeException(nameof(Units), $"单位 {unit.Id} 的暴击千分比越界");

                for (var j = 0; j < i; j++)
                    if (Units[j].Id == unit.Id)
                        throw new ArgumentException($"单位 id {unit.Id} 重复", nameof(Units));

                var known = false;
                for (var s = 0; s < sideCount; s++)
                    if (sides[s] == unit.Side) { known = true; break; }
                if (!known)
                {
                    if (sideCount == 2)
                        throw new ArgumentException($"阵营数超过 2（出现 {unit.Side}）", nameof(Units));
                    sides[sideCount++] = unit.Side;
                }
            }

            if (sideCount != 2)
                throw new ArgumentException($"必须恰好两个阵营，实际 {sideCount} 个", nameof(Units));

            for (var i = 0; i < Commands.Length; i++)
            {
                var command = Commands[i];
                if (command.Tick < 1 || command.Tick > MaxTicks)
                    throw new ArgumentException($"指令回合 {command.Tick} 超出 1–{MaxTicks}", nameof(Commands));
                if (IndexOfId(Units, command.UnitId) < 0)
                    throw new ArgumentException($"指令引用了不存在的单位 {command.UnitId}", nameof(Commands));
                if (IndexOfId(Units, command.TargetId) < 0)
                    throw new ArgumentException($"指令目标 {command.TargetId} 不存在", nameof(Commands));
            }
        }

        internal static int IndexOfId(BattleUnitDef[] units, int id)
        {
            // 线性查找而不是 Dictionary：单位的迭代顺序会进哈希，用哈希容器就等于
            // 把「顺序」交给运行时的实现细节。单位数上限 1024，线性查找不是瓶颈。
            for (var i = 0; i < units.Length; i++)
                if (units[i].Id == id) return i;
            return -1;
        }
    }

    /// <summary>
    /// 一场战斗的结果。双方各自算一遍，比对 <see cref="Hash"/> 即可。
    /// </summary>
    public sealed class BattleOutcome
    {
        internal BattleOutcome(int winnerSide, int ticks, int actions, ulong hash64, int[] hpRaw, bool[] alive)
        {
            WinnerSide = winnerSide;
            Ticks = ticks;
            Actions = actions;
            Hash64 = hash64;
            Hash = unchecked((int)((hash64 >> 32) ^ hash64));
            HpRaw = hpRaw;
            Alive = alive;
        }

        /// <summary>胜方阵营；<c>-1</c> 表示回合耗尽且双方剩余血量相同。</summary>
        public int WinnerSide { get; }

        /// <summary>实际进行的回合数。</summary>
        public int Ticks { get; }

        /// <summary>实际发生的攻击次数。用来区分「打得快」与「打得久但每次都很小」。</summary>
        public int Actions { get; }

        /// <summary>64 位结果摘要。跨端比对用它，避免 32 位折叠带来的偶然相等。</summary>
        public ulong Hash64 { get; }

        /// <summary>32 位结果摘要（由 <see cref="Hash64"/> 折叠而来），便于日志与断言。</summary>
        public int Hash { get; }

        /// <summary>每个单位的最终血量原始值，顺序与 <see cref="BattleSetup.Units"/> 一致。</summary>
        public int[] HpRaw { get; }

        /// <summary>每个单位是否存活，顺序同上。</summary>
        public bool[] Alive { get; }
    }
}
