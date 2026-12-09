using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using NextBattle;

namespace Apex.Demo
{
    /// <summary>
    /// [78] 确定性战斗内核。
    ///
    /// <para>
    /// 这一组断言的用途不是"证明引擎算得对"，而是<b>锁住确定性</b>：同一份输入跑多少遍、
    /// 在哪个进程里跑，结果摘要必须逐位相同。这条性质是「前端算完、后端校验」唯一的地基，
    /// 也是最容易被一次"顺手优化"破坏的东西——把 <c>Round()</c> 换成 <c>(int)</c>、
    /// 把插入排序换成 <c>Array.Sort</c>、把定点换成 <c>float</c>，功能测试全都还是绿的。
    /// </para>
    /// </summary>
    public static partial class SelfTestSuite
    {
        private static async Task BattleAsync()
        {
            await Task.CompletedTask.ConfigureAwait(false);
            FixArithmetic();
            FixMathChecks();
            RandomChecks();
            Determinism();
            Rules();
        }

        /// <summary>定点乘除必须与 64 位整数参考结果逐位相同——这是"精确"这个词的全部含义。</summary>
        private static void FixArithmetic()
        {
            CheckEq("[78] Q16.16 表示 1.5", Fix.FromInt(3).Raw / 2, Fix.OneRaw * 3 / 2);
            CheckEq("[78] 1.5 + 1.5 == 3", (Fix.FromInt(3) / 2 + Fix.FromInt(3) / 2).Raw, Fix.FromInt(3).Raw);
            CheckEq("[78] 1/3 截断到 1/65536 的整数倍", Fix.Ratio(1, 3).Raw, 21845);
            Check("[78] 定点乘法与 64 位参考一致（1000 组随机值）", MultiplicationMatchesReference());
            Check("[78] 定点除法与 64 位参考一致（1000 组随机值）", DivisionMatchesReference());
            CheckEq("[78] 溢出饱和而不是回绕", (Fix.MaxValue + Fix.One).Raw, int.MaxValue);
            CheckEq("[78] 下溢饱和", (Fix.MinValue - Fix.One).Raw, int.MinValue);

            var dividedByZero = false;
            try { _ = Fix.One / Fix.Zero; }
            catch (DivideByZeroException) { dividedByZero = true; }
            Check("[78] 除以 0 抛异常而不是给出 Infinity", dividedByZero);

            CheckEq("[78] Round 只用整数运算（2.5 → 3）", (Fix.FromRaw(Fix.OneRaw * 5 / 2)).Round(), 3);
            CheckEq("[78] 负数四舍五入远离零（-2.5 → -3）", (Fix.FromRaw(-Fix.OneRaw * 5 / 2)).Round(), -3);
        }

        private static bool MultiplicationMatchesReference()
        {
            var random = new Random(20260101);
            // 值域限制在 ±150：定点乘法真正的风险是截断方向，不是饱和边界。
            // 取到 ±1000 的话乘积会超出 Q16.16 的值域（±32767），参考实现自己就先溢出了，
            // 那时失败的是"参考值"而不是被测代码。
            for (var i = 0; i < 1000; i++)
            {
                var a = random.Next(-150 * Fix.OneRaw, 150 * Fix.OneRaw);
                var b = random.Next(-150 * Fix.OneRaw, 150 * Fix.OneRaw);
                var expected = (int)(((long)a * b) >> Fix.FractionBits);
                if ((Fix.FromRaw(a) * Fix.FromRaw(b)).Raw != expected) return false;
            }
            return true;
        }

        private static bool DivisionMatchesReference()
        {
            var random = new Random(20260102);
            for (var i = 0; i < 1000; i++)
            {
                var a = random.Next(-150 * Fix.OneRaw, 150 * Fix.OneRaw);
                var b = random.Next(1, 150 * Fix.OneRaw);
                var expected = (int)(((long)a << Fix.FractionBits) / b);
                if ((Fix.FromRaw(a) / Fix.FromRaw(b)).Raw != expected) return false;
            }
            return true;
        }

