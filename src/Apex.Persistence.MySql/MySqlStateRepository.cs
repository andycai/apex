using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Apex.Actors;
using Apex.Persistence;
using MySqlConnector;

namespace Apex.Persistence.MySql;

/// <summary>
/// 单份状态的 MySQL 仓储：一个状态类型一张表，主键是 <see cref="StateKey.Value"/>。
///
/// <para>
/// 与 <see cref="MongoStateRepository{TState}"/> 的对应关系逐个字段都对得上：
/// <c>_id → id</c>、<c>state → body</c>、<c>version → version</c>、<c>updatedAt → updated_at</c>。
/// 换库时业务代码一行不改，只换构造函数。
/// </para>
///
/// <para>
/// **快照格式是 UTF-8 JSON 字节，不是 MySQL 的 <c>JSON</c> 列类型**：<c>JSON</c> 列会被服务端
/// 规范化（重排键、去空白、合并重复键），写进去的字节和读出来的字节不再相同，
/// 「同一份状态两次序列化摘要一致」这种自测就失去了意义；而规范化还会静默吃掉重复键。
/// 存 <c>MEDIUMBLOB</c> 则是一个字节都不动的快照，与内存仓储（存 <c>byte[]</c>）语义一致。
/// </para>
///
/// <para>
/// **状态类型必须是 <c>class, new()</c>**：与接口约束一致；<c>new()</c> 用于读不到行时返回
/// <c>null</c> 而不是半初始化对象。
/// </para>
/// </summary>
public sealed class MySqlStateRepository<TState> : IStateRepository<TState>
    where TState : class, new()
{
    private readonly string _connectionString;
    private readonly string _table;
    private readonly TimeSpan _operationTimeout;
    private readonly JsonTypeInfo<TState>? _typeInfo;

    /// <summary>表名，便于运维与探针断言。</summary>
    public string Table => _table;

    /// <summary>
    /// <paramref name="tableName"/> 只用于「类型名不适合当表名」（泛型、或想和别的实现共表）的场合；
    /// 传了也照样走 <see cref="MySqlSchema.Identifier"/> 的白名单。
    /// </summary>
    /// <param name="typeInfo">
    /// Native AOT 宿主必须传：反射式 JSON 在 AOT 下被关掉，落库路径会抛
    /// <c>Reflection-based serialization has been disabled</c>，表现为「所有经济操作提交失败」。
    /// JIT 宿主可以留 <c>null</c> 走反射。
    /// </param>
    public MySqlStateRepository(MySqlOptions options, string? tableName = null,
        JsonTypeInfo<TState>? typeInfo = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        MySqlAotGuard.RequireTypeInfo(typeof(TState).Name, typeInfo ?? DefaultTypeInfo);
        _connectionString = MySqlSession.ConnectionString(options);
        _table = tableName is null
            ? MySqlSchema.StateTable(options, typeof(TState).Name)
            : MySqlSchema.Identifier(tableName);
        _operationTimeout = options.OperationTimeout;
        _typeInfo = typeInfo;
    }

    /// <summary>
    /// Native AOT 下必须由宿主（或探针）在创建仓储之前交进来一次，语义与
    /// <see cref="InMemoryStateRepository{TState}.DefaultTypeInfo"/> 完全一致。
    ///
    /// <para>
    /// 没有它时走的是反射式 <c>JsonSerializer.SerializeToUtf8Bytes(state)</c>，AOT 下每次落库都抛
    /// <c>Reflection-based serialization has been disabled</c>——而且是在 Actor 提交路径上抛。
    /// 这条不是驱动的要求，是我们自己的序列化要求：<c>MySqlConnector</c> 本身在 AOT 下能用，
    /// 实验证据见 <c>scripts/aot.sh</c> 的 MySQL 段。
    /// </para>
    /// </summary>
    public static JsonTypeInfo<TState>? DefaultTypeInfo { get; set; }

    // 延到用时才解析：静态属性通常在宿主 Main 的第一行赋值，而仓储可能在更早的静态初始化里就被造出来
    private JsonTypeInfo<TState>? TypeInfo => _typeInfo ?? DefaultTypeInfo;

    /// <summary>建表。<b>必须在第一次 <see cref="LoadAsync"/> 之前调</b>：MySQL 不会像 Mongo 那样凭空造表。</summary>
    public async Task CreateSchemaAsync(CancellationToken ct = default)
    {
        await MySqlSchema.ExecuteAsync(_connectionString, MySqlSchema.StateDdl(_table), ct).ConfigureAwait(false);
        // 对已存在的表 CREATE TABLE IF NOT EXISTS 是空转，老库的 fence 列只能靠这一句补（v2 迁移的落地动作）。
        // 放在这里而不是迁移器里：建表动作本来就归仓储，「让这张表符合当前代码」是同一件事。
        await MySqlSchema.EnsureFenceColumnAsync(_connectionString, _table, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 删掉 fence 列。这是 v2 迁移的回滚动作，返回"这次真的删了没有"。
    /// <para>
    /// 它和 <see cref="CreateSchemaAsync"/> 放在一起，理由相同：这张表的结构归仓储管，
    /// 让调用方自己拼表名去 ALTER，等于把「哪个表放玩家状态」这条知识复制一份到宿主里。
    /// </para>
    /// </summary>
    public Task<bool> DropFenceColumnAsync(CancellationToken ct = default)
        => MySqlSchema.DropFenceColumnAsync(_connectionString, _table, ct);

    /// <summary>
    /// 状态 JSON 的字节数。它不查库，只算「这份状态序列化后多大」——
    /// 库里那行还有表头与索引开销，但诊断要的是「这个 Actor 背着多少」。
    /// </summary>
    public int EstimateBytes(StateKey key, TState state)
    {
        try { return Serialize(state).Length; }
        catch (Exception) { return -1; }
    }

    private byte[] Serialize(TState state)
    {
        var typeInfo = TypeInfo;
        return typeInfo is null
            ? JsonSerializer.SerializeToUtf8Bytes(state)
            : JsonSerializer.SerializeToUtf8Bytes(state, typeInfo);
    }

    public async Task<StateEnvelope<TState>?> LoadAsync(StateKey key, CancellationToken ct)
    {
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT `body`, `version` FROM {MySqlSchema.Quote(_table)} WHERE `id` = @id";
        cmd.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, key.Value));

        await using var reader = await cmd.ExecuteReaderAsync(timeout.Token).ConfigureAwait(false);
        if (!await reader.ReadAsync(timeout.Token).ConfigureAwait(false)) return null;

        var bytes = (byte[])reader.GetValue(0);
        var version = reader.GetInt64(1);
        var typeInfo = TypeInfo;
        var state = typeInfo is null
            ? JsonSerializer.Deserialize<TState>(bytes)
            : JsonSerializer.Deserialize(bytes, typeInfo);

        // 空快照（列 NOT NULL 但内容可以是 "null"）与「没有这行」是两件事：前者是坏数据，宁可炸
        if (state is null)
            throw new InvalidOperationException($"状态 {key} 在表 {_table} 中的快照是 JSON null，无法反序列化");

        return new StateEnvelope<TState>(state, version);
    }

    /// <summary>不带围栏的写入（单节点部署，或这块状态不归任何租约管）。</summary>
    public Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, CancellationToken ct)
        => SaveAsync(key, state, expectedVersion, null, ct);

    public async Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, long? fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        var next = expectedVersion + 1;
        var body = Serialize(state);
        var now = MySqlSession.UtcNow();

        if (expectedVersion == 0)
        {
            // 首次写入：INSERT 撞主键就是「别人先建了这一行」，正好是冲突该有的结果。
            await using var insert = conn.CreateCommand();
            insert.CommandText = $"""
                INSERT INTO {MySqlSchema.Quote(_table)} (`id`, `version`, `body`, `updated_at`, `fence`)
                VALUES (@id, @version, @body, @updated_at, @fence)
                """;
            insert.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, key.Value));
            insert.Parameters.Add(MySqlSession.Param("@version", MySqlDbType.Int64, next));
            insert.Parameters.Add(MySqlSession.Param("@body", MySqlDbType.MediumBlob, body));
            insert.Parameters.Add(MySqlSession.Param("@updated_at", MySqlDbType.DateTime, now));
            insert.Parameters.Add(MySqlSession.Param("@fence", MySqlDbType.Int64, fence ?? 0));

            try
            {
                await insert.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
                return next;
            }
            catch (MySqlException ex) when (ex.Number == DuplicateEntry)
            {
                throw new StateConflictException(key, expectedVersion,
                    await ReadVersionAsync(conn, key, timeout.Token).ConfigureAwait(false));
            }
        }

        // 条件写：WHERE 带上版本，别人先写了就一行都不匹配，绝不覆盖。
        // 连接串开了 UseAffectedRows=true，所以「匹配到但内容完全没变」不会伪装成成功。
        // 围栏条件与版本条件在同一条 UPDATE 的 WHERE 里：判任期和写状态是一个原子操作，
        // 中间没有「查完发现任期够、写之前任期被抬高」的窗口。
        await using var update = conn.CreateCommand();
        update.CommandText = fence is null
            ? $"""
              UPDATE {MySqlSchema.Quote(_table)}
                 SET `version` = @version, `body` = @body, `updated_at` = @updated_at
               WHERE `id` = @id AND `version` = @expected
              """
            : $"""
              UPDATE {MySqlSchema.Quote(_table)}
                 SET `version` = @version, `body` = @body, `updated_at` = @updated_at, `fence` = @fence
               WHERE `id` = @id AND `version` = @expected AND `fence` <= @fence
              """;
        update.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, key.Value));
        update.Parameters.Add(MySqlSession.Param("@version", MySqlDbType.Int64, next));
        update.Parameters.Add(MySqlSession.Param("@expected", MySqlDbType.Int64, expectedVersion));
        update.Parameters.Add(MySqlSession.Param("@body", MySqlDbType.MediumBlob, body));
        update.Parameters.Add(MySqlSession.Param("@updated_at", MySqlDbType.DateTime, now));
        if (fence is { } writer)
            update.Parameters.Add(MySqlSession.Param("@fence", MySqlDbType.Int64, writer));

        var affected = await update.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
        if (affected == 0)
        {
            var version = await ReadVersionAsync(conn, key, timeout.Token).ConfigureAwait(false);
            var (storedFence, readError) = await ReadFenceAsync(conn, key, timeout.Token).ConfigureAwait(false);
            // 读不清就不猜：报「冲突」会让上层重载重试、每轮都被围栏挡住，而围栏永远报不上去。
            if (readError is not null)
                throw StateFencedException.Undetermined(key, fence ?? 0, readError);
            // 版本对得上却写不进去，只可能是围栏挡的：报「围栏」而不是「版本冲突」，
            // 后者会让上层重载重试，而这条路重试多少次都写不进去。
            if (fence is { } mine && version == expectedVersion && mine < storedFence)
                throw new StateFencedException(key, mine, storedFence);
            throw new StateConflictException(key, expectedVersion, version);
        }

        return next;
    }

    /// <summary>
    /// 冲突时回读库里的任期。**读不出来时把异常带回去，不要退化成 0**：
    /// 0 与「读不清」长得一样，而被拒的写入会因此被判成版本冲突、上层无限重试。
    /// </summary>
    private async Task<(long Fence, Exception? Error)> ReadFenceAsync(MySqlConnection conn, StateKey key, CancellationToken ct)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT `fence` FROM {MySqlSchema.Quote(_table)} WHERE `id` = @id";
            cmd.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, key.Value));
            var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return (value is null or DBNull ? 0 : Convert.ToInt64(value), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return (0, ex); }
    }

    public async Task DeleteAsync(StateKey key, CancellationToken ct)
    {
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"DELETE FROM {MySqlSchema.Quote(_table)} WHERE `id` = @id";
        cmd.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, key.Value));
        await cmd.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// 冲突时回读真实版本，失败就报 -1（与 Mongo 实现同一约定：冲突异常的唯一用途是让上层重读后重试，
    /// 只报 -1 等于把这条路堵死，报 0 则会和「行不存在」混淆）。
    /// </summary>
    private async Task<long> ReadVersionAsync(MySqlConnection conn, StateKey key, CancellationToken ct)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT `version` FROM {MySqlSchema.Quote(_table)} WHERE `id` = @id";
            cmd.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, key.Value));
            var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return value is null or DBNull ? 0 : Convert.ToInt64(value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return -1; }
    }

    /// <summary>MySQL 错误码 1062：<c>ER_DUP_ENTRY</c>。</summary>
    internal const int DuplicateEntry = 1062;
}
