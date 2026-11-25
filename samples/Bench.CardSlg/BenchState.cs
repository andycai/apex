using NexTs.Persistence;

namespace NexTs.Bench;

/// <summary>
/// 卡牌 + SLG 玩家状态的分区名。
///
/// 划分依据是**变更频率 × 变更粒度**，不是「字段像不像一类东西」：
/// 金币/城建每天改几百次但只有几十字节，背包一天改几次但有一百多 KB，
/// 任务进度几乎不动，定时器每分钟增删几条。
/// 把高频小改动和低频大块放进同一个文档，等于每次改金币都搬一遍背包。
///
/// <para>
/// **部队必须按队分**：第一版把 20 队部队放在一个 army 分区里，实测每次行军要写 8111 B
/// —— 只改一队却搬 20 队。把「一队」当分区之后，改一队只写一队（约 400 B）。
/// 这条是量出来的，不是想出来的：分区粒度必须与变更粒度对齐，否则 ``分片'' 只是换了排版。
/// </para>
/// </summary>
public static class BenchPartitions
{
    public static readonly StatePartition Base = StatePartition.Named("base");
    public static readonly StatePartition Inventory = StatePartition.Named("inventory");
    public static readonly StatePartition Quest = StatePartition.Named("quest");

    /// <summary>定时器单独一个分区：增删频繁、且将来会被持久定时器（Plan 02 #6）接管。</summary>
    public static readonly StatePartition Timers = StatePartition.Named("timers");

    /// <summary>一队部队一个分区。名字拼进 <c>_id</c>，所以只能用 <c>a-z0-9_-</c>。</summary>
    public static StatePartition Troop(int troopId) => StatePartition.Named($"troop_{troopId}");
}

/// <summary>
/// 卡牌 + SLG 玩家状态，按「单玩家 100 KB」这个已确认的假设定形状。
///
/// 为什么不是「随便塞 100KB」：写放大 = 每次落库的字节数，而落库的字节数由文档本身决定。
/// 用一个 20 字段的小对象测出来的写放大，比真实 SLG 状态低两个数量级，
/// 那个数字会让人得出「不需要分片」的错误结论。所以这里按真实业务的量级铺：
/// 100 个道具条目、20 队部队、30 个定时器、50 条任务进度。
///
/// <para>
/// **为什么实现 <see cref="IPartitionedState"/>**：Plan 01 的基准实测出 109 MB/s 的写放大，
/// 而其中绝大多数轮次只改了几十个字节——改金币却要把整份 143KB 搬一遍。
/// 拆成四个分区之后，改金币只写 base（实测 79 字节），背包压根不动。
/// 分区体是**独立类型**而不是「同一类型的不同字段」：落库单位必须真的是两份文档，
/// 否则只是换了排版，一次 ReplaceOne 照样发整份。
/// </para>
/// </summary>
public sealed class BenchPlayerState : IPartitionedState
{
    public BenchBasePart Base { get; set; } = new();
    public BenchInventoryPart Inventory { get; set; } = new();
    public BenchArmyPart Army { get; set; } = new();
    public BenchQuestPart Quest { get; set; } = new();

    // ── 分区视图的直通属性：让业务代码继续写 state.Coins / state.Items，
    //    不必到处写 state.Base.Coins。写操作请同时用 MarkDirty(BenchPartitions.X) 标脏，
    //    否则增量写会退化成整份写（安全方向，只是慢）。
    public long Uid { get => Base.Uid; set => Base.Uid = value; }
    public string Nickname { get => Base.Nickname; set => Base.Nickname = value; }
    public int CityLevel { get => Base.CityLevel; set => Base.CityLevel = value; }
    public long Power { get => Base.Power; set => Base.Power = value; }
    public long Coins { get => Base.Coins; set => Base.Coins = value; }
    public int LoginCount { get => Base.LoginCount; set => Base.LoginCount = value; }
    public Dictionary<string, BenchAppliedOp> AppliedOps => Base.AppliedOps;
    public List<BenchItem> Items => Inventory.Items;
    public List<BenchTroop> Troops => Army.Troops;
    public List<BenchTimer> Timers => Army.Timers;
    public List<BenchQuest> QuestProgress => Quest.QuestProgress;

    private StatePartition[]? _partitions;
    private int _partitionTroopCount = -1;

    /// <summary>
    /// 分区列表 = 固定四个 + 每队部队一个。
    /// 部队数变化时才重建（缓存的是分区对象，不是状态快照）。
    /// </summary>
    public IReadOnlyList<StatePartition> Partitions
    {
        get
        {
            if (_partitions is null || _partitionTroopCount != Army.Troops.Count)
            {
                var list = new StatePartition[4 + Army.Troops.Count];
                list[0] = BenchPartitions.Base;
                list[1] = BenchPartitions.Inventory;
                list[2] = BenchPartitions.Quest;
                list[3] = BenchPartitions.Timers;
                for (int i = 0; i < Army.Troops.Count; i++)
                    list[4 + i] = BenchPartitions.Troop(Army.Troops[i].TroopId);
                _partitions = list;
                _partitionTroopCount = Army.Troops.Count;
            }
            return _partitions;
        }
    }

    public object BodyOf(StatePartition partition)
    {
        if (partition == BenchPartitions.Base) return Base;
        if (partition == BenchPartitions.Inventory) return Inventory;
        if (partition == BenchPartitions.Quest) return Quest;
        if (partition == BenchPartitions.Timers) return new BenchTimersPart { Timers = Army.Timers };
        if (TryTroopIndex(partition, out int index)) return Army.Troops[index];
        throw new ArgumentOutOfRangeException(nameof(partition), $"未知分区：{partition}");
    }

