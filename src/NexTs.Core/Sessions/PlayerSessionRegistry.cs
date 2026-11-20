using System.Collections.Concurrent;
using System.Collections.Generic;

namespace NexTs.Sessions;

/// <summary>
/// uid -> 当前连接。重连时 Bind 覆盖旧连接；旧连接断开调 Unbind 时比对引用，
/// 避免「旧连接晚到的断开事件」把刚重连的新连接踢掉。
/// Actor 状态不随连接销毁，所以重连后业务状态天然还在。
/// </summary>
public sealed class PlayerSessionRegistry
{
    private readonly ConcurrentDictionary<long, Session> _byUid = new();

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
}
