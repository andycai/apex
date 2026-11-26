using System.Data;
using Apex.Actors;
using Apex.Timers;
using MySqlConnector;

namespace Apex.Persistence.MySql;

/// <summary>
/// MySQL 定时器存储。与状态分开一张表：两者写频率差两个数量级，混在一张表里会互相拖累
/// （状态表是热页，定时器表是稀疏扫描，放在一起对 InnoDB 的缓冲池是灾难）。
///
/// <para>
/// <c>due_at</c> 上的索引不是可选项：启动恢复与兜底扫描都是「按到期时间取一批」，
/// 没索引时那是全表读+文件排序，10 万级定时器会让启动从秒级变成分钟级。
/// </para>
/// <para>
/// <b>没有「库自己帮你删」这回事</b>：到期的定时器不会消失，必须由 <see cref="DeleteAsync"/> 显式删除。
/// 这比 Mongo 那边更显式——那边也没有 TTL，只是很容易被误以为有。
/// </para>
/// </summary>
public sealed class MySqlTimerStore : ITimerStore, IChunkedTimerStore
{
    private readonly string _connectionString;
    private readonly string _table;
    private readonly TimeSpan _operationTimeout;

    public string Table => _table;

    public MySqlTimerStore(MySqlOptions options, string? tableName = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _connectionString = MySqlSession.ConnectionString(options);
        _table = tableName is null ? MySqlSchema.TimerTable(options) : MySqlSchema.Identifier(tableName);
        _operationTimeout = options.OperationTimeout;
    }

    /// <summary>建表（必须在启动恢复之前调）。</summary>
    public Task CreateSchemaAsync(CancellationToken ct = default)
        => MySqlSchema.ExecuteAsync(_connectionString, MySqlSchema.TimerDdl(_table), ct);

    /// <summary>`{owner.Kind}:{owner.Key}#{timerId}`。用单列主键而不是复合键：`DeleteAsync` 与 `SaveAsync` 都只按它定位。</summary>
    private static string RowId(ActorId owner, string timerId) => $"{owner}#{timerId}";

    public async Task<IReadOnlyList<ScheduledTimer>> LoadAsync(ActorId owner, CancellationToken ct)
    {
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT `timer_id`, `due_at`, `payload`
              FROM {MySqlSchema.Quote(_table)}
             WHERE `owner_kind` = @owner_kind AND `owner_key` = @owner_key
             ORDER BY `due_at` ASC
            """;
        OwnerParameters(cmd, owner);

        var result = new List<ScheduledTimer>();
        await using var reader = await cmd.ExecuteReaderAsync(timeout.Token).ConfigureAwait(false);
        while (await reader.ReadAsync(timeout.Token).ConfigureAwait(false))
            result.Add(ToTimer(reader));

        return result;
    }

    public async Task SaveAsync(ActorId owner, ScheduledTimer timer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(timer);
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        // upsert 而不是 insert：同名重排必须覆盖。也**不能**「先删后插」——在删除与插入之间崩，
        // 那条定时器就永久消失了，而它在业务上是「借出去还没还的道具」。
        cmd.CommandText = $"""
            INSERT INTO {MySqlSchema.Quote(_table)}
                   (`id`, `owner_kind`, `owner_key`, `timer_id`, `due_at`, `payload`)
            VALUES (@id, @owner_kind, @owner_key, @timer_id, @due_at, @payload)
            ON DUPLICATE KEY UPDATE
                `due_at`  = @due_at,
                `payload` = @payload
            """;
        cmd.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, RowId(owner, timer.TimerId)));
        cmd.Parameters.Add(MySqlSession.Param("@owner_kind", MySqlDbType.VarChar, owner.Kind));
        cmd.Parameters.Add(MySqlSession.Param("@owner_key", MySqlDbType.VarChar, owner.Key));
        cmd.Parameters.Add(MySqlSession.Param("@timer_id", MySqlDbType.VarChar, timer.TimerId));
        cmd.Parameters.Add(MySqlSession.Param("@due_at", MySqlDbType.DateTime, MySqlSession.Utc(timer.DueAtUtc)));
        cmd.Parameters.Add(MySqlSession.Param("@payload", MySqlDbType.Text, timer.Payload));
        await cmd.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
    }

    public async Task DeleteAsync(ActorId owner, string timerId, CancellationToken ct)
    {
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        // DELETE 命不中行也返回成功（影响 0 行），正好是要的幂等语义。
        cmd.CommandText = $"DELETE FROM {MySqlSchema.Quote(_table)} WHERE `id` = @id";
        cmd.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, RowId(owner, timerId)));
        await cmd.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TimerOwner>> ScanAsync(DateTimeOffset upToUtc, int limit, CancellationToken ct)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "上限必须为正数");
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT `owner_kind`, `owner_key`, `timer_id`, `due_at`, `payload`
              FROM {MySqlSchema.Quote(_table)}
             WHERE `due_at` <= @due_at
             ORDER BY `due_at` ASC
             LIMIT @limit
            """;
        cmd.Parameters.Add(MySqlSession.Param("@due_at", MySqlDbType.DateTime, MySqlSession.Utc(upToUtc)));
        cmd.Parameters.Add(MySqlSession.Param("@limit", MySqlDbType.Int32, limit));

        var result = new List<TimerOwner>();
        await using var reader = await cmd.ExecuteReaderAsync(timeout.Token).ConfigureAwait(false);
        while (await reader.ReadAsync(timeout.Token).ConfigureAwait(false))
        {
            var owner = new ActorId(reader.GetString(0), reader.GetString(1));
            result.Add(new TimerOwner(owner, ToTimer(reader, offset: 2)));
        }

        return result;
    }

