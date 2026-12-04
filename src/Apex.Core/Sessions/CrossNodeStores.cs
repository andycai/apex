using Apex.Protocol;

namespace Apex.Sessions;

/// <summary>
/// 玩家级去重键：<c>(uid, MsgId, IdemToken)</c>。刻意不含 <c>ConnectionId</c>——
/// 它存在的唯一理由是「RequestId 按连接分配、重连后从 1 重新编号会撞车」，
/// 换成客户端全局单调的 <c>IdemToken</c> 之后撞车前提消失（见 <see cref="RequestDeduplicator.Key"/>）。
/// </summary>
public readonly record struct PlayerDedupeKey(long Uid, int MsgId, long IdemToken);

/// <summary>
/// 一次登记的结果。三种可能，调用方必须分得开：
/// <list type="bullet">
/// <item><see cref="IsFirst"/>：第一次见到，去执行，结束后 <see cref="IPlayerDedupeStore.CompleteAsync"/> 或 <see cref="IPlayerDedupeStore.ForgetAsync"/>。</item>
/// <item>不是第一次、<see cref="Frame"/> 非空：重放这一帧。</item>
/// <item>不是第一次、<see cref="Frame"/> 为空：同一请求正在执行（可能在另一个节点上），静默丢弃。</item>
/// <item><see cref="Expired"/>：见过但已出幂等窗口（D1），回可重试错误，不重新执行。</item>
/// </list>
/// <see cref="Lease"/> 是本次登记的持有凭据，只对 <see cref="IsFirst"/> 有意义：
/// 完成/放手时带上它，防止「自己的条目已经过期、别人重新登记」之后被自己覆盖。
/// </summary>
public readonly record struct DedupeSlot(bool IsFirst, string? Lease, byte[]? Frame, bool ExpiredOutcome = false)
{
    public static DedupeSlot First(string lease) => new(true, lease, null);

    public static readonly DedupeSlot InFlight = new(false, null, null);

    public static DedupeSlot Replay(byte[] frame) => new(false, null, frame);

    /// <summary>窗口外的同键重发（D1）：不执行、不重放，由调用方回一个可重试的错误。</summary>
    public static readonly DedupeSlot Expired = new(false, null, null, ExpiredOutcome: true);
}

/// <summary>
/// 跨实例的玩家级去重表（对应 <c>RequestDeduplicator</c> 的 IdemToken 那一半）。
///
/// <para>
/// 为什么需要共享：进程内的表答不了「这条请求是不是已经在别的节点上执行过」。
/// 玩家重连到另一台机器后重发，两台机器各自执行一次——对 <c>AddCoinsReq</c> 就是双倍发币。
/// 连接内去重（<c>RequestId</c> 那套）不需要共享：它本来就只活在那条连接上。
/// </para>
///
/// <para>
/// 失败语义：实现<b>可以抛</b>。调用方把「登记失败」当拒绝处理（返回可重试的错误），
/// 不退回本地去重——静默退回等于把这条保护关掉，而症状只在重连+重发时出现。
/// </para>
/// </summary>
public interface IPlayerDedupeStore
{
    ValueTask<DedupeSlot> TryBeginAsync(PlayerDedupeKey key, CancellationToken ct);

    /// <summary>执行完成，记下响应帧。空数组 = 已完成但无响应可回（Notify）。</summary>
    ValueTask CompleteAsync(PlayerDedupeKey key, string lease, ReadOnlyMemory<byte> frame, CancellationToken ct);

    /// <summary>执行没有发生/没有结果，允许重试时重新执行。</summary>
    ValueTask ForgetAsync(PlayerDedupeKey key, string lease, CancellationToken ct);
}

/// <summary>
/// 一条 uid → 节点/连接的绑定。<see cref="ExpiresAt"/> 由写者续期；读者拿到过期条目应按「没有」处理
/// （共享实现的 TTL 会自己删，进程内实现要自己判）。
/// </summary>
public readonly record struct PlayerBinding(
    long Uid, string NodeId, long ConnectionId, DateTimeOffset ExpiresAt);

/// <summary>
/// 跨实例的 uid → 连接分布表。
///
/// <para>
/// 它回答的是「这个 uid 现在挂在哪台机器上」，属于<b>可观测的分布信息</b>，不是权威：
/// 同一账号的登录归属由 <c>LoginClaims</c>（带任期的共享仓储）裁决。
/// 所以写失败只发 Notice、不影响登录——读到的旧值最多让人多转一次发。
/// </para>
/// </summary>
public interface IPlayerBindingStore
{
    ValueTask BindAsync(PlayerBinding binding, CancellationToken ct);

    /// <summary>只有 <paramref name="connectionId"/> 还是当前绑定时才删：旧连接的断连晚到不能踢掉重连的新连接。</summary>
    ValueTask UnbindAsync(long uid, long connectionId, CancellationToken ct);

    ValueTask<PlayerBinding?> LookupAsync(long uid, CancellationToken ct);
}

/// <summary>
/// 跨实例的按用途配额表（对应 <c>msg_id.json</c> 的 <c>quota</c>）。
///
/// <para>
/// 进程内的配额桶按<b>连接</b>计，多节点部署时同一账号可以在每台机器上各刷满一份。
/// 共享实现按 <c>(uid, MsgId)</c> 计，于是「该操作过于频繁」在多节点下还是同一句话。
/// 未认证（<c>uid == 0</c>）的请求不走这张表：登录本身就该被配额挡，而不是按 uid 合并。
/// </para>
///
/// <para>
/// 失败语义与去重表相反：实现抛异常时，调用方<b>放行</b>。配额是保护 CPU 的闸门，
/// 存储不可用时拦下全部请求，等于把「限流组件故障」升级成「全站不可用」。
/// </para>
/// </summary>
public interface IQuotaStore
{
    /// <summary>扣一次；<c>false</c> = 已超限。</summary>
    ValueTask<bool> TryConsumeAsync(long uid, int msgId, MessageQuota quota, CancellationToken ct);
}
