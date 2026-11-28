using System.Data;
using MySqlConnector;

namespace Apex.Persistence.MySql;

/// <summary>
/// 表结构的唯一创建点：DDL 集中在这里，适配器方法里不出现 <c>CREATE TABLE</c>。
///
/// <para>
/// **为什么 MySQL 需要显式建表而 Mongo 不需要**：Mongo 一个 <c>InsertOne</c> 就能凭空造出集合与索引，
/// MySQL 不会——表不存在时第一笔写就报 <c>Table 'xxx' doesn't exist</c>，
/// 而它发生在 Actor 提交路径上，表现为「所有经济操作提交失败、Actor 逐个停机」。
/// 所以每个适配器都带一个 <see cref="CreateSchemaAsync"/>，宿主启动时调一次。
/// </para>
///
/// <para>
/// 表名不做参数化（MySQL 不允许），因此 <see cref="Identifier"/> 是唯一入口并按白名单校验；
/// 表名只来自 <see cref="MySqlOptions.TablePrefix"/>、<see cref="StateKey.Kind"/> 与状态类型名。
/// </para>
/// </summary>
internal static class MySqlSchema
{
    /// <summary>
    /// 表名段的白名单。<c>`</c> 本身就是转义符，把反引号放进来等于把一个可绕过点交出去。
    /// 与 <see cref="StatePartition"/> 允许的字符集取交集后再收紧到标识符可用范围。
    /// </summary>
    internal static string Identifier(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("表名段不能为空", nameof(raw));
        foreach (var ch in raw)
        {
            bool ok = ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_';
            if (!ok)
                throw new ArgumentException(
                    $"表名段「{raw}」含非法字符 '{ch}'：只允许 [A-Za-z0-9_]", nameof(raw));
        }
        return raw;
    }

    internal static string Prefix(MySqlOptions options) => Identifier(options.TablePrefix);

    /// <summary>状态表名。<c>actor_player</c> 这种 kind 段来自 <see cref="StateKey.Kind"/>。</summary>
    internal static string StateTable(MySqlOptions options, string typeName)
        => Identifier($"{Prefix(options)}_state_{typeName.ToLowerInvariant()}");

    /// <summary>
    /// 分区表名。**所有 kind 共用一张表**：与 Mongo 的「按 kind 分集合」不同——
    /// MySQL 的分区行天然按主键聚簇，再按 kind 拆表只会让「一次批量写跨了多个 kind」
    /// 退化成多条 SQL，而运维查询反而要多查几张表。<c>kind</c> 单独存一列即可。
    /// </summary>
    internal static string PartitionTable(MySqlOptions options) => Identifier($"{Prefix(options)}_partition");
    internal static string OutboxTable(MySqlOptions options) => Identifier($"{Prefix(options)}_outbox");
    internal static string TimerTable(MySqlOptions options) => Identifier($"{Prefix(options)}_timers");
    internal static string AuditTable(MySqlOptions options) => Identifier($"{Prefix(options)}_audit");
    internal static string RecordingTable(MySqlOptions options) => Identifier($"{Prefix(options)}_recordings");

    /// <summary>反引号转义。标识符已经过白名单校验，这里只是让 DDL/DML 里的写法统一。</summary>
    internal static string Quote(string identifier) => $"`{identifier}`";

    /// <summary>
    /// 单份状态表：<c>id</c> 是 <see cref="StateKey.Value"/>（<c>kind:key</c>）。
    /// <para>
    /// <c>utf8mb4_bin</c> 而不是默认的 <c>utf8mb4_0900_ai_ci</c>：默认排序规则**大小写不敏感**，
    /// <c>player:ABC</c> 与 <c>player:abc</c> 会撞主键——对「玩家 key 是数字」的现状看不出来，
    /// 但装备 id、房间码这类 key 一旦混大小写就是两条身份合并成一条，且没有任何报错。
    /// </para>
    /// <c>version</c> 用 <c>BIGINT</c> 而不是 <c>INT</c>：与 <c>long</c> 对齐，
    /// 版本号是乐观锁的全部依据，溢出等于静默放开并发写。
    /// </para>
    /// <para>
    /// <c>id</c> 限 191 字符、<c>body</c> 用 <c>MEDIUMBLOB</c>（16MB）：前者对应 InnoDB 老行格式的
    /// 767 字节索引前缀上限，后者与 Mongo 单文档 16MB 上限对齐。两个上限都要让使用方知道。
    /// </summary>
    internal static string StateDdl(string table) => $"""
        CREATE TABLE IF NOT EXISTS {Quote(table)} (
            id          VARCHAR(191) NOT NULL,
            version     BIGINT       NOT NULL,
            fence       BIGINT       NOT NULL DEFAULT 0,
            body        MEDIUMBLOB   NOT NULL,
            updated_at  DATETIME(6)  NOT NULL,
            PRIMARY KEY (id),
            KEY ix_updated_at (updated_at)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
        """;

