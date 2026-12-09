using System;
using System.Collections.Generic;
using System.Diagnostics;
using NextBattle;

namespace Apex.Bench
{
    /// <summary>
    /// 单场战斗重算耗时基准（Plan 04 判据 3）。
    ///
    /// <para>
    /// 这个数字不是给"战斗爽不爽"看的，是给容量规划的：前端算完、后端再算一遍做校验，
    /// 意味着每一场战斗在服务端都要付一次完整模拟的代价。跨服服要仲裁多少场/秒，
    /// 就是 <c>单场耗时</c> 决定的——所以必须量到 p50/p99，而不是一个平均值。
    /// </para>
    /// <para>
    /// 用 <see cref="Stopwatch"/> 而不走 <c>IClock</c>：这里量的是"这台机器算一次要多久"，
    /// 是基准工具而不是业务代码，架构规则第 3 条（时间源收敛）本来就不覆盖 samples。
    /// </para>
    /// </summary>
    internal static class BattleBench
    {
        private const int WarmupRounds = 2000;

        public static Task<bool> RunAsync(int rounds, int units)
        {
            var setup = BuildSetup(units);
            var baseline = BattleEngine.Run(setup);
            if (baseline.Actions == 0)
                throw new InvalidOperationException("基准用的阵容一场都没打起来，量出来的耗时没有意义");

            // 长尾归因：把首轮（JIT 冷启动）、预热轮、预热后的计时分开报，
            // 否则「p99 很高」分不清是编译、GC 还是真的慢。
            var cold = Timed(setup, out _);

            var warmupSamples = new long[WarmupRounds];
            for (var i = 0; i < WarmupRounds; i++) warmupSamples[i] = Timed(setup, out _);

            // 快照必须取得比样本数组更晚：`new long[rounds]` 也是分配，
            // 放在前面会把基准自己的 16B/轮算进「每场分配」。
            var samples = new long[rounds];
            var cpuSamples = new long[rounds];
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var gen0Before = GC.CollectionCount(0);
            var gen1Before = GC.CollectionCount(1);
            var gen2Before = GC.CollectionCount(2);

            var cpuCount = 0;
            var cpuSkipped = 0;
            var mismatches = 0;
            for (var i = 0; i < rounds; i++)
            {
                var cpuBefore = CpuClock.Nanoseconds();
                samples[i] = Timed(setup, out var outcome);
                var cpuAfter = CpuClock.Nanoseconds();
                if (cpuBefore >= 0 && cpuAfter >= cpuBefore) cpuSamples[cpuCount++] = cpuAfter - cpuBefore;
                else cpuSkipped++;
                // 每轮都比一下摘要：既避免"整段被优化掉"这个基准经典事故，
                // 又顺手把"同一输入必须同一结果"在这台机器上再验一遍。
                if (outcome.Hash64 != baseline.Hash64) mismatches++;
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            var gen0 = GC.CollectionCount(0) - gen0Before;
            var gen1 = GC.CollectionCount(1) - gen1Before;
            var gen2 = GC.CollectionCount(2) - gen2Before;

            Array.Sort(samples);
            Array.Sort(cpuSamples, 0, cpuCount);
            var warmupSorted = (long[])warmupSamples.Clone();
            Array.Sort(warmupSorted);
            double P(int permille) => samples[Math.Clamp((int)((long)samples.Length * permille / 1000), 0, samples.Length - 1)] / 1000.0;
            double Pw(int permille) => warmupSorted[Math.Clamp((int)((long)warmupSorted.Length * permille / 1000), 0, warmupSorted.Length - 1)] / 1000.0;
            double Pc(int permille) => cpuCount == 0
                ? 0
                : cpuSamples[Math.Clamp((int)((long)cpuCount * permille / 1000), 0, cpuCount - 1)] / 1_000_000.0;

            var p50 = P(500);
            var p99 = P(990);
            var max = samples[^1] / 1000.0;
            var mean = 0.0;
            foreach (var s in samples) mean += s / 1000.0;
            mean /= samples.Length;

            Console.WriteLine();
            // 单体数会被阵容构造取整（一半对一半），报告实际参战数而不是请求值。
            Console.WriteLine($"== 战斗重算基准（{setup.Units.Length} 个单位，{rounds} 轮） ==");
            if (setup.Units.Length != units)
                Console.WriteLine($"  （请求 {units} 个单位，实际 {setup.Units.Length}：阵营要成对）");
            Console.WriteLine($"  回合 {baseline.Ticks}、出手 {baseline.Actions}、摘要 {baseline.Hash64:x16}");
            Console.WriteLine($"  p50 {p50:0.000}ms  p99 {p99:0.000}ms  max {max:0.000}ms  均值 {mean:0.000}ms");
            Console.WriteLine($"  首轮（冷启动） {cold / 1000.0:0.000}ms  预热 {WarmupRounds} 轮内 p99 {Pw(990):0.000}ms  预热后 p99 {p99:0.000}ms");
            if (cpuCount == 0)
                Console.WriteLine($"  线程 CPU：读不到（平台不支持或系统调用失败，{cpuSkipped} 轮缺数），只有 wall-clock 数字");
            else
                Console.WriteLine($"  线程 CPU：p50 {Pc(500):0.000}ms  p99 {Pc(990):0.000}ms  max {cpuSamples[cpuCount - 1] / 1_000_000.0:0.000}ms（排除调度抢占{(cpuSkipped > 0 ? $"，{cpuSkipped} 轮缺数" : "")}）");
            Console.WriteLine($"  每场分配 {allocated / (double)rounds:0.0}B（{rounds} 轮共 {allocated / 1024.0:0.0}KB；不含预热轮与基准自身的样本数组）  GC0/1/2 {gen0}/{gen1}/{gen2}");
            // 单线程:线程数 = 秒/场 → 一个核每秒能仲裁 1000/p99 场
            Console.WriteLine($"  单核吞吐 ≈ {1000.0 / p99:0} 场/s（按 p99 保守估）");
            Console.WriteLine($"  1000 场/s 需要的核数 ≈ {Math.Ceiling(1000 * p99 / 1000.0):0} 个");

            // 判据只看噪声无关的硬指标（见 CpuClock 的说明：wall p99 测的是机器不是引擎）：
            // 分配与 GC 是确定性计数，线程 CPU p50 在本机 load 24–143 之间也只漂 9–16µs。
            // 耗时阈值只当哨兵（p99 < 5ms ≈ 单核 200 场/s 以上）—— 拿它当目标等于在优化别的进程。
            const double AllocBudget = 200, CpuP50BudgetMs = 0.025;
            var perBattle = allocated / (double)rounds;
            var cpuP50 = Pc(500);
#if DEBUG
            // Debug 的 CPU 时间包含未优化代码，拿它卡阈值只会卡住自己
            const bool timingGated = false;
#else
            const bool timingGated = true;
#endif
            var gates = new List<(string Name, bool Pass)>
            {
                ($"每场分配 {perBattle:0.0}B ≤ {AllocBudget:0}B", perBattle <= AllocBudget),
                ($"GC0 {gen0} = 0", gen0 == 0),
                ($"{rounds} 轮摘要与首轮相同", mismatches == 0),
            };
            if (cpuCount > 0 && timingGated)
                gates.Add(($"线程 CPU p50 {cpuP50:0.000}ms ≤ {CpuP50BudgetMs:0.000}ms", cpuP50 <= CpuP50BudgetMs));

            foreach (var gate in gates)
                Console.WriteLine($"  {(gate.Pass ? "✓" : "✗")} {gate.Name}");
            var ok = true;
            foreach (var gate in gates) ok &= gate.Pass;
            // 哨兵：慢到 5ms/场就不是引擎问题了，是死在别的东西上
            ok &= p99 < 5.0;
            Console.WriteLine(ok ? "  == 战斗重算基准通过 ==" : "  == 战斗重算基准失败 ==");
            return Task.FromResult(ok);
        }

        /// <summary>测一场，返回微秒（与下面 p50/p99/max 的打印口径一致）。</summary>
        private static long Timed(BattleSetup setup, out BattleOutcome outcome)
        {
            var started = Stopwatch.GetTimestamp();
            outcome = BattleEngine.Run(setup);
            // 换成微秒再取整：Stopwatch 的频率在 1e9 量级，直接乘 1_000_000 会溢出。
            return (long)((Stopwatch.GetTimestamp() - started) * 1_000_000.0 / Stopwatch.Frequency);
        }

        /// <summary>
        /// 一半兵力打一半兵力，速度、攻击、血量按卡牌+SLG 的常见量级铺开。
        /// 单位数翻倍时耗时应接近线性（每回合出手数线性增长），
        /// 若出现平方级增长说明某处又在循环里做了全表扫描。
        /// </summary>
        private static BattleSetup BuildSetup(int units)
        {
            if (units < 2) units = 2;
            var half = units / 2;
            var defs = new BattleUnitDef[half * 2];
            var commands = new List<BattleCommand>();

            for (var i = 0; i < half; i++)
            {
                defs[i] = Unit(i + 1, 0, 1200 + i * 40, 140 + i * 5, 40, 22 + i);
                defs[half + i] = Unit(half + i + 1, 1, 1250 + i * 40, 135 + i * 5, 45, 21 + i);
            }

            // 前三回合各下一半单位的指令：真实战斗里玩家不会只普攻
            for (var tick = 1; tick <= 3; tick++)
            {
                for (var i = 0; i < half; i += 2)
                {
                    commands.Add(new BattleCommand(tick, i + 1, half + 1 + (i % half)));
                    commands.Add(new BattleCommand(tick, half + i + 1, 1 + (i % half)));
                }
            }

            return new BattleSetup(1, 20260101, defs, commands.ToArray());
        }

        private static BattleUnitDef Unit(int id, int side, int hp, int attack, int defense, int speed)
            => new BattleUnitDef(id, side, Fix.FromInt(hp), Fix.FromInt(attack), Fix.FromInt(defense),
                Fix.FromInt(speed), 150);
    }
}
