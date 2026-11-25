using System;

namespace NextBattle
{
    /// <summary>
    /// 战斗专用伪随机数：xorshift128+，状态两个 <c>ulong</c>，用 splitmix64 播种。
    ///
    /// <para>
    /// <b>为什么不用 <c>System.Random</c></b>：它的算法随运行时版本改过（.NET Framework 与
    /// .NET Core 不同，.NET 6 又换成了 xoshiro），同一个种子在不同平台上给出不同序列。
    /// 战斗录像要能一年后重放，就不能赌运行时不升级。
    /// </para>
    ///
    /// <para>
    /// <b>为什么不用 <c>Guid.NewGuid</c>/<c>DateTime.Now</c></b>：它们本身不可重放。
    /// 种子只能由服务端生成并通过 <c>C2G_BattleStart</c> 下发——让客户端带种子，
    /// 客户端就能刷种子挑有利开局，"前端算完后端校验"会退化成"前端挑结果"。
    /// </para>
    ///
    /// <para>
    /// 这是 <c>struct</c> 而不是共享实例：每场战斗各自持有一份状态，
    /// 战斗之间互不影响，也就不存在"多线程共用一个随机源"这种不可重放的写法。
    /// </para>
    /// </summary>
    public struct BattleRandom
    {
        private ulong _s0;
        private ulong _s1;

        /// <summary>用种子初始化。同一个种子在任何平台、任何运行时版本上给出同一条序列。</summary>
        public BattleRandom(ulong seed)
        {
            // 直接 s0 = seed 会让相邻种子（1、2、3…）的头几个输出高度相关。
            // splitmix64 把它打散；这也是 xorshift128+ 作者推荐的播种方式。
            _s0 = SplitMix64(ref seed);
            _s1 = SplitMix64(ref seed);
            if (_s0 == 0 && _s1 == 0) _s1 = 0x9E3779B97F4A7C15UL; // 全零状态是 xorshift 的不动点
        }

        private static ulong SplitMix64(ref ulong state)
        {
            state += 0x9E3779B97F4A7C15UL;
            ulong z = state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        /// <summary>下一个 64 位无符号数。</summary>
        public ulong NextUInt64()
        {
            ulong x = _s0;
            ulong y = _s1;
            _s0 = y;
            x ^= x << 23;
            _s1 = x ^ y ^ (x >> 17) ^ (y >> 26);
            return _s1 + y;
        }

        /// <summary>下一个 32 位无符号数（取高 32 位——xorshift 的低位质量较差）。</summary>
        public uint NextUInt32() => (uint)(NextUInt64() >> 32);

        /// <summary>
        /// <c>[0, maxExclusive)</c> 的整数。用 Lemire 的乘移取高位，不用取模——
        /// 取模在 <c>maxExclusive</c> 不整除 2^32 时有偏差（虽然确定，但会偏向小值）。
        /// </summary>
        public int NextInt(int maxExclusive)
        {
            if (maxExclusive <= 0) throw new ArgumentOutOfRangeException(nameof(maxExclusive));
            return (int)(((ulong)NextUInt32() * (ulong)maxExclusive) >> 32);
        }

        /// <summary>千分比命中判定。</summary>
        public bool ChancePerMille(int perMille) => NextInt(1000) < perMille;
    }
}
