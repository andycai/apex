using Apex.Persistence.Mongo;
using Apex.Persistence.MySql;
using MongoDB.Driver;
using MySqlConnector;

namespace Apex.Demo;

/// <summary>
/// <c>--reset-store</c>：把探针库清空，让「整套自测跑在真库上」这件事**可重复**。
/// <para>
/// 为什么需要它：自测用的 uid 是固定常量（<c>[4] 3 连接并发 10 次 +1</c> 之类），
/// 而真库是持久的——第二遍跑就会读到上一遍留下的余额，表现成
/// <c>预期 10，实际 20</c> 这种「代码明明没动却红了」。内存仓储没有这个问题，
/// 所以它一直没被暴露出来；而「真库模式下无法重复跑」等于这条链路只能验一次。
/// </para>
/// <para>
/// 为什么敢删：只对**库名里带 <c>probe</c>** 的库生效，且必须显式传 <c>--reset-store</c>。
/// 两条同时满足才动手——把 <c>--mysql</c> 指向生产库再手滑加一个开关，代价太大。
/// 不满足时抛 <see cref="ArgumentException"/>（ParamName 为 <c>args</c>），由 <c>Main</c>
/// 翻成一句话 + 退出码 2。
/// </para>
/// </summary>
internal static class StoreReset
{
    private const string GuardWord = "probe";

    public static async Task RunAsync(string? mongo, MySqlOptions? mysql, CancellationToken ct)
    {
        if (mysql is not null) await ResetMySqlAsync(mysql, ct).ConfigureAwait(false);
        if (mongo is not null) await ResetMongoAsync(mongo, ct).ConfigureAwait(false);
    }

    private static async Task ResetMySqlAsync(MySqlOptions options, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(options.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        string database;
        await using (var name = conn.CreateCommand())
        {
            name.CommandText = "SELECT DATABASE()";
            database = (await name.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString() ?? string.Empty;
        }

        RequireProbeDatabase(database, "--mysql");

        var tables = new List<string>();
        await using (var list = conn.CreateCommand())
        {
            list.CommandText = "SHOW TABLES";
            await using var reader = await list.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) tables.Add(reader.GetString(0));
        }

        // 一张表一条 DROP：库里的表数量是有界的（状态/定时器/outbox/审计/录像/迁移版本各若干），
        // 拼成一条语句反而更脆（外键、标识符转义）。
        foreach (var table in tables)
        {
            await using var drop = conn.CreateCommand();
            drop.CommandText = $"DROP TABLE IF EXISTS `{table.Replace("`", "``", StringComparison.Ordinal)}`";
            await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        Console.WriteLine($"[reset] MySQL 库 {database} 已清空（{tables.Count} 张表）");
    }

    private static async Task ResetMongoAsync(string connectionString, CancellationToken ct)
    {
        var url = MongoUrl.Create(connectionString);
        var database = url.DatabaseName;
        RequireProbeDatabase(database, "--mongo");

        var client = new MongoClient(connectionString);
        await client.DropDatabaseAsync(database, ct).ConfigureAwait(false);
        Console.WriteLine($"[reset] MongoDB 库 {database} 已删除（下一笔写入会重建集合与索引）");
    }

    private static void RequireProbeDatabase(string database, string flag)
    {
        if (string.IsNullOrEmpty(database))
            throw new ArgumentException($"{flag} 的连接串里没有库名，--reset-store 不知道该清哪个库", "args");
        if (!database.Contains(GuardWord, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"--reset-store 只对库名里带「{GuardWord}」的库生效（当前是 {database}）——" +
                "它会删光这个库里的所有表，指向生产库就是一次事故",
                "args");
    }
}
