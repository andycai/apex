using Apex.Actors;
using Apex.Persistence;
using Apex.Routing;

namespace Apex.Demo;

/// <summary>
/// [116] 跨节点备份的切分规则：每条状态**恰好**被一个节点认领。
///
/// 这条不变式是「各节点备份之和 = 全库」能成立的前提，而它不依赖数据库：
/// 少一个认领者 → 恢复时缺数据且没有任何信号；多一个认领者 → 两份备份里各有一份，
/// 恢复时后恢复的那份覆盖前一份，看起来「条数对得上」，实际是随机取其中一份。
/// 所以这里测的不是「备份能不能跑」，而是「归属函数是不是一个划分」。
/// </summary>
public static class SelfTestClusterBackup
{
    private static readonly string[] ThreeNodes = ["node-1", "node-2", "node-3"];

    public static Task RunAsync()
    {
        ClaimsExactlyOnce();
        KindOwnership();
        UnregisteredKindsGoToFirstNode();
        return Task.CompletedTask;
    }

    /// <summary>1000 个 uid × 3 个节点：每个 uid 恰好一个节点认领。</summary>
    private static void ClaimsExactlyOnce()
    {
        var rings = ThreeNodes.ToDictionary(n => n, n => new PlayerRouter(ThreeNodes, n), StringComparer.Ordinal);
        var none = 0;
        var multiple = 0;

        for (long uid = 1; uid <= 1000; uid++)
        {
            var id = StateKey.Of(ActorId.Player(uid)).Value;
            var owners = ThreeNodes.Count(n => ClusterBackupPlan.IsMine(id, n, ThreeNodes, rings[n]));
            if (owners == 0) none++;
            else if (owners > 1) multiple++;
        }

        SelfTestSuite.Check("[116] 每个 uid 恰好一个节点认领（少了会静默缺数据）", none == 0, $"（{none} 个没人认领）");
        SelfTestSuite.Check("[116] 每个 uid 不会被两个节点同时认领（多了会互相覆盖）", multiple == 0,
            $"（{multiple} 个被重复认领）");

        // 三个节点都分到了活：如果环退化成「全归第一台」，上面两条也全绿，但那不是切分。
        var perNode = ThreeNodes.ToDictionary(n => n, _ => 0, StringComparer.Ordinal);
        for (long uid = 1; uid <= 60; uid++)
        {
            var id = StateKey.Of(ActorId.Player(uid)).Value;
            foreach (var node in ThreeNodes)
                if (ClusterBackupPlan.IsMine(id, node, ThreeNodes, rings[node])) perNode[node]++;
        }

        SelfTestSuite.Check("[116] 三个节点都真的分到了玩家（不是全归第一台）",
            perNode.Values.All(c => c > 0), $"（{string.Join("/", perNode.Select(kv => $"{kv.Key}={kv.Value}"))}）");
    }

    /// <summary>非玩家 kind 按拓扑登记走；登记在谁那里就只有谁认领。</summary>
    private static void KindOwnership()
    {
        var rings = ThreeNodes.ToDictionary(n => n, n => new PlayerRouter(ThreeNodes, n), StringComparer.Ordinal);
        var id = StateKey.Of(new ActorId("room", "7")).Value;

        var owners = ThreeNodes
            .Where(n => ClusterBackupPlan.IsMine(id, n, ThreeNodes, rings[n]))
            .ToList();

        // 本仓库的拓扑只登记了 player/room 归 node-1，所以 room 只该由 node-1 认领；
        // 拓扑改了就跟着变——断言写「恰好一个」，不是写死哪个节点。
        SelfTestSuite.Check("[116] 按拓扑登记的 kind 只有一个节点认领", owners.Count == 1,
            $"（{owners.Count} 个：{string.Join(",", owners)}）");

        // 上面那条只证明「恰好一个」——把实现改成「全部 kind 都归第一台」它照样绿（真踩过：
        // 反向检查时这条没红，红的是未登记 kind 那几条）。所以这里指定 owner 再断言**是哪个节点**。
        static string? RoomIsNode2(string kind) => kind == "room" ? "node-2" : null;
        var pinned = ThreeNodes
            .Where(n => ClusterBackupPlan.IsMine(id, n, ThreeNodes, rings[n], RoomIsNode2))
            .ToList();
        SelfTestSuite.Check("[116] 「恰好一个」不是「全归第一台」：登记的 owner 说了算",
            pinned.Count == 1 && pinned[0] == "node-2", $"（{string.Join(",", pinned)}）");

        // 拓扑打错/漏 zone 时委托可能返回一个不在分片列表里的 owner。
        // 那样谁都不认领——注意这条只有对账的退出码 3 能发现，所以在这里直接钉住语义。
        var strayOwners = ThreeNodes
            .Where(n => ClusterBackupPlan.IsMine(id, n, ThreeNodes, rings[n], _ => "node-9"))
            .ToArray();
        SelfTestSuite.Check("[116] owner 不在分片列表里时谁都不认领（留给对账去发现）", strayOwners.Length == 0,
            $"({string.Join(",", strayOwners)})");

        // 空拓扑必须当场报错：返回「谁都不认领」会让整库在备份里凭空消失。
        var threw = false;
        try
        {
            ClusterBackupPlan.IsMine(id, "node-1", [], rings["node-1"]);
        }
        catch (ArgumentException)
        {
            threw = true;
        }
        SelfTestSuite.Check("[116] 空拓扑直接报错（不是「谁都不认领」）", threw);
    }

    /// <summary>没登记的 kind（lease / login / …）归第一台：总得有人备份，否则总账对不上。</summary>
    private static void UnregisteredKindsGoToFirstNode()
    {
        var rings = ThreeNodes.ToDictionary(n => n, n => new PlayerRouter(ThreeNodes, n), StringComparer.Ordinal);

        foreach (var kind in new[] { "lease", "login", "no-such-kind" })
        {
            var id = StateKey.Of(new ActorId(kind, "x")).Value;
            var owners = ThreeNodes
                .Where(n => ClusterBackupPlan.IsMine(id, n, ThreeNodes, rings[n]))
                .ToList();
            SelfTestSuite.Check($"[116] 未登记的 kind「{kind}」恰好一个节点认领（否则这部分谁都不备份）",
                owners.Count == 1, $"（{owners.Count} 个：{string.Join(",", owners)}）");
        }

        // 玩家 key 不是数字时不能走 uid 环：`player:abc` 落到环里就是凭空发明路由规则。
        var weird = StateKey.Of(new ActorId("player", "abc")).Value;
        var weirdOwners = ThreeNodes.Count(n => ClusterBackupPlan.IsMine(weird, n, ThreeNodes, rings[n]));
        SelfTestSuite.Check("[116] 非数字 key 的玩家状态也恰好一个节点认领", weirdOwners == 1,
            $"（{weirdOwners} 个）");
    }
}
