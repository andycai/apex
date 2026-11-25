using System.Data;
using System.Globalization;
using Apex.Time;
using MySqlConnector;
using NextBattle;

namespace Apex.Persistence.MySql;

/// <summary>
/// MySQL 战斗录像端，实现战斗内核的 <see cref="IBattleRecordingSink"/>。
///
/// <para>
/// **接口是同步的**（<c>void Record</c> / <c>BattleRecording? Find</c>），因为它在一次战斗校验的
/// 提交路径上被调，而校验本身是同步的。这里就用同步的 ADO 调用如实实现，不套 <c>.GetAwaiter().GetResult()</c>——
/// 那在同步上下文里会死锁，而且在热路径上白造一次状态机。
/// </para>
/// <para>
/// <b>与 Mongo 实现的关键差别：没有 TTL。</b>Mongo 侧靠 <c>ExpireAfter</c> 让库自己删过期录像；
/// MySQL 没有这个机制，过期垃圾**不会自己消失**。所以这里提供显式的 <see cref="PruneAsync"/>，
/// 需要一个定时任务（或运维脚本）按保留期定期调它，否则这张表会无限增长。
/// 这条差别必须让使用方看到，而不是「同样叫 sink 就以为行为一样」。
/// </para>
/// </summary>
public sealed class MySqlBattleRecordingSink : IBattleRecordingSink
{
    /// <summary>默认保留期：与 Mongo 实现的 30 天对齐。</summary>
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(30);

    private readonly string _connectionString;
    private readonly string _table;
    private readonly TimeSpan _operationTimeout;
    private readonly int CommandTimeoutSeconds;

    public string Table => _table;

    public MySqlBattleRecordingSink(MySqlOptions options, string? tableName = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        MySqlAotGuard.Ensure();
        _connectionString = MySqlSession.ConnectionString(options);
        _table = tableName is null ? MySqlSchema.RecordingTable(options) : MySqlSchema.Identifier(tableName);
        _operationTimeout = options.OperationTimeout;
        // MySqlConnector 把 0 当「无限」，所以下限留 1 秒
        CommandTimeoutSeconds = Math.Max(1, (int)Math.Ceiling(_operationTimeout.TotalSeconds));
    }

    /// <summary>建表。必须在第一场战斗之前调——表不存在时 <c>Record</c> 会抛异常，而它在战斗提交路径上。</summary>
    public Task CreateSchemaAsync(CancellationToken ct = default)
        => MySqlSchema.ExecuteAsync(_connectionString, MySqlSchema.RecordingDdl(_table), ct);

    public void Record(BattleRecording recording)
    {
        ArgumentNullException.ThrowIfNull(recording);

        using var conn = new MySqlConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        // 同步接口，没法把 CancellationToken 交给驱动，所以超时只能靠 CommandTimeout 表达。
        // 这里曾经写的是 `using var timeout = LinkedTimeout(...)`——那个 CTS 没人观察，
        // 读起来像有守卫、其实到点只是自己取消一次。
        cmd.CommandTimeout = CommandTimeoutSeconds;
        // upsert 而不是 insert：客户端重传同一场战斗（同一 battleId）应该覆盖而不是把「重传」变成报错。
        // 与 Mongo 的 ReplaceOne(IsUpsert) 同语义。
        cmd.CommandText = $"""
            INSERT INTO {MySqlSchema.Quote(_table)}
                   (`battle_id`, `uid`, `seed`, `rule_version`, `setup`, `commands`, `result_hash`,
                    `ticks`, `actions`, `winner_side`, `matched`, `recorded_at`)
            VALUES (@battle_id, @uid, @seed, @rule_version, @setup, @commands, @result_hash,
                    @ticks, @actions, @winner_side, @matched, @recorded_at)
            ON DUPLICATE KEY UPDATE
                `uid`          = @uid,
                `seed`         = @seed,
                `rule_version` = @rule_version,
                `setup`        = @setup,
                `commands`     = @commands,
                `result_hash`  = @result_hash,
                `ticks`        = @ticks,
                `actions`      = @actions,
                `winner_side`  = @winner_side,
                `matched`      = @matched,
                `recorded_at`  = @recorded_at
            """;
        cmd.Parameters.Add(MySqlSession.Param("@battle_id", MySqlDbType.Int64, recording.BattleId));
        cmd.Parameters.Add(MySqlSession.Param("@uid", MySqlDbType.Int64, recording.Uid));
        // 种子与结果摘要都是 ulong，MySQL 没有无符号 64 位整型的无损耗表示（BIGINT 是 signed），
        // 存 16 进制字符串：无损、可读、排序无意义但也不需要。
        cmd.Parameters.Add(MySqlSession.Param("@seed", MySqlDbType.VarChar,
            recording.Seed.ToString("x16", CultureInfo.InvariantCulture)));
        cmd.Parameters.Add(MySqlSession.Param("@rule_version", MySqlDbType.Int32, recording.RuleVersion));
        cmd.Parameters.Add(MySqlSession.Param("@setup", MySqlDbType.MediumBlob, recording.Setup));
        cmd.Parameters.Add(MySqlSession.Param("@commands", MySqlDbType.MediumBlob, recording.Commands));
        cmd.Parameters.Add(MySqlSession.Param("@result_hash", MySqlDbType.VarChar,
            recording.ResultHash.ToString("x16", CultureInfo.InvariantCulture)));
        cmd.Parameters.Add(MySqlSession.Param("@ticks", MySqlDbType.Int32, recording.Ticks));
        cmd.Parameters.Add(MySqlSession.Param("@actions", MySqlDbType.Int32, recording.Actions));
        cmd.Parameters.Add(MySqlSession.Param("@winner_side", MySqlDbType.Int32, recording.WinnerSide));
        cmd.Parameters.Add(MySqlSession.Param("@matched", MySqlDbType.Byte, recording.Matched ? 1 : 0));
        cmd.Parameters.Add(MySqlSession.Param("@recorded_at", MySqlDbType.DateTime,
            MySqlSession.Utc(recording.RecordedAtUtc)));
        cmd.ExecuteNonQuery();
    }

