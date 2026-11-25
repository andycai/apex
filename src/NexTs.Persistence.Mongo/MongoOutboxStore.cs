using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using NexTs.Actors;
using NexTs.Persistence;

namespace NexTs.Persistence.Mongo;

/// <summary>outbox 文档：一笔待投递的外部副作用，<c>_id</c> 与 <see cref="OpId"/> 的字符串形式一致。</summary>
public sealed class OutboxDocument
{
    [BsonId]
    public string Id { get; set; } = "";

    /// <summary>属主 Actor 的 kind + key，单独存一份便于按属主扫（排查「这个玩家还欠哪些副作用」）。</summary>
    [BsonElement("ok")]
    public string OwnerKind { get; set; } = "";

    [BsonElement("okey")]
    public string OwnerKey { get; set; } = "";

    [BsonElement("seq")]
    public long Sequence { get; set; }

    [BsonElement("k")]
    public string Kind { get; set; } = "";

    [BsonElement("p")]
    public byte[] Payload { get; set; } = Array.Empty<byte>();

    /// <summary>状态至少要写到的版本，见 <see cref="OutboxOp.ExpectedVersion"/>。</summary>
    [BsonElement("v")]
    public long ExpectedVersion { get; set; }

    [BsonElement("c")]
    public DateTime CreatedUtc { get; set; }

    [BsonElement("n")]
    public int Attempts { get; set; }

    [BsonElement("e")]
    public string? LastError { get; set; }
}

/// <summary>
/// Mongo outbox 存储。
///
/// <para>
/// 为什么需要它：分区化之后「扣道具 + 发邮件 + 写流水」是三次独立写，
/// 崩溃在任何一次之间都会留下半成功状态，而这个状态在数据上是自洽的——
/// 没有任何一层能发现。outbox 把「打算做什么」先落一条记录，
/// 使恢复时能从一个明确的位置继续。
/// </para>
/// </summary>
public sealed class MongoOutboxStore : IOutboxStore
{
    private readonly IMongoCollection<OutboxDocument> _collection;
    private readonly TimeSpan _operationTimeout;

    public MongoOutboxStore(
        IMongoDatabase database, string collectionName = "actor_outbox", TimeSpan? operationTimeout = null)
    {
        MongoAotGuard.Ensure();
        _collection = database.GetCollection<OutboxDocument>(collectionName);
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(5);
    }

    public static MongoOutboxStore Create(MongoOptions options, string collectionName = "actor_outbox")
    {
        var settings = MongoClientSettings.FromConnectionString(options.ConnectionString);
        settings.ServerSelectionTimeout = options.OperationTimeout;
        options.ApplyPool(settings);
        return new MongoOutboxStore(
            new MongoClient(settings).GetDatabase(options.Database), collectionName, options.OperationTimeout);
    }

    /// <summary>
    /// 建索引。启动恢复是「取全部 pending」，按 <c>c</c>（创建时间）升序既给排序一个落点，
    /// 也让运维能按时间范围翻查；按属主清理走 <c>ok+okey</c> 复合索引。
    /// </summary>
    public async Task EnsureIndexesAsync(CancellationToken ct = default)
    {
        await _collection.Indexes.CreateOneAsync(
            new CreateIndexModel<OutboxDocument>(
                Builders<OutboxDocument>.IndexKeys.Ascending(d => d.CreatedUtc),
                new CreateIndexOptions { Name = "c_1" }),
            cancellationToken: ct).ConfigureAwait(false);

        await _collection.Indexes.CreateOneAsync(
            new CreateIndexModel<OutboxDocument>(
                Builders<OutboxDocument>.IndexKeys.Ascending(d => d.OwnerKind).Ascending(d => d.OwnerKey),
                new CreateIndexOptions { Name = "owner_1" }),
            cancellationToken: ct).ConfigureAwait(false);
    }

    public async Task SaveAsync(ActorId owner, IReadOnlyList<OutboxOp> ops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ops);
        if (ops.Count == 0) return;

        // 用 Replace 而不是 Insert：同一批 op 在「上次写成功、状态写失败」的重试里会再写一次，
        // Insert 会在第二次撞 _id 唯一索引，把「重试」变成「永久失败」。
        var models = new WriteModel<OutboxDocument>[ops.Count];
        for (int i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            models[i] = new ReplaceOneModel<OutboxDocument>(
                Builders<OutboxDocument>.Filter.Eq(d => d.Id, op.Id.ToString()),
                new OutboxDocument
                {
                    Id = op.Id.ToString(),
                    OwnerKind = owner.Kind,
                    OwnerKey = owner.Key,
                    Sequence = op.Id.Sequence,
                    Kind = op.Kind,
                    Payload = op.Payload,
                    ExpectedVersion = op.ExpectedVersion,
                    CreatedUtc = op.CreatedUtc,
                    Attempts = op.Attempts,
                    LastError = op.LastError,
                })
            { IsUpsert = true };
        }

        using var timeout = new CancellationTokenSource(_operationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        await _collection.BulkWriteAsync(models, cancellationToken: linked.Token).ConfigureAwait(false);
    }

    public async Task DeleteAsync(ActorId owner, OpId id, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(_operationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        await _collection
            .DeleteOneAsync(Builders<OutboxDocument>.Filter.Eq(d => d.Id, id.ToString()), linked.Token)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PendingOutboxOp>> LoadPendingAsync(int limit, CancellationToken ct)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "上限必须为正数");

        using var timeout = new CancellationTokenSource(_operationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        // 多取一条判超限：截断意味着「有一批副作用被静默忘了」，而忘了的那批永远不会有人发现。
        var documents = await _collection
            .Find(FilterDefinition<OutboxDocument>.Empty)
            .Sort(Builders<OutboxDocument>.Sort.Ascending(d => d.CreatedUtc))
            .Limit(limit + 1)
            .ToListAsync(linked.Token).ConfigureAwait(false);

        if (documents.Count > limit)
            throw new InvalidOperationException(
                $"outbox 里待投递超过 {limit} 笔：拒绝启动而不是静默丢弃一批副作用（先查为什么没有投递成功）");

        var result = new List<PendingOutboxOp>(documents.Count);
        foreach (var document in documents)
        {
            result.Add(new PendingOutboxOp(
                new ActorId(document.OwnerKind, document.OwnerKey),
                new OutboxOp
                {
                    Id = new OpId(document.OwnerKind + ":" + document.OwnerKey, document.Sequence),
                    Kind = document.Kind,
                    Payload = document.Payload,
                    ExpectedVersion = document.ExpectedVersion,
                    CreatedUtc = document.CreatedUtc,
                    Attempts = document.Attempts,
                    LastError = document.LastError,
                }));
        }

        return result;
    }
}