    /// <summary>
    /// v2 迁移动作用：给已有的状态表补上 <c>fence</c> 列。
    /// <para>
    /// <c>CREATE TABLE IF NOT EXISTS</c> 对已存在的表是空转，所以光改建表语句升不上去——老库必须真的 <c>ALTER</c>。
    /// 先查 <c>information_schema</c> 再决定要不要改，这样这一步是幂等的：迁移器要求每一步都能重跑，
    /// 跑到一半崩了再跑一遍不能报「列已存在」。
    /// </para>
    /// <c>DEFAULT 0</c> 让历史行落在「没有围栏」上，与 Mongo 侧「字段缺失 = 没有围栏」对齐；
    /// <c>NOT NULL</c> 是为了让写入条件 <c>fence &lt;= @fence</c> 不会因为 NULL 变成永不匹配。
    /// </summary>
    internal static string FenceColumnCheckSql(string table) => $"""
        SELECT COUNT(*) FROM information_schema.COLUMNS
         WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{table}' AND COLUMN_NAME = 'fence'
        """;

    /// <summary>补列语句。只在 <see cref="FenceColumnCheckSql"/> 返回 0 时执行。</summary>
    internal static string FenceColumnDdl(string table)
        => $"ALTER TABLE {Quote(table)} ADD COLUMN `fence` BIGINT NOT NULL DEFAULT 0";

    /// <summary>
    /// 分区表：<c>id = {状态键}#{分区名}</c>，<c>state_key</c> 冗余一份并建索引——
    /// 读路径是「按状态键取齐所有分区」，不冗余就只能用 <c>LIKE 'key#%'</c>，
    /// 而 <c>#</c> 不在字符集白名单里，那等于把 LIKE 的元字符又请回来一次。
    /// <c>v</c> 记「这个分区最后一次被写入时的状态版本」，写入条件用 <c>v &lt;= @expected</c>，
    /// 与 Mongo 分区仓储同一语义（见 <c>MongoPartitionedStateRepository</c> 的类注释）。
    /// </summary>
    internal static string PartitionDdl(string table) => $"""
        CREATE TABLE IF NOT EXISTS {Quote(table)} (
            id             VARCHAR(191) NOT NULL,
            state_key      VARCHAR(191) NOT NULL,
            kind           VARCHAR(64)  NOT NULL,
            partition_name VARCHAR(32)  NOT NULL,
            v              BIGINT       NOT NULL,
            body           MEDIUMBLOB   NOT NULL,
            updated_at     DATETIME(6)  NOT NULL,
            PRIMARY KEY (id),
            KEY ix_state_key (state_key),
            KEY ix_updated_at (updated_at)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
        """;

    /// <summary>outbox：启动恢复是「取全部 pending 按创建时间升序」，所以按 <c>created_at</c> 建索引。</summary>
    internal static string OutboxDdl(string table) => $"""
        CREATE TABLE IF NOT EXISTS {Quote(table)} (
            id               VARCHAR(191)  NOT NULL,
            owner_kind       VARCHAR(64)   NOT NULL,
            owner_key        VARCHAR(128)  NOT NULL,
            seq              BIGINT        NOT NULL,
            kind             VARCHAR(128)  NOT NULL,
            payload          MEDIUMBLOB    NOT NULL,
            expected_version BIGINT        NOT NULL,
            created_at       DATETIME(6)   NOT NULL,
            attempts         INT           NOT NULL,
            last_error       TEXT          NULL,
            PRIMARY KEY (id),
            KEY ix_created_at (created_at),
            KEY ix_owner (owner_kind, owner_key)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
        """;

    /// <summary>定时器：启动恢复与兜底扫描都是「按到期时间取一批」，<c>due_at</c> 必须有索引。</summary>
    internal static string TimerDdl(string table) => $"""
        CREATE TABLE IF NOT EXISTS {Quote(table)} (
            id          VARCHAR(191) NOT NULL,
            owner_kind  VARCHAR(64)  NOT NULL,
            owner_key   VARCHAR(128) NOT NULL,
            timer_id    VARCHAR(128) NOT NULL,
            due_at      DATETIME(6)  NOT NULL,
            payload     TEXT         NOT NULL,
            PRIMARY KEY (id),
            KEY ix_due_at (due_at),
            KEY ix_owner (owner_kind, owner_key)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
        """;

    /// <summary>
    /// 审计：只追加。<c>id</c> 是自增 <c>BIGINT</c>（Mongo 侧是 ObjectId），
    /// 两份实现都不提供更新/删除入口——「审计」这个词的全部含义就在这里。
    /// </summary>
    internal static string AuditDdl(string table) => $"""
        CREATE TABLE IF NOT EXISTS {Quote(table)} (
            id         BIGINT       NOT NULL AUTO_INCREMENT,
            at_utc     DATETIME(6)  NOT NULL,
            operator   BIGINT       NOT NULL,
            action     VARCHAR(128) NOT NULL,
            target     BIGINT       NOT NULL,
            device     VARCHAR(128) NULL,
            detail     TEXT         NULL,
            PRIMARY KEY (id),
            KEY ix_at_utc (at_utc),
            KEY ix_target_at (target, at_utc)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
        """;

