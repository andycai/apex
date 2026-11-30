using Apex.Persistence;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Apex.Persistence.Mongo;

public sealed class MongoOptions
{
    public string ConnectionString { get; init; } = "mongodb://localhost:27017";
    public string Database { get; init; } = "apex";
    public string CollectionPrefix { get; init; } = "actor_state";

    /// <summary>单次操作超时。没有它，驱动等集群选主时会一直挂着，Actor 的落库永远不返回。</summary>
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 连接池上限。驱动默认 100，而「每个 actor 各自落库」的写法会让
    /// 上千个 actor 的 bulkWrite 同时挤这 100 条连接——实测 2000 actor 时
    /// 排队队列直接溢满，抛出 <c>MongoWaitQueueFullException</c>，那一轮状态就没落库。
    /// 这里只给配置口，不急着抬默认值：真正的解法是「跨 actor 合批写入」，
    /// 抬连接数只能缓解。
    /// </summary>
    public int MaxConnectionPoolSize { get; init; } = 100;

    /// <summary>
    /// 并发建连上限（驱动 3.x 的 <c>MaxConnecting</c>，默认 2）。
    ///
    /// <para>
    /// 抬这个值而不是抬池大小：2000 个 Actor 在同一轮 flush 里各发一个 bulkWrite 时，
    /// 池里还没连接，于是所有请求一起去建连，而驱动默认只允许 2 条同时在建立——
    /// 其余的在队里等，等到 ServerSelectionTimeout 就变成
    /// <c>MongoWaitQueueFullException</c>。实测 2000 Actor 时抛过 12748 次。
    /// </para>
    ///
    /// <para>
    /// 旧的 <c>WaitQueueSize</c> 在驱动 3.x 已废弃（改成无界队列 + MaxConnecting 限流），
    /// 所以能配的只有这里。
    /// </para>
    /// </summary>
    public int MaxConnecting { get; init; } = 64;

    /// <summary>
    /// 写关注。默认「多数派确认 + 落 journal」。
    ///
    /// <para>
    /// 这个仓储里每一笔写几乎都是「已经回包给客户端」的写（扣金币、领奖励、发邮件）。
    /// 驱动默认的 <c>w:1</c> 在 primary 崩掉时会丢掉最后一段已确认的写，而唯一副本就在
    /// 那台机器的内存里 —— 玩家看到的是「钱扣了、东西没进包」，事后无从对账。
    /// </para>
    ///
    /// <para>
    /// 代价是每次写多一次跨节点往返并等 journal（约 w:1 的 1/2~1/3 吞吐）。
    /// 单机 mongod 跑 <c>w:majority</c> 只会退化成 w:1 却仍然等 journal，
    /// 那种环境请显式给 <see cref="WriteConcern.Acknowledged"/> —— 所以它是配置项，不是硬编码。
    /// </para>
    /// </summary>
    public WriteConcern WriteConcern { get; init; } = DefaultWriteConcern;

    /// <summary>默认写关注：<c>w:majority</c> 且要求落 journal。</summary>
    public static WriteConcern DefaultWriteConcern => WriteConcern.WMajority.With(journal: true);

    /// <summary>
    /// 把「majority」/「1」这类配置字符串解成写关注。null 或空 = 没配（返回 null，由调用方用默认）。
    /// 认不出来就抛：静默回退到默认会让「我明明配了 w:1」变成没法排查的谜。
    /// </summary>
    public static WriteConcern? ParseWriteConcern(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "majority" or "w:majority" => DefaultWriteConcern,
        "1" or "w:1" or "local" or "acknowledged" => WriteConcern.Acknowledged,
        _ => throw new ArgumentException($"写关注只认 majority / 1（local），收到的是 {text}"),
    };

    /// <summary>把池参数与写关注应用到驱动设置上。所有 <c>Create</c> 都要调，否则仓储之间行为不一致。</summary>
    public void Apply(MongoClientSettings settings)
    {
        if (MaxConnectionPoolSize > 0) settings.MaxConnectionPoolSize = MaxConnectionPoolSize;
        if (MaxConnecting > 0) settings.MaxConnecting = MaxConnecting;
        settings.WriteConcern = WriteConcern;
    }
}

/// <summary>
/// 包装一层文档壳，_id / version / updatedAt 与领域状态分开。
/// 别把 Actor 状态直接当文档顶层：以后加版本号、分片键、软删标记都要改结构。
/// </summary>
public sealed class StateDocument<TState> where TState : class, new()
{
    [BsonId]
    public string Id { get; set; } = "";

    [BsonElement("state")]
    public TState State { get; set; } = new();

    /// <summary>乐观锁版本号，每次成功写入 +1。0/缺失 = 该文档还没被本框架写过。</summary>
    [BsonElement("version")]
    public long Version { get; set; }

