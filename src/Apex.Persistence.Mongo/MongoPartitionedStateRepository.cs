using System.Collections.Concurrent;
using Apex.Persistence;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Apex.Persistence.Mongo;

/// <summary>
/// 分区文档：一份 Actor 状态的**一个分区**就是一条文档，_id 是 <c>{状态键}#{分区名}</c>。
///
/// <para>
/// 为什么不把分区塞进整份文档的子文档里：那样一次 <c>ReplaceOne</c> 仍然要把整份 143KB 发出去，
/// 拆文档只是换了个排版。要真正省掉「改 8 个字节搬 143KB」，必须让被改的部分成为独立的写入单位。
/// </para>
/// </summary>
public sealed class PartitionDocument
{
    [BsonId]
    public string Id { get; set; } = "";

    /// <summary>分区名。单独存一份，方便运维按分区聚合查询，不必去解析 _id。</summary>
    [BsonElement("p")]
    public string Partition { get; set; } = "";

    /// <summary>状态级逻辑版本号。同一状态的**所有**分区共享同一个值，见类注释。</summary>
    [BsonElement("v")]
    public long Version { get; set; }

    /// <summary>
    /// 分区体。类型由 <see cref="IPartitionedState.BodyTypeOf"/> 显式给出，
    /// 所以这里用 <see cref="BsonDocument"/> 而不是 <c>object</c>。
    ///
    /// <para>
    /// 实测：声明成 <c>object</c> 会让驱动的 <c>ObjectSerializer</c> 拒绝未知类型——
    /// <c>BsonSerializationException: Type X is not configured as a type that is allowed to be
    /// serialized for this instance of ObjectSerializer</c>，而且是在**第一笔写落库那一刻**才炸，
    /// 启动、激活、读路径全都正常。改成「显示给运行时类型」之后两条路都干净。
    /// </para>
    /// </summary>
    [BsonElement("body")]
    public BsonDocument? Body { get; set; }

