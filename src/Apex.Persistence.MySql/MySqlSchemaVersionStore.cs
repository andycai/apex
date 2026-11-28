using System.Data;
using System.Globalization;
using MySqlConnector;

namespace Apex.Persistence.MySql;

/// <summary>
/// MySQL 的表结构版本记录。
///
/// <para>
/// 单独一张 <c>{prefix}_schema</c> 表、只有一行（<c>id = 1</c>），而不是把版本塞进业务表：
/// 业务表会被删、会被重建、会按 kind 分表，版本记录不能跟着它们一起消失。
/// </para>
/// <para>
/// 锁用 MySQL 自己的 <c>GET_LOCK</c>，不用"读一行再写一行"的自旋：
/// 前者在连接断开时自动释放，后者会在进程被 kill -9 之后留下一个永久锁。
/// <c>GET_LOCK</c> 的锁是**连接级**的，所以加锁与解锁必须走同一条连接——这是本类持有
/// 一条专用连接的全部原因。
/// </para>
/// </summary>
public sealed class MySqlSchemaVersionStore : ISchemaVersionStore, IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly string _table;
    private readonly MySqlAdvisoryLock _lock;

    public MySqlSchemaVersionStore(MySqlOptions options, string? tableName = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _connectionString = options.ConnectionString;
        _table = MySqlSchema.Identifier(tableName ?? $"{MySqlSchema.Prefix(options)}_schema");
        // 锁名用表名：同一个库上两个账本实现互斥，名字在库内唯一就够（见 MySqlAdvisoryLock）。
        _lock = new MySqlAdvisoryLock(_connectionString, _table);
    }

    /// <summary>版本表名，给运维与探针看。</summary>
    public string TableName => _table;

    /// <summary>
    /// 只建版本表本身。它在迁移之前跑，所以**不能**是迁移的一部分（鸡生蛋）。
    /// <c>IF NOT EXISTS</c> 让并发启动的几个节点都安全。
    /// </summary>
    public async Task CreateSchemaAsync(CancellationToken ct = default)
    {
        string ddl = $"""
            CREATE TABLE IF NOT EXISTS {MySqlSchema.Quote(_table)} (
              `id` TINYINT NOT NULL PRIMARY KEY,
              `version` INT NOT NULL,
              `updated_at` DATETIME(6) NOT NULL,
              `updated_by` VARCHAR(64) NOT NULL
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
            """;
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(ddl, conn) { CommandTimeout = 10 };
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> ReadAsync(CancellationToken ct)
    {
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            $"SELECT `version` FROM {MySqlSchema.Quote(_table)} WHERE `id` = 1", conn);
        object? value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    public async Task RecordAsync(int version, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        // 单调：只允许往上写。`version < @v` 让「并发节点把版本写回旧值」变成 0 行受影响而不是覆盖。
        await using var cmd = new MySqlCommand($"""
            INSERT INTO {MySqlSchema.Quote(_table)} (`id`, `version`, `updated_at`, `updated_by`)
            VALUES (1, @v, @now, @by)
            ON DUPLICATE KEY UPDATE
              `version` = IF(`version` < @v, @v, `version`),
              `updated_at` = IF(`version` < @v, @now, `updated_at`),
              `updated_by` = IF(`version` < @v, @by, `updated_by`)
            """, conn);
        cmd.Parameters.AddWithValue("@v", version);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
        cmd.Parameters.AddWithValue("@by", Environment.MachineName);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 把版本改小（回滚专用）。条件是 <c>version &gt; @v</c>：它只能往下走，
    /// 所以并发节点用同一个入口也抬不高版本——单向保护仍然成立。
    /// </summary>
    public async Task RewindAsync(int version, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand($"""
            UPDATE {MySqlSchema.Quote(_table)}
               SET `version` = @v, `updated_at` = @now, `updated_by` = @by
             WHERE `id` = 1 AND `version` > @v
            """, conn);
        cmd.Parameters.AddWithValue("@v", version);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
        cmd.Parameters.AddWithValue("@by", Environment.MachineName);
        int affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (affected == 0)
        {
            // 0 行受影响只有两种可能：账本行不存在（还没迁过），或版本已经不高于目标（别人先退了）。
            // 两种都不该当成成功——回滚命令的调用方需要知道"这一步什么都没退"。
            int actual = await ReadAsync(ct).ConfigureAwait(false);
            if (actual != version)
                throw new InvalidOperationException(
                    $"版本账本没有从 v{actual} 改成 v{version}：账本行不存在，或版本已经低于/等于目标。");
        }
    }

    public Task<bool> TryLockAsync(TimeSpan ttl, CancellationToken ct) => _lock.TryAcquireAsync(ttl, ct);

    public Task UnlockAsync(CancellationToken ct) => _lock.ReleaseAsync(ct);

    public async ValueTask DisposeAsync() => await _lock.DisposeAsync().ConfigureAwait(false);
}
