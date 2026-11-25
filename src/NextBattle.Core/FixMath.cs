using System;

namespace NextBattle
{
    /// <summary>
    /// 定点数学。全部用整数运算实现，<b>不调用</b> <c>Math.Sin</c>/<c>Math.Sqrt</c>/<c>Math.Pow</c>。
    ///
    /// <para>
    /// 理由不是"整数更快"，而是"整数在各平台逐位相同"。libm 的实现随运行时/芯片变：
    /// glibc 与 Darwin 的 <c>sin</c> 末位不同，arm64 与 x86_64 的 <c>sqrt</c> 在某些
    /// 输入上差 1 ulp。战斗里任何一处用了它们，玩家手机与服务器就可能算出不同的胜负，
    /// 而"输的那一方"永远认为自己赢了。
    /// </para>
    /// </summary>
    public static class FixMath
    {
        private static readonly Fix TwoPi = Fix.FromRaw(Fix.Pi.Raw * 2);

        /// <summary>平方根。负数输入抛异常而不是返回 NaN——定点里没有 NaN，静默返回 0 会被当成合法的零距离。</summary>
        public static Fix Sqrt(Fix value)
        {
            if (value.Raw < 0) throw new ArgumentOutOfRangeException(nameof(value), "FixMath.Sqrt 的输入为负");
            if (value.Raw == 0) return Fix.Zero;
            // sqrt(raw / 2^16) * 2^16 == sqrt(raw * 2^16)
            return Fix.FromRaw((int)IntegerSqrt((long)value.Raw << Fix.FractionBits));
        }

        /// <summary>整数平方根（向下取整），逐位算法：不依赖任何浮点，结果与平台无关。</summary>
        private static long IntegerSqrt(long value)
        {
            long remainder = value;
            long result = 0;
            // 从最高的 4 的幂开始试；1L << 62 是 long 内最大的 4 的幂
            long bit = 1L << 62;
            while (bit > remainder) bit >>= 2;
            while (bit != 0)
            {
                if (remainder >= result + bit)
                {
                    remainder -= result + bit;
                    result = (result >> 1) + bit;
                }
                else
                {
                    result >>= 1;
                }
                bit >>= 2;
            }
            return result;
        }

        /// <summary>
        /// 正弦。输入是弧度（定点）。
        ///
        /// <para>
        /// 归约与多项式全都用整数运算：先按 <c>2π</c> 取模（整数取余，向零截断，逐位确定），
        /// 再折到 <c>[0, π/2]</c>，最后用 7 阶泰勒展开。<c>[0, π/2]</c> 上 7 阶的截断误差
        /// ≈ (π/2)⁹/9! ≈ 1.6e-4，而 Q16.16 的精度是 1.5e-5 —— 也就是说误差比表示精度大一个
        /// 数量级。对战斗（命中判定、扇形范围）够用；如果哪天要做精确弹道，应该加表而不是加阶数，
        /// 因为阶数一高，定点乘法的截断误差就开始反过来主导。
        /// </para>
        /// </summary>
        public static Fix Sin(Fix radians)
        {
            int raw = radians.Raw % TwoPi.Raw;
            if (raw > Fix.Pi.Raw) raw -= TwoPi.Raw;
            if (raw < -Fix.Pi.Raw) raw += TwoPi.Raw;

            // sin(-x) == -sin(x)：统一折到非负，少一半分支
            var negative = raw < 0;
            if (negative) raw = -raw;

            // sin(π - x) == sin(x)：折到 [0, π/2]
            if (raw > Fix.HalfPi.Raw) raw = Fix.Pi.Raw - raw;

            var x = Fix.FromRaw(raw);
            var x2 = x * x;
            var x3 = x2 * x;
            var x5 = x3 * x2;
            var x7 = x5 * x2;

            var sum = x - x3 / 6 + x5 / 120 - x7 / 5040;
            return negative ? sum.Negate() : sum;
        }

        /// <summary>余弦。<c>cos(x) == sin(x + π/2)</c>，不另写一套归约。</summary>
        public static Fix Cos(Fix radians) => Sin(radians + Fix.HalfPi);

        /// <summary>两点距离（定点）。用于射程/范围判定；只要比较远近的地方应该用平方距离，省一次开方。</summary>
        public static Fix Distance(Fix dx, Fix dy) => Sqrt(dx * dx + dy * dy);
    }
}
