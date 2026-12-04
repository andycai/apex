namespace Apex.Sessions;

/// <summary>
/// 进程内的玩家级去重表：把 <see cref="RequestDeduplicator"/> 的 IdemToken 那一半
/// 包成 <see cref="IPlayerDedupeStore"/>。
///
/// <para>
/// 存在的理由不是「多一层」，而是让宿主只有一条代码路径：配了共享表就用共享表，
/// 没配就用本进程的表，调用点不写 <c>if</c>。两者的上限差异（容量淘汰 vs TTL）
/// 留在各自的实现里，而不是渗进请求管线。
/// </para>
/// </summary>
internal sealed class LocalPlayerDedupeStore : IPlayerDedupeStore
{
    private readonly RequestDeduplicator _inner;

    public LocalPlayerDedupeStore(RequestDeduplicator inner)
        => _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public ValueTask<DedupeSlot> TryBeginAsync(PlayerDedupeKey key, CancellationToken ct)
    {
        var local = RequestDeduplicator.Key.OfIdemToken(key.Uid, key.MsgId, key.IdemToken);
        if (_inner.TryBegin(local, out var cachedFrame, out var outcome, out var innerLease))
            // 代号由表产出、原样交给调用点；Unregistered 时 innerLease 为空，后续写入一律 no-op。
            return new ValueTask<DedupeSlot>(DedupeSlot.First(innerLease ?? string.Empty));
        return new ValueTask<DedupeSlot>(outcome switch
        {
            DedupeOutcome.Expired => DedupeSlot.Expired,
            { } when cachedFrame is not null => DedupeSlot.Replay(cachedFrame),
            _ => DedupeSlot.InFlight,
        });
    }

    public ValueTask CompleteAsync(
        PlayerDedupeKey key, string lease, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        var local = RequestDeduplicator.Key.OfIdemToken(key.Uid, key.MsgId, key.IdemToken);
        if (frame.IsEmpty) _inner.CompleteWithoutReply(local, lease);
        else _inner.Complete(local, lease, frame.ToArray());
        return ValueTask.CompletedTask;
    }

    public ValueTask ForgetAsync(PlayerDedupeKey key, string lease, CancellationToken ct)
    {
        _inner.Forget(
            RequestDeduplicator.Key.OfIdemToken(key.Uid, key.MsgId, key.IdemToken), lease);
        return ValueTask.CompletedTask;
    }
}
