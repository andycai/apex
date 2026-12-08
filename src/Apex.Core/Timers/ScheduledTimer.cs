using Apex.Actors;

namespace Apex.Timers;

/// <summary>一条已排定的定时器。落库形态与内存形态是同一个类型，避免两套字段名漂开。</summary>
public sealed class ScheduledTimer
{
    /// <summary>
    /// 业务侧的唯一名，在**同一个 Actor 内**唯一。同名重排即覆盖（见 <see cref="ITimerScheduler"/>）。
    /// 为什么按 Actor 内唯一而不是全局唯一：业务天然只知道「我这一队兵的行军定时器」，
    /// 要求它拼出全局唯一串等于把 ActorId 泄漏到业务代码里。
    /// </summary>
    public string TimerId { get; set; } = "";

    public DateTime DueAtUtc { get; set; }

    /// <summary>原样回传给业务的不透明字符串。框架不解析它——一旦解析就得跟着业务演进改框架。</summary>
    public string Payload { get; set; } = "";

    public override string ToString() => $"{TimerId}@{DueAtUtc:O}";
}

/// <summary>
/// 定时器持久化。**刻意不并进 <see cref="Apex.Persistence.IStateRepository{TState}"/>**：
/// 定时器的写频率与状态完全不同（排一个定时器改几十字节，而状态可能是 143KB），
/// 合在一起会让「只改状态」与「只改定时器」互相拖累——那正是 Plan 02 #5 刚花两周修掉的问题。
///
/// <para>
/// 代价是原子性：定时器与状态是两次写。崩在中间时定时器还在、状态没变，
/// 重启后定时器再触发一次。所以业务侧 <c>Settle()</c> 必须幂等（用已有幂等账本），
/// 且**先结算成功再取消定时器**——顺序反了就会丢事件。
/// </para>
/// </summary>
public interface ITimerStore
{
    /// <summary>取某个 Actor 的全部定时器（激活时不需要它，恢复扫描时才用得上）。</summary>
    Task<IReadOnlyList<ScheduledTimer>> LoadAsync(ActorId owner, CancellationToken ct);

    /// <summary>写一条（同名覆盖）。返回前必须已持久化：调用方拿到成功后崩进程，定时器也不能丢。</summary>
    Task SaveAsync(ActorId owner, ScheduledTimer timer, CancellationToken ct);

    /// <summary>删一条。删不存在的 id 必须成功（幂等），否则重试路径会卡死。</summary>
    Task DeleteAsync(ActorId owner, string timerId, CancellationToken ct);

    /// <summary>
    /// 扫出到期时间不晚于 <paramref name="upToUtc"/> 的定时器，按到期时间升序，最多 <paramref name="limit"/> 条。
    /// 兜底扫描与压测用它；启动恢复用 <see cref="LoadAllAsync"/>。
    /// </summary>
    Task<IReadOnlyList<TimerOwner>> ScanAsync(DateTimeOffset upToUtc, int limit, CancellationToken ct);

    /// <summary>
    /// 取全部定时器，按到期时间升序，最多 <paramref name="limit"/> 条。
    ///
    /// <para>
    /// 启动恢复必须用这个方法而不是 <see cref="ScanAsync"/>：只捞已到期的会让
    /// 「停服前刚下的两小时行军令」在重启后永不触发——兵永远在外面不回来，
    /// 而兜底查询也只能在玩家自己拉主城时才发现。
    /// </para>
    ///
    /// <para>
    /// 超过 <paramref name="limit"/> 条时拒绝（抛 <see cref="InvalidOperationException"/>）而不是截断：
    /// 静默截断等于把超出部分永久丢掉，而调用方从返回值上看不出来。
    /// </para>
    /// </summary>
    Task<IReadOnlyList<TimerOwner>> LoadAllAsync(int limit, CancellationToken ct);

    Task<int> CountAsync(CancellationToken ct);
}

/// <summary>
/// 支持分页流式恢复的定时器存储（可选能力）。
///
/// <para>
/// 为什么单独一个接口而不是给 <see cref="ITimerStore"/> 加成员：加了就是破坏性变更，
/// 而「一次性把所有定时器读进一个 List」对实现是合法的——小规模下甚至更好。
/// 恢复路径用 <c>is IChunkedTimerStore</c> 探测，没有就走老路，行为不变。
/// </para>
///
/// <para>
/// 流式的收益只有一处，但那一处很贵：50 万条定时器一次性读回是 50 万个小对象 + 一个巨大的
/// <c>List</c>，全在启动第一秒分配完，GC 直接把这台机器上的其它服务一起拖慢；
/// 分页之后峰值只剩一页。恢复本来就要跑几秒，把它摊平没有任何代价。
/// </para>
/// </summary>
public interface IChunkedTimerStore
{
    /// <summary>
    /// 按到期时间升序流式返回全部定时器，每页 <paramref name="chunkSize"/> 条。
    ///
    /// <para>
    /// 超过 <paramref name="limit"/> 条时必须在读完前抛 <see cref="InvalidOperationException"/>，
    /// 与 <see cref="ITimerStore.LoadAllAsync"/> 一致：拒绝启动而不是静默截断。
    /// 分页游标必须能跨页推进（同一到期时间的多条不能重复也不能漏）。
    /// </para>
    /// </summary>
    IAsyncEnumerable<TimerOwner> LoadAllChunkedAsync(int chunkSize, int limit, CancellationToken ct);
}

/// <summary>扫出来的一条：它是谁的定时器。</summary>
public readonly record struct TimerOwner(ActorId Owner, ScheduledTimer Timer);

/// <summary>
/// 恢复上限的拒绝文案。文案是契约语义的一部分（拒绝启动而不是静默截断），
/// 所以它跟着接口住在这里，而不是在两个适配器里各写一份——两份文案里先改的那一份
/// 会让另一侧的用户看到不同的指导。
/// </summary>
internal static class TimerRecoveryLimits
{
    internal static string OverLimit(int limit) =>
        $"定时器总数超过上限 {limit}：拒绝启动而不是静默丢弃（调大 TimerOptions.RecoveryLimit 或分批迁移）";
}

/// <summary>
/// 业务侧排定时器的入口。<see cref="Apex.Actors.ActorBase{TState}"/> 持有一个，
/// 实现放在 <c>Apex.Timers</c>——Core 不引实现，实现引 Core，方向与 Diagnostics 一致。
/// </summary>
public interface ITimerScheduler
{
    /// <summary>
    /// 排一条，同名覆盖。**返回即已持久化**：调用方可以在返回后回包给客户端，
    /// 「我说了会到」这句话必须撑得住一次 kill -9。
    /// </summary>
    ValueTask ScheduleAsync(ActorId owner, string timerId, DateTimeOffset dueAt, string payload, CancellationToken ct);

    /// <summary>取消一条。不存在也算成功。</summary>
    ValueTask CancelAsync(ActorId owner, string timerId, CancellationToken ct);
}

/// <summary>
/// 投递给 Actor 的「定时器到点」消息。业务在
/// <see cref="Apex.Actors.ActorBase{TState}.OnTimerAsync"/> 里接它。
/// </summary>
public sealed record TimerFired(string TimerId, string Payload);
