using Apex.Persistence;
using Apex.Persistence.Mongo;
using Apex.Persistence.MySql;

namespace Apex.Demo;

/// <summary>
/// 把各仓储登记的建表/建索引动作收成一次「按版本执行」的迁移。
///
/// <para>
/// v1 是**基线**：它执行的是"这个版本的代码要求的全部结构"（建表 + 建索引）。
/// 空库跑 v1 = 建出今天的库；已有的历史库跑 v1 = 一堆 <c>IF NOT EXISTS</c> 的空转，
/// 然后把版本记成 1。两边收敛到同一个版本号，之后每一次真正的结构变更都是 v2、v3…
/// </para>
/// <para>
/// 版本号与结构必须一一对应，所以**不允许删步骤**：删了 v2 会让已经迁到 v3 的库
/// 在下次启动时被判定为"比代码新"，而那个判定是对的——库确实有代码不认识的结构。
/// 要撤销一个变更，办法是加一步 v4 把它改回去。
/// </para>
/// </summary>
internal static class SchemaSetup
{
    internal static async Task RunAsync(
        MySqlOptions? mysql,
        string? mongoConnection,
        List<(string Name, Func<CancellationToken, Task> Apply)> mysqlParts,
        List<(string Name, Func<CancellationToken, Task> Apply)> mongoParts,
        CancellationToken ct = default)
    {
        var action = ActionFromEnvironment();
        if (mysql is not null && mysqlParts.Count > 0)
        {
            await using var store = new MySqlSchemaVersionStore(mysql);
            // 版本表自己不能是迁移的一部分（要先有表才能记版本），所以单独建一次。
            await store.CreateSchemaAsync(ct).ConfigureAwait(false);
            var migrations = new SchemaMigrations(
            [
                new SchemaStep(1, "基线：状态/定时器/outbox/审计/录像表", ct2 => RunParts(mysqlParts, ct2)),
                // v2：状态表补 fence 列（归属租约的任期）。基线是 IF NOT EXISTS，对已有的表是空转，
                // 所以老库必须真的 ALTER 一次——这一步重跑安全，建表动作自己会先查 information_schema。
                new SchemaStep(2, "状态表补 fence 列（围栏任期）", ct2 => RunParts(mysqlParts, ct2)),
            ]);
            await migrations.RunAsync(store, action, Console.WriteLine, ct: ct).ConfigureAwait(false);
        }

        if (mongoConnection is not null && mongoParts.Count > 0)
        {
            var store = new MongoSchemaVersionStore(new MongoOptions { ConnectionString = mongoConnection });
            await using (store)
            {
                var migrations = new SchemaMigrations(
                    [new SchemaStep(1, "基线：状态/定时器/outbox/审计/录像索引", ct2 => RunParts(mongoParts, ct2))]);
                await migrations.RunAsync(store, action, Console.WriteLine, ct: ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task RunParts(
        List<(string Name, Func<CancellationToken, Task> Apply)> parts, CancellationToken ct)
    {
        foreach (var (_, apply) in parts)
            await apply(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>APEX_SCHEMA=check</c> 只校验不迁移。默认 apply，因为默认值必须等于"单机跑得起来"——
    /// 生产上要的是相反的默认，那就用环境变量把它反过来，而不是让所有开发环境都先手工建表。
    /// </summary>
    private static SchemaAction ActionFromEnvironment()
        => string.Equals(Environment.GetEnvironmentVariable("APEX_SCHEMA"), "check", StringComparison.OrdinalIgnoreCase)
            ? SchemaAction.Check
            : SchemaAction.Apply;
}
