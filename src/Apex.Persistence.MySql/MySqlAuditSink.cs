using System.Data;
using Apex.Security;
using MySqlConnector;

namespace Apex.Persistence.MySql;

/// <summary>
/// 只追加的 MySQL 审计端：这个类**没有** Update 与 Delete 的代码路径，也不该有人加。
/// <para>
/// 与之配套的纪律：数据库账号只给这张表 <c>INSERT</c>（和读）权限，不给 <c>UPDATE</c>/<c>DELETE</c>。
/// 只靠代码自律是不够的——能连上库的人绕过去就改了记录，而审计的价值恰恰在于「连管理员也改不了」。
/// 示例（在库上执行一次）：
/// <code>
/// GRANT INSERT, SELECT ON apex.apex_audit TO 'apex_app'@'%';
/// </code>
/// </para>
/// </summary>
public sealed class MySqlAuditSink : IAuditSink
{
    private readonly string _connectionString;
    private readonly string _table;
    private readonly TimeSpan _operationTimeout;

    public string Table => _table;

    public MySqlAuditSink(MySqlOptions options, string? tableName = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        MySqlAotGuard.Ensure();
        _connectionString = MySqlSession.ConnectionString(options);
        _table = tableName is null ? MySqlSchema.AuditTable(options) : MySqlSchema.Identifier(tableName);
        _operationTimeout = options.OperationTimeout;
    }

    /// <summary>建表。自增主键由库生成，业务侧不需要稳定键。</summary>
    public Task CreateSchemaAsync(CancellationToken ct = default)
        => MySqlSchema.ExecuteAsync(_connectionString, MySqlSchema.AuditDdl(_table), ct);

    public async ValueTask WriteAsync(AuditEntry entry, CancellationToken ct = default)
    {
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        // 只有 INSERT。用 UPDATE 会让「同一条记录被改两次」成为可能，那恰好是审计要防的事。
        cmd.CommandText = $"""
            INSERT INTO {MySqlSchema.Quote(_table)}
                   (`at_utc`, `operator`, `action`, `target`, `device`, `detail`)
            VALUES (@at_utc, @operator, @action, @target, @device, @detail)
            """;
        cmd.Parameters.Add(MySqlSession.Param("@at_utc", MySqlDbType.DateTime, MySqlSession.Utc(entry.AtUtc)));
        cmd.Parameters.Add(MySqlSession.Param("@operator", MySqlDbType.Int64, entry.OperatorUid));
        cmd.Parameters.Add(MySqlSession.Param("@action", MySqlDbType.VarChar, entry.Action));
        cmd.Parameters.Add(MySqlSession.Param("@target", MySqlDbType.Int64, entry.TargetUid));
        cmd.Parameters.Add(MySqlSession.Param("@device", MySqlDbType.VarChar, entry.DeviceId));
        cmd.Parameters.Add(MySqlSession.Param("@detail", MySqlDbType.Text, entry.Detail));
        await cmd.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
    }

    /// <summary>按被操作账号取最近若干条（排查用；不是审计的读接口契约）。</summary>
    public async Task<List<AuditEntry>> RecentForTargetAsync(long targetUid, int limit = 50,
        CancellationToken ct = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));

        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT `at_utc`, `operator`, `action`, `target`, `device`, `detail`
              FROM {MySqlSchema.Quote(_table)}
             WHERE `target` = @target
             ORDER BY `at_utc` DESC
             LIMIT @limit
            """;
        cmd.Parameters.Add(MySqlSession.Param("@target", MySqlDbType.Int64, targetUid));
        cmd.Parameters.Add(MySqlSession.Param("@limit", MySqlDbType.Int32, limit));

        var result = new List<AuditEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(timeout.Token).ConfigureAwait(false);
        while (await reader.ReadAsync(timeout.Token).ConfigureAwait(false))
        {
            result.Add(new AuditEntry(
                new DateTimeOffset(MySqlSession.AsUtc(reader.GetDateTime(0))),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return result;
    }
}