    [BsonElement("u")]
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>
/// 按分区落库的 MongoDB 仓储。
///
/// <para>
/// 与 <see cref="MongoStateRepository{TState}"/> 的关系：两者都实现
/// <see cref="IStateRepository{TState}"/>，区别是这一个额外实现
/// <see cref="IPartitionedStateRepository{TState}"/>，允许只写变更分区。
/// 状态类型没实现 <see cref="IPartitionedState"/> 时用前者，实现了用后者。
/// </para>
///
/// <para>
/// **版本号为什么是状态级而不是分区级**：Actor 是它自己状态的唯一写者，
/// 版本号防的是「实例被换掉、旧实例还在写」这种分裂脑，不是并发改不同分区。
/// 用状态级版本可以让 `ActorBase` 只维护一个 <c>long</c>。
/// <para>
/// **但干净分区不再推版本**（第一版推了，实测每轮多出 20 条 <c>$set</c>）：
/// 每个分区文档的 <c>v</c> 记的是「它最后一次被写入时的状态版本」，不是「当前状态版本」。
/// 写入 filter 用 <c>v &lt;= expectedVersion</c>：
/// 它保证「晚于我知道的版本的写入」不会被覆盖，同时允许一个在版本 7 写过的分区
/// 在版本 12 再写一次（它的 <c>v</c> 还停在 7）。
/// 分裂脑仍然被捉住：持有旧版本 7 的实例去写 <c>v == 12</c> 的文档时 filter 不匹配，
/// upsert 会撞 <c>_id</c> 唯一索引，变成 <see cref="StateConflictException"/>。
/// </para>
/// </summary>
public sealed class MongoPartitionedStateRepository<TState> : IPartitionedStateBatchWriter<TState>
    where TState : class, IPartitionedState, new()
{
    private readonly IMongoDatabase _database;
    private readonly string _collectionPrefix;
    private readonly TimeSpan _operationTimeout;

    /// <summary>每个 kind 一个集合，首次用到时才取句柄。</summary>
    private readonly ConcurrentDictionary<string, IMongoCollection<PartitionDocument>> _collections = new();

    /// <summary>
    /// 启动自检用的样本状态（构造期序列化一遍每个分区）。
    /// 分区集合可以是动态的（比如一队部队一个分区），所以这里存样本而不是缓存分区数组：
    /// 缓存 <c>new TState().Partitions</c> 会只拿到空列表那几个固定分区，
    /// 然后部队分区全部被当成「不认识」。
    /// </summary>
    private readonly TState _shapeSample;

    public MongoPartitionedStateRepository(IMongoDatabase database, string collectionPrefix = "actor_state",
        TimeSpan? operationTimeout = null, TState? shapeSample = null)
    {
        MongoAotGuard.Ensure();
        _database = database;
        _collectionPrefix = collectionPrefix;
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(5);
        _shapeSample = shapeSample ?? new TState();
        if (_shapeSample.Partitions.Count == 0)
            throw new ArgumentException($"{typeof(TState).Name} 的 Partitions 为空：分区状态至少要有一个分区");
        VerifyShapeAtStartup();
    }

    public static MongoPartitionedStateRepository<TState> Create(MongoOptions options)
    {
        var settings = MongoClientSettings.FromConnectionString(options.ConnectionString);
        // 三处都要设：只设一个的话，最慢的那段（连不上/选不到主）仍然没有上限
        settings.ConnectTimeout = options.OperationTimeout;
        settings.ServerSelectionTimeout = options.OperationTimeout;
        settings.SocketTimeout = options.OperationTimeout;
        options.Apply(settings);

        return new MongoPartitionedStateRepository<TState>(
            new MongoClient(settings).GetDatabase(options.Database),
            options.CollectionPrefix,
            options.OperationTimeout);
    }

    /// <summary>
    /// 启动自检：把一份空状态的每个分区**真的序列化一遍**。
    ///
    /// <para>
    /// 这不是仪式感。BSON 不接受非字符串键的字典
    /// （<c>DictionaryRepresentation.Document key values must serialize as strings</c>），
    /// 而内存仓储用 JSON，能存得好好的——于是「换 Mongo 就在第一笔写那一刻炸」，
    /// 报错还藏在 <c>SaveAsync</c> 里表现为「某个 actor 提交失败」。
    /// 真实状态里「任务进度」「兵种数量」最容易写成 <c>Dictionary&lt;int, T&gt;</c>。
    /// 让它在构造期就炸，并把分区名带进消息里。
    /// </para>
    /// </summary>
    private void VerifyShapeAtStartup()
    {
        foreach (var partition in _shapeSample.Partitions)
        {
            // 先按类型判：样本里的字典是空的，下面那次真序列化对非字符串键是盲的。
            MongoShapeGuard.Verify(_shapeSample.BodyTypeOf(partition), $"{typeof(TState).Name} 的分区「{partition.Name}」");
            object body = _shapeSample.BodyOf(partition);
            try
            {
                _ = body.ToBsonDocument(_shapeSample.BodyTypeOf(partition));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"{typeof(TState).Name} 的分区「{partition.Name}」无法序列化成 BSON：{ex.Message}" +
                    "（常见原因：字典用了非字符串键。BSON 要求 DictionaryRepresentation.Document 的键是可序列化的字符串）",
                    ex);
            }
        }
    }

    private IMongoCollection<PartitionDocument> CollectionFor(StateKey key)
        => _collections.GetOrAdd(key.Kind, kind => _database.GetCollection<PartitionDocument>($"{_collectionPrefix}_{kind}"));

    /// <summary>分区文档的 _id。用 <c>#</c> 分隔：分区名不允许出现它（见 <see cref="StatePartition.Named"/>）。</summary>
    private static string DocId(StateKey key, StatePartition partition) => $"{key.Value}#{partition.Name}";

    private static FilterDefinition<PartitionDocument> VersionFilter(string id, long expectedVersion)
        => Builders<PartitionDocument>.Filter.And(
            Builders<PartitionDocument>.Filter.Eq(d => d.Id, id),
            Builders<PartitionDocument>.Filter.Lte(d => d.Version, expectedVersion));