    [BsonElement("updatedAt")]
    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>
    /// 最后一次成功写入时声明的任期（租约的 <c>Term</c>）。0/缺失/null = 没有围栏。
    /// <para>
    /// 类型是 <c>long?</c> 而不是 <c>long</c>：库里真的可能出现 null（早期版本、手工改库、
    /// 或从只写了部分字段的备份恢复）。用 <c>long</c> 的话，读这类文档会抛
    /// <c>FormatException: Cannot deserialize a Int64 from BsonType Null</c>——
    /// 一条脏数据让整份状态读不出来，比围栏本身失效严重得多。
    /// </para>
    /// <para>
    /// 与 <see cref="Version"/> 是两件事：版本防「同一任期内两个人同时写」，围栏防
    /// 「上一个任期的节点在租约易手之后还在写」。前者可以重载重试，后者重试一辈子也写不进去。
    /// </para>
    /// </summary>
    [BsonElement("fence")]
    public long? Fence { get; set; }
}

public sealed class MongoStateRepository<TState> : IStateRepository<TState>, IAtomicListAppend
    where TState : class, new()
{
    private readonly IMongoCollection<StateDocument<TState>> _collection;
    private readonly TimeSpan _operationTimeout;

    public IMongoCollection<StateDocument<TState>> Collection => _collection;

    public MongoStateRepository(IMongoDatabase database, string? collectionName = null,
        TimeSpan? operationTimeout = null)
    {
        EnsureReflectionAvailable();
        var name = collectionName ?? $"actor_state_{typeof(TState).Name.ToLowerInvariant()}";
        // 形状不对就在构造期失败：否则要等某个玩家第一次往字典里放东西，那一刻的落库才炸。
        MongoShapeGuard.Verify(typeof(TState), $"{typeof(TState).Name}（集合 {name}）");
        _collection = database.GetCollection<StateDocument<TState>>(name);
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>AOT 判定与实测证据见 <see cref="MongoAotGuard"/>；这里只留调用点，两个仓储共用同一处判定。</summary>
    private static void EnsureReflectionAvailable() => MongoAotGuard.Ensure();

    public static MongoStateRepository<TState> Create(MongoOptions options)
    {
        var settings = MongoClientSettings.FromConnectionString(options.ConnectionString);
        // 三处都要设：只设一个的话，最慢的那段（连不上/选不到主）仍然没有上限
        settings.ConnectTimeout = options.OperationTimeout;
        settings.ServerSelectionTimeout = options.OperationTimeout;
        settings.SocketTimeout = options.OperationTimeout;
        options.Apply(settings);

        var client = new MongoClient(settings);
        var database = client.GetDatabase(options.Database);
        var name = $"{options.CollectionPrefix}_{typeof(TState).Name.ToLowerInvariant()}";
        return new MongoStateRepository<TState>(database, name, options.OperationTimeout);
    }

    /// <summary>可选：给运维查询/冷数据归档加个时间索引（不做 TTL，避免误删活跃玩家）。</summary>
    public Task EnsureIndexesAsync(CancellationToken ct = default)
        => _collection.Indexes.CreateOneAsync(
            new CreateIndexModel<StateDocument<TState>>(
                Builders<StateDocument<TState>>.IndexKeys.Ascending(d => d.UpdatedAtUtc)),
            cancellationToken: ct);

    public async Task<StateEnvelope<TState>?> LoadAsync(StateKey key, CancellationToken ct)
    {
        using var timeout = LinkedTimeout(ct);
        // 先把 Value 取成局部变量再进 lambda：别让驱动去翻译「结构体的属性访问」
        var id = key.Value;
        using var cursor = await _collection
            .FindAsync(d => d.Id == id, cancellationToken: timeout.Token)
            .ConfigureAwait(false);
        var doc = await cursor.FirstOrDefaultAsync(timeout.Token).ConfigureAwait(false);
        return doc is null ? null : new StateEnvelope<TState>(doc.State, doc.Version);
    }

    /// <summary>
    /// 一次 <c>$in</c> 取完一批。默认的逐条读在好友列表这种 50 人场景里就是 50 次往返，
    /// 而它们本来就是同一个查询。
    /// </summary>
    public async Task<StateEnvelope<TState>?[]> LoadManyAsync(IReadOnlyList<StateKey> keys, CancellationToken ct)
    {
        // 空列表不能发：$in [] 仍然是一次网络往返
        if (keys.Count == 0) return [];

        using var timeout = LinkedTimeout(ct);
        var ids = new List<string>(keys.Count);
        foreach (var key in keys) ids.Add(key.Value);

        var found = new Dictionary<string, StateDocument<TState>>(ids.Count, StringComparer.Ordinal);
        var docs = await _collection
            .Find(Builders<StateDocument<TState>>.Filter.In(d => d.Id, ids))
            .ToListAsync(timeout.Token).ConfigureAwait(false);
        foreach (var doc in docs) found[doc.Id] = doc;

        var results = new StateEnvelope<TState>?[keys.Count];
        for (int i = 0; i < keys.Count; i++)
            if (found.TryGetValue(keys[i].Value, out var doc))
                results[i] = new StateEnvelope<TState>(doc.State, doc.Version);
        return results;
    }

    /// <summary>
    /// 这份状态落成文档后有多大（BSON 长度，含 _id/version/updatedAt 的固定开销）。
    /// <para>
    /// 每次调用都真序列化一遍——所以它只服务诊断端点，别在热路径上问。
    /// 失败一律 -1：诊断接口不许成为新的故障点。
    /// </para>
    /// </summary>
    public int EstimateBytes(StateKey key, TState state)
    {
        try
        {
            var doc = new StateDocument<TState> { Id = key.Value, State = state, UpdatedAtUtc = DateTime.UtcNow };
            return doc.ToBsonDocument().ToBson().Length;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>不带围栏的写入（单节点部署，或这块状态不归任何租约管）。</summary>
    public Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, CancellationToken ct)
        => SaveAsync(key, state, expectedVersion, null, ct);

    public async Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, long? fence, CancellationToken ct)
    {
        using var timeout = LinkedTimeout(ct);
        var id = key.Value;
        var next = expectedVersion + 1;
        var doc = new StateDocument<TState>
        {
            Id = id,
            State = state,
            Version = next,
            UpdatedAtUtc = DateTime.UtcNow,
            Fence = fence,
        };

        if (expectedVersion == 0)
        {
            // 首次写入：upsert 遇到「文档已经存在」会撞 _id 唯一索引，正好就是冲突该有的结果
            try
            {
                await _collection.InsertOneAsync(doc, cancellationToken: timeout.Token).ConfigureAwait(false);
                return next;
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                var (conflictVersion, _, readError) = await ReadVersionAndFenceAsync(id, timeout.Token).ConfigureAwait(false);
                if (readError is not null)
                    throw StateFencedException.Undetermined(key, fence ?? 0, readError);
                throw new StateConflictException(key, expectedVersion, conflictVersion);
            }
        }

        // 条件写：filter 带上版本（别人先写了就匹配不到），再带上围栏（任期比自己新的就匹配不到）。
        // 两者放在同一个 filter 里，所以「查任期」和「写状态」之间没有可乘之机。
        var filter = Builders<StateDocument<TState>>.Filter.And(
            Builders<StateDocument<TState>>.Filter.Eq(d => d.Id, id),
            Builders<StateDocument<TState>>.Filter.Eq(d => d.Version, expectedVersion));

        if (fence is { } writer)
        {
            // 老文档没有 fence 字段，而 Mongo 的类型括号比较不会让「缺失」匹配 $lte 数字，
            // 所以必须显式把「字段不存在」也放进来，否则升级后第一笔写入就永远写不进去。
            // null 也要算进来：手工改库或早期版本可能把字段写成 null，而 null 在类型括号里同样不匹配数字。
            var fenceFilter = Builders<StateDocument<TState>>.Filter.Or(
                Builders<StateDocument<TState>>.Filter.Exists(d => d.Fence, false),
                Builders<StateDocument<TState>>.Filter.Eq("fence", BsonNull.Value),
                Builders<StateDocument<TState>>.Filter.Lte(d => d.Fence, writer));
            filter = Builders<StateDocument<TState>>.Filter.And(filter, fenceFilter);
        }

        // 用 $set 而不是整份 ReplaceOne：没有任期的写入必须**不动**库里的任期。
        // 整份替换会把 fence 写成 0（doc 里那个默认值），于是「单节点启动一次就把围栏清零」——
        // 这正好是「渐进上线时不设围栏」的场景，而它会让之后的旧节点写入重新变得合法。
        var update = Builders<StateDocument<TState>>.Update
            .Set(d => d.State, state)
            .Set(d => d.Version, next)
            .Set(d => d.UpdatedAtUtc, DateTime.UtcNow);
        if (fence is { } setFence) update = update.Set(d => d.Fence, (long?)setFence);

        var result = await _collection.UpdateOneAsync(
            filter,
            update,
            new UpdateOptions { IsUpsert = false },
            timeout.Token).ConfigureAwait(false);

        if (result.MatchedCount == 0)
        {
            var (version, storedFence, readError) = await ReadVersionAndFenceAsync(id, timeout.Token).ConfigureAwait(false);
            // 读不清就不猜：既不能报「冲突」（上层会重载重试，而这条路可能每轮都被围栏挡住），
            // 也不能报「确定是围栏」（我们并不知道库里的任期）。
            if (readError is not null)
                throw StateFencedException.Undetermined(key, fence ?? 0, readError);
            // 版本对得上却写不进去，只可能是围栏挡的——必须报「围栏」而不是「版本冲突」，
            // 否则上层会重载重试，而这条路重试多少次都写不进去。
            if (fence is { } mine && version == expectedVersion && mine < storedFence)
                throw new StateFencedException(key, mine, storedFence);
            throw new StateConflictException(key, expectedVersion, version);
        }

        return next;
    }

    /// <summary>
    /// 冲突时回读版本与任期。**读不出来时把异常带回去，不要退化成 (当前版本, 0)**：
    /// 退化之后「读不清」与「任期是 0」长得一样，于是被拒的写入会被判成版本冲突，
    /// 上层重载重试、每轮都被围栏挡住，而围栏永远不会报到宿主——节点就这样安全地继续服务一个它写不进去的库。
    /// </summary>
    private async Task<(long Version, long Fence, Exception? Error)> ReadVersionAndFenceAsync(string id, CancellationToken ct)
    {
        try
        {
            var current = await _collection
                .Find(Builders<StateDocument<TState>>.Filter.Eq(d => d.Id, id))
                .Project(d => new StateDocument<TState> { Version = d.Version, Fence = d.Fence })
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            return current is null ? (-1, 0, null) : (current.Version, current.Fence ?? 0, null);
        }
        catch (Exception ex) { return (-1, 0, ex); }
    }

    /// <summary>
    /// 冲突时回读真实版本，失败就报 -1。
    /// 冲突异常的唯一用途就是让上层决定「重读后重试」，只报 -1 等于把这条路堵死。
    /// 回读的代价只在冲突时付一次，正常路径没有额外往返。
    /// </summary>
    private async Task<long> ReadVersionAsync(string id, CancellationToken ct)
    {
        try
        {
            var current = await _collection
                .Find(Builders<StateDocument<TState>>.Filter.Eq(d => d.Id, id))
                .Project(d => d.Version)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            return current;
        }
        catch (Exception) { return -1; }
    }

    /// <summary>
    /// 一次 <c>$push</c> + <c>$slice</c>：不读旧值，也就不会撞版本号。
    ///
    /// <para>
    /// 字段名从属性名映射出来（这里没有注册 camelCase 约定，所以默认就等于属性名），
    /// 调方传的是 <c>nameof(...)</c>，而不是手拼一个数据库字段。
    /// </para>
    /// <para>
    /// 文档不存在时 upsert：先 $push 建出空壳，再补 version/updatedAt。不带 version 元素时
    /// 后续的乐观锁写会匹配不到（版本缺失不等于 0），那份文档就再也改不回去了。
    /// </para>
    /// </summary>
    public async Task AppendAsync(StateKey key, string listMember, object item, int keepCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keepCount);
        using var timeout = LinkedTimeout(ct);

        var member = StateMemberName(listMember);
        var path = $"state.{member}";

        var push = Builders<StateDocument<TState>>.Update.PushEach(
            path,
            new[] { item },
            slice: -keepCount);

        var update = Builders<StateDocument<TState>>.Update.Combine(
            push,
            Builders<StateDocument<TState>>.Update.Inc(d => d.Version, 1),
            Builders<StateDocument<TState>>.Update.Set(d => d.UpdatedAtUtc, DateTime.UtcNow));

        try
        {
            await _collection.UpdateOneAsync(
                Builders<StateDocument<TState>>.Filter.Eq(d => d.Id, key.Value),
                update,
                new UpdateOptions { IsUpsert = true },
                timeout.Token).ConfigureAwait(false);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // upsert 与别人同时新建同一份文档：对方已经建好了，那就只做追加
            await _collection.UpdateOneAsync(
                Builders<StateDocument<TState>>.Filter.Eq(d => d.Id, key.Value),
                update,
                new UpdateOptions { IsUpsert = false },
                timeout.Token).ConfigureAwait(false);
        }
    }

    /// <summary>属性名 → 数据库字段名。没注册约定时驱动用属性名；这里显式查一次，别靠巧合。</summary>
    private static string StateMemberName(string property)
    {
        var map = BsonClassMap.LookupClassMap(typeof(TState));
        foreach (var member in map.AllMemberMaps)
            if (member.MemberInfo?.Name == property) return member.ElementName;
        throw new ArgumentException($"{typeof(TState).Name} 上没有 {property} 这个可序列化成员", nameof(property));
    }

    public async Task DeleteAsync(StateKey key, CancellationToken ct)
    {
        using var timeout = LinkedTimeout(ct);
        var id = key.Value;
        await _collection.DeleteOneAsync(d => d.Id == id, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>调用方的 ct 和操作超时取先到者：两边都要生效。</summary>
    private CancellationTokenSource LinkedTimeout(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_operationTimeout);
        return cts;
    }
}
