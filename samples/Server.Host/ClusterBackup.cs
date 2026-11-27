using Apex.Persistence.Mongo;
using MongoDB.Driver;
using Apex.Routing;

namespace Apex.Demo;

/// <summary>
/// 宿主侧看跨节点备份：把拓扑与归属规则翻成一个分片列表，其余交给 <see cref="MongoClusterBackup"/>。
/// <para>
/// 切分规则（<see cref="ClusterBackupPlan.IsMine"/>）与请求路由同源：玩家按 uid 环，
/// 其它 kind 按 <see cref="Topology.NodeOfKind"/>，未登记的归第一台。
/// 这里只负责「谁来当分片」，对账和导文件都在持久化层。
/// </para>
/// </summary>
public static class ClusterBackup
{
    /// <summary>导出全部节点各自那份并核对账。返回 0 = 对上了。</summary>
    public static async Task<int> RunAsync(string connectionString, string outDir, string? database = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(outDir);

        var nodes = Topology.Nodes;
        if (nodes.Length == 0)
        {
            Console.Error.WriteLine("[cluster-backup] 拓扑里一个节点都没有，无从切分");
            return 2;
        }

        var shards = nodes
            .Select(node =>
            {
                var ring = new PlayerRouter(nodes, node);
                return new BackupShard(node, id => ClusterBackupPlan.IsMine(id, node, nodes, ring));
            })
            .ToList();

        using var client = new MongoClient(connectionString);
        var db = client.GetDatabase(database ?? MongoBackup.DefaultDatabase);
        return await MongoClusterBackup.RunAsync(db, outDir, shards, ct).ConfigureAwait(false);
    }
}
