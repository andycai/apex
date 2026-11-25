using System.Collections.Concurrent;
using NexTs.Sessions;

namespace NexTs.Push;

/// <summary>
/// 进程内订阅表：组 -> 在线连接，连接 -> 所在组。两个方向都要，因为
/// 广播只查正方向，断连时必须靠反方向一次性摘干净。
///
/// <para>
/// <b>表里存的是连接，不是 uid。</b> 这是本类型最容易做错的一处：
/// 存 uid 意味着「公会的 200 个成员都在表里」，广播时逐个查在线表，
/// 30 人在线要做 200 次查找、其中 170 次注定落空；而且成员表会变成
/// 业务花名册的第二份副本（离线成员永远不清），两份数据迟早不一致。
/// 存连接则表的大小恒等于在线人数，断连即摘除，不存在悬空项。
/// 花名册归业务层（状态里），这里只回答「现在谁能收到」。
/// </para>
/// <para>
/// 读路径（<see cref="Members"/>）不加锁：广播是高频操作，加锁会让 200 人联盟的
/// 广播串行化。写路径（加入/退出）低频（登录、进公会、断连），用
/// <see cref="ConcurrentDictionary{TKey,TValue}"/> 的原子操作就够。
/// </para>
/// </summary>
public sealed class PushGroups
{
    private readonly ConcurrentDictionary<PushChannel, ConcurrentDictionary<Session, byte>> _members;

    private readonly ConcurrentDictionary<Session, ConcurrentDictionary<PushChannel, byte>> _bySession;

    public PushGroups()
    {
        _members = new ConcurrentDictionary<PushChannel, ConcurrentDictionary<Session, byte>>();
        // Session 没重写 Equals/GetHashCode，但显式指定引用相等，避免以后有人加了
        // 值语义的相等判断就把「两条不同连接」并成一个订阅者。
        _bySession = new ConcurrentDictionary<Session, ConcurrentDictionary<PushChannel, byte>>(
            ReferenceEqualityComparer.Instance);
    }

    /// <summary>组的个数。空组会被顺手清掉，所以这个数不会随「历史上发过多少消息」增长。</summary>
    public int ChannelCount => _members.Count;

    /// <summary>加入。已在该组时返回 <c>false</c>（重复加入是幂等的，不是错误）。</summary>
    public bool Join(PushChannel channel, Session session)
    {
        if (session is null) throw new ArgumentNullException(nameof(session));

        var members = _members.GetOrAdd(channel, static _ => new ConcurrentDictionary<Session, byte>());
        if (!members.TryAdd(session, 0)) return false;
        _bySession.GetOrAdd(session, static _ => new ConcurrentDictionary<PushChannel, byte>())
            .TryAdd(channel, 0);
        return true;
    }

    /// <summary>退出。不在该组时返回 <c>false</c>。</summary>
    public bool Leave(PushChannel channel, Session session)
    {
        if (session is null) throw new ArgumentNullException(nameof(session));

        if (!_members.TryGetValue(channel, out var members) || !members.TryRemove(session, out _))
            return false;
        if (_bySession.TryGetValue(session, out var mine)) mine.TryRemove(channel, out _);
        PruneIfEmpty(channel, members);
        return true;
    }

    /// <summary>
    /// 摘掉一条连接的所有订阅，返回摘掉了几个组。
    /// 断连路径必须调它：漏掉的话表里留下一条永远收不到也永远不清的连接，
    /// 内存涨到上限触发踢人时还会被重复统计。
    /// </summary>
    public int RemoveAll(Session session)
    {
        if (session is null) throw new ArgumentNullException(nameof(session));
        if (!_bySession.TryRemove(session, out var mine)) return 0;

        int removed = 0;
        foreach (var channel in mine.Keys)
        {
            if (!_members.TryGetValue(channel, out var members)) continue;
            if (members.TryRemove(session, out _)) removed++;
            PruneIfEmpty(channel, members);
        }

        return removed;
    }

    /// <summary>组的当前快照。<c>Session[]</c> 而不是活视图：广播过程中有人增减订阅不该改变本次的收件人。</summary>
    public Session[] Members(PushChannel channel)
        => _members.TryGetValue(channel, out var members) && !members.IsEmpty
            ? members.Keys.ToArray()
            : Array.Empty<Session>();

    public int Count(PushChannel channel)
        => _members.TryGetValue(channel, out var members) ? members.Count : 0;

    /// <summary>这条连接当前在几个组里。</summary>
    public int SubscriptionCount(Session session)
        => _bySession.TryGetValue(session, out var mine) ? mine.Count : 0;

    /// <summary>
    /// 组空了就从表里删掉。不删的后果是「历史上打过的每一场战役」都留一个空字典，
    /// 而 zone / channel 两类组的名字是按内容生成的，无限增长。
    /// </summary>
    private void PruneIfEmpty(PushChannel channel, ConcurrentDictionary<Session, byte> members)
    {
        if (members.IsEmpty)
            _members.TryRemove(new KeyValuePair<PushChannel, ConcurrentDictionary<Session, byte>>(channel, members));
    }
}
