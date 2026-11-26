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

    private readonly IActorOwnership? _ownership;
    private readonly PlayerRouter? _router;

    /// <param name="ownership">按 kind 的归属表；null 表示不判 kind。</param>
    /// <param name="router">按 uid 的一致性哈希环；null 表示不判 uid。</param>
    public ActorPlacement(IActorOwnership? ownership, PlayerRouter? router)
    {
        _ownership = ownership;
        _router = router;
    }

    /// <summary>是否两个维度都不判（单机部署）。诊断用：为真时 <see cref="IsLocal"/> 恒为真。</summary>
    public bool IsSingleNode => _ownership is null && _router is null;

    /// <summary>
    /// 这个 Actor 的状态允许在本节点被写吗。
    /// <para>
    /// 不认识的 kind 在 <see cref="TopologyOwnership"/> 下会返回 false（宁可让一次跨服操作
    /// 明确失败，也不要两台机器同时写）；<see cref="LocalOwnership"/> 下返回 true（单机零配置）。
    /// </para>
    /// </summary>
    public bool IsLocal(ActorId id)
    {
        if (_ownership is not null && !_ownership.IsOwnedLocally(id.Kind)) return false;

        // key 不是数字的 kind（房间码、装备 id 之类）没有一致性哈希的输入，
        // 只能停在 kind 这一层判定：为它编一个数字哈希等于凭空发明一条路由规则。
        if (_router is not null
            && long.TryParse(id.Key, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var number)
            && !_router.IsOwnedHere(number))
            return false;

        return true;
    }
}