    /// <summary><c>_id</c> 以 <c>{状态键}#</c> 开头。前缀已 <see cref="Escape"/>，不会把玩家的名字当成正则。</summary>
    private static FilterDefinition<PartitionDocument> PrefixFilter(StateKey key)
        => Builders<PartitionDocument>.Filter.Regex(d => d.Id,
            new BsonRegularExpression("^" + Escape(key.Value + "#")));

    public Task EnsureIndexesAsync(CancellationToken ct = default)
        => throw new NotSupportedException(
            "分区仓储按 kind 分集合，建索引要先知道 kind。请对每个集合单独调用 EnsureIndexesAsync(kind, ct)。");

    /// <summary>给某个 kind 的集合补运维索引（按 updatedAt 归档查询用，不做 TTL）。</summary>
    public Task EnsureIndexesAsync(string kind, CancellationToken ct = default)
        => _database.GetCollection<PartitionDocument>($"{_collectionPrefix}_{kind}")
            .Indexes.CreateOneAsync(
                new CreateIndexModel<PartitionDocument>(
                    Builders<PartitionDocument>.IndexKeys.Ascending(d => d.UpdatedAtUtc)),
                cancellationToken: ct);

    /// <summary>
    /// 读：按 <c>_id</c> 前缀取齐所有分区。
    ///
    /// 不能用「已知分区名列表」拼 <c>$in</c>：分区集合是动态的（一队部队一个分区），
    /// 而读的时候手里还没有状态对象，不知道这个玩家有几队部队。
    /// 前缀正则的 <c>^</c> 锚定在 <c>_id</c> 索引上，走的是区间扫描不是全集合扫描。
    /// </summary>
    public async Task<StateEnvelope<TState>?> LoadAsync(StateKey key, CancellationToken ct)
    {
        using var timeout = LinkedTimeout(ct);
        using var cursor = await CollectionFor(key)
            .FindAsync(PrefixFilter(key), cancellationToken: timeout.Token)
            .ConfigureAwait(false);
        var docs = await cursor.ToListAsync(timeout.Token).ConfigureAwait(false);
        if (docs.Count == 0) return null;

        var state = new TState();
        long version = 0;
        foreach (var doc in docs)
        {
            if (doc.Version > version) version = doc.Version;
            if (doc.Body is null) continue;   // 只有版本号没有体的分区：状态保持默认值
            var partition = StatePartition.Named(doc.Partition);
            var body = BsonSerializer.Deserialize(doc.Body, state.BodyTypeOf(partition));
            state.MergeBody(partition, body);
        }

        return new StateEnvelope<TState>(state, version);
    }

