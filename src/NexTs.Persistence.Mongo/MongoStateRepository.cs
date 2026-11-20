using System;
using System.Threading;
using System.Threading.Tasks;
using NexTs.Persistence;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace NexTs.Persistence.Mongo;

public sealed class MongoOptions
{
    public string ConnectionString { get; init; } = "mongodb://localhost:27017";
    public string Database { get; init; } = "nexts";
    public string CollectionPrefix { get; init; } = "actor_state";
}

/// <summary>
/// 包装一层文档壳，_id / updatedAt 与领域状态分开。
/// 别把 Actor 状态直接当文档顶层：以后加版本号、分片键、软删标记都要改结构。
/// </summary>
public sealed class StateDocument<TState> where TState : class, new()
{
    [BsonId]
    public string Id { get; set; } = "";

    [BsonElement("state")]
    public TState State { get; set; } = new();

    [BsonElement("updatedAt")]
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class MongoStateRepository<TState> : IStateRepository<TState>
    where TState : class, new()
{
    private readonly IMongoCollection<StateDocument<TState>> _collection;

    public IMongoCollection<StateDocument<TState>> Collection => _collection;

    public MongoStateRepository(IMongoDatabase database, string? collectionName = null)
    {
        var name = collectionName ?? $"actor_state_{typeof(TState).Name.ToLowerInvariant()}";
        _collection = database.GetCollection<StateDocument<TState>>(name);
    }

    public static MongoStateRepository<TState> Create(MongoOptions options)
    {
        var client = new MongoClient(options.ConnectionString);
        var database = client.GetDatabase(options.Database);
        var name = $"{options.CollectionPrefix}_{typeof(TState).Name.ToLowerInvariant()}";
        return new MongoStateRepository<TState>(database, name);
    }

    /// <summary>可选：给运维查询/冷数据归档加个时间索引（不做 TTL，避免误删活跃玩家）。</summary>
    public Task EnsureIndexesAsync(CancellationToken ct = default)
        => _collection.Indexes.CreateOneAsync(
            new CreateIndexModel<StateDocument<TState>>(
                Builders<StateDocument<TState>>.IndexKeys.Ascending(d => d.UpdatedAtUtc)),
            cancellationToken: ct);

    public async Task<TState?> LoadAsync(string id, CancellationToken ct)
    {
        using var cursor = await _collection
            .FindAsync(d => d.Id == id, cancellationToken: ct)
            .ConfigureAwait(false);
        var doc = await cursor.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return doc?.State;
    }

    public Task SaveAsync(string id, TState state, CancellationToken ct)
        => _collection.ReplaceOneAsync(
            d => d.Id == id,
            new StateDocument<TState>
            {
                Id = id,
                State = state,
                UpdatedAtUtc = DateTime.UtcNow,
            },
            new ReplaceOptions { IsUpsert = true },
            ct);

    public Task DeleteAsync(string id, CancellationToken ct)
        => _collection.DeleteOneAsync(d => d.Id == id, ct);
}
