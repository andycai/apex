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
}
