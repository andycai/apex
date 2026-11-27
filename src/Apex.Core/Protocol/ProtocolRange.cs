namespace Apex.Protocol;

/// <summary>
/// 服务端愿意同时支持的协议版本区间（闭区间）。
///
/// 灰度发布的前提是新旧客户端能同时在线。精确匹配（只认当前版本）等于每次发布
/// 都是一次全量强制升级：玩家的旧包在更新完成之前只能看到「版本不符」。
/// 所以闸门只挡两头——比 <see cref="Min"/> 还旧、比 <see cref="Max"/> 还新。
/// 中间那些版本的差异，由调用方自己决定（多半是「这条消息这个版本才开始有」）。
/// </summary>
public readonly record struct ProtocolRange
{
    public ProtocolRange(int min, int max)
    {
        if (min < 1)
            throw new ArgumentOutOfRangeException(nameof(min), min, "协议版本从 1 起：0 表示「还没声明」，不是一个可协商的版本");
        if (max < min)
            throw new ArgumentOutOfRangeException(nameof(max), max, $"上限 {max} 小于下限 {min}：这个区间里一个版本都放不进去");

        Min = min;
        Max = max;
    }

    /// <summary>最早的那一版：字段缺省（客户端没声明）就按它算。</summary>
    public const int Baseline = 1;

    public int Min { get; }

    public int Max { get; }

    public static ProtocolRange Exact(int version) => new(version, version);

    public bool Contains(int version) => version >= Min && version <= Max;

    public string Describe() => Min == Max ? $"v{Min}" : $"v{Min}..v{Max}";

    public override string ToString() => Describe();
}

/// <summary>
/// 连接声明的协议版本不在服务端支持的区间里。
///
/// 单独一种异常而不是返回 false：调用点（登录处理）必须把它翻成
/// <see cref="ErrorCodes.UpgradeRequired"/> 回给客户端，「版本不符」和「登录失败」
/// 对玩家的处置完全不同——一个是去更新，一个是重输密码。
/// </summary>
public sealed class ProtocolVersionRejectedException : Exception
{
    public ProtocolVersionRejectedException(int requested, ProtocolRange supported)
        : base($"客户端协议 v{requested} 不在本端支持的 {supported.Describe()} 内，请提示客户端更新")
    {
        Requested = requested;
        Supported = supported;
    }

    public int Requested { get; }

    public ProtocolRange Supported { get; }
}
