using System;
using System.Globalization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using NextBattle;

namespace NexTs.Persistence.Mongo;

/// <summary>
/// 战斗录像落 Mongo。
///
/// <para>
/// 放在持久化工程而不是战斗内核里：内核必须能在 Unity 侧编译，不能带驱动。
/// 为这一个文件另开一个工程也不划算，所以和别的适配器放在一起——
/// 代价是本工程多一个 <c>NextBattle.Core</c> 引用，收益是「录像只有一个实现」。
/// </para>
/// <para>
/// 三个刻意的选择：
/// </para>
/// <list type="number">
/// <item><c>_id</c> 就是 battleId，用 <c>ReplaceOne{IsUpsert}</c> 而不是「先删后插」——
///       先删后插中途崩会永久丢一条，而覆盖写让「重放同一份上报」变成无操作。</item>
/// <item>种子与摘要存 16 进制字符串。MongoDB 没有无符号 64 位整型，
///       <c>ulong</c> 超过 <c>long.MaxValue</c> 时驱动直接抛——而那正好是一半的种子。</item>
/// <item>TTL 索引按 <c>at</c> 过期。录像的价值随时间下降，而集合不设上限就会一直涨。</item>
/// </list>
/// </summary>
public sealed class MongoBattleRecordingSink : IBattleRecordingSink
{
    public const string DefaultCollectionName = "battle_recordings";
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(30);

    private readonly IMongoCollection<BattleRecordingDocument> _collection;

    public MongoBattleRecordingSink(IMongoDatabase database, string collectionName = DefaultCollectionName)
    {
        ArgumentNullException.ThrowIfNull(database);
        _collection = database.GetCollection<BattleRecordingDocument>(collectionName);
    }

    public static MongoBattleRecordingSink Create(MongoOptions options, string collectionName = DefaultCollectionName)
    {
        ArgumentNullException.ThrowIfNull(options);

        var settings = MongoClientSettings.FromConnectionString(options.ConnectionString);
        settings.ConnectTimeout = options.OperationTimeout;
        settings.ServerSelectionTimeout = options.OperationTimeout;
        settings.SocketTimeout = options.OperationTimeout;
        options.ApplyPool(settings);

        var database = new MongoClient(settings).GetDatabase(options.Database);
        return new MongoBattleRecordingSink(database, collectionName);
    }

    /// <summary>
    /// 建 TTL 索引。必须在写第一条之前建：不建的话每条录像都永久留着，
    /// 而「永久」这个决定通常是某次磁盘告警时才被发现的。
    /// </summary>
    public void EnsureIndexes(TimeSpan? retention = null)
    {
        var expire = retention ?? DefaultRetention;
        if (expire <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retention), expire, "保留期必须为正");

        _collection.Indexes.CreateOne(new CreateIndexModel<BattleRecordingDocument>(
            Builders<BattleRecordingDocument>.IndexKeys.Descending(d => d.RecordedAtUtc),
            new CreateIndexOptions { ExpireAfter = expire, Name = "at_ttl" }));
    }

    public void Record(BattleRecording recording)
    {
        ArgumentNullException.ThrowIfNull(recording);

        var doc = new BattleRecordingDocument
        {
            Id = recording.BattleId,
            Uid = recording.Uid,
            Seed = recording.Seed.ToString("x16", CultureInfo.InvariantCulture),
            RuleVersion = recording.RuleVersion,
            Setup = recording.Setup,
            Commands = recording.Commands,
            ResultHash = recording.ResultHash.ToString("x16", CultureInfo.InvariantCulture),
            Ticks = recording.Ticks,
            Actions = recording.Actions,
            WinnerSide = recording.WinnerSide,
            Matched = recording.Matched,
            RecordedAtUtc = recording.RecordedAtUtc.UtcDateTime,
        };

        _collection.ReplaceOne(
            Builders<BattleRecordingDocument>.Filter.Eq(d => d.Id, recording.BattleId),
            doc,
            new ReplaceOptions { IsUpsert = true });
    }

    public BattleRecording? Find(long battleId)
    {
        var doc = _collection
            .Find(Builders<BattleRecordingDocument>.Filter.Eq(d => d.Id, battleId))
            .FirstOrDefault();

        if (doc is null) return null;

        return new BattleRecording(
            doc.Id,
            doc.Uid,
            ulong.Parse(doc.Seed, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            doc.RuleVersion,
            doc.Setup,
            doc.Commands,
            ulong.Parse(doc.ResultHash, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            doc.Ticks,
            doc.Actions,
            doc.WinnerSide,
            doc.Matched,
            new DateTimeOffset(DateTime.SpecifyKind(doc.RecordedAtUtc, DateTimeKind.Utc)));
    }
}

/// <summary>录像文档。字段名压到最短：一个集合几十万条时，省下的就是磁盘。</summary>
public sealed class BattleRecordingDocument
{
    [BsonId]
    public long Id { get; set; }

    [BsonElement("uid")]
    public long Uid { get; set; }

    [BsonElement("seed")]
    public string Seed { get; set; } = string.Empty;

    [BsonElement("rv")]
    public int RuleVersion { get; set; }

    [BsonElement("setup")]
    public byte[] Setup { get; set; } = Array.Empty<byte>();

    [BsonElement("cmds")]
    public byte[] Commands { get; set; } = Array.Empty<byte>();

    [BsonElement("hash")]
    public string ResultHash { get; set; } = string.Empty;

    [BsonElement("ticks")]
    public int Ticks { get; set; }

    [BsonElement("acts")]
    public int Actions { get; set; }

    [BsonElement("win")]
    public int WinnerSide { get; set; }

    [BsonElement("ok")]
    public bool Matched { get; set; }

    [BsonElement("at")]
    public DateTime RecordedAtUtc { get; set; }
}
