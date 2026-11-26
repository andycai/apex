namespace Apex.Distribution;

/// <summary>
/// 所有权表：某个 Actor 种类该由哪台节点写。
///
/// <para>
/// 这层存在的唯一理由是一条硬约束：**一份数据同一时刻只能有一个写入者**。
/// 跨服线上事故九成是这条被破坏——道具复制、等级回退、结算丢包，都是从
/// 「两台机器都以为自己该写」开始的。所以归属判定必须是显式的、可枚举的，
/// 而不是「连不上对端就当自己是主人」。
/// </para>
///
/// <para>
/// 单服部署时用 <see cref="LocalOwnership"/>：所有种类都归本机，零配置。
/// 接入 <c>proto/topology.json</c> 时用 <see cref="TopologyOwnership"/>，
/// 它的答案来自编译期生成的常量，不是运行期注册表——配置写错在编译期就红。
/// </para>
/// </summary>
public interface IActorOwnership
{
    /// <summary>这类 Actor 归本机写吗。未登记的种类必须返回 false，由调用方报错而不是猜。</summary>
    bool IsOwnedLocally(string kind);

    /// <summary>这类 Actor 归哪个 zone；未登记返回 null。</summary>
    string? ZoneOfKind(string kind);

    /// <summary>这类 Actor 归哪台 node；未登记返回 null。</summary>
    string? NodeOfKind(string kind);
}

/// <summary>
/// 单服：所有种类都归本机。
///
/// <para>
/// 默认实现必须是这个，而不是「查不到归属就报错」——单进程部署连
/// <c>topology.json</c> 都不需要，报错会把默认路径变成必须配置。
/// </para>
/// </summary>
public sealed class LocalOwnership : IActorOwnership
{
    public static readonly LocalOwnership Instance = new();

    public bool IsOwnedLocally(string kind) => true;

    public string? ZoneOfKind(string kind) => null;

    public string? NodeOfKind(string kind) => null;
}

/// <summary>
/// 由 <c>topology.json</c> 的生成物喂进来的所有权表。
///
/// <para>
/// 生成物在业务命名空间里（<c>Topology.ZoneOfKind</c> 等），Core 不能引用它，
/// 所以这里收两个委托。这一层间接也顺便让「测试里想要一张假拓扑」不用改配置文件。
/// </para>
///
/// <para>
/// 未登记的种类<b>一律不算本地</b>：宁可让一封跨服邮件明确失败，也不要让两台机器
/// 同时写同一份状态然后在落库时靠版本号互撞——后者的症状是「偶发数据回退」，
/// 排查成本高一个数量级。
/// </para>
/// </summary>
public sealed class TopologyOwnership : IActorOwnership
{
    private readonly Func<string, string?> _zoneOfKind;
    private readonly Func<string, string?> _nodeOfKind;
    private readonly string _localZone;

    public TopologyOwnership(
        string localZone,
        Func<string, string?> zoneOfKind,
        Func<string, string?> nodeOfKind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localZone);
        ArgumentNullException.ThrowIfNull(zoneOfKind);
        ArgumentNullException.ThrowIfNull(nodeOfKind);
        _localZone = localZone;
        _zoneOfKind = zoneOfKind;
        _nodeOfKind = nodeOfKind;
    }

    public string? ZoneOfKind(string kind) => _zoneOfKind(kind);

    public string? NodeOfKind(string kind) => _nodeOfKind(kind);

    public bool IsOwnedLocally(string kind)
    {
        var zone = _zoneOfKind(kind);
        // null = 这个种类没有任何归属条目。返回 false 会让调用方去报错，
        // 返回 true 会让两台机器都以为自己是主人——后者才是要防的那种事故。
        return zone is not null && string.Equals(zone, _localZone, StringComparison.Ordinal);
    }
}

/// <summary>节点地址。<see cref="IsValid"/> 为假表示「知道有个节点，但不知道怎么连过去」。</summary>
public readonly record struct EndpointAddress(string Host, int Port)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Host) && Port > 0 && Port <= 65535;

    public override string ToString()
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Host}:{Port}");

    /// <summary>
    /// 解析 <c>host:port</c>。只认最后一个冒号，所以 <c>[::1]:7001</c> 也能解对
    /// （主机部分保留方括号，与 <see cref="ToString"/> 对称）。
    /// </summary>
    public static bool TryParse(string? text, out EndpointAddress address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        int sep = text.LastIndexOf(':');
        if (sep <= 0 || sep == text.Length - 1) return false;
        if (!int.TryParse(text.AsSpan(sep + 1), out int port)) return false;

        address = new EndpointAddress(text[..sep], port);
        return address.IsValid;
    }
}

/// <summary>
/// 节点名 → 地址。单服实现只认本机。
///
/// <para>
/// 刻意不做服务发现：SLG 的扩容模型是分区分服 + 赛季合服，区服数量由运营定，
/// 不靠节点心跳自动注册。把节点名到地址的映射放进配置文件，运维能一眼说清
/// 「这次请求去了哪台机器」——这是多进程上线后第一个会被问到的问题。
/// </para>
/// </summary>
public interface IEndpointResolver
{
    /// <summary>解析节点地址；解析不到返回 false（调用方必须报错，不能退回连本机）。</summary>
    bool TryResolve(string node, out EndpointAddress address);
}

