using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using NexTs.Security;

namespace NexTs.Persistence.Mongo;

/// <summary>审计文档。`_id` 交给驱动生成：审计表是只追加的，不需要业务侧的稳定键。</summary>
public sealed class AuditDocument
{
    [BsonId]
    public ObjectId Id { get; set; }

    [BsonElement("at")]
    public DateTime AtUtc { get; set; }

    [BsonElement("op")]
    public long OperatorUid { get; set; }

    [BsonElement("act")]
    public string Action { get; set; } = "";

    [BsonElement("tgt")]
    public long TargetUid { get; set; }

    [BsonElement("dev")]
    public string? DeviceId { get; set; }

    [BsonElement("detail")]
    public string? Detail { get; set; }
}

/// <summary>
/// 只追加的 Mongo 审计端：这个类**没有** Update 与 Delete 的代码路径，也不该有人加。
/// <para>
/// 与之配套的纪律：数据库账号只给这条集合 <c>insert</c> 权限，不给 <c>update</c>/<c>remove</c>。
/// 只靠代码自律是不够的——能连上库的人绕过去就改了记录，而审计的价值恰恰在于「连管理员也改不了」。
/// </para>
/// </summary>
public sealed class MongoAuditSink : IAuditSink
{
    private readonly IMongoCollection<AuditDocument> _collection;
    private readonly TimeSpan _operationTimeout;

    public MongoAuditSink(IMongoDatabase database, string collectionName = "audit_log",
        TimeSpan? operationTimeout = null)
    {
        MongoAotGuard.Ensure();
        _collection = database.GetCollection<AuditDocument>(collectionName);
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(5);
    }

    public static MongoAuditSink Create(MongoOptions options, string collectionName = "audit_log")
    {
        var settings = MongoClientSettings.FromConnectionString(options.ConnectionString);
        settings.ServerSelectionTimeout = options.OperationTimeout;
        options.ApplyPool(settings);
        return new MongoAuditSink(
            new MongoClient(settings).GetDatabase(options.Database), collectionName, options.OperationTimeout);
    }

    /// <summary>
    /// 两个索引：按时间倒序查「最近发生了什么」，按被操作账号查「这个号被谁动过」。
    /// 两者都是事后排查的入口，没有索引时数据量一上来就查不动了。
    /// </summary>
    public async Task EnsureIndexesAsync(CancellationToken ct = default)
    {
        var keys = Builders<AuditDocument>.IndexKeys;
        await _collection.Indexes
            .CreateOneAsync(new CreateIndexModel<AuditDocument>(keys.Descending(d => d.AtUtc),
                new CreateIndexOptions { Name = "at_desc" }), cancellationToken: ct)
            .ConfigureAwait(false);
        await _collection.Indexes
            .CreateOneAsync(new CreateIndexModel<AuditDocument>(keys.Ascending(d => d.TargetUid).Descending(d => d.AtUtc),
                new CreateIndexOptions { Name = "tgt_at" }), cancellationToken: ct)
            .ConfigureAwait(false);
    }

    public async ValueTask WriteAsync(AuditEntry entry, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_operationTimeout);

        // 只有 Insert。用 Replace/Update 会让「同一条记录被改两次」成为可能，
        // 那恰好是审计要防的事。
        await _collection.InsertOneAsync(new AuditDocument
        {
            AtUtc = entry.AtUtc.UtcDateTime,
            OperatorUid = entry.OperatorUid,
            Action = entry.Action,
            TargetUid = entry.TargetUid,
            DeviceId = entry.DeviceId,
            Detail = entry.Detail,
        }, cancellationToken: timeout.Token).ConfigureAwait(false);
    }

    /// <summary>按被操作账号取最近若干条（排查用；不是审计的读接口契约）。</summary>
    public async Task<List<AuditDocument>> RecentForTargetAsync(long targetUid, int limit = 50,
        CancellationToken ct = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        var filter = Builders<AuditDocument>.Filter.Eq(d => d.TargetUid, targetUid);
        return await _collection.Find(filter)
            .SortByDescending(d => d.AtUtc)
            .Limit(limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