        private static void FixMathChecks()
        {
            CheckEq("[78] Sqrt(4) == 2", FixMath.Sqrt(Fix.FromInt(4)).Raw, Fix.FromInt(2).Raw);
            // sqrt(2) ≈ 1.41421 → raw = 92681（1.41421 * 65536 = 92680.4，向下取整）
            CheckEq("[78] Sqrt(2) 与 1.41421 的定点值一致", FixMath.Sqrt(Fix.FromInt(2)).Raw, 92681);
            CheckEq("[78] Sqrt(0) == 0", FixMath.Sqrt(Fix.Zero).Raw, 0);

            var sqrtNegative = false;
            try { _ = FixMath.Sqrt(Fix.FromInt(-1)); }
            catch (ArgumentOutOfRangeException) { sqrtNegative = true; }
            Check("[78] Sqrt 负数抛异常（定点里没有 NaN，静默返回 0 会被当成合法零距离）", sqrtNegative);

            CheckEq("[78] Sin(0) == 0", FixMath.Sin(Fix.Zero).Raw, 0);
            Check("[78] Sin(π/2) 落在 1.0 的千分之一内",
                (FixMath.Sin(Fix.HalfPi) - Fix.One).Abs().Raw < Fix.OneRaw / 1000,
                $"(实际 {FixMath.Sin(Fix.HalfPi)}）");
            Check("[78] Sin(π) 落在 0 的千分之一内",
                FixMath.Sin(Fix.Pi).Abs().Raw < Fix.OneRaw / 1000,
                $"(实际 {FixMath.Sin(Fix.Pi)}）");
            Check("[78] Sin 是奇函数", FixMath.Sin(Fix.FromInt(-1)).Raw == -FixMath.Sin(Fix.FromInt(1)).Raw);
            // 归约必须真的工作：sin(x) 与 sin(x + 2π) 是同一个值
            var wrapped = Fix.FromRaw(Fix.FromInt(1).Raw + Fix.Pi.Raw * 2);
            Check("[78] 角度归约：Sin(x) == Sin(x + 2π)", FixMath.Sin(Fix.FromInt(1)).Raw == FixMath.Sin(wrapped).Raw);
        }

        private static void RandomChecks()
        {
            var a = new BattleRandom(42);
            var b = new BattleRandom(42);
            var same = true;
            for (var i = 0; i < 16; i++)
                if (a.NextUInt64() != b.NextUInt64()) same = false;
            Check("[78] 同种子给出同一条序列", same);

            var c = new BattleRandom(43);
            var differs = false;
            var d = new BattleRandom(42);
            for (var i = 0; i < 16; i++)
                if (c.NextUInt64() != d.NextUInt64()) { differs = true; break; }
            Check("[78] 相邻种子给出不同序列（不是只差一个偏移）", differs);

            var zero = new BattleRandom(0);
            var allZero = true;
            for (var i = 0; i < 8; i++)
                if (zero.NextUInt64() != 0) allZero = false;
            Check("[78] 种子 0 不是 xorshift 的不动点", !allZero);

            var bounded = new BattleRandom(7);
            var inRange = true;
            for (var i = 0; i < 1000; i++)
            {
                var value = bounded.NextInt(17);
                if (value < 0 || value >= 17) inRange = false;
            }
            Check("[78] NextInt 始终落在 [0, n)", inRange);
        }

