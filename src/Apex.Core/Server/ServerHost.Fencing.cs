using Apex.Actors;
using Apex.Persistence;

namespace Apex.Server;

public sealed partial class ServerHost
{
    /// <summary>
    /// 某次落库被围栏拒绝（库里那份状态的任期比本节点新）。
    /// <para>
    /// 这不是「偶发失败」，是<b>本节点已经不该再服务</b>的硬证据：租约被别人接手了，
    /// 本进程接下来写什么都写不进去，而内存里的状态还在往前走。所以宿主要拿它触发停机，
    /// 而不是记一笔日志继续跑——继续跑的唯一结果是对玩家显示成功、对库没生效。
    /// </para>
    /// </summary>
    public event Action<ActorId, Persistence.StateFencedException>? FencedWrite;

    /// <summary>被围栏拒绝的落库次数，供探针与日志尾部看出趋势。</summary>
    public long FencedWrites => Interlocked.Read(ref _fencedWrites);

    private long _fencedWrites;

    /// <summary>最近一次围栏处置（自愈 + 可能停机）。停机路径要等它，否则退出码可能被算成 Ok。</summary>
    private Task _fencedHandling = Task.CompletedTask;

    /// <summary>
    /// 停机时等围栏自愈落定的上界。这是一笔**额外**预算，叠在 <see cref="ServerOptions.ShutdownDrainTimeout"/>
    /// 之后（最坏停机时间 = 排空超时 + 这个值）。取小值是因为自愈本身只是两三笔 CAS：
    /// 等不到就照原样退出，让编排按退出码重试，好过把停机拖成不可预测。
    /// </summary>
    private static readonly TimeSpan FencedSettleTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 围栏拒绝的处理顺序：**先看能不能抬任期，抬不动才停机**。
    /// <para>
    /// 两种情况长得一模一样（都是「库里的任期比我高」），但正确的反应相反：
    /// </para>
    /// <list type="bullet">
    /// <item>租约记录被清过 / 恢复到旧快照：租约还是我的，只是任期从 1 重新开始了。
    /// 这时拒绝服务只会把节点打进「写不进去 → 退出 → 拉起 → 又从 1 开始」的循环，
    /// 而库里的数据一点问题都没有。抬到「库里任期 + 1」就继续——库里的状态说明
    /// 有过一个任期 N 的写者，那我声明自己是 N+1，语义上完全成立。</item>
    /// <item>真的被别人接手了：<see cref="IOwnershipGuard.RaiseTermAsync"/> 会返回 false
    /// （持有者不是自己、或记录已不在），这时停机是对的。</item>
    /// </list>
    /// <para>
    /// 被拒的那一笔写入的结局取决于它从哪条路径来，这两条不要混：
    /// <c>Ask</c> 路径把异常当场交给调用方（这一笔作废，客户端看到失败）；
    /// 后台落库 / <c>Flush</c> 路径会保留脏状态，在**新的任期**下重试（此时它已经合法），
    /// 一直到排空时才把仍然失败的原因抛出来。所以「客户端一定只看到一次失败」只对 Ask 成立；
    /// 副作用重放与否由调用方的幂等键决定，不能由这里替它决定。
    /// </para>
    /// </summary>
    private async Task OnFencedWriteAsync(ActorId id, StateFencedException fenced)
    {
        try
        {
            if (_options.OwnershipGuard is { } guard && fenced.Determined && fenced.StoredFence >= 0)
            {
                var raised = await guard
                    .RaiseTermAsync(fenced.StoredFence + 1, CancellationToken.None)
                    .ConfigureAwait(false);
                if (raised)
                {
                    Notify(
                        $"[fence] 已把租约任期抬到 {fenced.StoredFence + 1} 并继续服务（库里那份状态的任期是 {fenced.StoredFence}）：" +
                        "被拒的那一笔没有落库；Ask 路径当场失败，后台落库路径会在新任期下重试");
                    return;
                }
            }

            RaiseFencedWrite(id, fenced);
        }
        catch (Exception ex)
        {
            // 自愈路径自己抛出去就成了「静默不停机」：宿主要么停机，要么明确继续，不能什么都不做。
            Notify($"[fence] 抬任期失败：{ex.Message}；按失去归属处理");
            RaiseFencedWrite(id, fenced);
        }
    }

    /// <summary>
    /// 通知订阅者「这个 Actor 的写入被围栏拒了」。订阅者是宿主代码（通常会触发停机），
    /// 它抛异常不该逃逸成一个没人观察的 Task 异常——那时进程既没停机也没继续，只是静默地什么也没做。
    /// </summary>
    private void RaiseFencedWrite(ActorId id, StateFencedException fenced)
    {
        try
        {
            FencedWrite?.Invoke(id, fenced);
        }
        catch (Exception ex)
        {
            // 只发 Notice 不够：Notice 是「给人看的一行」，唯一宿主的实现里根本没订阅它；
            // 订阅者抛异常时进程既没停机也没继续，必须同时走 Error（默认打到 stderr）才有人发现。
            Notify($"[fence] FencedWrite 订阅者抛出异常：{ex.Message}（按失去归属处理）");
            Error?.Invoke(new InvalidOperationException(
                $"FencedWrite 订阅者抛出异常：{ex.Message}（围栏拒绝的处置没生效）", ex));
        }
    }
}
