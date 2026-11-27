using MongoDB.Bson;
using MongoDB.Driver;

namespace Apex.Persistence.Mongo;

/// <summary>一个节点要备份的范围：节点名 + 「这条 id 归不归我」。</summary>
/// <param name="Mine">给定状态 id（<c>kind:key</c>），返回它是否归这个节点。</param>
public sealed record BackupShard(string Node, Func<string, bool> Mine);

/// <summary>
/// 跨节点备份的编排与对账：每个节点只导出自己那份，然后核对「各份之和 = 全库」。
/// <para>
/// 为什么需要编排：多节点部署共用一个库，整库导一份等于没有分摊；而只恢复到某一份的时候，
/// 缺的那部分不会有任何信号。按归属切分成几份之后，「谁负责哪部分」变成一本可以对账的账本：
/// 各份之和少了会指出缺哪个集合、缺多少；多了说明同一批状态被两个节点各备了一次，
/// 恢复时后一份会覆盖前一份——那是「条数对得上但内容是错的」。
/// </para>
/// <para>
/// 切分规则本身不在这里（归属是业务判定，见宿主的 <c>ClusterBackupPlan</c>）：
/// 这一层只负责「按给定的划分导文件、然后对数」。
/// </para>
/// </summary>
public static class MongoClusterBackup
{
    /// <summary>导出所有分片并核对。返回 0 = 对上了，3 = 账对不上，2 = 没法切分。</summary>
    public static async Task<int> RunAsync(IMongoDatabase database, string outDir,
        IReadOnlyList<BackupShard> shards, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(outDir);
        ArgumentNullException.ThrowIfNull(shards);
        if (shards.Count == 0)
        {
            Console.Error.WriteLine("[cluster-backup] 没有分片可以备份");
            return 2;
        }

        Directory.CreateDirectory(outDir);

        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var shard in shards)
        {
            var safe = SafeName(shard.Node);
            var path = Path.Combine(outDir, $"node-{safe}.jsonl");
            var summary = await MongoBackup.DumpAsync(database, path, shard.Mine, ct).ConfigureAwait(false);
            Console.WriteLine($"[cluster-backup] {shard.Node} → {path}（{summary.Documents} 条 / {summary.Bytes} 字节）");
            foreach (var (collection, count) in summary.Counts ?? new Dictionary<string, long>())
                totals[collection] = totals.GetValueOrDefault(collection) + count;
        }

        var live = new Dictionary<string, long>(StringComparer.Ordinal);
        var names = (await database.ListCollectionNamesAsync(cancellationToken: ct).ConfigureAwait(false))
            .ToList(ct)
            .Where(n => !n.StartsWith("system.", StringComparison.Ordinal));
        foreach (var name in names)
        {
            live[name] = await database.GetCollection<BsonDocument>(name)
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: ct)
                .ConfigureAwait(false);
        }

        var broken = 0;
        foreach (var (collection, count) in live.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var dumped = totals.GetValueOrDefault(collection);
            if (dumped == count) continue;
            broken++;
            Console.Error.WriteLine(
                $"[cluster-backup] {collection}：备份合计 {dumped} 条，库里 {count} 条（差 {count - dumped}）");
        }

        foreach (var (collection, dumped) in totals.Where(kv => !live.ContainsKey(kv.Key)))
        {
            broken++;
            Console.Error.WriteLine($"[cluster-backup] {collection}：备份里有 {dumped} 条，库里没有这个集合");
        }

        if (broken == 0)
            Console.WriteLine(
                $"[cluster-backup] 核对通过：{shards.Count} 份备份之和等于全库（{live.Count} 个集合）");
        else
            Console.Error.WriteLine($"[cluster-backup] 核对失败：{broken} 个集合的账对不上");

        return broken == 0 ? 0 : 3;
    }

    /// <summary>节点名进文件名：只留字母数字与 <c>-_.</c>，其余换成 <c>_</c>（防路径穿越）。</summary>
    private static string SafeName(string node)
    {
        var chars = node.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray();
        return chars.Length == 0 ? "node" : new string(chars);
    }
}
