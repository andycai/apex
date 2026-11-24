namespace NexTs.Bench;

/// <summary>
/// 卡牌 + SLG 玩家状态，按「单玩家 100 KB」这个已确认的假设定形状。
///
/// 为什么不是「随便塞 100KB」：写放大 = 每次落库的字节数，而落库的字节数由文档本身决定。
/// 用一个 20 字段的小对象测出来的写放大，比真实 SLG 状态低两个数量级，
/// 那个数字会让人得出「不需要分片」的错误结论。所以这里按真实业务的量级铺：
/// 100 个道具条目、20 队部队、30 个定时器、50 条任务进度。
/// </summary>
public sealed class BenchPlayerState
{
    public long Uid { get; set; }
    public string Nickname { get; set; } = "新玩家";
    public int CityLevel { get; set; } = 1;
    public long Power { get; set; }
    public long Coins { get; set; }
    public int LoginCount { get; set; }

    /// <summary>100 个道具条目：id / 数量 / 过期 / 品质 / 来源，各自带 4 个词条。</summary>
    public List<BenchItem> Items { get; set; } = new();

    /// <summary>20 队部队：每队带兵种配比、坐标、行军时间。</summary>
    public List<BenchTroop> Troops { get; set; } = new();

    /// <summary>30 个业务定时器：建造完成、行军到达、体力恢复、护盾到期。</summary>
    public List<BenchTimer> Timers { get; set; } = new();

    /// <summary>50 条任务进度。同上：不用 <c>Dictionary&lt;int,int&gt;</c>，理由见 <see cref="BenchTroop.Units"/>。</summary>
    public List<BenchQuest> QuestProgress { get; set; } = new();

    /// <summary>已落库的业务幂等账本（与余额同文档，判重 + 生效 + 落库一个原子步）。</summary>
    public Dictionary<string, BenchAppliedOp> AppliedOps { get; set; } = new();

    public const int AppliedOpsWindowMs = 120_000;
    public const int MaxAppliedOps = 1024;
}

public sealed class BenchItem
{
    public int Id { get; set; }
    public long Count { get; set; }
    public long ExpireAt { get; set; }
    public int Quality { get; set; }
    public string Source { get; set; } = "";
    public List<string> Affixes { get; set; } = new();
}

public sealed class BenchTroop
{
    public int TroopId { get; set; }
    public int FromX { get; set; }
    public int FromY { get; set; }
    public int ToX { get; set; }
    public int ToY { get; set; }
    public long ArriveAt { get; set; }
    public long ReturnAt { get; set; }
    public int State { get; set; }
    /// <summary>兵种配比（兵种 id + 数量）。
    ///
    /// 刻意不是 <c>Dictionary&lt;int,int&gt;</c>：BSON 文档的键必须是字符串，
    /// <c>Dictionary&lt;int,T&gt;</c> 在内存仓储（JSON）下能存、换 MongoStateRepository
    /// 就在写盘那一刻抛 <c>BsonSerializationException: key values must serialize as strings</c>。
    /// 这个坑是在跑这份基准时踩到的，真实业务状态里「任务进度」「兵种数量」最容易这么写。
    /// </summary>
    public List<BenchUnit> Units { get; set; } = new();
}

public sealed class BenchUnit
{
    public int Id { get; set; }
    public int Count { get; set; }
}

public sealed class BenchTimer
{
    public string Id { get; set; } = "";
    public long DueAt { get; set; }
    public string Kind { get; set; } = "";
    public string Payload { get; set; } = "";
}

public sealed class BenchQuest
{
    public int Id { get; set; }
    public int Progress { get; set; }
}

public sealed class BenchAppliedOp
{
    public long Result { get; set; }
    public long AtUnixMs { get; set; }
}

// ── Actor 内部消息（不进网络契约）──
public sealed record BenchCitySnapshot;
public sealed record BenchMarchOrder(int TroopId, int TargetX, int TargetY, long ArriveAt, int Seed);
public sealed record BenchMarchSettle(long MarchId);
public sealed record BenchMailPull(int Page);

public sealed record BenchCityDto(long Uid, int CityLevel, long Power, int ItemCount, int TroopCount);
public sealed record BenchMarchDto(long MarchId, long ArriveAt);
public sealed record BenchSettleDto(int LootItems, long Coins, long MailId);
public sealed record BenchMailDto(int MailCount, long LastMailId);
