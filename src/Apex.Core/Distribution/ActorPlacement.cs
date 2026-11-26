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

        // 环的本节点名与拓扑的本节点名不一致，说明宿主把两份配置各读了一半。
        // 那个组合下的行为无法解释（环说归我、拓扑说归别人），所以在构造时就炸，
        // 而不是等到线上某台机器上发现一半玩家不被恢复。
        if (_localNode is not null && _router?.Self is { } routerSelf
            && !string.Equals(routerSelf, _localNode, StringComparison.Ordinal))
            throw new ArgumentException(
                $"本节点名不一致：路由环认为自己是「{routerSelf}」，拓扑认为自己是「{_localNode}」", nameof(localNode));
    }

    /// <summary>是否两个维度都不判（单机部署）。诊断用：为真时 <see cref="IsLocal"/> 恒为真。</summary>
    public bool IsSingleNode => _ownership is null && _router is null;

    /// <summary>这个 kind 的身份是玩家 uid、要走环判定。诊断与配置检查用。</summary>
    public bool IsUidRouted(string kind) => _router is not null && _uidRoutedKinds.Contains(kind);

    /// <summary>
    /// 把一组 kind 分成「整体归本机」「归别的节点」「按 uid 环分」三类。启动日志与配置检查用。
    /// <para>
    /// 单独给一个方法而不是让调用方各自拼判断：走环的 kind 不能用 kind 层去分类。
    /// <c>player</c> 在拓扑里只能登记到一台节点（<c>proto/topology.json</c> 的 schema 就是这样），
    /// 拿 kind 层判它，另一台机器上的玩家会被判成「归别的节点」而**永远不被恢复**——
    /// 这与「环说这个 uid 归我」是直接冲突的。日志如果按 kind 层打印，
    /// 它就是在用错的判据描述系统的行为，比不打印更误导。
    /// </para>
    /// </summary>
    public (string[] Local, string[] Remote, string[] UidRouted, string[] Unregistered) ClassifyKinds(
        IEnumerable<string> kinds)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        var local = new List<string>();
        var remote = new List<string>();
        var routed = new List<string>();
        var unregistered = new List<string>();
        foreach (var kind in kinds)
        {
            // 「拓扑里没登记」与「登记在别的节点」是两件不同的事，后果也不同：
            // 前者谁都不会恢复它（没有任何节点认领），后者去那台机器上找就有。
            // 混成一栏会让运维去错的地方找，而这行日志存在的全部理由就是让人找对地方。
            if (_ownership is not null && _localNode is not null && _ownership.ZoneOfKind(kind) is null)
                unregistered.Add(kind);
            else if (IsUidRouted(kind)) routed.Add(kind);
            else if (KindLevelOwned(kind)) local.Add(kind);
            else remote.Add(kind);
        }
        return (local.ToArray(), remote.ToArray(), routed.ToArray(), unregistered.ToArray());
    }

    /// <summary>
    /// 这个 kind 整体归不归本节点（zone + node 两层，不看具体 key）。
    /// <para>
    /// <b>对走 uid 环的 kind 没有意义</b>：它们由环按 uid 逐个别判，
    /// 而拓扑里一个 kind 只能登记到一台节点。见 <see cref="ClassifyKinds"/>。
    /// </para>
    /// </summary>
    private bool KindLevelOwned(string kind)
    {
        if (_ownership is null) return true;
        if (!_ownership.IsOwnedLocally(kind)) return false;

        // zone 归属只是第一层。<see cref="TopologyOwnership.IsOwnedLocally"/> 只比 zone，
        // 所以同 zone 内的两个节点对「这类 Actor 归不归我」会给出同一个答案——那就是两台机器都写 room。
        // 节点这一层必须单独判。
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
        if (IsUidRouted(id.Kind))
        {
            // 走环的 kind 只过 zone 这一层，**不过节点层**：拓扑里一个 kind 只能登记到一台节点，
            // 而 player 这一类的成员按 uid 散在全部节点上。拿节点层判它，
            // 环说「uid 42 归我」而 kind 层说「player 归 node-1」，两者必有一个是错的——
            // 结果就是另一台机器上的全部玩家都不被恢复，且谁也没报错。
            if (_ownership is not null && !_ownership.IsOwnedLocally(id.Kind)) return false;

            // 环在多机时由宿主注入。单机时 _router 为 null（见 Local），不会走到这里。
            if (_router is null) return true;

            // 走环的 kind 而 key 解析不出 uid 时判否：这种 Actor 没人认领，
            // 而「没人认领」放行一次就是两台机器同时写它。
            // NumberStyles.None：整数样式会放过前导空格与「+」号，
            // 于是 " 42" 与 "+42" 与 "42" 是同一个玩家——三份状态互相覆盖。
            if (!long.TryParse(id.Key, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var uid))
                return false;

            return _router.IsOwnedHere(uid);
        }

        // 不走环的 kind：kind 层说了算。「房间号 7」不是 uid，
        // 拿去查玩家环等于凭空发明一条路由规则。
        return KindLevelOwned(id.Kind);
    }
}
