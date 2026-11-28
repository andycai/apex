using Apex.Persistence;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Apex.Persistence.Mongo;

/// <summary>
/// Mongo 的表结构版本记录。
///
/// <para>
/// Mongo 没有 DDL，但**一样需要版本**：索引变更、字段改名、回填脚本、
/// <c>$jsonSchema</c> 校验器，都是会与旧代码并存的变更。
/// 没有版本记录时它们的失败方式是最难查的一种——新代码读到旧字段的默认值，
/// 把它当成真实数据继续算下去。
/// </para>
/// <para>
/// 锁用"带过期时间的锁文档"而不是 Mongo 的分布式锁服务：
/// 进程被 kill -9 时锁文档会留下，过期时间让它自动失效。
/// 代价是同一瞬间可能有两个节点都认为锁是自己的（时钟偏移），
/// 所以每一步仍然要求幂等——与 MySQL 那边同一条纪律。
/// </para>
/// </summary>
public sealed class MongoSchemaVersionStore : ISchemaVersionStore, IAsyncDisposable
{
    private const string VersionId = "version";
    private const string LockId = "lock";

    private readonly IMongoCollection<BsonDocument> _collection;
    private bool _lockHeld;

    public MongoSchemaVersionStore(MongoOptions options, string? collectionName = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var client = new MongoClient(options.ConnectionString);
        var database = client.GetDatabase(options.Database);
        _collection = database.GetCollection<BsonDocument>(
            collectionName ?? $"{options.CollectionPrefix}_schema");
    }

    public async Task<int> ReadAsync(CancellationToken ct)
    {
        var doc = await _collection
            .Find(Builders<BsonDocument>.Filter.Eq("_id", VersionId))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return doc is null || !doc.TryGetValue("version", out var v) || !v.IsInt32 ? 0 : v.AsInt32;
    }

    public async Task RecordAsync(int version, CancellationToken ct)
    {
        // $max 天然单调：并发节点把版本往回写的企图会变成无效操作，而不是覆盖。
        var update = Builders<BsonDocument>.Update.Max("version", version).Set("updatedAt", DateTime.UtcNow);
        await _collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", VersionId),
            update,
            new UpdateOptions { IsUpsert = true },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 把版本改小（回滚专用）。用 <c>$min</c> 而不是 <c>$set</c>：
    /// 它天然只能往下走，所以并发节点用同一个入口也抬不高版本。
    /// </summary>
    public async Task RewindAsync(int version, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        var update = Builders<BsonDocument>.Update
            .Min("version", version)
            .Set("updatedAt", DateTime.UtcNow);
        await _collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", VersionId),
            update,
            cancellationToken: ct).ConfigureAwait(false);
    }

    public async Task<bool> TryLockAsync(TimeSpan ttl, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ttl;
        // 第一枪：抢一个不存在的锁文档。重复键异常就是"别人先到了"。
        try
        {
            await _collection.InsertOneAsync(new BsonDocument
            {
                ["_id"] = LockId,
                ["expiresAt"] = deadline,
                ["owner"] = Environment.MachineName,
            }, cancellationToken: ct).ConfigureAwait(false);
            _lockHeld = true;
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // 第二枪：接管一个已经过期的锁。过滤器里带条件，所以只有一个节点能接管成功。
            var filter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("_id", LockId),
                Builders<BsonDocument>.Filter.Lt("expiresAt", DateTime.UtcNow));
            var update = Builders<BsonDocument>.Update
                .Set("expiresAt", deadline)
                .Set("owner", Environment.MachineName);
            var result = await _collection.UpdateOneAsync(filter, update, cancellationToken: ct).ConfigureAwait(false);
            _lockHeld = result.ModifiedCount == 1;
            return _lockHeld;
        }
    }

    public async Task UnlockAsync(CancellationToken ct)
    {
        if (!_lockHeld)
            return;
        _lockHeld = false;
        try
        {
            await _collection.DeleteOneAsync(
                Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("_id", LockId),
                    Builders<BsonDocument>.Filter.Eq("owner", Environment.MachineName)),
                ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 删不掉就等它过期：迁移已经完成了，这里失败不该把启动一起拖死。
        }
    }

    public ValueTask DisposeAsync() => new(UnlockAsync(CancellationToken.None));
}
