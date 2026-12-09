using System;

namespace NextBattle
{
    /// <summary>
    /// 战斗模拟器。<b>纯函数式</b>：同样的 <see cref="BattleSetup"/> 一定给出同样的
    /// <see cref="BattleOutcome"/>，不用外部随机源、不读时钟、结果不依赖任何静态可变状态。
    /// <para>
    /// 唯一的静态可变量是<strong>每线程的临时缓冲</strong>（复用数组以减少 GC），它只影响速度不影响结果：
    /// 每次运行都把要读的位置从头写满，跨调用不传值。它也不是全局共享的——按线程隔离，
    /// 所以并发调用不会互相踩。
    /// </para>
    ///
    /// <para>
    /// 返回值只由「输入 + 规则版本」决定。这条性质是整个「前端算完、后端校验」方案的地基：
    /// 一旦引擎里出现 <c>DateTime.Now</c>、<c>System.Random</c>、<c>float</c>、
    /// 或者依赖 <c>Dictionary</c> 的迭代顺序，两端就会算出不同结果，而且只在某些
    /// 玩家手机上不一致——排查成本高到没人愿意查，最后方案会被放弃。
    /// </para>
    ///
    /// <para>
    /// <b>为什么全量重放而不是增量</b>：永远从 tick 1 算起。看起来低效，但它保证
    /// 「录像 = 输入」：没有中间状态要序列化，没有存档格式要版本化。单场在微秒级，
    /// 这点成本买到的可复现性很划算。
    /// </para>
    /// </summary>
    public static class BattleEngine
    {
        /// <summary>暴击伤害 150%。</summary>
        private static readonly Fix CritMultiplier = Fix.FromRaw((3 << Fix.FractionBits) / 2);

        /// <summary>防御减伤的除数：实际伤害 = 攻击 − 防御/2。</summary>
        private const int DefenseDivisor = 2;

        /// <summary>最小伤害。高防御方不能完全免疫，否则一场战斗可以无限空转。</summary>
        private static readonly Fix MinimumDamage = Fix.FromRaw(Fix.OneRaw / 100);

        private const ulong HashBasis = 14695981039346656037UL;

        private const ulong HashPrime = 1099511628211UL;

        /// <summary>跑一场战斗。无锁、不抛异常（非法输入在 <see cref="BattleSetup"/> 构造期就拦了）。
        /// <para>
        /// 除交付给 <see cref="BattleOutcome"/> 的两个数组外不再分配：临时缓冲按线程复用，
        /// 且每次运行都从头写满（<c>hp</c>/<c>alive</c>/<c>sideOf</c>/<c>order</c> 全部覆盖，
        /// <c>commanded</c> 每回合清零）。因此<strong>结果仍然只由输入决定</strong>。
        /// 不用单个全局缓冲是因为那样会把并发调用变成数据竞争；按线程隔离后，两个线程各算各的。
        /// </para>
        /// </summary>
        public static BattleOutcome Run(BattleSetup setup)
        {
            if (setup is null) throw new ArgumentNullException(nameof(setup));

            var scratch = RentScratch(setup.Units.Length, setup.Commands.Length);
            try
            {
                return RunCore(setup, scratch);
            }
            finally
            {
                scratch.InUse = false;
            }
        }

