using Apex.Persistence.Mongo;
using Apex.Persistence.MySql;
using MongoDB.Driver;
using MySqlConnector;

namespace Apex.Demo;

/// <summary>
/// <c>--reset-store &lt;库名&gt;</c>：把探针库清空，让「整套自测跑在真库上」这件事**可重复**。
/// <para>
/// 为什么需要它：自测用的 uid 是固定常量（<c>[4] 3 连接并发 10 次 +1</c> 之类），
/// 而真库是持久的——第二遍跑就会读到上一遍留下的余额，表现成
/// <c>预期 10，实际 20</c> 这种「代码明明没动却红了」。内存仓储没有这个问题，
/// 所以它一直没被暴露；而「真库模式下无法重复跑」等于这条链路只能验一次。
/// </para>
/// <para>
/// 这是本仓第一条**会删数据**的开关，所以守卫不靠一句文档：
/// </para>
/// <list type="number">
/// <item>必须**复述库名**（<c>--reset-store apex_probe</c>），且复述的那串必须与连接串里解析出的库名**逐字相等**——
/// 仅凭「名字里带 probe」是不够的：<c>prod_probe</c>、<c>probe_prod</c>、团队共享的那台
/// <c>apex_probe</c> 都带这五个字母。</item>
/// <item>库名还必须真的带 <c>probe</c>（复述对了但指向 <c>nextmvp</c> 也拒）。</item>
/// <item>动手前先把解析到的 <c>Server</c> 与 <c>Database</c> 打出来——出事时日志里得有「它当时以为清的是谁」。</item>
/// </list>
/// <para>
/// 代价要写清：它会把**版本账本表**（<c>*_schema</c>）一起删掉，所以这一次运行里
/// 「库比代码新」的检查（<c>SchemaTooNewException</c>）必然失效——
/// 探针库如果跑过更新的分支，会被静默降级后重建，而不是报错。
/// </para>
/// </summary>
internal static class StoreReset
{
    private const string GuardWord = "probe";

    public static async Task RunAsync(string? mongo, MySqlOptions? mysql, string expected, CancellationToken ct)
    {
        if (mysql is not null) await ResetMySqlAsync(mysql, expected, ct).ConfigureAwait(false);
        if (mongo is not null) await ResetMongoAsync(mongo, expected, ct).ConfigureAwait(false);
    }

    private static async Task ResetMySqlAsync(MySqlOptions options, string expected, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(options.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        string database;
        await using (var name = conn.CreateCommand())
        {
            name.CommandText = "SELECT DATABASE()";
            database = (await name.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString() ?? string.Empty;
        }

        var mysqlUrl = new MySqlConnectionStringBuilder(options.ConnectionString);
        Require(expected, database, $"{mysqlUrl.Server}:{mysqlUrl.Port}", "--mysql");

        // 只删基表：SHOW TABLES 会把视图也算进来，对视图 DROP TABLE 报 ER_WRONG_OBJECT
        // 直接中断循环 —— 而那时库已经被删掉一部分了。
        var tables = new List<string>();
        await using (var list = conn.CreateCommand())
        {
            list.CommandText = "SELECT TABLE_NAME FROM information_schema.TABLES "
                             + "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE'";
            await using var reader = await list.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) tables.Add(reader.GetString(0));
        }

        // DDL 在 MySQL 里隐式提交，没有事务可用：中途失败一定留下半清空的库。
        // 所以逐张删、累计成功数，失败时把「已删几张」说出来再抛——运维看到的第一句话
        // 必须是「库现在是什么状态」，而不是一段驱动的嵌套异常。
        int dropped = 0;
        foreach (var table in tables)
        {
            try
            {
                await using var drop = conn.CreateCommand();
                drop.CommandText = $"DROP TABLE IF EXISTS `{table.Replace("`", "``", StringComparison.Ordinal)}`";
                await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                dropped++;
            }
            catch (MySqlException ex)
            {
                throw new InvalidOperationException(
                    $"--reset-store 删到第 {dropped + 1}/{tables.Count} 张表（{table}）时失败，库处于**半清空**状态：" +
                    $"{ex.Message}。先把剩下的表手工处理干净再重跑。", ex);
            }
        }

        Console.WriteLine($"[reset] MySQL 库 {database} 已清空（{dropped} 张表）");
    }

    private static async Task ResetMongoAsync(string connectionString, string expected, CancellationToken ct)
    {
        var url = MongoUrl.Create(connectionString);
        var database = url.DatabaseName;
        Require(expected, database, $"{url.Server}/{database}", "--mongo");

        var client = new MongoClient(connectionString);
        await client.DropDatabaseAsync(database, ct).ConfigureAwait(false);
        Console.WriteLine($"[reset] MongoDB 库 {database} 已删除（下一笔写入会重建集合与索引）");
    }

    private static void Require(string expected, string database, string target, string flag)
    {
        if (string.IsNullOrEmpty(database))
            throw new ArgumentException($"{flag} 的连接串里没有库名，--reset-store 不知道该清哪个库", "args");
        if (!database.Contains(GuardWord, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"--reset-store 只对库名里带「{GuardWord}」的库生效（当前是 {database}）——"
                + "它会删光这个库里的所有表，指向生产库就是一次事故",
                "args");
        if (!string.Equals(database, expected, StringComparison.Ordinal))
            throw new ArgumentException(
                $"--reset-store 要复述库名，且必须与连接串里的一致：你写的是「{expected}」，连接串里是「{database}」"
                + "（`prod_probe`、`probe_prod` 都带 probe，光看名字挡不住手滑）",
                "args");

        // 打出来的是「它以为自己在清谁」——出事时这一行就是证据。
        Console.WriteLine(
            $"[reset] 目标：{flag} {target}"
            + "（这会删掉该库的全部基表，含版本账本表；本次运行不再做『库比代码新』检查）");
    }
}
