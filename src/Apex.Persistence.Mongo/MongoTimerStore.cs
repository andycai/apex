using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Apex.Actors;
using Apex.Timers;

namespace Apex.Persistence.Mongo;

/// <summary>定时器文档。与状态文档分开集合：两者写频率差两个数量级，混在一起会互相拖累。</summary>
public sealed class TimerDocument
{
    /// <summary>`{owner.Kind}:{owner.Key}#{timerId}`。用单字段 <c>_id</c> 而不是复合键：驱动对复合 _id 的索引与 upsert 行为更难预测。</summary>
    [BsonId]
    public string Id { get; set; } = "";

    /// <summary>归属 Actor 的 kind。单独存一份是为了按 kind 扫（节点启动只扫自己归属的种类）。</summary>
    [BsonElement("ok")]
    public string OwnerKind { get; set; } = "";

    [BsonElement("okey")]
    public string OwnerKey { get; set; } = "";

    [BsonElement("tid")]
    public string TimerId { get; set; } = "";

    [BsonElement("due")]
    public DateTime DueAtUtc { get; set; }

    [BsonElement("p")]
    public string Payload { get; set; } = "";
}

/// <summary>
/// Mongo 定时器存储。<c>due</c> 必须建索引——启动恢复与兜底扫描都是「按到期时间取一批」，
/// 没索引时那是全集合扫，10 万级定时器会让启动慢到不可用。
/// </summary>
public sealed class MongoTimerStore : ITimerStore, IChunkedTimerStore
{
    private readonly IMongoCollection<TimerDocument> _collection;
    private readonly TimeSpan _operationTimeout;

    public MongoTimerStore(IMongoDatabase database, string collectionName = "actor_timers", TimeSpan? operationTimeout = null)
    {
        MongoAotGuard.Ensure();
        _collection = database.GetCollection<TimerDocument>(collectionName);
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(5);
    }

    public static MongoTimerStore Create(MongoOptions options, string collectionName = "actor_timers")
    {
        var settings = MongoClientSettings.FromConnectionString(options.ConnectionString);
        settings.ServerSelectionTimeout = options.OperationTimeout;
        options.Apply(settings);
        return new MongoTimerStore(
            new MongoClient(settings).GetDatabase(options.Database), collectionName, options.OperationTimeout);
    }

