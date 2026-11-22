using NexTs.Persistence;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace NexTs.Persistence.Mongo;

public sealed class MongoOptions
{
    public string ConnectionString { get; init; } = "mongodb://localhost:27017";
    public string Database { get; init; } = "nexts";
    public string CollectionPrefix { get; init; } = "actor_state";

    /// <summary>单次操作超时。没有它，驱动等集群选主时会一直挂着，Actor 的落库永远不返回。</summary>
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(5);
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
}

public sealed class MongoStateRepository<TState> : IStateRepository<TState>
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
        _collection = database.GetCollection<StateDocument<TState>>(name);
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>
    /// Native AOT 下拒绝启动：驱动靠反射构造序列化器、靠反射读 BSON 类映射的成员，两样都会被裁剪掉。
    ///
    /// 实测（osx-arm64 / 驱动 3.14.1 / ILC 8.0.27）两种结局都不能接受：
    /// 不裁剪时启动就炸 <c>MissingMethodException: No suitable constructor found for serializer type:
    /// 'MongoDB.Bson.Serialization.Serializers.StringSerializer'</c>；
    /// 把 MongoDB.Bson/MongoDB.Driver 声明成 TrimmerRootAssembly 之后崩得更少、但错得更狠——
    /// <c>BsonClassMap.AutoMap()</c> 映射到 0 个成员，写入只落一个驱动自动生成的 ObjectId <c>_id</c>，
    /// <c>state/version/updatedAt</c> 全丢，读回来是 null。那是**静默丢数据**。
    ///
    /// 所以这里宁可开不了机：AOT 用内存仓储、MongoDB 用 JIT 发布，两条路各自都验过。
    /// 判据在 <c>scripts/aot.sh</c>：AOT 发布件带 <c>--mongo-probe</c> 必须打出这句话并以非 0 退出。
    /// </summary>
    private static void EnsureReflectionAvailable()
    {
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) return;
        throw new PlatformNotSupportedException(
            "MongoDB 存储在 Native AOT 下不可用：驱动的 BSON 类映射依赖运行时反射，裁剪后会把状态写成空文档（静默丢数据）。" +
            "请用 JIT 发布跑 MongoDB，或用内存仓储跑 AOT。详见 README「Native AOT 发布件」小节。");
    }

    public static MongoStateRepository<TState> Create(MongoOptions options)
    {
        var settings = MongoClientSettings.FromConnectionString(options.ConnectionString);
        // 三处都要设：只设一个的话，最慢的那段（连不上/选不到主）仍然没有上限
        settings.ConnectTimeout = options.OperationTimeout;
        settings.ServerSelectionTimeout = options.OperationTimeout;
        settings.SocketTimeout = options.OperationTimeout;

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

    public async Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, CancellationToken ct)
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
                throw new StateConflictException(key, expectedVersion,
                    await ReadVersionAsync(id, timeout.Token).ConfigureAwait(false));
            }
        }

        // 条件写：filter 带上版本，别人先写了就匹配不到，绝不覆盖
        var result = await _collection.ReplaceOneAsync(
            Builders<StateDocument<TState>>.Filter.And(
                Builders<StateDocument<TState>>.Filter.Eq(d => d.Id, id),
                Builders<StateDocument<TState>>.Filter.Eq(d => d.Version, expectedVersion)),
            doc,
            new ReplaceOptions { IsUpsert = false },
            timeout.Token).ConfigureAwait(false);

        if (result.MatchedCount == 0)
            throw new StateConflictException(key, expectedVersion,
                await ReadVersionAsync(id, timeout.Token).ConfigureAwait(false));

        return next;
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