    /// <summary>取一场录像；不存在返回 <c>null</c>（接口约定：不抛）。</summary>
    public BattleRecording? Find(long battleId)
    {
        using var conn = new MySqlConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = CommandTimeoutSeconds;
        cmd.CommandText = $"""
            SELECT `uid`, `seed`, `rule_version`, `setup`, `commands`, `result_hash`,
                   `ticks`, `actions`, `winner_side`, `matched`, `recorded_at`
              FROM {MySqlSchema.Quote(_table)}
             WHERE `battle_id` = @battle_id
            """;
        cmd.Parameters.Add(MySqlSession.Param("@battle_id", MySqlDbType.Int64, battleId));

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        return new BattleRecording(
            battleId,
            reader.GetInt64(0),
            ulong.Parse(reader.GetString(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            reader.GetInt32(2),
            (byte[])reader.GetValue(3),
            (byte[])reader.GetValue(4),
            ulong.Parse(reader.GetString(5), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetInt32(8),
            reader.GetBoolean(9),
            new DateTimeOffset(MySqlSession.AsUtc(reader.GetDateTime(10))));
    }

    /// <summary>
    /// 删掉早于 <paramref name="cutoffUtc"/> 的录像，返回删除行数。
    ///
    /// <para>
    /// **必须有人定期调它**（cron / 后台定时器）。Mongo 实现靠 TTL 索引自动清理，
    /// 这份实现不会——把保留期交给业务显式执行，是因为 MySQL 里删数据本来就是运维动作，
    /// 藏在一个索引参数后面反而让人以为「配了就完事」。
    /// </para>
    /// <para>
    /// 分批删（<c>LIMIT</c>）而不是一条 DELETE 扫全表：一条大 DELETE 会长时间持锁，
    /// 把战斗写入路径堵住。返回的是本批删除行数，调用方循环到返回 0。
    /// </para>
    /// </summary>
    public async Task<int> PruneAsync(DateTimeOffset cutoffUtc, int batch = 1000, CancellationToken ct = default)
    {
        if (batch <= 0) throw new ArgumentOutOfRangeException(nameof(batch), "批量必须为正数");

        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            DELETE FROM {MySqlSchema.Quote(_table)}
             WHERE `recorded_at` < @cutoff
             ORDER BY `recorded_at` ASC
             LIMIT @batch
            """;
        cmd.Parameters.Add(MySqlSession.Param("@cutoff", MySqlDbType.DateTime, MySqlSession.Utc(cutoffUtc)));
        cmd.Parameters.Add(MySqlSession.Param("@batch", MySqlDbType.Int32, batch));
        return await cmd.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
    }

    /// <summary>按默认保留期清理（<see cref="DefaultRetention"/> 天之前的一批）。</summary>
    public Task<int> PruneAsync(IClock clock, int batch = 1000, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return PruneAsync(clock.UtcNow - DefaultRetention, batch, ct);
    }
}