    /// <summary>
    /// 建索引。**必须在启动恢复之前调**：恢复是「按 due 升序取 N 条」，
    /// 没索引时 10 万条定时器每次恢复都要全表读+排序，启动会从秒级变成分钟级。
    /// </summary>
    public async Task EnsureIndexesAsync(CancellationToken ct = default)
    {
        // 恢复扫描：按到期时间升序取一批。单键升序索引即可覆盖。
        await _collection.Indexes.CreateOneAsync(
            new CreateIndexModel<TimerDocument>(
                Builders<TimerDocument>.IndexKeys.Ascending(d => d.DueAtUtc),
                new CreateIndexOptions { Name = "due_1" }),
            cancellationToken: ct).ConfigureAwait(false);

        // 分页恢复的游标索引：先 due 再 _id。
        // 只用 due_1 也能查，但同一到期时间的一整批跨页时排序要落盘，
        // 而分页恢复恰恰是「一堆定时器全在同一秒到期」的场景。
        await _collection.Indexes.CreateOneAsync(
            new CreateIndexModel<TimerDocument>(
                Builders<TimerDocument>.IndexKeys.Ascending(d => d.DueAtUtc).Ascending(d => d.Id),
                new CreateIndexOptions { Name = "due_1_id_1" }),
            cancellationToken: ct).ConfigureAwait(false);

        // 按 Actor 取全部（调试 / 兜底查询）：owner kind + key 复合索引。
        await _collection.Indexes.CreateOneAsync(
            new CreateIndexModel<TimerDocument>(
                Builders<TimerDocument>.IndexKeys.Ascending(d => d.OwnerKind).Ascending(d => d.OwnerKey),
                new CreateIndexOptions { Name = "owner_1" }),
            cancellationToken: ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScheduledTimer>> LoadAsync(ActorId owner, CancellationToken ct)
    {
        using var cts = PersistenceSkeleton.LinkedTimeout(ct, _operationTimeout);
        var docs = await _collection
            .Find(OwnerFilter(owner))
            .SortBy(d => d.DueAtUtc)
            .ToListAsync(cts.Token).ConfigureAwait(false);
        return docs.Select(ToTimer).ToArray();
    }

    public async Task SaveAsync(ActorId owner, ScheduledTimer timer, CancellationToken ct)
    {
        using var cts = PersistenceSkeleton.LinkedTimeout(ct, _operationTimeout);
        var doc = new TimerDocument
        {
            Id = DocId(owner, timer.TimerId),
            OwnerKind = owner.Kind,
            OwnerKey = owner.Key,
            TimerId = timer.TimerId,
            DueAtUtc = timer.DueAtUtc,
            Payload = timer.Payload,
        };
        // 用 ReplaceOne + upsert 而不是 InsertOne：同名重排必须覆盖，
        // 而「先删后插」在中间崩会永久丢一条定时器。
        await _collection.ReplaceOneAsync(
            Builders<TimerDocument>.Filter.Eq(d => d.Id, doc.Id),
            doc,
            new ReplaceOptions { IsUpsert = true },
            cts.Token).ConfigureAwait(false);
    }

    public async Task DeleteAsync(ActorId owner, string timerId, CancellationToken ct)
    {
        using var cts = PersistenceSkeleton.LinkedTimeout(ct, _operationTimeout);
        // DeleteOne 对不存在的文档也返回成功（DeletedCount=0），正好是我们要的幂等语义。
        await _collection.DeleteOneAsync(
            Builders<TimerDocument>.Filter.Eq(d => d.Id, DocId(owner, timerId)),
            cts.Token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TimerOwner>> ScanAsync(DateTimeOffset upToUtc, int limit, CancellationToken ct)
    {
        using var cts = PersistenceSkeleton.LinkedTimeout(ct, _operationTimeout);
        var docs = await _collection
            .Find(Builders<TimerDocument>.Filter.Lte(d => d.DueAtUtc, upToUtc.UtcDateTime))
            .SortBy(d => d.DueAtUtc)
            .Limit(limit)
            .ToListAsync(cts.Token).ConfigureAwait(false);
        return docs.Select(d => new TimerOwner(new ActorId(d.OwnerKind, d.OwnerKey), ToTimer(d))).ToArray();
    }

    public async Task<IReadOnlyList<TimerOwner>> LoadAllAsync(int limit, CancellationToken ct)
    {
        using var cts = PersistenceSkeleton.LinkedTimeout(ct, _operationTimeout);
        // 多取一条用来判定是否超限：比起先 Count 再取，少一次往返，也不会在两查之间被写穿。
        var docs = await _collection
            .Find(Builders<TimerDocument>.Filter.Empty)
            .SortBy(d => d.DueAtUtc)
            .Limit(limit + 1)
            .ToListAsync(cts.Token).ConfigureAwait(false);

        // 超限拒绝而不是截断：静默截断等于永久丢掉超出部分，而调用方从返回值上看不出来。
        PersistenceSkeleton.EnsureCapacity(docs.Count, limit, TimerRecoveryLimits.OverLimit(limit));

        return docs.Select(d => new TimerOwner(new ActorId(d.OwnerKind, d.OwnerKey), ToTimer(d))).ToArray();
    }

    /// <summary>
    /// 按键集（keyset）分页，不用 Skip：Skip 要服务端跳过前 N 条，页码一大就退化成全表扫，
    /// 而恢复的页数正是「定时器总数 / 1000」这个量级。壳在 <see cref="PersistenceSkeleton"/>，
    /// 这里只剩「按游标取一页」这一件方言事。
    /// </summary>
    public IAsyncEnumerable<TimerOwner> LoadAllChunkedAsync(int chunkSize, int limit, CancellationToken ct)
        => PersistenceSkeleton.ReadByKeysetAsync<TimerOwner, TimerCursor>(
            chunkSize, limit, TimerRecoveryLimits.OverLimit(limit), FetchPageAsync, ct);

    /// <summary>取一页，并给出下一页的游标；<paramref name="cursor"/> 为 null 表示第一页。</summary>
    private async Task<(IReadOnlyList<TimerOwner> Items, TimerCursor? Next)> FetchPageAsync(
        TimerCursor? cursor, int chunkSize, CancellationToken ct)
    {
        using var cts = PersistenceSkeleton.LinkedTimeout(ct, _operationTimeout);

        var filter = Builders<TimerDocument>.Filter.Empty;
        if (cursor is { } after)
        {
            // 同一毫秒到期的定时器很多：只比 due 会漏掉或者重复，必须带 _id 做决胜。
            filter = Builders<TimerDocument>.Filter.Or(
                Builders<TimerDocument>.Filter.Gt(d => d.DueAtUtc, after.DueAtUtc),
                Builders<TimerDocument>.Filter.And(
                    Builders<TimerDocument>.Filter.Eq(d => d.DueAtUtc, after.DueAtUtc),
                    Builders<TimerDocument>.Filter.Gt(d => d.Id, after.Id)));
        }

        var docs = await _collection
            .Find(filter)
            .SortBy(d => d.DueAtUtc).ThenBy(d => d.Id)
            .Limit(chunkSize)
            .ToListAsync(cts.Token).ConfigureAwait(false);

        if (docs.Count == 0) return ([], null);

        var items = new TimerOwner[docs.Count];
        for (var i = 0; i < docs.Count; i++)
            items[i] = new TimerOwner(new ActorId(docs[i].OwnerKind, docs[i].OwnerKey), ToTimer(docs[i]));

        var last = docs[^1];
        return (items, new TimerCursor(last.DueAtUtc, last.Id));
    }

    /// <summary>分页游标：排序键 due 加决胜键 _id，两者一起才能跨页不重不漏。</summary>
    private sealed record TimerCursor(DateTime DueAtUtc, string Id);

    public async Task<int> CountAsync(CancellationToken ct)
    {
        using var cts = PersistenceSkeleton.LinkedTimeout(ct, _operationTimeout);
        // 用 CountDocuments 而不是 EstimatedDocumentCount：后者读元数据，可能落后于真实值。
        var count = await _collection.CountDocumentsAsync(
            Builders<TimerDocument>.Filter.Empty, cancellationToken: cts.Token).ConfigureAwait(false);
        return (int)count;
    }

    /// <summary>
    /// 兜底查询：某个 Actor 有没有超期未结算的定时器。业务侧拉主城时调它，
    /// 用来补「定时器投递丢了」的场景——补的是同一条 <c>Settle()</c>，不是另写一套逻辑。
    /// </summary>
    public async Task<IReadOnlyList<ScheduledTimer>> LoadOverdueAsync(
        ActorId owner, DateTimeOffset nowUtc, CancellationToken ct)
    {
        using var cts = PersistenceSkeleton.LinkedTimeout(ct, _operationTimeout);
        var filter = Builders<TimerDocument>.Filter.And(
            OwnerFilter(owner),
            Builders<TimerDocument>.Filter.Lte(d => d.DueAtUtc, nowUtc.UtcDateTime));
        var docs = await _collection.Find(filter).SortBy(d => d.DueAtUtc).ToListAsync(cts.Token).ConfigureAwait(false);
        return docs.Select(ToTimer).ToArray();
    }

    private static FilterDefinition<TimerDocument> OwnerFilter(ActorId owner)
        => Builders<TimerDocument>.Filter.And(
            Builders<TimerDocument>.Filter.Eq(d => d.OwnerKind, owner.Kind),
            Builders<TimerDocument>.Filter.Eq(d => d.OwnerKey, owner.Key));

    private static string DocId(ActorId owner, string timerId) => $"{owner}#{timerId}";

    private static ScheduledTimer ToTimer(TimerDocument d)
        => new() { TimerId = d.TimerId, DueAtUtc = d.DueAtUtc, Payload = d.Payload };
}