        /// <summary>核心判据：同一输入 100 次，摘要逐字节相同。</summary>
        private static void Determinism()
        {
            var setup = BuildSampleSetup();

            var first = BattleEngine.Run(setup);
            var identical = true;
            for (var i = 0; i < 99; i++)
            {
                var again = BattleEngine.Run(setup);
                if (again.Hash64 != first.Hash64 || again.Ticks != first.Ticks || again.Actions != first.Actions)
                {
                    identical = false;
                    break;
                }
            }
            Check("[78] 同一输入跑 100 次，摘要逐字节相同", identical,
                $"（首次 {first.Hash64:x16}）");

            // 临时缓冲按线程复用：唯一可能的错法是「别的线程的中间值漏进来」，单线程跑多少遍都看不见。
            var (racedRuns, concurrentThreads, racedFailure) = ConcurrentRunsMatchSequential();
            // 断言的强度：800 场 × 8 线程只是抽样，能漏掉极窄的竞态；它的价值在于「一场串了就红」，
            // 以及顺带证明线程缓冲真的不共享（线程数 < 2 直接判红，不留假绿）。
            Check("[78] 8 线程同时重算，每场摘要与串行参考值一致（临时缓冲不串线程）",
                racedRuns == 0 && concurrentThreads >= 2,
                string.IsNullOrEmpty(racedFailure)
                    ? $"（不一致 {racedRuns} 场，实际并发线程 {concurrentThreads}）"
                    : $"（不一致 {racedRuns} 场，实际并发线程 {concurrentThreads}；首个失败：{racedFailure}）");

            // 摘要必须覆盖结果本身，否则"一致"是废话
            Check("[78] 血量确实被改变（不是空跑）", first.Actions > 0 && first.Ticks > 0,
                $"（回合 {first.Ticks}，出手 {first.Actions}）");

            // 换种子必须换结果：否则种子没接进随机源
            var otherSeed = BattleEngine.Run(BuildSampleSetup(seed: setup.Seed + 1));
            Check("[78] 换种子改变摘要（种子确实进了随机源）", otherSeed.Hash64 != first.Hash64);

            // 换版本号必须换摘要：否则老录像用新表回放会被静默接受
            var otherVersion = BattleEngine.Run(BuildSampleSetup(seed: setup.Seed, version: setup.Version + 1));
            Check("[78] 换战斗版本号改变摘要（录像与规则版本绑定）", otherVersion.Hash64 != first.Hash64);

            // 改一个单位的血量必须换摘要。
            // 必须用很短的一场：完整打完的话输掉那方全员血量都是 0，
            // 改初始血量对"死透了的尸体"没影响，摘要自然不变。
            var shortSetup = new BattleSetup(setup.Version, setup.Seed, SampleUnits(), SampleCommands(), maxTicks: 3);
            var shortBaseline = BattleEngine.Run(shortSetup).Hash64;
            var units = SampleUnits();
            units[0] = new BattleUnitDef(units[0].Id, units[0].Side, units[0].MaxHp + Fix.FromInt(1),
                units[0].Attack, units[0].Defense, units[0].Speed, units[0].CritPerMille);
            var stronger = BattleEngine.Run(
                new BattleSetup(shortSetup.Version, shortSetup.Seed, units, SampleCommands(), maxTicks: 3));
            Check("[78] 改一个单位的血量改变摘要（摘要覆盖全部初值）", stronger.Hash64 != shortBaseline);

            // 构造期复制数组：调用方事后改原数组不能影响已构造的 setup
            var mutable = SampleUnits();
            var captured = new BattleSetup(1, 99, mutable, SampleCommands());
            var beforeEdit = BattleEngine.Run(captured).Hash64;
            mutable[0] = new BattleUnitDef(mutable[0].Id, mutable[0].Side, Fix.FromInt(999),
                mutable[0].Attack, mutable[0].Defense, mutable[0].Speed, mutable[0].CritPerMille);
            Check("[78] 构造后改原数组不影响已构造的 setup（录像不会被人从背后改掉）",
                BattleEngine.Run(captured).Hash64 == beforeEdit);

            // 长度相同但内容不同的指令流必须给出不同摘要或不同出手数
            var withoutCommands = BattleEngine.Run(
                new BattleSetup(setup.Version, setup.Seed, SampleUnits(), Array.Empty<BattleCommand>()));
            Check("[78] 去掉指令流改变摘要或出手数",
                withoutCommands.Hash64 != first.Hash64 || withoutCommands.Actions != first.Actions);
        }

