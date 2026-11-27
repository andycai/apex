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
    private readonly string _lockName;
    private MySqlConnection? _lockConnection;
    private bool _lockHeld;

    public MySqlSchemaVersionStore(MySqlOptions options, string? tableName = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _connectionString = options.ConnectionString;
        _table = MySqlSchema.Identifier(tableName ?? $"{MySqlSchema.Prefix(options)}_schema");
        // 锁名上限 64 字符（MySQL 5.7+），表名本身已受白名单约束，这里只需截断兜底。
        _lockName = _table.Length <= 64 ? _table : _table[..64];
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

    public async Task<bool> TryLockAsync(TimeSpan ttl, CancellationToken ct)
    {
        var conn = new MySqlConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            // GET_LOCK 的第二个参数是"等多少秒"，ttl 在这里就是最长等待时间。
            await using var cmd = new MySqlCommand("SELECT GET_LOCK(@name, @wait)", conn);
            cmd.Parameters.AddWithValue("@name", _lockName);
            cmd.Parameters.AddWithValue("@wait", Math.Max(1, (int)ttl.TotalSeconds));
            object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            bool got = result is not null && Convert.ToInt32(result, CultureInfo.InvariantCulture) == 1;
            if (!got)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
                return false;
            }

            _lockConnection = conn;
            _lockHeld = true;
            return true;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task UnlockAsync(CancellationToken ct)
    {
        if (!_lockHeld || _lockConnection is null)
            return;
        try
        {
            await using var cmd = new MySqlCommand("SELECT RELEASE_LOCK(@name)", _lockConnection);
            cmd.Parameters.AddWithValue("@name", _lockName);
            await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 释放失败不该盖住迁移本身的失败：连接的销毁会一并释放连接级锁。
        }
        finally
        {
            _lockHeld = false;
            var conn = _lockConnection;
            _lockConnection = null;
            await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await UnlockAsync(CancellationToken.None).ConfigureAwait(false);
}
