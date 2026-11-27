using System.Data;
using System.Text.Json;
using Apex.Actors;
using Apex.Persistence;
using MySqlConnector;

namespace Apex.Persistence.MySql;

/// <summary>
/// 按分区落库的 MySQL 仓储：一份 Actor 状态的**一个分区**是一行，
/// 主键是 <c>{状态键}#{分区名}</c>，与 <see cref="MongoPartitionedStateRepository{TState}"/> 的文档形态逐字段对应。
///
/// <para>
/// **版本号是状态级而不是分区级**：Actor 是它自己状态的唯一写者，版本号防的是
/// 「实例被换掉、旧实例还在写」这种分裂脑。但干净分区不推版本——每行的 <c>v</c> 记的是
/// 「它最后一次被写入时的状态版本」，写入条件是 <c>v &lt;= @expected</c>，所以
/// 「在版本 7 写过的分区」可以在版本 12 再写一次，而拿旧版本 7 去覆盖别人写的 12 会一行不改。
/// </para>
///
/// <para>
/// **一次写入 = 一条语句/分区，没有跨行事务**：与 Mongo 的 <c>IsOrdered = false</c> 批量写同语义——
/// 允许部分成功，冲突靠「这一行没改动」表达，然后整份状态按冲突处理并重读。
/// 之所以不用一个事务把整批包起来：MySQL 的 <c>ON DUPLICATE KEY UPDATE</c> 只能报**整条语句**的影响行数，
/// 多行合一句就分不出是哪一行撞了冲突；而逐行语句更直白，代价是每分区一次往返。
/// 想要更少的往返，正确的方向是「先把冲突查出来再合并成一条多行 upsert」，
/// 那需要额外的探针列来识别到底哪几行生效——在 24 分区量级上不值得。
/// </para>
/// </summary>
public sealed class MySqlPartitionedStateRepository<TState> : IPartitionedStateBatchWriter<TState>
    where TState : class, IPartitionedState, new()
{
    private readonly string _connectionString;
    private readonly string _table;
    private readonly TimeSpan _operationTimeout;

    /// <summary>
    /// 启动自检用的样本状态。分区集合可以是动态的（一队部队一个分区），
    /// 所以这里存样本而不是缓存分区数组：缓存 <c>new TState().Partitions</c>
    /// 只会拿到空列表那几个固定分区，部队分区全被当成「不认识」。
    /// </summary>
    private readonly TState _shapeSample;

    public string Table => _table;

    /// <summary>
    /// Native AOT 下的分区体序列化元数据来源，语义与
    /// <see cref="InMemoryStateRepository{TState}.DefaultTypeInfo"/> 一致：宿主在创建仓储之前赋值一次。
    ///
    /// <para>
    /// 为什么要 <see cref="JsonSerializerOptions"/> 而不是单个 <c>JsonTypeInfo</c>：分区体类型是
    /// <c>TState.BodyTypeOf(partition)</c> 在运行时给出的（固定分区几个、部队分区每队一个），
    /// 编译期拿不到完整类型集。source-gen 上下文的 <c>Options</c> 自带 resolver，
    /// 交给 <c>JsonSerializer.SerializeToUtf8Bytes(value, type, options)</c> 就不会走反射。
    /// </para>
    /// </summary>
    public static JsonSerializerOptions? DefaultJsonOptions { get; set; }

    private readonly JsonSerializerOptions? _jsonOptions;

    private JsonSerializerOptions? JsonOptions => _jsonOptions ?? DefaultJsonOptions;

    public MySqlPartitionedStateRepository(MySqlOptions options, TState? shapeSample = null,
        string? tableName = null, JsonSerializerOptions? jsonOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _jsonOptions = jsonOptions;
        MySqlAotGuard.RequireJsonOptions(typeof(TState).Name, JsonOptions);
        _connectionString = MySqlSession.ConnectionString(options);
        _table = tableName is null ? MySqlSchema.PartitionTable(options) : MySqlSchema.Identifier(tableName);
        _operationTimeout = options.OperationTimeout;
        _shapeSample = shapeSample ?? new TState();
        if (_shapeSample.Partitions.Count == 0)
            throw new ArgumentException($"{typeof(TState).Name} 的 Partitions 为空：分区状态至少要有一个分区");
        VerifyShapeAtStartup();
    }

    /// <summary>
    /// 分区体 → JSON 字节。有 resolver 就绝不走反射：AOT 下反射重载会直接抛
    /// <c>Reflection-based serialization has been disabled</c>，而且是在 Actor 提交路径上抛。
    /// </summary>
    /// <summary>所有分区 JSON 之和（不是脏分区之和）：诊断问的是全量占用。</summary>
    public int EstimateBytes(Apex.Persistence.StateKey key, TState state)
    {
        try
        {
            int total = 0;
            foreach (var partition in state.Partitions)
                total += SerializeBody(state.BodyOf(partition), state.BodyTypeOf(partition)).Length;
            return total == 0 ? -1 : total;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private byte[] SerializeBody(object body, Type type)
    {
        var json = JsonOptions;
        return json is null
            ? JsonSerializer.SerializeToUtf8Bytes(body, type)
            : JsonSerializer.SerializeToUtf8Bytes(body, type, json);
    }

    private object? DeserializeBody(byte[] bytes, Type type)
    {
        var json = JsonOptions;
        return json is null
            ? JsonSerializer.Deserialize(bytes, type)
            : JsonSerializer.Deserialize(bytes, type, json);
    }

    /// <summary>建表，必须在第一次读写之前调。分区表是所有 kind 共用的。</summary>
    public Task CreateSchemaAsync(CancellationToken ct = default)
        => MySqlSchema.ExecuteAsync(_connectionString, MySqlSchema.PartitionDdl(_table), ct);

    /// <summary>
    /// 启动自检：把一份空状态的每个分区**真的序列化一遍**。
    ///
    /// <para>
    /// 这不是仪式感。System.Text.Json 不接受接口/抽象类型的成员（除非配了多态），
    /// 也不接受循环引用；而内存仓储用同一套 JSON 却又可能因为值的实际类型不同而侥幸成功——
    /// 于是「换 MySQL 就在第一笔写那一刻炸」，报错还藏在 <c>SaveAsync</c> 里表现为
    /// 「某个 actor 提交失败」。让它在构造期就炸，并把分区名带进消息里。
    /// </para>
    /// </summary>
    private void VerifyShapeAtStartup()
    {
        foreach (var partition in _shapeSample.Partitions)
        {
            object? body = _shapeSample.BodyOf(partition);
            try
            {
                _ = SerializeBody(body, _shapeSample.BodyTypeOf(partition));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"{typeof(TState).Name} 的分区「{partition.Name}」无法序列化成 JSON：{ex.Message}" +
                    "（常见原因：分区体里有接口/抽象类型成员或循环引用）", ex);
            }
        }
    }

    /// <summary>分区行的主键。用 <c>#</c> 分隔：分区名不允许出现它（见 <see cref="StatePartition.Named"/>）。</summary>
    private static string RowId(StateKey key, StatePartition partition) => $"{key.Value}#{partition.Name}";

    public async Task<StateEnvelope<TState>?> LoadAsync(StateKey key, CancellationToken ct)
    {
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT `partition_name`, `body`, `v`
              FROM {MySqlSchema.Quote(_table)}
             WHERE `state_key` = @state_key
            """;
        cmd.Parameters.Add(MySqlSession.Param("@state_key", MySqlDbType.VarChar, key.Value));

        var state = new TState();
        long version = 0;
        var found = false;

        await using var reader = await cmd.ExecuteReaderAsync(timeout.Token).ConfigureAwait(false);
        while (await reader.ReadAsync(timeout.Token).ConfigureAwait(false))
        {
            found = true;
            var name = reader.GetString(0);
            var bytes = (byte[])reader.GetValue(1);
            var rowVersion = reader.GetInt64(2);
            if (rowVersion > version) version = rowVersion;

            var partition = StatePartition.Named(name);
            var body = DeserializeBody(bytes, state.BodyTypeOf(partition))
                ?? throw new InvalidOperationException(
                    $"状态 {key} 的分区「{name}」快照是 JSON null，无法反序列化");
            state.MergeBody(partition, body);
        }

        return found ? new StateEnvelope<TState>(state, version) : null;
    }

    /// <summary>整份写：把当前状态的每个分区都当脏的写一遍（救援/迁移用，正常路径走增量）。</summary>
    public Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, CancellationToken ct)
        => SavePartitionsAsync(key, state, expectedVersion, state.Partitions, ct);

    /// <summary>
    /// 带围栏的写：分区仓储暂不支持，给了任期就明确抛错。
    /// <para>
    /// 为什么不是「忽略任期照写」：那等于给出一个不成立的保证——调用方以为租约易手后的旧写会被拒，
    /// 实际照写不误，而症状只会在真正发生双主时才出现。半做的围栏比没有围栏更危险，
    /// 所以这里选「立刻失败」而不是「静默降级」。要支持的话，围栏列得跟 <c>v</c> 一样进每一条分区行。
    /// </para>
    /// </summary>
    public Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, long? fence, CancellationToken ct)
        => ((IPartitionedStateRepository<TState>)this).SavePartitionsAsync(key, state, expectedVersion, state.Partitions, fence, ct);

    public async Task<long> SavePartitionsAsync(StateKey key, TState state, long expectedVersion,
        IReadOnlyList<StatePartition> dirty, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(dirty);
        if (dirty.Count == 0) return expectedVersion;   // 没有脏分区：不发请求，也不推版本

        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        var next = expectedVersion + 1;
        var now = MySqlSession.UtcNow();

        foreach (var partition in dirty)
        {
            var body = SerializeBody(
                state.BodyOf(partition) ?? throw new InvalidOperationException(
                    $"{typeof(TState).Name} 的分区「{partition.Name}」BodyOf 返回 null")
                , state.BodyTypeOf(partition));

            if (await UpsertAsync(conn, key, partition, body, expectedVersion, next, now, timeout.Token)
                .ConfigureAwait(false))
                continue;

            // 条件不成立 = 库里已有更新的写入。这正是分裂脑该被捉住的地方。
            throw new StateConflictException(key, expectedVersion,
                await ReadVersionAsync(conn, key, timeout.Token).ConfigureAwait(false));
        }

        return next;
    }

    /// <summary>
    /// 一次写完多个 Actor 的脏分区。
    ///
    /// <para>
    /// **允许部分失败**：一条版本冲突只让那个 Actor 拿到失败结果，同批其余人照常写。
    /// 冲突以外的错误（连不上、表不存在、字段超长）仍然整批抛出——那是「环境坏了」，
    /// 不是「某个人落后了」，把它降级成单条失败只会让真正的故障更难发现。
    /// </para>
    /// <para>
    /// **连接复用**：整批复用一条连接（池里取一次）。与 Mongo 的「同名集合合并成一次 bulkWrite」
    /// 相比，这里省下的是建连/池排队，不是往返次数——见类注释里为什么不做多行合并。
    /// </para>
    /// </summary>
    public async Task<StateWriteOutcome[]> SaveBatchAsync(
        IReadOnlyList<StateWrite<TState>> writes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writes);
        var outcomes = new StateWriteOutcome[writes.Count];
        if (writes.Count == 0) return outcomes;

        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);
        var now = MySqlSession.UtcNow();

        // 中途断连（连接被库踢掉、网络抖）时不能把已经写完的那几条一起丢掉：
        // Actor 看到「整批失败」会重放,而 writes[0] 其实已经落库了——重放等于二次扣款。
        // 所以按 done 记住进度,中断时已完成的 outcome 原样返回,当前与没跑到的显式标失败。
        int done = 0;
        try
        {
            for (; done < writes.Count; done++)
            {
                var write = writes[done];
                if (write.Dirty.Count == 0)
                {
                    // 没有脏分区：必须回「成功、版本不变」。返回失败会让 Actor 把实例换掉，
                    // 而它其实什么都没改。
                    outcomes[done] = StateWriteOutcome.Success(write.ExpectedVersion);
                    continue;
                }

                var next = write.ExpectedVersion + 1;
                StateWriteOutcome outcome = StateWriteOutcome.Success(next);

                foreach (var partition in write.Dirty)
                {
                    var body = SerializeBody(
                        write.State.BodyOf(partition) ?? throw new InvalidOperationException(
                            $"{typeof(TState).Name} 的分区「{partition.Name}」BodyOf 返回 null"),
                        write.State.BodyTypeOf(partition));

                    if (await UpsertAsync(conn, write.Key, partition, body, write.ExpectedVersion, next, now,
                            timeout.Token).ConfigureAwait(false))
                        continue;

                    outcome = StateWriteOutcome.Failure(write.ExpectedVersion,
                        new StateConflictException(write.Key, write.ExpectedVersion,
                            await ReadVersionAsync(conn, write.Key, timeout.Token).ConfigureAwait(false)));
                    break;
                }

                outcomes[done] = outcome;
            }
        }
        catch (Exception ex) when (IsBatchAbort(ex, timeout, ct))
        {
            // 接两类中断：
            // 1) 传输层（MySqlException：连接被库踢掉、socket 关掉）；
            // 2) 本适配器自己的操作超时——LinkedTimeout 到点取消命令,抛的是 OperationCanceledException。
            // 调用方自己的取消不接,那是它的意图,要原样冒出去。
            // StateConflictException 也不走这条通道,冲突是正常结局,由 UpsertAsync 的返回值表达。
            Exception error = ex is MySqlException
                ? ex
                : new TimeoutException($"批量写未在 {_operationTimeout} 内完成,已写的照实返回", ex);
            for (int j = done; j < writes.Count; j++)
            {
                // 不能留空数组项：default(StateWriteOutcome) 的 Error 是 null,
                // 也就是「成功、版本 0」,留在那里等于谎报成功。
                outcomes[j] = StateWriteOutcome.Failure(writes[j].ExpectedVersion, error);
            }
        }

        return outcomes;
    }

    public async Task DeleteAsync(StateKey key, CancellationToken ct)
    {
        using var timeout = MySqlSession.LinkedTimeout(ct, _operationTimeout);
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(timeout.Token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"DELETE FROM {MySqlSchema.Quote(_table)} WHERE `state_key` = @state_key";
        cmd.Parameters.Add(MySqlSession.Param("@state_key", MySqlDbType.VarChar, key.Value));
        await cmd.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// 单分区的条件 upsert，返回「这一行是否真的被写进去了」。
    ///
    /// <para>
    /// <b>赋值顺序不能调换</b>：MySQL 在 <c>ON DUPLICATE KEY UPDATE</c> 里从左到右求值，
    /// **后面引用的列已经是新值**。所以 <c>body</c>、<c>updated_at</c> 必须在 <c>v</c> 之前赋值——
    /// 反过来写的话，第三行的判断会看到刚被推进的 <c>v</c>，条件恒为假，
    /// 结果是「版本推进了但 <c>updated_at</c> 永远停在第一次写入」。
    /// 这个坑只有在按时间归档/排障时才会显形。
    /// </para>
    ///
    /// <para>
    /// 冲突检测靠影响行数：连接串开了 <c>UseAffectedRows=true</c>，于是
    /// 插入 = 1、真更新 = 2、一个字段都没改 = 0。条件不成立时三个赋值全是 no-op → 0。
    /// </para>
    /// </summary>
    /// <summary>
    /// 判断「这批还能不能继续」。<paramref name="timeout"/> 是本次调用自己的链接令牌源：
    /// 它已取消而调用方未取消 → 是本适配器的操作超时，按批次中断处理。
    /// </summary>
    private static bool IsBatchAbort(Exception ex, CancellationTokenSource timeout, CancellationToken ct)
        // 调用方已经取消时，任何异常都原样冒出去——包括驱动抛的 MySqlException：
        // 那不是「这批写不下去了」，而是「调用方不要了」，用 Failure 表达会让调用方
        // 以为这是一次可重试的数据竞争。
        => !ct.IsCancellationRequested
           && (ex is MySqlException || (ex is OperationCanceledException && timeout.IsCancellationRequested));

    private async Task<bool> UpsertAsync(MySqlConnection conn, StateKey key, StatePartition partition,
        byte[] body, long expectedVersion, long nextVersion, DateTime now, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {MySqlSchema.Quote(_table)}
                   (`id`, `state_key`, `kind`, `partition_name`, `v`, `body`, `updated_at`)
            VALUES (@id, @state_key, @kind, @partition_name, @next_version, @body, @updated_at)
            ON DUPLICATE KEY UPDATE
                `body`       = IF(`v` <= @expected_version, @body, `body`),
                `updated_at` = IF(`v` <= @expected_version, @updated_at, `updated_at`),
                `v`          = IF(`v` <= @expected_version, @next_version, `v`)
            """;
        cmd.Parameters.Add(MySqlSession.Param("@id", MySqlDbType.VarChar, RowId(key, partition)));
        cmd.Parameters.Add(MySqlSession.Param("@state_key", MySqlDbType.VarChar, key.Value));
        cmd.Parameters.Add(MySqlSession.Param("@kind", MySqlDbType.VarChar, key.Kind));
        cmd.Parameters.Add(MySqlSession.Param("@partition_name", MySqlDbType.VarChar, partition.Name));
        cmd.Parameters.Add(MySqlSession.Param("@next_version", MySqlDbType.Int64, nextVersion));
        cmd.Parameters.Add(MySqlSession.Param("@expected_version", MySqlDbType.Int64, expectedVersion));
        cmd.Parameters.Add(MySqlSession.Param("@body", MySqlDbType.MediumBlob, body));
        cmd.Parameters.Add(MySqlSession.Param("@updated_at", MySqlDbType.DateTime, now));

        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    /// <summary>冲突时回读该状态的真实版本（所有分区里的最大值）；读不到就返回 0。</summary>
    private async Task<long> ReadVersionAsync(MySqlConnection conn, StateKey key, CancellationToken ct)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COALESCE(MAX(`v`), 0) FROM {MySqlSchema.Quote(_table)} WHERE `state_key` = @state_key";
            cmd.Parameters.Add(MySqlSession.Param("@state_key", MySqlDbType.VarChar, key.Value));
            var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return value is null or DBNull ? 0 : Convert.ToInt64(value);
        }
        // 取消不是「读不到」：吞成 -1 会把一次超时伪装成「冲突，实际版本未知」，
        // 上层就再也分不出是撞车还是中断。只有真读失败才降级成 -1。
        catch (Exception ex) when (ex is not OperationCanceledException) { return -1; }
    }
}
