using System.Collections.Concurrent;
using NexTs.Time;

namespace NexTs.Sessions;

/// <summary>
/// uid -> 当前连接。重连时 Bind 覆盖旧连接；旧连接断开调 Unbind 时比对引用，
/// 避免「旧连接晚到的断开事件」把刚重连的新连接踢掉。
/// Actor 状态不随连接销毁，所以重连后业务状态天然还在。
/// </summary>
public sealed class PlayerSessionRegistry
{
    /// <summary>会话票超过这个数量才顺手清一次过期项，避免每次登录都 O(n) 扫。</summary>
    private const int SweepWatermark = 4096;

    private readonly ConcurrentDictionary<long, Session> _byUid = new();
    private readonly ConcurrentDictionary<long, SessionTicket> _tickets = new();
    private readonly IClock _clock;
    private long _nextTicketId;
    private int _writes;

    public PlayerSessionRegistry(IClock? clock = null) => _clock = clock ?? SystemClock.Instance;

    /// <summary>某一代会话票：<see cref="Id"/> 是账号级的「第几次登录」，不是连接 id。</summary>
    private readonly record struct SessionTicket(long Id, DateTimeOffset ExpiresAt);

    /// <summary>
    /// 换一代会话 id 并返回它。新登录（登录票）走这里，之前签出去的会话票当场失效——
    /// 这就是「不额外维护撤销表」的那一半：撤销 = 换一代，一个整数足够。
    /// </summary>
    public long BeginSession(long uid, DateTimeOffset expiresAt)
    {
        if (uid == 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 不能为 0");
        long id = Interlocked.Increment(ref _nextTicketId);
        _tickets[uid] = new SessionTicket(id, expiresAt);
        SweepIfCrowded(_clock.UtcNow);
        return id;
    }

    /// <summary>
    /// 会话票续期校验：只认「这个账号当前那一代」，过期即失效。
    ///
    /// 注意这里<b>不</b>拿连接 id 比对：断线重连拿到的是新连接，拿连接 id 比就等于
    /// 要求「用已经断掉的那条连接来证明自己」——会话票正好在最需要它的时候失效。
    /// </summary>
    public bool IsCurrentSession(long uid, long sessionId, DateTimeOffset now)
    {
        if (uid == 0 || sessionId == 0) return false;
        if (!_tickets.TryGetValue(uid, out var ticket)) return false;
        if (ticket.ExpiresAt <= now)
        {
            _tickets.TryRemove(new KeyValuePair<long, SessionTicket>(uid, ticket));
            return false;
        }

        return ticket.Id == sessionId;
    }

    /// <summary>还活着的会话票代数（不随连接断开变化：重连要用它）。</summary>
    public int TicketCount => _tickets.Count;

    public void Bind(long uid, Session session)
    {
        session.State["uid"] = uid;
        _byUid.AddOrUpdate(uid, session, (_, _) => session);
    }

    public bool TryGet(long uid, out Session? session) => _byUid.TryGetValue(uid, out session);

    public void Unbind(long uid, Session session)
    {
        if (_byUid.TryGetValue(uid, out var current) && ReferenceEquals(current, session))
            _byUid.TryRemove(new KeyValuePair<long, Session>(uid, session));
    }

    public int Count => _byUid.Count;

    public IEnumerable<long> Uids => _byUid.Keys;

    /// <summary>
    /// 过期条目不主动清就会随「登录过的账号数」一直涨。登录不是高频操作，
    /// 每 256 次顺手清一次，代价摊薄到看不出来。
    /// </summary>
    private void SweepIfCrowded(DateTimeOffset now)
    {
        if (Interlocked.Increment(ref _writes) % 256 != 0) return;
        if (_tickets.Count <= SweepWatermark) return;

        foreach (var pair in _tickets)
        {
            if (pair.Value.ExpiresAt <= now)
                _tickets.TryRemove(pair);
        }
    }
}
