using System.Globalization;
using MySqlConnector;

namespace Apex.Persistence.MySql;

/// <summary>
/// 把表结构版本记在**状态表里的一行**（<c>id = "__schema"</c>），而不是单独一张
/// <c>{prefix}_schema</c>。给那些「表数量被卡死、或者不允许新建表」的部署用。
///
/// <para>
/// 为什么值得多一个实现：独立账本表是更干净的默认（业务表会被删、会被重建，
/// 版本记录不该跟着消失），但它要求 DBA 多批一张表。有的环境只给了「既有几张表的
/// DDL 权限」，那时候迁移只能落在已有的表上；没有这个实现，那类环境的正确答案是
/// 「永远手工迁移」，而那意味着版本号迟早和代码不一致，且没有人能证明一致。
/// </para>
/// <para>
/// 语义与 <see cref="MySqlSchemaVersionStore"/> 完全一致：单调前进、回滚单独一个入口、
/// 锁用 <c>GET_LOCK</c>。区别只有「这一行存在哪张表的哪个 id 上」。
/// </para>
/// <para>
/// 代价写在这里：版本行与业务行共表，所以「表被 DROP 重建」会同时丢掉状态**和**版本记录——
/// 那时 <c>SchemaTooNewException</c> 的保护也一起没了（库看起来比代码旧）。选它就是要接受这一条。
/// </para>
/// </summary>
public sealed class MySqlStateVersionStore : ISchemaVersionStore, IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly string _table;
    private readonly MySqlAdvisoryLock _lock;

    /// <summary>账本行的 id。用 <c>__schema</c> 而不是数字：状态键是 <c>{kind}:{key}</c>，不会被它撞上。</summary>
    internal const string VersionId = "__schema";

    public MySqlStateVersionStore(MySqlOptions options, string typeName = "PlayerState")
    {
        ArgumentNullException.ThrowIfNull(options);
        _connectionString = options.ConnectionString;
        _table = MySqlSchema.StateTable(options, typeName);
        _lock = new MySqlAdvisoryLock(_connectionString, _table);
    }

    /// <summary>账本所在的表名，给运维与探针看。</summary>
    public string TableName => _table;

    /// <summary>
    /// 建表并把两列补齐。它是**账本的启动前提**：版本行要落在这张表上，表不存在就没法记。
    /// <para>
    /// 老库（v1 时代建的）已经有 <c>version</c>/<c>updated_at</c>——它们是状态行的乐观锁字段，
    /// 账本行借用了同一组语义："每行一个版本号"。所以这里通常什么都不用改。
    /// </para>
    /// </summary>
    public async Task EnsureAsync(CancellationToken ct = default)
    {
        await MySqlSchema.ExecuteAsync(_connectionString, MySqlSchema.StateDdl(_table), ct).ConfigureAwait(false);
        await MySqlSchema.EnsureColumnAsync(
            _connectionString, _table, "version", "BIGINT NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await MySqlSchema.EnsureColumnAsync(
            _connectionString, _table, "updated_at", "DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6)", ct)
            .ConfigureAwait(false);
    }

    public async Task<int> ReadAsync(CancellationToken ct)
    {
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            $"SELECT `version` FROM {MySqlSchema.Quote(_table)} WHERE `id` = @id", conn);
        cmd.Parameters.AddWithValue("@id", VersionId);
        object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        // 没有那一行 = 空库/没迁过。返回 0 而不是报错：迁移器对 0 的处理就是「从 v1 开始」。
        return result is null or DBNull ? 0 : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    public async Task RecordAsync(int version, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        // 与独立账本表同一套写法：`version < @v` 让「并发节点把版本写回旧值」变成空操作。
        // body 是 NOT NULL，账本行要一份占位内容（空 JSON 对象），不然后续任何
        // 「读出状态并反序列化」的代码读到它会炸。
        await using var cmd = new MySqlCommand($"""
            INSERT INTO {MySqlSchema.Quote(_table)} (`id`, `version`, `body`, `updated_at`)
            VALUES (@id, @v, @body, @now)
            ON DUPLICATE KEY UPDATE
              `version`     = IF(`version` < @v, @v, `version`),
              `updated_at`  = IF(`version` < @v, @now, `updated_at`)
            """, conn);
        cmd.Parameters.AddWithValue("@id", VersionId);
        cmd.Parameters.AddWithValue("@v", version);
        cmd.Parameters.AddWithValue("@body", Array.Empty<byte>());
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>把版本改小（回滚专用）。与 <see cref="RecordAsync"/> 分开的理由同独立账本表。</summary>
    public async Task RewindAsync(int version, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand($"""
            UPDATE {MySqlSchema.Quote(_table)} SET `version` = @v, `updated_at` = @now
             WHERE `id` = @id AND `version` > @v
            """, conn);
        cmd.Parameters.AddWithValue("@id", VersionId);
        cmd.Parameters.AddWithValue("@v", version);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
        int affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (affected == 0)
        {
            int actual = await ReadAsync(ct).ConfigureAwait(false);
            if (actual != version)
                throw new InvalidOperationException(
                    $"状态表里的版本行没有从 v{actual} 改成 v{version}：那一行不存在，或版本已经低于/等于目标。");
        }
    }

    public Task<bool> TryLockAsync(TimeSpan ttl, CancellationToken ct) => _lock.TryAcquireAsync(ttl, ct);

    public Task UnlockAsync(CancellationToken ct) => _lock.ReleaseAsync(ct);

    public async ValueTask DisposeAsync() => await _lock.DisposeAsync().ConfigureAwait(false);
}
