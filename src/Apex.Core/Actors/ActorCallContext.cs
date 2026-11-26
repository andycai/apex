namespace Apex.Actors;

/// <summary>
/// 「现在这条消息是哪个 Actor 在处理」。用 <see cref="AsyncLocal{T}"/> 而不是参数透传，
/// 是因为调用链要穿过业务 handler、仓储、定时器——让每个签名都多一个 ActorId 参数，
/// 代价远大于这里的一个静态槽。
/// <para>
/// 它只服务两件事：跨 Actor 等待成环的检测，以及（将来）在日志里标出「这条日志属于谁」。
/// </para>
/// </summary>
internal static class ActorCallContext
{
    private static readonly AsyncLocal<ActorId?> _current = new();

    /// <summary>当前 Actor；不在 Actor 主循环里时为 null（例如直接从连接处理里调用的路径）。</summary>
    public static ActorId? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }
}
