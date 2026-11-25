using System.Data;
using Apex.Actors;
using Apex.Persistence;
using MySqlConnector;

namespace Apex.Persistence.MySql;

/// <summary>
/// MySQL outbox 存储。
///
/// <para>
/// 为什么需要它（与 <c>MongoOutboxStore</c> 同一个理由，这里是再陈述一次，因为接新库的人往往以为它可省）：
/// 分区化之后「扣道具 + 发邮件 + 写流水」是三次独立写，崩溃在任何一次之间都会留下半成功状态，
/// 而这个状态在数据上是自洽的——没有任何一层能发现。outbox 把「打算做什么」先落一条记录，
/// 使恢复时能从一个明确的位置继续。
/// </para>
/// <para>
/// **写入必须是 upsert 而不是 insert**：同一批 op 在「上次写成功、状态写失败」的重试里会再写一次，
/// insert 会在第二次撞主键，把「重试」变成「永久失败」。
/// </para>
/// </summary>
public sealed class MySqlOutboxStore : IOutboxStore
{
    private readonly string _connectionString;
    private readonly string _table;
    private readonly TimeSpan _operationTimeout;

    public string Table => _table;

    public MySqlOutboxStore(MySqlOptions options, string? tableName = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        MySqlAotGuard.Ensure();
        _connectionString = MySqlSession.ConnectionString(options);
        _table = tableName is null ? MySqlSchema.OutboxTable(options) : MySqlSchema.Identifier(tableName);
        _operationTimeout = options.OperationTimeout;
    }

    /// <summary>建表。</summary>
    public Task CreateSchemaAsync(CancellationToken ct = default)
        => MySqlSchema.ExecuteAsync(_connectionString, MySqlSchema.OutboxDdl(_table), ct);

    public async Task SaveAsync(ActorId owner, IReadOnlyList<OutboxOp> ops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ops);
        if (ops.Count == 0) return;

        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        // 一条连接写完整批：建连/池排队只付一次。不用事务是有意的——这批 op 各自独立，
        // 包进事务只会把「一个 op 写失败」放大成「整批回滚」，而恢复逻辑本来就能处理部分存在。
        foreach (var op in ops)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                INSERT INTO {MySqlSchema.Quote(_table)}
                       (`id`, `owner_kind`, `owner_key`, `seq`, `kind`, `payload`,
                        `expected_version`, `created_at`, `attempts`, `last_error`)
                VALUES (@id, @owner_kind, @owner_key, @seq, @kind, @payload,
                        @expected_version, @created_at, @attempts, @last_error)
                ON DUPLICATE KEY UPDATE
                    `owner_kind`       = @owner_kind,
                    `owner_key`        = @owner_key,
                    `seq`              = @seq,
                    `kind`             = @kind,
                    `payload`          = @payload,
                    `expected_version` = @expected_version,
                    `created_at`       = @created_at,
                    `attempts`         = @attempts,
                    `last_error`       = @last_error
                """;
            cmd.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, op.Id.ToString()));
            cmd.Parameters.Add(MySqlSession.Param("@owner_kind", MySqlDbType.VarChar, owner.Kind));
            cmd.Parameters.Add(MySqlSession.Param("@owner_key", MySqlDbType.VarChar, owner.Key));
            cmd.Parameters.Add(MySqlSession.Param("@seq", MySqlDbType.Int64, op.Id.Sequence));
            cmd.Parameters.Add(MySqlSession.Param("@kind", MySqlDbType.VarChar, op.Kind));
            cmd.Parameters.Add(MySqlSession.Param("@payload", MySqlDbType.MediumBlob, op.Payload));
            cmd.Parameters.Add(MySqlSession.Param("@expected_version", MySqlDbType.Int64, op.ExpectedVersion));
            cmd.Parameters.Add(MySqlSession.Param("@created_at", MySqlDbType.DateTime, MySqlSession.Utc(op.CreatedUtc)));
            cmd.Parameters.Add(MySqlSession.Param("@attempts", MySqlDbType.Int32, op.Attempts));
            cmd.Parameters.Add(MySqlSession.Param("@last_error", MySqlDbType.Text, op.LastError));
            await cmd.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
        }
    }

    public async Task DeleteAsync(ActorId owner, OpId id, CancellationToken ct)
    {
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"DELETE FROM {MySqlSchema.Quote(_table)} WHERE `id` = @id";
        cmd.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, id.ToString()));
        await cmd.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PendingOutboxOp>> LoadPendingAsync(int limit, CancellationToken ct)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "上限必须为正数");

        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        // 多取一条判超限：截断意味着「有一批副作用被静默忘了」，而忘了的那批永远不会有人发现。
        cmd.CommandText = $"""
            SELECT `id`, `owner_kind`, `owner_key`, `seq`, `kind`, `payload`,
                   `expected_version`, `created_at`, `attempts`, `last_error`
              FROM {MySqlSchema.Quote(_table)}
             ORDER BY `created_at` ASC
             LIMIT @limit
            """;
        cmd.Parameters.Add(MySqlSession.Param("@limit", MySqlDbType.Int32, limit + 1));

        var result = new List<PendingOutboxOp>();
        await using var reader = await cmd.ExecuteReaderAsync(timeout.Token).ConfigureAwait(false);
        while (await reader.ReadAsync(timeout.Token).ConfigureAwait(false))
        {
            var ownerKind = reader.GetString(1);
            var ownerKey = reader.GetString(2);
            result.Add(new PendingOutboxOp(
                new ActorId(ownerKind, ownerKey),
                new OutboxOp
                {
                    Id = new OpId(ownerKind + ":" + ownerKey, reader.GetInt64(3)),
                    Kind = reader.GetString(4),
                    Payload = (byte[])reader.GetValue(5),
                    ExpectedVersion = reader.GetInt64(6),
                    CreatedUtc = MySqlSession.AsUtc(reader.GetDateTime(7)),
                    Attempts = reader.GetInt32(8),
                    LastError = reader.IsDBNull(9) ? null : reader.GetString(9),
                }));
        }

        if (result.Count > limit)
            throw new InvalidOperationException(
                $"outbox 里待投递超过 {limit} 笔：拒绝启动而不是静默丢弃一批副作用（先查为什么没有投递成功）");

        return result;
    }
}