        private static BattleOutcome RunCore(BattleSetup setup, Scratch scratch)
        {
            var units = setup.Units;
            var count = units.Length;

            var hp = scratch.Hp;
            var alive = new bool[count];
            var sideOf = scratch.SideOf;
            var sides = scratch.Sides;
            var sideCount = 0;

            for (var i = 0; i < count; i++)
            {
                hp[i] = units[i].MaxHp;
                alive[i] = true;
                var side = units[i].Side;
                sideOf[i] = side;
                if (sideCount == 0) { sides[0] = side; sideCount = 1; }
                else if (sides[0] != side)
                {
                    if (sideCount == 1) { sides[1] = side; sideCount = 2; }
                    // sideCount == 2 时再出现第三种阵营已被构造期拒绝，走不到这里
                }
            }

            var order = BuildOrder(units, count, scratch.Order);
            var commanded = scratch.Commanded;
            var commandCount = SortedCommands(setup.Commands, scratch.Commands);
            var commands = scratch.Commands;
            var random = new BattleRandom(setup.Seed);

            var hash = HashBasis;
            hash = Mix(hash, (ulong)(uint)setup.Version);
            hash = Mix(hash, setup.Seed);
            hash = Mix(hash, (ulong)(uint)count);

            var actions = 0;
            var ticks = 0;
            var commandIndex = 0;

            for (var tick = 1; tick <= setup.MaxTicks; tick++)
            {
                ticks = tick;
                if (AliveCount(alive, sideOf, sides[0], count) == 0 ||
                    AliveCount(alive, sideOf, sides[1], count) == 0)
                    break;

                Array.Clear(commanded, 0, count);
                var actedThisTick = false;

                // 第一轮：本回合的指令，按「tick 升序 + 输入顺序」执行
                while (commandIndex < commandCount && commands[commandIndex].Tick == tick)
                {
                    var command = commands[commandIndex];
                    commandIndex++;

                    var attacker = BattleSetup.IndexOfId(units, command.UnitId);
                    if (attacker < 0 || !alive[attacker]) continue;
                    if (commanded[attacker]) continue; // 同一回合多条指令只认第一条

                    var target = BattleSetup.IndexOfId(units, command.TargetId);
                    // 目标已死或打到自己人 → 退回「下标最小的存活敌人」。
                    // 这是规则而不是兜底：端到端一致的前提是任何输入下都有确定的目标。
                    if (target < 0 || !alive[target] || sideOf[target] == sideOf[attacker])
                        target = FirstAliveEnemy(alive, sideOf, sideOf[attacker], count);
                    if (target < 0) continue;

                    Strike(units, hp, alive, attacker, target, ref random, ref hash);
                    commanded[attacker] = true;
                    actedThisTick = true;
                    actions++;
                }

                // 第二轮：没下指令的存活单位按速度顺序自动普攻。
                // 已下指令的单位不再出手——否则「下了指令」等于「攻击两次」，
                // 而这个 bug 在对称阵容下完全看不出来。
                for (var o = 0; o < count; o++)
                {
                    var attacker = order[o];
                    if (!alive[attacker] || commanded[attacker]) continue;

                    var target = FirstAliveEnemy(alive, sideOf, sideOf[attacker], count);
                    if (target < 0) break;

                    Strike(units, hp, alive, attacker, target, ref random, ref hash);
                    actedThisTick = true;
                    actions++;
                }

                // 一整回合没有任何人出手（双方都已无敌人或全灭）：
                // 再转下去也不会变化，直接结束而不是空转到 MaxTicks。
                if (!actedThisTick) break;
            }

            var winner = DetermineWinner(units, hp, alive, sideOf, sides, count);

            var hpRaw = new int[count];
            for (var i = 0; i < count; i++) hpRaw[i] = hp[i].Raw;
            for (var i = 0; i < count; i++) hash = Mix(hash, (ulong)(uint)hpRaw[i]);
            for (var i = 0; i < count; i++) hash = Mix(hash, alive[i] ? 1UL : 0UL);
            hash = Mix(hash, (ulong)(uint)ticks);
            hash = Mix(hash, (ulong)(uint)actions);
            hash = Mix(hash, unchecked((ulong)(long)winner));

            return new BattleOutcome(winner, ticks, actions, hash, hpRaw, alive);
        }

        /// <summary>
        /// 按 tick 稳定排序，结果写进调用方给的缓冲。插入排序而非 <c>Array.Sort</c>：后者不稳定，
        /// 同一 tick 内两条指令的先后会随实现变，而先后会改变伤害结算顺序。
        /// 指令流通常几十到几百条，插入排序足够。返回排好的条数。
        /// </summary>
        private static int SortedCommands(BattleCommand[] commands, BattleCommand[] buffer)
        {
            var length = commands.Length;
            if (length == 0) return 0;
            Array.Copy(commands, buffer, length);
            for (var i = 1; i < length; i++)
            {
                var value = buffer[i];
                var j = i - 1;
                while (j >= 0 && buffer[j].Tick > value.Tick)
                {
                    buffer[j + 1] = buffer[j];
                    j--;
                }
                buffer[j + 1] = value;
            }
            return length;
        }

        /// <summary>行动顺序：速度降序，同速按 Id 升序。定下就冻结，不在循环里因死亡重排。</summary>
        private static int[] BuildOrder(BattleUnitDef[] units, int count, int[] order)
        {
            for (var i = 0; i < count; i++) order[i] = i;
            for (var i = 1; i < count; i++)
            {
                var index = order[i];
                var j = i - 1;
                while (j >= 0 && CompareUnits(units, order[j], index) < 0)
                {
                    order[j + 1] = order[j];
                    j--;
                }
                order[j + 1] = index;
            }
            return order;
        }

        /// <summary>负数表示 a 应排在 b 之后（a 更慢）。</summary>
        private static int CompareUnits(BattleUnitDef[] units, int a, int b)
        {
            var bySpeed = units[a].Speed.Raw.CompareTo(units[b].Speed.Raw);
            return bySpeed != 0 ? bySpeed : units[b].Id.CompareTo(units[a].Id);
        }

