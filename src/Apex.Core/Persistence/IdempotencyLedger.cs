namespace Apex.Persistence;

/// <summary>
/// 「这些请求已经落库了」的账本。它和状态存在同一个文档里，因此天然是原子的：
/// 状态写成功则账本一定在，重启后照样在；写失败则两者都不在，重放会真的重放。
/// <para>
/// 为什么要有它：<c>RequestDeduplicator</c> 只在内存里（窗口 2min）。崩溃重启后幂等表清空，
/// 「请求已执行、响应丢了」的重发会被当成第一次再执行一遍——多节点网格下这就是跨节点双扣。
/// </para>
/// <para>
/// 账本自己不做网络、不做锁：它由 Actor 的单线程主循环推进，随状态一起被序列化。
/// </para>
/// </summary>
public sealed class IdempotencyLedger
{
    /// <summary>一条已应用记录。时间戳用于按窗口淘汰，键是业务给的幂等键。</summary>
    public sealed class Entry
    {
        public long Key { get; set; }

        public DateTime AtUtc { get; set; }
    }

    /// <summary>默认容量。窗口内超过这个条数时，淘汰最旧的——容量是兜底，不是主判据。</summary>
    public const int DefaultCapacity = 128;

    /// <summary>默认保留窗口，与 <c>ServerOptions.RequestDeduplicationWindow</c> 的 2min 对齐。</summary>
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(2);

    /// <summary>序列化进状态文档的那份数据。顺序按写入先后，淘汰从头部开始。</summary>
    public List<Entry> Entries { get; set; } = new();

    public int Capacity { get; set; } = DefaultCapacity;

    /// <summary>是否已应用过 <paramref name="key"/>（只看窗口内）。</summary>
    public bool Contains(long key, DateTime nowUtc, TimeSpan? window = null)
    {
        var span = window ?? DefaultWindow;
        for (int i = Entries.Count - 1; i >= 0; i--)
        {
            var e = Entries[i];
            if (e.Key != key) continue;
            return nowUtc - e.AtUtc <= span;
        }
        return false;
    }

    /// <summary>
    /// 记一笔。同一个键重复记录只更新时间，不新增行：否则一次客户端重试风暴就能把
    /// 账本撑到容量上限，把真正的历史记录挤出去。
    /// </summary>
    public void Record(long key, DateTime nowUtc, TimeSpan? window = null)
    {
        var span = window ?? DefaultWindow;
        for (int i = 0; i < Entries.Count; i++)
        {
            if (Entries[i].Key != key) continue;
            Entries[i].AtUtc = nowUtc;
            Prune(nowUtc, span);
            return;
        }

        Entries.Add(new Entry { Key = key, AtUtc = nowUtc });
        Prune(nowUtc, span);
    }

    /// <summary>淘汰窗口外的记录，再按容量从最旧开始砍。</summary>
    public void Prune(DateTime nowUtc, TimeSpan? window = null)
    {
        var span = window ?? DefaultWindow;
        Entries.RemoveAll(e => nowUtc - e.AtUtc > span);

        int capacity = Capacity > 0 ? Capacity : DefaultCapacity;
        if (Entries.Count > capacity)
            Entries.RemoveRange(0, Entries.Count - capacity);
    }

    public int Count => Entries.Count;
}

/// <summary>
/// 状态想参与幂等记账就实现它。放成接口而不是「框架自己找地方存」：
/// 账本必须与状态在同一个文档里才能真正原子，而那只有状态自己携带才做得到。
/// </summary>
public interface IIdempotentState
{
    IdempotencyLedger Ledger { get; }
}