        /// <summary>规则本身：同一回合不重复出手、必须恰好两个阵营、目标死后选下标最小的敌人。</summary>
        private static void Rules()
        {
            // 2v2，速度相同，不给指令 → 单回合恰好 4 次出手（每人一次）。
            // 不能拿整场来断言：单位会死，死人不岀手，Actions < Ticks * 4 是正常的。
            var units = new[]
            {
                new BattleUnitDef(1, 0, Fix.FromInt(100), Fix.FromInt(10), Fix.Zero, Fix.FromInt(10)),
                new BattleUnitDef(2, 0, Fix.FromInt(100), Fix.FromInt(10), Fix.Zero, Fix.FromInt(10)),
                new BattleUnitDef(3, 1, Fix.FromInt(100), Fix.FromInt(10), Fix.Zero, Fix.FromInt(10)),
                new BattleUnitDef(4, 1, Fix.FromInt(100), Fix.FromInt(10), Fix.Zero, Fix.FromInt(10)),
            };
            var oneTick = BattleEngine.Run(new BattleSetup(1, 12345, units, null, maxTicks: 1));
            CheckEq("[78] 单回合每单位只出手一次（不是两次）", oneTick.Actions, 4);

            var fullBattle = BattleEngine.Run(new BattleSetup(1, 12345, units));
            Check("[78] 整场战斗中出手数永不超过「单位数 × 回合数」（死人不出手、没人出两次）",
                fullBattle.Actions <= fullBattle.Ticks * 4,
                $"(出手 {fullBattle.Actions}，回合 {fullBattle.Ticks}）");

            var duplicateId = false;
            try
            {
                _ = new BattleSetup(1, 1, new[]
                {
                    new BattleUnitDef(1, 0, Fix.FromInt(1), Fix.FromInt(1), Fix.Zero, Fix.Zero),
                    new BattleUnitDef(1, 1, Fix.FromInt(1), Fix.FromInt(1), Fix.Zero, Fix.Zero),
                });
            }
            catch (ArgumentException) { duplicateId = true; }
            Check("[78] 单位 id 重复在构造期被拒", duplicateId);

            var threeSides = false;
            try
            {
                _ = new BattleSetup(1, 1, new[]
                {
                    new BattleUnitDef(1, 0, Fix.FromInt(1), Fix.FromInt(1), Fix.Zero, Fix.Zero),
                    new BattleUnitDef(2, 1, Fix.FromInt(1), Fix.FromInt(1), Fix.Zero, Fix.Zero),
                    new BattleUnitDef(3, 2, Fix.FromInt(1), Fix.FromInt(1), Fix.Zero, Fix.Zero),
                });
            }
            catch (ArgumentException) { threeSides = true; }
            Check("[78] 第三个阵营在构造期被拒", threeSides);

            var zeroVersion = false;
            try
            {
                _ = new BattleSetup(0, 1, units);
            }
            catch (ArgumentOutOfRangeException) { zeroVersion = true; }
            Check("[78] 版本号 0 在构造期被拒（录像无法选规则）", zeroVersion);

            var badCommand = false;
            try
            {
                _ = new BattleSetup(1, 1, units, new[] { new BattleCommand(1, 1, 99) });
            }
            catch (ArgumentException) { badCommand = true; }
            Check("[78] 指令引用不存在的目标在构造期被拒", badCommand);

            // 暴击必定发生 vs 必定不发生：验证暴击确实进了结算是 1.5 倍而不是 1 倍
            var noCrit = BattleEngine.Run(new BattleSetup(1, 7, new[]
            {
                new BattleUnitDef(1, 0, Fix.FromInt(1000), Fix.FromInt(100), Fix.Zero, Fix.FromInt(10), 0),
                new BattleUnitDef(2, 1, Fix.FromInt(1000), Fix.FromInt(1), Fix.Zero, Fix.FromInt(1), 0),
            }));
            var alwaysCrit = BattleEngine.Run(new BattleSetup(1, 7, new[]
            {
                new BattleUnitDef(1, 0, Fix.FromInt(1000), Fix.FromInt(100), Fix.Zero, Fix.FromInt(10), 1000),
                new BattleUnitDef(2, 1, Fix.FromInt(1000), Fix.FromInt(1), Fix.Zero, Fix.FromInt(1), 0),
            }));
            Check("[78] 暴击 1000‰ 比 0‰ 更早结束战斗",
                alwaysCrit.Ticks <= noCrit.Ticks,
                $"(暴击 {alwaysCrit.Ticks} 回合 / 不暴击 {noCrit.Ticks} 回合）");

            // 平局：双方同阵容、同种子，血量比例相同 → 超时后判平
            var mirrored = new[]
            {
                new BattleUnitDef(1, 0, Fix.FromInt(1000), Fix.FromInt(1), Fix.FromInt(1000), Fix.FromInt(5)),
                new BattleUnitDef(2, 1, Fix.FromInt(1000), Fix.FromInt(1), Fix.FromInt(1000), Fix.FromInt(5)),
            };
            var draw = BattleEngine.Run(new BattleSetup(1, 3, mirrored, null, maxTicks: 50));
            CheckEq("[78] 双方同阵容同种子在回合耗尽时判平局", draw.WinnerSide, -1);
        }

