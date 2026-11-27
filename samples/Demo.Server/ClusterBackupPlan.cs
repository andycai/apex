using System.Globalization;
using Apex.Routing;

namespace Apex.Demo;

/// <summary>
/// 「哪一条状态归哪个节点备份」——与运行时归属同源的切分规则。
/// <para>
/// 放在 Demo.Server（自测与宿主都引用这一份）而不是 Server.Host：这条规则要有测试，
/// 而测试引用不到宿主程序集。与 <see cref="RedirectWiring"/> 同一个理由——
/// 让自测测的就是生产那一份，而不是「照抄一份看起来一样的」。
/// </para>
/// <para>
/// 切分「按归属」而不是「按机器」是因为多节点部署共用一个库：整库导一份等于没有分摊，
/// 而只恢复某一份的时候，缺失的部分不会有任何信号。按归属切分才能核对
/// 「各份之和 = 全库」，并指出是哪个集合缺了多少。
/// </para>
/// </summary>
public static class ClusterBackupPlan
{
    private const string PlayerKind = "player";

    /// <summary>这条 id 归不归 <paramref name="node"/>。与 <c>ServerHost</c> 的归属闸同一个判定。</summary>
    /// <param name="nodeOfKind">
    /// 拓扑查询。默认 <see cref="Topology.NodeOfKind"/>；参数化的理由是让测试能指定
    /// 「这个 kind 归 node-2」，从而断言**具体是哪个节点**认领，而不是只断言「恰好一个」——
    /// 后者在实现退化成「全归第一台」时照样为真（自测里踩过）。
    /// </param>
    public static bool IsMine(string id, string node, IReadOnlyList<string> nodes, PlayerRouter ring,
        Func<string, string?>? nodeOfKind = null)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (nodes.Count == 0) throw new ArgumentException("拓扑里一个节点都没有", nameof(nodes));

        var colon = id.IndexOf(':');
        var kind = colon > 0 ? id[..colon] : id;
        var key = colon > 0 ? id[(colon + 1)..] : string.Empty;

        // 玩家按 uid 环分：与请求路由同一个环，不另立一套「备份归属」。
        // 与运行时同一个解析口径（NumberStyles.None）：运行时用「只认纯数字」判 uid，
        // 这里若放宽到允许前导空格/加号，同一个 id 会在路由与备份两边得到不同答案。
        if (string.Equals(kind, PlayerKind, StringComparison.Ordinal)
            && long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
            return ring.IsOwnedHere(uid);

        // 其它 kind 按拓扑登记；没登记的（lease / login / audit …）归第一台：
        // 它们不是「谁的份额」，但总得有人导出，否则「之和 = 全库」永远不成立。
        var owner = (nodeOfKind ?? Topology.NodeOfKind)(kind);
        return owner is null
            ? string.Equals(node, nodes[0], StringComparison.Ordinal)
            : string.Equals(node, owner, StringComparison.Ordinal);
    }
}
