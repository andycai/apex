using NexTs.Persistence;

namespace NexTs.Demo;

/// <summary>
/// 分区状态的「自足」契约：从库里读回来的时候，状态必须能只靠分区文档重建。
///
/// <para>
/// <b>为什么这条契约值得单独断言</b>：卡牌+SLG 基准里的 <c>BenchPlayerState</c> 用
/// <c>troop_{id}</c> 作为动态分区，而「有哪些队」这份花名册本身不是分区。
/// 第一版把 <c>troop_1</c> 的合并写成「在花名册里找到这一队，否则抛未知分区」——
/// 于是这类状态<b>一旦写出就再也读不回来</b>：库里 <c>troop_1..troop_20</c> 齐全，
/// 而新构造的状态花名册是空的，第一份 troop 文档合并就抛
/// <c>ArgumentOutOfRangeException: 未知分区：troop_1</c>。
/// </para>
///
/// <para>
/// 这个错误只在「Actor 实例被淘汰后重新激活」时才出现：正常跑一整晚都不会碰到，
/// 而线上第一次见到它的时候，玩家进度已经在库里、读不出来。
/// 所以这里用一个<b>和基准同形状</b>的状态把规则钉住：
/// 动态分区的存在性由分区文档决定，不由任何「索引字段」决定；合并顺序任意。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private static void PartitionContractAsync()
    {
        var saved = new RosterState();
        saved.Nickname = "roster";
        saved.Roster.Clear();                 // 花名册刻意留空：它不落库
        for (int id = 1; id <= 3; id++)
        {
            saved.Roster.Add(new RosterSlot { SlotId = id });
            var body = (RosterBody)saved.BodyOf(RosterPartitions.Slot(id));
            body.Amount = id * 100;
        }

        // ① 形状校验不得依赖花名册：它跑在加载之前，那时花名册一定是空的。
        bool shapeOk = true;
        try { _ = saved.BodyTypeOf(RosterPartitions.Slot(99)); }
        catch (ArgumentOutOfRangeException) { shapeOk = false; }
        Check("[84] 没加载过的状态也能报出动态分区的类型（形状校验不依赖花名册）", shapeOk);
        Check("[84] 分区类型就是分区体的类型", saved.BodyTypeOf(RosterPartitions.Slot(1)) == typeof(RosterBody));

        // ② 按「倒序」装回去：顺序无关是这条契约的核心，
        //    正序能过而倒序不能过的实现，在驱动/集合迭代顺序变化时就会炸。
        var restored = new RosterState();
        Check("[84] 刚构造的状态里没有花名册条目（复现事故现场）", restored.Roster.Count == 0);

        var partitions = saved.Partitions;
        for (int i = partitions.Count - 1; i >= 0; i--)
            restored.MergeBody(partitions[i], saved.BodyOf(partitions[i]));

        Check("[84] 倒序装回后花名册被分区文档重建", restored.Roster.Count == 3);
        // ③ 顺序必须与加载顺序无关：库返回分区的次序是任意的，
        //    如果花名册按到达顺序长出来，同一份数据两次加载会得到两种顺序，
        //    状态的 BSON 字节就跟着变——比较哈希、比对快照、看 diff 全部失效。
        Check("[84] 花名册按 id 升序，与加载顺序无关",
            restored.Roster[0].SlotId == 1 && restored.Roster[1].SlotId == 2 && restored.Roster[2].SlotId == 3);
        Check("[84] 装回后 Nickname 正确", restored.Nickname == "roster");
        Check("[84] 装回后每个分区的金额与存之前一致",
            ((RosterBody)restored.BodyOf(RosterPartitions.Slot(2))).Amount == 200);
        Check("[84] 装回后分区集合与存之前一致", SamePartitions(saved.Partitions, restored.Partitions));

        // ③ 空花名册 + 只有一份 troop 文档，也必须能装回去。
        //    这一条针对「队伍被解散过、只剩一份残留文档」的真实情形。
        var onlyOne = new RosterState();
        onlyOne.MergeBody(RosterPartitions.Slot(7), new RosterBody { Amount = 7 });
        Check("[84] 只有一份动态分区文档时也能装回（不需要别的分区先到）",
            onlyOne.Roster.Count == 1 && onlyOne.Roster[0].SlotId == 7);
        Check("[84] 装回后该分区可读", ((RosterBody)onlyOne.BodyOf(RosterPartitions.Slot(7))).Amount == 7);
    }

    private static bool SamePartitions(IReadOnlyList<StatePartition> left, IReadOnlyList<StatePartition> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (left[i] != right[i]) return false;
        return true;
    }

    private static class RosterPartitions
    {
        public static readonly StatePartition Base = StatePartition.Named("base");
        public static StatePartition Slot(int slotId) => StatePartition.Named($"slot_{slotId}");
    }

    private sealed class RosterBody
    {
        public int Amount { get; set; }
    }

    private sealed class RosterSlot
    {
        public int SlotId { get; set; }
    }

    /// <summary>
    /// 与 <c>samples/Bench.CardSlg/BenchPlayerState</c> 同形状：固定分区 + 每个槽位一个动态分区，
    /// 而「有哪些槽位」这份花名册<b>不是分区</b>。这正是会在加载时炸的那类形状。
    /// </summary>
    private sealed class RosterState : IPartitionedState
    {
        public string Nickname { get; set; } = string.Empty;

        public List<RosterSlot> Roster { get; } = new();

        public IReadOnlyList<StatePartition> Partitions
        {
            get
            {
                var list = new StatePartition[Roster.Count + 1];
                list[0] = RosterPartitions.Base;
                for (int i = 0; i < Roster.Count; i++)
                    list[i + 1] = RosterPartitions.Slot(Roster[i].SlotId);
                return list;
            }
        }

        public object BodyOf(StatePartition partition)
        {
            if (partition == RosterPartitions.Base) return Nickname;
            return _bodies[IndexOf(partition)];
        }

        public void MergeBody(StatePartition partition, object body)
        {
            if (partition == RosterPartitions.Base) { Nickname = (string)body; return; }
            _bodies[IndexOf(partition)] = (RosterBody)body;
        }

        /// <summary>只看名字，不看花名册——形状校验跑在加载之前。</summary>
        public Type BodyTypeOf(StatePartition partition)
            => partition == RosterPartitions.Base ? typeof(string) : typeof(RosterBody);

        private readonly List<RosterBody> _bodies = new();

        /// <summary>
        /// 槽位存在与否由<b>分区文档</b>决定：花名册里没有就<b>按 id 升序</b>插一条。
        /// 不允许「找不到就抛」——那会让写出去的状态永远读不回来；
        /// 也不允许「追加到末尾」——那会让分区顺序跟着库的返回顺序漂。
        /// </summary>
        private int IndexOf(StatePartition partition)
        {
            string name = partition.Name;
            int slotId = int.Parse(name.AsSpan("slot_".Length), System.Globalization.CultureInfo.InvariantCulture);
            int at = 0;
            while (at < Roster.Count && Roster[at].SlotId < slotId) at++;
            if (at < Roster.Count && Roster[at].SlotId == slotId)
            {
                while (_bodies.Count <= at) _bodies.Add(new RosterBody());
                return at;
            }

            Roster.Insert(at, new RosterSlot { SlotId = slotId });
            _bodies.Insert(at, new RosterBody());
            return at;
        }
    }
}
