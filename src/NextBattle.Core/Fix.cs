using System;
using System.Globalization;

namespace NextBattle
{
    /// <summary>
    /// Q16.16 定点数：整数部分 16 位、小数部分 16 位，值域 ±32767.99998，精度 1/65536。
    ///
    /// <para>
    /// <b>为什么不是 Q32.32</b>：这份代码要同时被 Unity（.NET Standard 2.1）与服务端编译。
    /// Q32.32 的乘除需要 128 位中间量，而 .NET Standard 2.1 既没有 <c>Int128</c> 也没有
    /// <c>Math.BigMul(long, long)</c>，只能手写移位减法；那是上百行「每一行写错都会变成
    /// 静默的确定性破坏」的代码，换来的只是更大的值域。Q16.16 用 <c>long</c> 中间量就能
    /// 精确算完乘除，值域 ±32767 覆盖任何卡牌/SLG 战斗的血量、攻击、距离、百分比。
    /// 真需要更大的数，正确做法是给这场战斗一个缩放系数——那是业务选择，可见、可查、
    /// 可写进战斗版本号；而把定点类型加宽是基础设施选择，出错时静默。
    /// </para>
    ///
    /// <para>
    /// <b>溢出饱和而不是回绕</b>：回绕会把 30000 点血变成 -30000（单位满血复活），这是
    /// 可利用的。饱和的代价是一次比较，回绕的代价是一个可复现的数值漏洞。
    /// </para>
    ///
    /// <para>
    /// <b>为什么不用 float</b>：IL2CPP 与 JIT、不同 arm 芯片之间，浮点结果可能不一致
    /// （FMA 合并、x87 80 位中间精度、不同的舍入模式）。差分在单机上测不出来，
    /// 只在「玩家的手机算出赢、服务器算出输」时出现。
    /// </para>
    /// </summary>
    public readonly struct Fix : IEquatable<Fix>, IComparable<Fix>
    {
        /// <summary>小数位宽。改这个值等于改所有战斗录像的可回放性，不要改。</summary>
        public const int FractionBits = 16;

        /// <summary>1.0 的原始值。</summary>
        public const int OneRaw = 1 << FractionBits;

        /// <summary>最大的可表示值。</summary>
        public static readonly Fix MaxValue = new Fix(int.MaxValue);

        /// <summary>最小的可表示值。</summary>
        public static readonly Fix MinValue = new Fix(int.MinValue);

        /// <summary>零。</summary>
        public static readonly Fix Zero = new Fix(0);

        /// <summary>一。</summary>
        public static readonly Fix One = new Fix(OneRaw);

        /// <summary>圆周率（截断到 1/65536）。</summary>
        public static readonly Fix Pi = FromRaw(205887);

        /// <summary>二分之一圆周率。</summary>
        public static readonly Fix HalfPi = FromRaw(102944);

        /// <summary>定点原始值。同值同 Raw，比较与哈希都直接看它。</summary>
        public readonly int Raw;

        private Fix(int raw) => Raw = raw;

        /// <summary>从原始值构造。只有确实知道自己在做什么的地方才该用它。</summary>
        public static Fix FromRaw(int raw) => new Fix(raw);

        /// <summary>从整数构造。</summary>
        public static Fix FromInt(int value) => new Fix(Saturate((long)value * OneRaw));

        /// <summary>从分子/分母构造，用于把配置表里的整数比例转成定点。</summary>
        public static Fix Ratio(int numerator, int denominator)
        {
            if (denominator == 0) throw new DivideByZeroException("Fix.Ratio 的分母为 0");
            return new Fix(Saturate(((long)numerator << FractionBits) / denominator));
        }

        /// <summary>向下取整。</summary>
        public int Floor() => Raw >> FractionBits;

        /// <summary>四舍五入到整数（远离零）。</summary>
        public int Round()
        {
            long half = (long)OneRaw / 2;
            return (int)((Raw >= 0 ? Raw + half : Raw - half) >> FractionBits);
        }

        /// <summary>取绝对值。</summary>
        public Fix Abs() => Raw == int.MinValue ? MaxValue : new Fix(Math.Abs(Raw));

        /// <summary>取负。</summary>
        public Fix Negate() => new Fix(Saturate(-(long)Raw));

        /// <summary>下限裁剪。</summary>
        public Fix AtLeast(Fix floor) => Raw < floor.Raw ? floor : this;

        /// <summary>上限裁剪。</summary>
        public Fix AtMost(Fix ceiling) => Raw > ceiling.Raw ? ceiling : this;

        public static Fix operator +(Fix a, Fix b) => new Fix(Saturate((long)a.Raw + b.Raw));

        public static Fix operator -(Fix a, Fix b) => new Fix(Saturate((long)a.Raw - b.Raw));

        public static Fix operator -(Fix value) => value.Negate();

        /// <summary>乘法。<c>(a·b)</c> 的中间量是 64 位，右移 16 位后仍在 32 位内。</summary>
        public static Fix operator *(Fix a, Fix b)
            => new Fix(Saturate(((long)a.Raw * b.Raw) >> FractionBits));

        /// <summary>除法。分子左移 16 位放进取 64 位，再做整数除法（向零截断）。</summary>
        public static Fix operator /(Fix a, Fix b)
        {
            if (b.Raw == 0) throw new DivideByZeroException("Fix 除以 0");
            return new Fix(Saturate(((long)a.Raw << FractionBits) / b.Raw));
        }

        public static bool operator ==(Fix a, Fix b) => a.Raw == b.Raw;

        public static bool operator !=(Fix a, Fix b) => a.Raw != b.Raw;

        public static bool operator <(Fix a, Fix b) => a.Raw < b.Raw;

        public static bool operator >(Fix a, Fix b) => a.Raw > b.Raw;

        public static bool operator <=(Fix a, Fix b) => a.Raw <= b.Raw;

        public static bool operator >=(Fix a, Fix b) => a.Raw >= b.Raw;

        /// <summary>两种写法都存在时的隐式换算点：整数到定点是精确的，反向不是，所以只给这一个方向。</summary>
        public static implicit operator Fix(int value) => FromInt(value);

        private static int Saturate(long raw)
        {
            if (raw > int.MaxValue) return int.MaxValue;
            if (raw < int.MinValue) return int.MinValue;
            return (int)raw;
        }

        public bool Equals(Fix other) => Raw == other.Raw;

        public override bool Equals(object? obj) => obj is Fix other && Equals(other);

        public override int GetHashCode() => Raw;

        public int CompareTo(Fix other) => Raw.CompareTo(other.Raw);

        /// <summary>
        /// 纯整数格式化，不碰 <c>CultureInfo.CurrentCulture</c>。
        /// 用它写日志/断言消息可以，但<b>不要</b>用它产生参与哈希的字符串——
        /// 哈希只看 <see cref="Raw"/>。
        /// </summary>
        public override string ToString()
        {
            long raw = Raw;
            var sign = raw < 0 ? "-" : string.Empty;
            if (raw < 0) raw = -raw;
            long whole = raw >> FractionBits;
            // 把小数部分换算成 5 位十进制再裁掉尾零：1/65536 ≈ 0.0000152588
            long fraction = ((raw & (OneRaw - 1)) * 100000) / OneRaw;
            if (fraction == 0) return sign + whole.ToString(CultureInfo.InvariantCulture);
            var digits = fraction.ToString("D5", CultureInfo.InvariantCulture).TrimEnd('0');
            return sign + whole.ToString(CultureInfo.InvariantCulture) + "." + digits;
        }
    }
}
