namespace NexTs.Sessions;

/// <summary>
/// 客户端幂等键的分配器：按玩家单调递增，重连、换传输都不重置。
///
/// <para>
/// 为什么不能每次请求都落库：一次存档一次磁盘写，客户端每秒几十个请求就是每秒几十次
/// 写盘，手机上先扛不住的是电量。所以只定期 <b>checkpoint</b>，重启时从
/// <c>checkpoint + resumeMargin</c> 继续——用一段「故意跳过的号」换「绝不与崩溃前撞键」。
/// </para>
///
/// <para>
/// <b>两个使用约束</b>（写错不会有报错，只会偶发双扣币）：
/// </para>
/// <list type="number">
/// <item><c>resumeMargin</c> 必须大于「一次会话里最多可能同时在途的请求数」。
/// 崩溃时那些请求的键还留在服务端去重表里，重置到同一个值就会被当成重放。</item>
/// <item>checkpoint 间隔必须保证「两次 checkpoint 之间产生的键数 &lt; resumeMargin」，
/// 否则崩溃后跳过的余量不足以覆盖已经用掉的那一段。</item>
/// </list>
/// </summary>
public sealed class IdemTokenCounter
{
    /// <summary>默认的跳跃余量。4000 条远超一次会话的在途请求量（实测 8 连接压测在途 &lt; 200）。</summary>
    public const int DefaultResumeMargin = 4096;

    private long _current;

    private IdemTokenCounter(long current) => _current = current;

    /// <summary>
    /// 从上次落库的值恢复。会先跳过 <paramref name="resumeMargin"/> 个号，
    /// 让崩溃前用过但没落库的那一段不再被分配。
    /// </summary>
    public static IdemTokenCounter Resume(long persistedLastUsed, int resumeMargin = DefaultResumeMargin)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(persistedLastUsed);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resumeMargin);
        return new IdemTokenCounter(persistedLastUsed + resumeMargin);
    }

    /// <summary>取下一个键。0 保留给「没带幂等键」，所以第一个键从 1 起。</summary>
    public long Next() => Interlocked.Increment(ref _current);

    /// <summary>已经用到的值，落库时读它。<b>不要</b>在每次 <see cref="Next"/> 之后落库。</summary>
    public long LastUsed => Volatile.Read(ref _current);
}