    public async Task<IReadOnlyList<TimerOwner>> LoadAllAsync(int limit, CancellationToken ct)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "上限必须为正数");
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        // 多取一条判上限：比起先 Count 再取，少一次往返，也不会在两查之间被写穿。
        cmd.CommandText = $"""
            SELECT `owner_kind`, `owner_key`, `timer_id`, `due_at`, `payload`
              FROM {MySqlSchema.Quote(_table)}
             ORDER BY `due_at` ASC
             LIMIT @limit
            """;
        cmd.Parameters.Add(MySqlSession.Param("@limit", MySqlDbType.Int32, limit + 1));

        var result = new List<TimerOwner>();
        await using var reader = await cmd.ExecuteReaderAsync(timeout.Token).ConfigureAwait(false);
        while (await reader.ReadAsync(timeout.Token).ConfigureAwait(false))
        {
            var owner = new ActorId(reader.GetString(0), reader.GetString(1));
            result.Add(new TimerOwner(owner, ToTimer(reader, offset: 2)));
        }

        // 超限拒绝而不是截断：静默截断等于永久丢掉超出部分，而调用方从返回值上看不出来。
        if (result.Count > limit)
            throw new InvalidOperationException(
                $"定时器总数超过上限 {limit}：拒绝启动而不是静默丢弃（调大 TimerOptions.RecoveryLimit 或分批迁移）");

        return result;
    }

    /// <summary>
    /// 按键集分页读全部定时器。用行比较 (due_at, owner_kind, owner_key, timer_id) > (?, ?, ?, ?)
    /// 而不是 OFFSET：OFFSET 每页都要扫过前面所有行，恢复的页数正是「总数 / 1000」。
    /// </summary>
    public async IAsyncEnumerable<TimerOwner> LoadAllChunkedAsync(
        int chunkSize, int limit, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize), "分页大小必须为正数");

        DateTime? lastDue = null;
        string? lastKind = null, lastKey = null, lastTimer = null;
        int seen = 0;

        while (true)
        {
            using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = lastDue is null
                ? $"""
                    SELECT `owner_kind`, `owner_key`, `timer_id`, `due_at`, `payload`
                      FROM {MySqlSchema.Quote(_table)}
                     ORDER BY `due_at` ASC, `owner_kind` ASC, `owner_key` ASC, `timer_id` ASC
                     LIMIT @chunk
                    """
                : $"""
                    SELECT `owner_kind`, `owner_key`, `timer_id`, `due_at`, `payload`
                      FROM {MySqlSchema.Quote(_table)}
                     WHERE (`due_at`, `owner_kind`, `owner_key`, `timer_id`) > (@due, @kind, @okey, @tid)
                     ORDER BY `due_at` ASC, `owner_kind` ASC, `owner_key` ASC, `timer_id` ASC
                     LIMIT @chunk
                    """;
            cmd.Parameters.Add(MySqlSession.Param("@chunk", MySqlDbType.Int32, chunkSize));
            if (lastDue is { } due)
            {
                cmd.Parameters.Add(MySqlSession.Param("@due", MySqlDbType.DateTime, due));
                cmd.Parameters.Add(MySqlSession.Param("@kind", MySqlDbType.VarChar, lastKind));
                cmd.Parameters.Add(MySqlSession.Param("@okey", MySqlDbType.VarChar, lastKey));
                cmd.Parameters.Add(MySqlSession.Param("@tid", MySqlDbType.VarChar, lastTimer));
            }

            var page = new List<TimerOwner>(chunkSize);
            await using (var reader = await cmd.ExecuteReaderAsync(timeout.Token).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(timeout.Token).ConfigureAwait(false))
                {
                    var owner = new ActorId(reader.GetString(0), reader.GetString(1));
                    page.Add(new TimerOwner(owner, ToTimer(reader, offset: 2)));
                }
            }

            if (page.Count == 0) yield break;

            foreach (var item in page)
            {
                seen++;
                if (seen > limit)
                    throw new InvalidOperationException(
                        $"定时器总数超过上限 {limit}：拒绝启动而不是静默丢弃（调大 TimerOptions.RecoveryLimit 或分批迁移）");
                yield return item;
            }

            // 不满一页说明读完了；满一页才需要推进游标。
            if (page.Count < chunkSize) yield break;

            var last = page[^1];
            lastDue = last.Timer.DueAtUtc;
            lastKind = last.Owner.Kind;
            lastKey = last.Owner.Key;
            lastTimer = last.Timer.TimerId;
        }
    }

    public async Task<int> CountAsync(CancellationToken ct)
    {
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {MySqlSchema.Quote(_table)}";
        var value = await cmd.ExecuteScalarAsync(timeout.Token).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt32(value);
    }

    /// <summary>
    /// 兜底查询：某个 Actor 有没有超期未结算的定时器。业务侧拉主城时调它，
    /// 用来补「定时器投递丢了」的场景——补的是同一条 <c>Settle()</c>，不是另写一套逻辑。
    /// </summary>
    public async Task<IReadOnlyList<ScheduledTimer>> LoadOverdueAsync(
        ActorId owner, DateTimeOffset nowUtc, CancellationToken ct)
    {
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT `timer_id`, `due_at`, `payload`
              FROM {MySqlSchema.Quote(_table)}
             WHERE `owner_kind` = @owner_kind AND `owner_key` = @owner_key AND `due_at` <= @due_at
             ORDER BY `due_at` ASC
            """;
        OwnerParameters(cmd, owner);
        cmd.Parameters.Add(MySqlSession.Param("@due_at", MySqlDbType.DateTime, MySqlSession.Utc(nowUtc)));

        var result = new List<ScheduledTimer>();
        await using var reader = await cmd.ExecuteReaderAsync(timeout.Token).ConfigureAwait(false);
        while (await reader.ReadAsync(timeout.Token).ConfigureAwait(false))
            result.Add(ToTimer(reader));

        return result;
    }

    private static void OwnerParameters(MySqlCommand cmd, ActorId owner)
    {
        cmd.Parameters.Add(MySqlSession.Param("@owner_kind", MySqlDbType.VarChar, owner.Kind));
        cmd.Parameters.Add(MySqlSession.Param("@owner_key", MySqlDbType.VarChar, owner.Key));
    }

    /// <summary>从 <c>timer_id</c> 开始的三列（或 <paramref name="offset"/> 之后的同序三列）读出一条定时器。</summary>
    private static ScheduledTimer ToTimer(MySqlDataReader reader, int offset = 0) => new()
    {
        TimerId = reader.GetString(offset),
        DueAtUtc = MySqlSession.AsUtc(reader.GetDateTime(offset + 1)),
        Payload = reader.GetString(offset + 2),
    };
}