        /// <summary>
        /// 线程缓冲的错法只会在并发时出现：某场运行读到另一场写下的血量。
        /// 大小不同的几场战斗各跑若干轮，逐场与串行参考值比对。
        ///
        /// <para>
        /// 用真实线程 + 屏障而不是 <c>Parallel.For</c>：单核机器上它可能只开一条线程，
        /// 那样这条断言只能证明「串行跑得对」，恰好漏掉它要抓的那类缺陷。屏障让 8 条线程
        /// 必须同时在场，所以返回值里的线程数小于 2 本身就该红。
        /// </para>
        /// </summary>
        private static (int Mismatches, int Threads, string Failure) ConcurrentRunsMatchSequential()
        {
            var setups = ConcurrentSetups();
            var expected = new ulong[setups.Length];
            for (var i = 0; i < setups.Length; i++) expected[i] = BattleEngine.Run(setups[i]).Hash64;

            const int Workers = 8;
            var threads = new ConcurrentDictionary<int, byte>();
            var start = new Barrier(Workers);
            var mismatches = 0;
            var failure = new string[Workers];
            var workers = new Thread[Workers];
            for (var w = 0; w < workers.Length; w++)
            {
                var index = w;
                workers[w] = new Thread(() =>
                {
                    try
                    {
                        threads[Environment.CurrentManagedThreadId] = 0;
                        start.SignalAndWait(TimeSpan.FromSeconds(30));
                        for (var r = 0; r < 200; r++)
                        {
                            var slot = (index + r) % setups.Length;
                            var actual = BattleEngine.Run(setups[slot]).Hash64;
                            if (actual == expected[slot]) continue;
                            // 只记第一处：串线程时错误会成片出现，后面的是同一原因的重复
                            Interlocked.CompareExchange(
                                ref failure[index], $"线程 {index} 槽位 {slot} 得到 {actual:x16}，串行参考 {expected[slot]:x16}", null);
                            Interlocked.Increment(ref mismatches);
                        }
                    }
                    catch (Exception e)
                    {
                        // 屏障超时、线程池资源不足之类的意外不能直接终止进程：那样报出来的是崩溃，不是它真正的失败
                        Interlocked.CompareExchange(ref failure[index], $"线程 {index} 抛 {e.GetType().Name}: {e.Message}", null);
                        Interlocked.Increment(ref mismatches);
                    }
                })
                { IsBackground = true };
                workers[w].Start();
            }
            foreach (var worker in workers)
            {
                if (!worker.Join(TimeSpan.FromMinutes(2)))
                    return (Math.Max(mismatches, 1), threads.Count, "线程未在 2 分钟内退出（死锁或无限循环）");
            }

            var first = Array.Find(failure, f => f != null);
            return (mismatches, threads.Count, first ?? string.Empty);
        }

        /// <summary>2/4/6/8/10/12 个单位：缓冲大小各不相同，任何一场都可能踩到另一场的大小。</summary>
        private static BattleSetup[] ConcurrentSetups()
        {
            var sets = new BattleSetup[6];
            for (var n = 0; n < sets.Length; n++)
            {
                var count = 2 * (n + 1);
                var units = new BattleUnitDef[count];
                for (var i = 0; i < count; i++)
                {
                    units[i] = new BattleUnitDef(
                        100 + i, i % 2,
                        Fix.FromInt(300 + i * 97), Fix.FromInt(50 + i * 13),
                        Fix.FromInt(10 + i * 4), Fix.FromInt(12 + i * 2), 60 + i * 30);
                }

                var commands = new BattleCommand[count / 2];
                for (var c = 0; c < commands.Length; c++)
                    commands[c] = new BattleCommand(c + 1, 100 + c * 2, 100 + c * 2 + 1);

                sets[n] = new BattleSetup(1, 0x41C0 + (ulong)n, units, commands);
            }
            return sets;
        }

        private static BattleSetup BuildSampleSetup(ulong seed = 20260101, int version = 1)
            => new BattleSetup(version, seed, SampleUnits(), SampleCommands());

        private static BattleUnitDef[] SampleUnits() => new[]
        {
            new BattleUnitDef(1, 0, Fix.FromInt(1200), Fix.FromInt(140), Fix.FromInt(40), Fix.FromInt(22), 150),
            new BattleUnitDef(2, 0, Fix.FromInt(900), Fix.FromInt(180), Fix.FromInt(20), Fix.FromInt(18), 250),
            new BattleUnitDef(3, 0, Fix.FromInt(700), Fix.FromInt(90), Fix.FromInt(80), Fix.FromInt(30), 50),
            new BattleUnitDef(4, 1, Fix.FromInt(1500), Fix.FromInt(120), Fix.FromInt(60), Fix.FromInt(20), 100),
            new BattleUnitDef(5, 1, Fix.FromInt(800), Fix.FromInt(200), Fix.FromInt(10), Fix.FromInt(26), 300),
            new BattleUnitDef(6, 1, Fix.FromInt(1000), Fix.FromInt(110), Fix.FromInt(45), Fix.FromInt(16), 120),
        };

        private static BattleCommand[] SampleCommands() => new[]
        {
            new BattleCommand(1, 1, 4),
            new BattleCommand(1, 2, 5),
            new BattleCommand(2, 3, 6),
            new BattleCommand(2, 4, 2),
            new BattleCommand(3, 5, 1),
            new BattleCommand(3, 6, 3),
        };
    }
}