        private static void Strike(
            BattleUnitDef[] units,
            Fix[] hp,
            bool[] alive,
            int attacker,
            int target,
            ref BattleRandom random,
            ref ulong hash)
        {
            var reduced = units[attacker].Attack - units[target].Defense / DefenseDivisor;
            if (reduced < MinimumDamage) reduced = MinimumDamage;

            // 掷骰必须在任何提前返回之前完成：若「目标已死就不掷」，
            // 随机序列会随战斗进程分叉，两端只要有一处判定顺序不同就再也追不回来。
            var crit = units[attacker].CritPerMille > 0
                       && random.ChancePerMille(units[attacker].CritPerMille);
            if (crit) reduced *= CritMultiplier;

            var damage = reduced.Round();
            if (damage < 1) damage = 1;

            var remaining = hp[target] - Fix.FromInt(damage);
            if (remaining.Raw <= 0)
            {
                remaining = Fix.Zero;
                alive[target] = false;
            }
            hp[target] = remaining;

            hash = Mix(hash, (ulong)(uint)attacker);
            hash = Mix(hash, (ulong)(uint)target);
            hash = Mix(hash, (ulong)(uint)damage);
            hash = Mix(hash, crit ? 1UL : 0UL);
        }

        private static int FirstAliveEnemy(bool[] alive, int[] sideOf, int attackerSide, int count)
        {
            for (var i = 0; i < count; i++)
                if (alive[i] && sideOf[i] != attackerSide) return i;
            return -1;
        }

        private static int AliveCount(bool[] alive, int[] sideOf, int side, int count)
        {
            var n = 0;
            for (var i = 0; i < count; i++)
                if (alive[i] && sideOf[i] == side) n++;
            return n;
        }

        private static int DetermineWinner(
            BattleUnitDef[] units, Fix[] hp, bool[] alive, int[] sideOf, int[] sides, int count)
        {
            var alive0 = AliveCount(alive, sideOf, sides[0], count);
            var alive1 = AliveCount(alive, sideOf, sides[1], count);
            if (alive0 > 0 && alive1 == 0) return sides[0];
            if (alive1 > 0 && alive0 == 0) return sides[1];
            if (alive0 == 0 && alive1 == 0) return -1;

            // 回合耗尽：比剩余血量<b>比例</b>，不比绝对值。
            // 绝对值的判据会让「3 个残血小兵」输给「1 个残血大 boss」，
            // 而玩法上前者是赢的。分母用该阵营的初始总血量，死掉的单位也计入分母。
            var ratio0 = HpRatio(units, hp, alive, sideOf, sides[0], count);
            var ratio1 = HpRatio(units, hp, alive, sideOf, sides[1], count);
            if (ratio0 > ratio1) return sides[0];
            if (ratio1 > ratio0) return sides[1];
            return -1;
        }

        private static Fix HpRatio(
            BattleUnitDef[] units, Fix[] hp, bool[] alive, int[] sideOf, int side, int count)
        {
            var current = Fix.Zero;
            var maximum = Fix.Zero;
            for (var i = 0; i < count; i++)
            {
                if (sideOf[i] != side) continue;
                maximum += units[i].MaxHp;      // 分母含已阵亡单位，否则「死得越多比例越高」
                if (alive[i]) current += hp[i];
            }
            return maximum.Raw == 0 ? Fix.Zero : current / maximum;
        }

        /// <summary>
        /// 每个线程一份的临时缓冲。不跨线程共享：共享要加锁，而战斗重算是要跑满所有核的。
        /// 缓冲只增不减；每次运行都从头写满需要读的位置，所以上一场的内容漏不进这一场。
        /// </summary>
        private sealed class Scratch
        {
            public Fix[] Hp = Array.Empty<Fix>();

            public int[] SideOf = Array.Empty<int>();

            public int[] Order = Array.Empty<int>();

            public bool[] Commanded = Array.Empty<bool>();

            public BattleCommand[] Commands = Array.Empty<BattleCommand>();

            public readonly int[] Sides = new int[2];

            public bool InUse;

            public void EnsureCapacity(int units, int commands)
            {
                if (Hp.Length < units)
                {
                    Hp = new Fix[units];
                    SideOf = new int[units];
                    Order = new int[units];
                    Commanded = new bool[units];
                }

                if (Commands.Length < commands) Commands = new BattleCommand[commands];
            }
        }

        [ThreadStatic]
        private static Scratch? t_scratch;

        private static Scratch RentScratch(int units, int commands)
        {
            var scratch = t_scratch ??= new Scratch();
            // 同线程重入（目前不会发生）就用一次性缓冲，不踩外层正在用的那份。
            if (scratch.InUse) scratch = new Scratch();
            scratch.EnsureCapacity(units, commands);
            scratch.InUse = true;
            return scratch;
        }

        private static ulong Mix(ulong hash, ulong value)
        {
            // FNV-1a 的 8 字节版：逐字节异或再乘。写成移位循环而不是 BitConverter，
            // 因为 BitConverter 按机器字节序工作——大小端机器上必须得到同一个哈希。
            for (var i = 0; i < 8; i++)
            {
                hash ^= (value >> (i * 8)) & 0xFF;
                hash *= HashPrime;
            }
            return hash;
        }
    }
}
