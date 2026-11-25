using System.Globalization;

namespace NexTs.Push;

/// <summary>
/// 一个推送组 = 命名空间 + 组名。
///
/// <para>
/// 命名空间只允许四个值（<c>guild</c> / <c>alliance</c> / <c>zone</c> / <c>channel</c>），
/// 拼错一律抛错。理由不是洁癖：分组是纯内存表，写错一个字母得到的组永远没人加入，
/// 广播那边只会安静地返回「0 个成员」，现场表现是「消息发了但没人收到」——
/// 这种错必须在构造时炸，不能等到线上。
/// </para>
/// <para>
/// 组名用 <c>long</c> 的 id 而不是自由文本，因为四类组的主键都是实体 id：
/// 公会 id、联盟 id、区域 id。只有 <c>channel</c>（聊天频道/战场频道）是文本名。
/// </para>
/// </summary>
public readonly record struct PushChannel
{
    public const string GuildNamespace = "guild";
    public const string AllianceNamespace = "alliance";
    public const string ZoneNamespace = "zone";
    public const string ChannelNamespace = "channel";

    private static readonly string[] Known =
    {
        GuildNamespace, AllianceNamespace, ZoneNamespace, ChannelNamespace,
    };

    /// <summary>组名长度上限。拼进日志与指标标签，太长会把日志刷成一屏。</summary>
    private const int MaxNameLength = 64;

    public string Namespace { get; }

    public string Name { get; }

    public PushChannel(string nameSpace, string name)
    {
        if (nameSpace is null) throw new ArgumentNullException(nameof(nameSpace));
        if (!Known.Contains(nameSpace, StringComparer.Ordinal))
            throw new ArgumentException(
                $"未知推送命名空间「{nameSpace}」，只允许 {string.Join(" / ", Known)}", nameof(nameSpace));
        if (string.IsNullOrEmpty(name)) throw new ArgumentException("推送组名不能为空", nameof(name));
        if (name.Length > MaxNameLength)
            throw new ArgumentException($"推送组名不能超过 {MaxNameLength} 字符", nameof(name));
        Namespace = nameSpace;
        Name = name;
    }

    public static PushChannel Guild(long id) => new(GuildNamespace, Id(id));

    public static PushChannel Alliance(long id) => new(AllianceNamespace, Id(id));

    public static PushChannel Zone(long id) => new(ZoneNamespace, Id(id));

    public static PushChannel Named(string name) => new(ChannelNamespace, name);

    public override string ToString() => Namespace + ":" + Name;

    private static string Id(long id)
    {
        if (id == 0) throw new ArgumentOutOfRangeException(nameof(id), "推送组 id 不能为 0");
        return id.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// 一次广播的去向统计。分三个数而不是一个，是因为三种「没送到」的处置完全不同：
/// <list type="bullet">
/// <item><see cref="Members"/> 为 0：组是空的 —— 业务侧该查「人是不是没进组」。</item>
/// <item><see cref="Dropped"/> 大于 0：队列满了 —— 这个连接是慢消费者，该被踢或限速。</item>
/// </list>
/// 只返回「送给了几个人」的话，这两种情况都表现为数字偏小，无法区分。
/// </summary>
public readonly record struct PushResult(int Members, int Accepted, int Dropped);
