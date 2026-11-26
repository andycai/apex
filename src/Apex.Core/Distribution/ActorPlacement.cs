using Apex.Actors;
using Apex.Routing;

namespace Apex.Distribution;

/// <summary>
/// 「这个 Actor 该不该由本节点激活」的唯一判据。
///
/// <para>
/// 仓库里本来有两个各自正确的答案，但从来没有同一个地方把它们合起来用：
/// <see cref="IActorOwnership"/>（按 kind，来自 <c>proto/topology.json</c> 的编译期常量）
/// 管「这类东西归哪台」，<see cref="PlayerRouter"/>（按 uid，一致性哈希）管「这个玩家归哪台」。
/// kind 归属更粗——`player` 这一类可能横跨全部节点，谁具体是主人得看 uid。
/// </para>
///
/// <para>
/// 为什么需要这一层而不是让每个调用点自己判：判定只要有一处写松，症状就是
/// 「两台机器都以为自己该写」——道具复制、等级回退、结算丢包都是从那里开始的，
/// 而落库时的版本号互撞只是让它变成偶发，不是让它变安全。
/// </para>
///
/// <para>
/// <b>它不解决故障接管。</b>这张表是静态配置：节点死了，它名下的玩家没有人接手，
/// 恢复扫描也会继续跳过。要接管必须有租约与 fencing——在拿到那个之前，
/// 「少一层重复投递」和「能自动接管」之间不能假装等价。
/// </para>
/// </summary>
public sealed class ActorPlacement
{
    /// <summary>单机：一切都是本地的。默认实现必须是这个，否则默认路径会变成「必须配置否则不干活」。</summary>
    public static readonly ActorPlacement Local = new(null, null);

    /// <summary>
    /// 默认走 uid 环的 kind。只有一个：<c>player</c>。
    /// <para>
    /// 这个集合存在的理由：环是<b>玩家</b>环（<see cref="PlayerRouter.OwnerOf"/> 的输入是 uid），
    /// 而 <see cref="ActorId"/> 的 key 恰好大多是数字。<c>room:7</c>、<c>battle:12</c> 也解析成 long，
    /// 拿 7 去问「这个玩家归谁」会得到一个看起来很像答案的错误答案——房间和 id 相同的玩家
    /// 被绑定到同一台机器，于是 kind 层刚说的「room 归本节点」被 uid 层悄悄推翻。
    /// </para>
    /// </summary>
    public static readonly IReadOnlySet<string> DefaultUidRoutedKinds =
        new HashSet<string>(StringComparer.Ordinal) { "player" };

    private readonly IActorOwnership? _ownership;
    private readonly PlayerRouter? _router;
    private readonly IReadOnlySet<string> _uidRoutedKinds;
    private readonly string? _localNode;

    /// <param name="ownership">按 kind 的归属表；null 表示不判 kind。</param>
    /// <param name="router">按 uid 的一致性哈希环；null 表示不判 uid。</param>
    /// <param name="uidRoutedKinds">
    /// 哪些 kind 的身份就是玩家 uid、因此要再过一层环。null 用 <see cref="DefaultUidRoutedKinds"/>。
    /// 传空集合等于完全不判 uid（只有 kind 层）。
    /// </param>
    /// <param name="localNode">
    /// 本节点名。给了就按 <see cref="IActorOwnership.NodeOfKind"/> 再判一层节点归属。
    /// </param>
    public ActorPlacement(
        IActorOwnership? ownership,
        PlayerRouter? router,
        IReadOnlySet<string>? uidRoutedKinds = null,
        string? localNode = null)
    {
        _ownership = ownership;
        _router = router;
        _uidRoutedKinds = uidRoutedKinds ?? DefaultUidRoutedKinds;
        _localNode = string.IsNullOrWhiteSpace(localNode) ? null : localNode;
    }

    /// <summary>是否两个维度都不判（单机部署）。诊断用：为真时 <see cref="IsLocal"/> 恒为真。</summary>
    public bool IsSingleNode => _ownership is null && _router is null;

    /// <summary>这个 kind 的身份是玩家 uid、要走环判定。诊断与配置检查用。</summary>
    public bool IsUidRouted(string kind) => _router is not null && _uidRoutedKinds.Contains(kind);

    /// <summary>
    /// 这个 kind 整体归不归本节点（zone + node 两层，不看具体 key）。
    /// <para>
    /// 单独暴露是因为启动日志要打「本机负责哪些 kind」，而那时手里没有真实 key：
    /// 拿一个空 key 去问 <see cref="IsLocal"/>，走环的 kind 会因为 key 解析不出 uid 而判否，
    /// 日志就会把 player 报成「归别的节点」——比不打印更误导。
    /// </para>
    /// </summary>
    public bool IsKindOwned(string kind)
    {
        if (_ownership is null) return true;
        if (!_ownership.IsOwnedLocally(kind)) return false;

        // zone 归属只是第一层。<see cref="TopologyOwnership.IsOwnedLocally"/> 只比 zone，
        // 所以同 zone 内的两个节点对「这类 Actor 归不归我」会给出同一个答案——那就是两台机器都写 room。
        // 节点这一层必须单独判，且必须在 kind 层之后：uid 环管的是「这一类里哪一个归我」，
        // 管不了「这一类整体归谁」。
        if (_localNode is null) return true;
        var node = _ownership.NodeOfKind(kind);
        return node is null || string.Equals(node, _localNode, StringComparison.Ordinal);
    }

    /// <summary>
    /// 这个 Actor 的状态允许在本节点被写吗。
    /// <para>
    /// 不认识的 kind 在 <see cref="TopologyOwnership"/> 下会返回 false（宁可让一次跨服操作
    /// 明确失败，也不要两台机器同时写）；<see cref="LocalOwnership"/> 下返回 true（单机零配置）。
    /// 所以「配了拓扑却漏登记一个 kind」的后果是那个 kind 的定时器与 outbox 永远不被恢复——
    /// 调用方必须在启动时把 <see cref="TopologyOwnership"/> 认识的 kind 打出来（见宿主日志）。
    /// </para>
    /// </summary>
    public bool IsLocal(ActorId id)
    {
        if (!IsKindOwned(id.Kind)) return false;

        // 不走环的 kind 到此为止：它们整体归谁已经由 IsKindOwned 答过了，
        // 而「房间号 7」不是 uid，拿去查玩家环等于凭空发明一条路由规则。
        if (!IsUidRouted(id.Kind)) return true;

        // 走环的 kind 而 key 解析不出 uid 时判否：这种 Actor 没人认领，
        // 而「没人认领」放行一次就是两台机器同时写它。
        // NumberStyles.None：整数样式会放过前导空格与「+」号，
        // 于是 " 42" 与 "+42" 与 "42" 是同一个玩家——三份状态互相覆盖。
        if (!long.TryParse(id.Key, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var uid))
            return false;

        return _router!.IsOwnedHere(uid);
    }
}