    /// <summary>
    /// 这份状态的所有分区加起来有多大。
    /// <para>
    /// 注意是<b>所有</b>分区，不是脏分区：诊断问的是「这个 Actor 背着多少数据」，
    /// 用脏分区回答会得到「只改了一个字段的玩家显示 0.7KB」——正是写放大那组数字的反面。
    /// </para>
    /// </summary>
    public int EstimateBytes(StateKey key, TState state)
    {
        try
        {
            int total = 0;
            foreach (var partition in state.Partitions)
            {
                // 每个分区文档还有 _id/partition/version/updatedAt 的固定开销，按实测量级留 64B。
                var body = state.BodyOf(partition).ToBsonDocument(state.BodyTypeOf(partition));
                total += body.ToBson().Length + 64;
            }
            return total == 0 ? -1 : total;
        }
        catch (Exception)
        {
            return -1;
        }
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
        if (dirty.Count == 0) return expectedVersion;   // 没有脏分区：不发请求，也不推版本

        using var timeout = LinkedTimeout(ct);
        var collection = CollectionFor(key);
        long next = expectedVersion + 1;
        var now = DateTime.UtcNow;

        // 只发脏分区。干净分区一条也不碰：
        // 第一版为了「让所有分区的版本号一致」推了全部（一队部队一个分区时那是 24 条 $set），
        // 实测这部分占写入条目数的 90%，而它不携带任何业务信息。
        // 现在每个分区文档的 v 是「它最后一次被写入时的状态版本」，filter 用 v <= expectedVersion，
        // 于是「以前写过、现在没改」的分区不需要被碰。
        var models = new List<WriteModel<PartitionDocument>>(dirty.Count);
        foreach (var partition in dirty)
        {
            var id = DocId(key, partition);
            var doc = new PartitionDocument
            {
                Id = id,
                Partition = partition.Name,
                Version = next,
                Body = state.BodyOf(partition).ToBsonDocument(state.BodyTypeOf(partition)),
                UpdatedAtUtc = now,
            };
            models.Add(new ReplaceOneModel<PartitionDocument>(VersionFilter(id, expectedVersion), doc)
            {
                IsUpsert = true,
            });
        }

        try
        {
            await collection.BulkWriteAsync(models, cancellationToken: timeout.Token).ConfigureAwait(false);
            return next;
        }
        catch (MongoBulkWriteException<PartitionDocument> ex) when (HasDuplicateKey(ex))
        {
            // filter 是 v <= expectedVersion，所以「库里已有更新的写入」→ 不匹配 → upsert 撞 _id 唯一索引。
            // 这正是分裂脑该被捉住的地方：拿旧版本号去覆盖别人写的新数据是不允许的。
            throw new StateConflictException(key, expectedVersion,
                await ReadVersionAsync(collection, key).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// 一次写完多个 Actor 的脏分区：同集合的写合并成**一次** <c>bulkWrite</c>。
    ///
    /// <para>
    /// 这是「跨 Actor 合批」的落地端。没有它，合批只是把 N 个 Actor 排进一个队列，
    /// 然后照样发 N 次只有一个文档的 <c>bulkWrite</c> —— 往返次数一个都没省。
    /// 实测依据见 <see cref="Apex.Persistence.StateWriteBatcher{TState}"/> 的类注释：
    /// 2000 Actor × 每 5s 一次 = 400 次/s 的单文档批量写把连接池占满，
    /// 抛 12748 条 <c>MongoWaitQueueFullException</c> 而状态没落库。
    /// </para>
    ///
    /// <para>
    /// **按集合分组**：不同 kind 落在不同集合（<c>{prefix}_{kind}</c>），
    /// 而 <c>bulkWrite</c> 只能作用于一个集合。所以一批里若有多个 kind，
    /// 就是每个 kind 一次批量写 —— 这仍然是合批（通常只有一个 kind）。
    /// </para>
    ///
    /// <para>
    /// **允许部分失败**：<c>IsOrdered = false</c> 时 Mongo 会尽量把能写的都写掉，
    /// 失败的那些在 <c>WriteErrors</c> 里带模型下标。这里按下标回填到对应 Actor 的结果上，
    /// 一条冲突不会让同批其余人白等一轮超时。
    /// </para>
    /// </summary>
    public async Task<StateWriteOutcome[]> SaveBatchAsync(
        IReadOnlyList<StateWrite<TState>> writes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writes);
        var outcomes = new StateWriteOutcome[writes.Count];
        if (writes.Count == 0) return outcomes;

        // 没有脏分区的条目不参与写入，但必须回一个「成功、版本不变」——
        // 返回失败会让 Actor 把实例换掉，而它其实什么都没改。
        var byKind = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < writes.Count; i++)
        {
            var write = writes[i];
            if (write.Dirty.Count == 0)
            {
                outcomes[i] = StateWriteOutcome.Success(write.ExpectedVersion);
                continue;
            }

            if (!byKind.TryGetValue(write.Key.Kind, out var indexes))
                byKind[write.Key.Kind] = indexes = new List<int>();
            indexes.Add(i);
        }

        if (byKind.Count == 0) return outcomes;

        using var timeout = LinkedTimeout(ct);
        foreach (var indexes in byKind.Values)
            await WriteGroupAsync(writes, indexes, outcomes, timeout.Token).ConfigureAwait(false);

        return outcomes;
    }

    private async Task WriteGroupAsync(IReadOnlyList<StateWrite<TState>> writes, List<int> indexes,
        StateWriteOutcome[] outcomes, CancellationToken ct)
    {
        var collection = CollectionFor(writes[indexes[0]].Key);
        var now = DateTime.UtcNow;
        var models = new List<WriteModel<PartitionDocument>>();
        // 模型下标 → 批次下标。部分失败时要靠它把错误还给正确的那个 Actor。
        var owners = new List<int>();

        foreach (int i in indexes)
        {
            var write = writes[i];
            long next = write.ExpectedVersion + 1;
            foreach (var partition in write.Dirty)
            {
                var id = DocId(write.Key, partition);
                var doc = new PartitionDocument
                {
                    Id = id,
                    Partition = partition.Name,
                    Version = next,
                    Body = write.State.BodyOf(partition).ToBsonDocument(write.State.BodyTypeOf(partition)),
                    UpdatedAtUtc = now,
                };
                models.Add(new ReplaceOneModel<PartitionDocument>(VersionFilter(id, write.ExpectedVersion), doc)
                {
                    IsUpsert = true,
                });
                owners.Add(i);
            }
        }

        try
        {
            await collection
                .BulkWriteAsync(models, new BulkWriteOptions { IsOrdered = false }, ct)
                .ConfigureAwait(false);

            foreach (int i in indexes) outcomes[i] = StateWriteOutcome.Success(writes[i].ExpectedVersion + 1);
        }
        catch (MongoBulkWriteException<PartitionDocument> ex)
        {
            if (ex.WriteErrors.Count == 0)
            {
                // 整个请求没发出去（连接、选主、超时）。逐条标记，
                // 不能因为「没有单条错误」就当成功。
                var whole = new IOException($"批量写失败：{ex.Message}", ex);
                foreach (int i in indexes) outcomes[i] = StateWriteOutcome.Failure(writes[i].ExpectedVersion, whole);
                return;
            }

            var failed = new Dictionary<int, Exception>();
            foreach (var error in ex.WriteErrors)
            {
                if (error.Index < 0 || error.Index >= owners.Count) continue;
                int owner = owners[error.Index];
                failed[owner] = error.Category == ServerErrorCategory.DuplicateKey
                    // 版本过滤是 v <= expected，所以「库里已有更新的写入」→ 不匹配 → upsert 撞 _id。
                    // 这正是分裂脑该被捉住的地方，也是唯一需要回读真实版本的场合。
                    ? new StateConflictException(writes[owner].Key, writes[owner].ExpectedVersion,
                        await ReadVersionAsync(collection, writes[owner].Key).ConfigureAwait(false))
                    : new IOException($"分区写入失败（{error.Category}）：{error.Message}", ex);
            }

            foreach (int i in indexes)
            {
                outcomes[i] = failed.TryGetValue(i, out var error)
                    ? StateWriteOutcome.Failure(writes[i].ExpectedVersion, error)
                    : StateWriteOutcome.Success(writes[i].ExpectedVersion + 1);
            }
        }
        catch (Exception ex)
        {
            foreach (int i in indexes) outcomes[i] = StateWriteOutcome.Failure(writes[i].ExpectedVersion, ex);
        }
    }

    private static bool HasDuplicateKey(MongoBulkWriteException<PartitionDocument> ex)
    {
        foreach (var error in ex.WriteErrors)
            if (error.Category == ServerErrorCategory.DuplicateKey) return true;
        return false;
    }

    /// <summary>冲突时回读真实版本，失败报 -1。冲突异常的唯一用途是让上层「重读后重试」，只报 -1 等于堵死这条路。</summary>
    private async Task<long> ReadVersionAsync(IMongoCollection<PartitionDocument> collection, StateKey key)
    {
        try
        {
            var doc = await collection
                .Find(PrefixFilter(key))
                .SortByDescending(d => d.Version)
                .FirstOrDefaultAsync().ConfigureAwait(false);
            return doc?.Version ?? 0;
        }
        catch (Exception) { return -1; }
    }

    private static string Escape(string literal) => System.Text.RegularExpressions.Regex.Escape(literal);

    public async Task DeleteAsync(StateKey key, CancellationToken ct)
    {
        using var timeout = LinkedTimeout(ct);
        await CollectionFor(key).DeleteManyAsync(PrefixFilter(key), timeout.Token).ConfigureAwait(false);
    }

    /// <summary>调用方的 ct 和操作超时取先到者：两边都要生效。</summary>
    private CancellationTokenSource LinkedTimeout(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_operationTimeout);
        return cts;
    }
}