    public void MergeBody(StatePartition partition, object body)
    {
        if (partition == BenchPartitions.Base) { Base = (BenchBasePart)body; return; }
        if (partition == BenchPartitions.Inventory) { Inventory = (BenchInventoryPart)body; return; }
        if (partition == BenchPartitions.Quest) { Quest = (BenchQuestPart)body; return; }
        if (partition == BenchPartitions.Timers)
        {
            Army.Timers = ((BenchTimersPart)body).Timers;
            return;
        }
        if (TryTroopIndex(partition, out int index))
        {
            Army.Troops[index] = (BenchTroop)body;
            return;
        }
        throw new ArgumentOutOfRangeException(nameof(partition), $"未知分区：{partition}");
    }

    public Type BodyTypeOf(StatePartition partition)
    {
        if (partition == BenchPartitions.Base) return typeof(BenchBasePart);
        if (partition == BenchPartitions.Inventory) return typeof(BenchInventoryPart);
        if (partition == BenchPartitions.Quest) return typeof(BenchQuestPart);
        if (partition == BenchPartitions.Timers) return typeof(BenchTimersPart);
        // 只看名字，不看花名册：形状校验会在加载之前跑，
        // 那时候 Army.Troops 还是空的，依赖它就会把「好数据」判成坏分区。
        if (TryTroopId(partition, out _)) return typeof(BenchTroop);
        throw new ArgumentOutOfRangeException(nameof(partition), $"未知分区：{partition}");
    }

    /// <summary>把 <c>troop_{id}</c> 里的 id 解出来。</summary>
    private static bool TryTroopId(StatePartition partition, out int troopId)
    {
        string name = partition.Name;
        if (!name.StartsWith("troop_", StringComparison.Ordinal)) { troopId = -1; return false; }
        return int.TryParse(name.AsSpan(6), out troopId);
    }

    /// <summary>
    /// 把 <c>troop_{id}</c> 解回数组下标；花名册里没有就地补一条。
    ///
    /// <para>
    /// **为什么必须补而不是报错**：部队花名册本身不是一个分区（它只是「有哪些队」的索引），
    /// 所以从库里读回来的时候它是空的，而各个 <c>troop_*</c> 文档是齐全的。
    /// 早先的版本在这里抛「未知分区」，后果是这类状态**一旦写出就再也读不回来** ——
    /// 而这个错误只在「实例被淘汰后重新激活」时才出现，正常跑一整晚都不会碰到。
    /// 现在补一条：队存在与否由它的分区文档决定，不由花名册决定。
    /// </para>
    /// </summary>
    private bool TryTroopIndex(StatePartition partition, out int index)
    {
        if (!TryTroopId(partition, out int troopId)) { index = -1; return false; }
        for (int i = 0; i < Army.Troops.Count; i++)
        {
            if (Army.Troops[i].TroopId == troopId) { index = i; return true; }
        }

        Army.Troops.Add(new BenchTroop { TroopId = troopId });
        index = Army.Troops.Count - 1;
        return true;
    }

    public const int AppliedOpsWindowMs = 120_000;
    public const int MaxAppliedOps = 1024;
}

/// <summary>base 分区：高频小改动。实测约 200 字节，改金币只写这一份。</summary>
public sealed class BenchBasePart
{
    public long Uid { get; set; }
    public string Nickname { get; set; } = "新玩家";
    public int CityLevel { get; set; } = 1;
    public long Power { get; set; }
    public long Coins { get; set; }
    public int LoginCount { get; set; }

    /// <summary>已落库的业务幂等账本（与余额同分区，判重 + 生效 + 落库一个原子步）。</summary>
    public Dictionary<string, BenchAppliedOp> AppliedOps { get; set; } = new();
}

/// <summary>inventory 分区：低频但最大。100+ 条目，占总字节数的绝大部分。</summary>
public sealed class BenchInventoryPart
{
    /// <summary>100 个道具条目：id / 数量 / 过期 / 品质 / 来源，各自带 4 个词条。</summary>
    public List<BenchItem> Items { get; set; } = new();
}

/// <summary>army 分区：部队列表（分区粒度见 <see cref="BenchPartitions.Troop"/>）+ 业务定时器。</summary>
public sealed class BenchArmyPart
{
    /// <summary>20 队部队：每队带兵种配比、坐标、行军时间。</summary>
    public List<BenchTroop> Troops { get; set; } = new();

    /// <summary>30 个业务定时器：建造完成、行军到达、体力恢复、护盾到期。</summary>
    public List<BenchTimer> Timers { get; set; } = new();
}

/// <summary>定时器分区体。定时器列表与部队列表分开落库：增删定时器不该搬部队。</summary>
public sealed class BenchTimersPart
{
    public List<BenchTimer> Timers { get; set; } = new();
}

/// <summary>quest 分区：几乎不动。</summary>
public sealed class BenchQuestPart
{
    /// <summary>50 条任务进度。同上：不用 <c>Dictionary&lt;int,int&gt;</c>，理由见 <see cref="BenchTroop.Units"/>。</summary>
    public List<BenchQuest> QuestProgress { get; set; } = new();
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
    ///
    /// 现在这类错误由 <c>MongoPartitionedStateRepository</c> 的构造期自检提前拦住。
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
