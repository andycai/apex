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
/// 要撤销一个变更，办法是加一步 v4 把它改回去——或者，如果那一步声明了 Rollback，
/// 用 <c>--schema-rollback-to</c> 显式退回去（见 <see cref="RollbackAsync"/>）。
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

        // 先把两个库都预检一遍（只读），再动手：MySQL 迁完才在 Mongo 上发现"库比代码新"，
        // 会让两个库停在不同的版本上，而它们之间没有事务能救。
        if (mysql is not null && mysqlParts.Count > 0)
        {
            await using var pre = await OpenMysqlStoreAsync(mysql, ct).ConfigureAwait(false);
            await new SchemaMigrations(MysqlSteps(mysql, mysqlParts))
                .PrecheckAsync(pre, action, ct: ct).ConfigureAwait(false);
        }

        if (mongoConnection is not null && mongoParts.Count > 0)
        {
            var pre = new MongoSchemaVersionStore(new MongoOptions { ConnectionString = mongoConnection });
            await using (pre)
            {
                await new SchemaMigrations(MongoSteps(mongoParts))
                    .PrecheckAsync(pre, action, ct: ct).ConfigureAwait(false);
            }
        }

        if (mysql is not null && mysqlParts.Count > 0)
        {
            await using var store = await OpenMysqlStoreAsync(mysql, ct).ConfigureAwait(false);
            var migrations = new SchemaMigrations(MysqlSteps(mysql, mysqlParts));
            await migrations.RunAsync(store, action, log: Console.WriteLine, ct: ct).ConfigureAwait(false);
        }

        if (mongoConnection is not null && mongoParts.Count > 0)
        {
            var store = new MongoSchemaVersionStore(new MongoOptions { ConnectionString = mongoConnection });
            await using (store)
            {
                var migrations = new SchemaMigrations(MongoSteps(mongoParts));
                await migrations.RunAsync(store, action, log: Console.WriteLine, ct: ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 建好账本并返回它。两个实现的差别只有「版本记在哪」，所以调用点不该各写一遍。
    /// <para>
    /// 账本自己不能是迁移的一部分（要先有地方记版本），所以两条路都在这里单独建一次。
    /// </para>
    /// </summary>
    private static async Task<ISchemaVersionStore> OpenMysqlStoreAsync(MySqlOptions mysql, CancellationToken ct)
    {
        if (mysql.SchemaVersionOnStateTable)
        {
            var onState = new MySqlStateVersionStore(mysql);
            await onState.EnsureAsync(ct).ConfigureAwait(false);
            return onState;
        }

        var separate = new MySqlSchemaVersionStore(mysql);
        await separate.CreateSchemaAsync(ct).ConfigureAwait(false);
        return separate;
    }

    /// <summary>
    /// 显式回滚到 <paramref name="to"/>。只由 <c>--schema-rollback-to</c> 触发。
    /// <para>
    /// 它不跑 <c>Apply</c>，但**仍然要求按同一份步骤表构造迁移对象**——回滚动作挂在步骤上，
    /// 两份表迟早会漂移，而漂移的表现是"回滚跑了别的 SQL"。
    /// </para>
    /// </summary>
    internal static async Task RollbackAsync(
        MySqlOptions? mysql,
        string? mongoConnection,
        List<(string Name, Func<CancellationToken, Task> Apply)> mysqlParts,
        List<(string Name, Func<CancellationToken, Task> Apply)> mongoParts,
        int to,
        CancellationToken ct = default)
    {
        var any = false;

        // 先对**所有**配置了仓储的库做一遍只读预检，全部通过再动手。
        // 少了这一步会出现「MySQL 已经退到 v1，Mongo 那边因为缺回滚动作拒绝了」的现场，
        // 而两个库之间没有事务能救它。
        if (mysql is not null && mysqlParts.Count > 0)
        {
            await using var pre = await OpenMysqlStoreAsync(mysql, ct).ConfigureAwait(false);
            await new SchemaMigrations(MysqlSteps(mysql, mysqlParts))
                .PrecheckAsync(pre, SchemaAction.Rollback, to, ct).ConfigureAwait(false);
        }

        if (mongoConnection is not null && mongoParts.Count > 0)
        {
            var pre = new MongoSchemaVersionStore(new MongoOptions { ConnectionString = mongoConnection });
            await using (pre)
            {
                await new SchemaMigrations(MongoSteps(mongoParts))
                    .PrecheckAsync(pre, SchemaAction.Rollback, to, ct).ConfigureAwait(false);
            }
        }

        if (mysql is not null && mysqlParts.Count > 0)
        {
            any = true;
            await using var store = await OpenMysqlStoreAsync(mysql, ct).ConfigureAwait(false);
            var migrations = new SchemaMigrations(MysqlSteps(mysql, mysqlParts));
            var outcome = await migrations.RunAsync(store, SchemaAction.Rollback, to, Console.WriteLine, ct: ct)
                .ConfigureAwait(false);
            Console.WriteLine($"[schema] MySQL：{outcome.From} → {outcome.To}，回滚 {outcome.RolledBack} 步");
        }

        if (mongoConnection is not null && mongoParts.Count > 0)
        {
            any = true;
            var store = new MongoSchemaVersionStore(new MongoOptions { ConnectionString = mongoConnection });
            await using (store)
            {
                var migrations = new SchemaMigrations(MongoSteps(mongoParts));
                var outcome = await migrations.RunAsync(store, SchemaAction.Rollback, to, Console.WriteLine, ct: ct)
                    .ConfigureAwait(false);
                Console.WriteLine($"[schema] Mongo：{outcome.From} → {outcome.To}，回滚 {outcome.RolledBack} 步");
            }
        }

        if (!any)
            throw new InvalidOperationException("没有可回滚的仓储：既没配 --mysql 也没配 --mongo。");
    }

    /// <summary>MySQL 的步骤表。**加步骤只在这里加**，回滚与前进看的是同一份。</summary>
    private static List<SchemaStep> MysqlSteps(
        MySqlOptions mysql, List<(string Name, Func<CancellationToken, Task> Apply)> parts) =>
    [
        new SchemaStep(1, "基线：状态/定时器/outbox/审计/录像表", ct2 => RunParts(parts, ct2)),
        // v2：状态表补 fence 列（归属租约的任期）。基线是 IF NOT EXISTS，对已有的表是空转，
        // 所以老库必须真的 ALTER 一次——这一步重跑安全，建表动作自己会先查 information_schema。
        new SchemaStep(2, "状态表补 fence 列（围栏任期）",
            ct2 => RunParts(parts, ct2),
            // 回滚就是把它删掉。丢的是任期这类历史，不是活数据（见 MySqlSchema.DropFenceColumnAsync 的注释）。
            ct2 => DropFenceAsync(mysql, ct2)),
    ];

    /// <summary>
    /// 删除状态表的 fence 列。走仓储而不是直接 ALTER：表名怎么算只有仓储知道，
    /// 复制一份到宿主里，两处迟早对不上（然后回滚会去删一张不存在的表）。
    /// </summary>
    private static async Task DropFenceAsync(MySqlOptions mysql, CancellationToken ct)
    {
        var states = new MySqlStateRepository<PlayerState>(mysql, typeInfo: DemoJson.Default.PlayerState);
        await states.DropFenceColumnAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Mongo 的步骤表。v1 是基线，没有回滚声明：删集合不是"退一步"。</summary>
    private static List<SchemaStep> MongoSteps(List<(string Name, Func<CancellationToken, Task> Apply)> parts) =>
        [new SchemaStep(1, "基线：状态/定时器/outbox/审计/录像索引", ct2 => RunParts(parts, ct2))];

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