/// <summary>
/// 单服：任何节点名都解不出地址。
///
/// <para>
/// 看起来「什么也做不了」是对的：单进程部署本来就没有跨服调用。
/// 但绝不能做成「解不出就连本机」——那会让一个配错的跨服调用悄悄打到本地，
/// 结果是拿本地的另一份状态给远端的玩家结算。
/// </para>
/// </summary>
public sealed class NoRemoteEndpoints : IEndpointResolver
{
    public static readonly NoRemoteEndpoints Instance = new();

    public bool TryResolve(string node, out EndpointAddress address)
    {
        address = default;
        return false;
    }
}

/// <summary>
/// 内部号段。客户端帧里出现这个区间一律丢弃。
///
/// <para>
/// 它必须住在 Core 而不是跨服工程里：闸门在 <c>ServerHost</c> 上，而 <c>Apex.CrossServer</c>
/// 是引用 Core 的一方。把常量放到上面去会让 Core 反过来依赖跨服工程，
/// 那时「客户端能不能发内部号」就取决于哪一个工程先被引用。
/// </para>
/// </summary>
public static class InternalMsgId
{
    public const int Base = 0x2000_0000;
    public const int End = 0x2FFF_FFFF;

    public static bool IsReserved(int msgId) => msgId >= Base && msgId <= End;
}

/// <summary>跨服请求。载荷已是编码后的字节，传输层不需要认识具体消息类型。</summary>
/// <param name="Uid">发起这个请求的玩家。对端要按它做归属校验与幂等记账；0 表示系统级调用。</param>
public readonly record struct CrossServerRequest(
    string TargetNode,
    int MsgId,
    long IdemToken,
    ReadOnlyMemory<byte> Payload,
    long Uid = 0);

/// <summary>跨服应答。<see cref="Error"/> 非 null 表示对端明确拒绝，调用方不该把它当成「没发生」。</summary>
public readonly record struct CrossServerReply(int MsgId, ReadOnlyMemory<byte> Payload, string? Error)
{
    public bool IsSuccess => Error is null;
}

/// <summary>
/// 跨服调用：请求 → 应答，带超时与幂等键。
///
/// <para>
/// 语义是<b>最多一次</b>的承诺方在对端：同一个 <see cref="CrossServerRequest.IdemToken"/>
/// 在窗口内重放只会执行一次。调用方超时后可以安全重发，但不能假设「没收到应答 = 没执行」。
/// </para>
/// </summary>
public interface ICrossServerCall
{
    ValueTask<CrossServerReply> CallAsync(CrossServerRequest request, CancellationToken ct = default);
}

/// <summary>
/// 单服默认实现：任何跨服调用都明确失败。
///
/// <para>
/// 抛 <see cref="NotSupportedException"/> 而不是返回一个空应答，是因为静默的空应答
/// 会让业务把「跨服没配」当成「对端返回了空数据」——那是一次无声的数据丢失。
/// </para>
/// </summary>
public sealed class UnavailableCrossServerCall : ICrossServerCall
{
    public static readonly UnavailableCrossServerCall Instance = new();

    public ValueTask<CrossServerReply> CallAsync(CrossServerRequest request, CancellationToken ct = default)
        => throw new NotSupportedException(
            $"本进程没有配置跨服通道，无法调用 {request.TargetNode} 的 MsgId={request.MsgId}。" +
            "单服部署时不该走到这里——如果走到了，说明有业务代码在假设「跨服一定可用」。");
}

/// <summary>
/// 跨服结算结果：只描述「发生了什么」，不携带对方的完整状态。
///
/// <para>
/// 这是 Plan 03 的核心取舍：跨服服算完把<b>结果</b>回写给各逻辑服，由逻辑服自己落库。
/// 不让跨服服直接写 A 服玩家的道具——那等于把单一写入者原则撕成两半，
/// 而且跨服服一旦挂掉，两边都停在半成功状态，谁也说不清哪边是对的。
/// </para>
/// </summary>
public readonly record struct RemoteSettlement(
    string Kind,
    long TargetUid,
    long IdemToken,
    int MsgId,
    ReadOnlyMemory<byte> Payload);

/// <summary>结算落地：把跨服服算出的结果写进本服状态。实现必须按 <see cref="RemoteSettlement.IdemToken"/> 幂等。</summary>
public interface IRemoteSettlement
{
    ValueTask ApplyAsync(RemoteSettlement settlement, CancellationToken ct = default);
}

/// <summary>单服默认实现：拒绝所有跨服结算，理由与 <see cref="UnavailableCrossServerCall"/> 相同。</summary>
public sealed class RejectingRemoteSettlement : IRemoteSettlement
{
    public static readonly RejectingRemoteSettlement Instance = new();

    public ValueTask ApplyAsync(RemoteSettlement settlement, CancellationToken ct = default)
        => throw new NotSupportedException(
            $"本进程没有配置跨服结算入口，拒绝 {settlement.Kind} 对 uid={settlement.TargetUid} 的结果。" +
            "静默接受会让一份来历不明的结果直接落库。");
}