    /// <summary>
    /// 战斗录像。没有 TTL 索引这种「库自己帮你删」的机制，保留期由 <see cref="MySqlBattleRecordingSink"/> 的
    /// <c>PruneAsync</c> 显式执行——过期垃圾不会自己消失，这一点与 Mongo 实现不同，必须在文档里说清。
    /// </summary>
    internal static string RecordingDdl(string table) => $"""
        CREATE TABLE IF NOT EXISTS {Quote(table)} (
            battle_id     BIGINT        NOT NULL,
            uid           BIGINT        NOT NULL,
            seed          CHAR(16)      NOT NULL,
            rule_version  INT           NOT NULL,
            setup         MEDIUMBLOB    NOT NULL,
            commands      MEDIUMBLOB    NOT NULL,
            result_hash   CHAR(16)      NOT NULL,
            ticks         INT           NOT NULL,
            actions       INT           NOT NULL,
            winner_side   INT           NOT NULL,
            matched       TINYINT(1)    NOT NULL,
            recorded_at   DATETIME(6)   NOT NULL,
            PRIMARY KEY (battle_id),
            KEY ix_recorded_at (recorded_at),
            KEY ix_uid (uid)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
        """;

    /// <summary>
    /// 判某一列在不在。<paramref name="table"/> 与 <paramref name="column"/> 都过白名单：
    /// 这条语句把名字拼进**字符串字面量**，参数化救不了它，只能靠白名单挡注入。
    /// </summary>
    internal static string ColumnCheckSql(string table, string column) => $"""
        SELECT COUNT(*) FROM information_schema.COLUMNS
         WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{Identifier(table)}' AND COLUMN_NAME = '{Identifier(column)}'
        """;

    /// <summary>
    /// 幂等地补一列：查 <c>information_schema</c>，缺了才 <c>ALTER</c>。返回是否真的执行了 DDL。
    /// <para>
    /// <paramref name="definition"/> 是**代码里的字面量**，不是外部输入（类型 + 约束 + 默认值）。
    /// 仍然拒绝分号与反引号：一个被拼进来的 <c>;</c> 就是第二条语句，那才是这条路径上最贵的事故。
    /// </para>
    /// </summary>
    internal static async Task<bool> EnsureColumnAsync(
        string connectionString, string table, string column, string definition, CancellationToken ct)
    {
        table = Identifier(table);
        column = Identifier(column);
        if (definition.Contains(';') || definition.Contains('`'))
            throw new ArgumentException($"列定义里不能有分号或反引号：{definition}", nameof(definition));

        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using (var check = conn.CreateCommand())
        {
            check.CommandText = ColumnCheckSql(table, column);
            var present = Convert.ToInt64(await check.ExecuteScalarAsync(ct).ConfigureAwait(false));
            if (present > 0) return false;
        }

        await using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {Quote(table)} ADD COLUMN `{column}` {definition}";
        await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 幂等地把 <c>fence</c> 列补上：查 <c>information_schema</c>，缺了才 <c>ALTER</c>。
    /// 返回是否真的执行了 DDL（运维关心「这次启动到底改没改表」）。
    /// </summary>
    internal static Task<bool> EnsureFenceColumnAsync(string connectionString, string table, CancellationToken ct)
        => EnsureColumnAsync(connectionString, table, "fence", "BIGINT NOT NULL DEFAULT 0", ct);

    /// <summary>
    /// 删掉 <c>fence</c> 列（v2 的回滚动作）。列不存在时返回 false，所以重跑安全。
    /// <para>
    /// 删列会丢掉库里每一行的任期。这不是"顺手清掉一个计数器"：任期是围栏写入的判据，
    /// 退回 v1 之后旧代码本来就不认它，所以丢的是**已经用不上的历史**，而不是活数据。
    /// 但这件事值得写在这里，因为它是最容易被当成"删一列没事"的那种变更。
    /// </para>
    /// </summary>
    internal static async Task<bool> DropFenceColumnAsync(string connectionString, string table, CancellationToken ct)
    {
        table = Identifier(table);

        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using (var check = conn.CreateCommand())
        {
            check.CommandText = ColumnCheckSql(table, "fence");
            var present = Convert.ToInt64(await check.ExecuteScalarAsync(ct).ConfigureAwait(false));
            if (present == 0) return false;
        }

        await using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {Quote(table)} DROP COLUMN `fence`";
        await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>执行一条 DDL。DDL 不参与事务，命令超时也要给足（建索引在大表上是分钟级）。</summary>
    internal static async Task ExecuteAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandType = CommandType.Text;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
