namespace Apex.Routing;

/// <summary>
/// 「本进程现在还该不该服务这些玩家」的运行时判定，和 <see cref="PlayerRouter"/> 的静态判定互补。
///
/// 为什么需要第二层：<see cref="PlayerRouter"/> 算的是「按节点名该不该归我」，它假定节点集合
/// 与自己的存活是稳定的。一次网络分区里，两台机器都能算出同一个答案「归我」，而两边都在跑——
/// 静态判定在这种情况下没有错，它只是答不了「我还在集群里吗」。
/// 这一层负责在「我不再是那个节点」时把服务关掉：判定失败必须关得起来，而不是继续服务到有人发现。
/// </summary>
public interface IOwnershipGuard
{
    /// <summary>本进程当前是否有权服务自己名下的玩家。false 时属于它的请求一律拒绝。</summary>
    bool IsHeld { get; }

    /// <summary>失去归属的原因，给运维看的一句话；<see cref="IsHeld"/> 为 true 时是 null。</summary>
    string? LostReason { get; }

    /// <summary>
    /// 当前任期的编号，每次易手 +1；没有租约的实现返回 <c>null</c>（= 落库不设围栏）。
    /// <para>
    /// 它同时是「换手次数」和「写入许可的代号」：<see cref="Apex.Actors.ActorBase{TState}"/> 每次落库都把它
    /// 交给仓储，仓储只接受不小于库里已记任期的写入。这样「旧节点在租约易手之后还在写」会被数据库挡掉，
    /// 而不再只依赖旧节点自己有没有发现租约丢了。
    /// </para>
    /// <para>
    /// 默认 <c>null</c>：假闸门（测试用）与单节点实现不必为此编一个假任期——编一个 0 会让
    /// 库里记下 0 并让之后的多节点部署永远写不进去。
    /// </para>
    /// </summary>
    long? Term => null;

    /// <summary>
    /// 把当前任期抬到至少 <paramref name="atLeast"/>；做不到返回 false。
    /// <para>
    /// 存在的理由是一个真实的自锁：库里的租约记录被清掉（换库、误删、恢复到旧快照）之后，
    /// 节点重新拿到的任期会从 1 重新开始，而状态上的任期可能已经是 12——
    /// 于是这个节点此后<b>每一笔写入都被围栏拒绝</b>，进程退出、被重新拉起、再次从 1 开始，
    /// 变成一个谁也修不好的崩溃循环。而「抬任期」这件事在它确实持有租约时是完全合法的：
    /// 库里的状态说明有过一个任期 12 的写者，那我就声明自己是 13。
    /// </para>
    /// <para>
    /// 默认返回 false：没有租约的部署不该凭空造任期，也不该因此把围栏关掉。
    /// </para>
    /// </summary>
    Task<bool> RaiseTermAsync(long atLeast, CancellationToken ct) => Task.FromResult(false);
}
