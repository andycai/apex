using System.Runtime.CompilerServices;

namespace Apex.Persistence;

/// <summary>
/// 持久化适配器的公共骨架：三样与方言无关的壳，两个适配器不再各写一遍。
///
/// <para>
/// 为什么在 Core 却是 <c>internal</c>：这三样只服务 <c>Apex.Persistence.Mongo</c> 与
/// <c>Apex.Persistence.MySql</c>，靠 <c>Apex.Core.csproj</c> 的 <c>InternalsVisibleTo</c> 开放。
/// 它们承载的是不变式——超时取先到者、超限拒绝而不是截断、分页不重不漏——
/// 而两份手抄的不变式迟早只在一侧被改，那种失败会表现为「重启后静默丢几条定时器」或
/// 「超时只认一边」。放进公开面则要为两个内部使用者守兼容，代价比收益大。
/// </para>
/// <para>
/// 方言层留在各自的适配器里：查询文本、文档/行结构、行→领域对象的映射、游标构造、
/// 序列化格式（Mongo 落 BSON、MySql 落 JSON，合并只会变成「一种格式加一层 if」）。
/// 这个文件里不出现任何驱动类型。
/// </para>
/// </summary>
internal static class PersistenceSkeleton
{
    /// <summary>调用方的 ct 与适配器的单次操作超时取先到者：两边都要生效。</summary>
    internal static CancellationTokenSource LinkedTimeout(CancellationToken ct, TimeSpan timeout)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        return cts;
    }

    /// <summary>
    /// 超限拒绝而不是截断：静默截断等于永久丢掉超出部分，而调用方从返回值上看不出来。
    /// 判定放在这里，<c>limit + 1</c> 的「多取一条」留在方言层——它和查询是同一件事。
    /// </summary>
    internal static void EnsureCapacity(int count, int limit, string overLimitMessage)
    {
        if (count > limit) throw new InvalidOperationException(overLimitMessage);
    }

    /// <summary>
    /// 键集分页读取的壳：游标推进、空页终止、逐条判超限、不满一页终止。
    ///
    /// <para>
    /// 方言只提供「按游标取一页」，返回本页条目与下一个游标。分页必须按
    /// （排序键, 决胜键）复合推进——只比排序键时同一时刻到期的多条会重读或漏读，
    /// 这是这套壳唯一抽象不掉的方言细节。
    /// </para>
    /// </summary>
    /// <param name="chunkSize">每页条数，必须为正。</param>
    /// <param name="limit">
    /// 防御上限。逐条判定：读出第 <c>limit + 1</c> 条时立刻抛，
    /// 不把整库拼进内存再判——分页的全部意义就是峰值只有一页。
    /// </param>
    /// <param name="overLimitMessage">超限文案由持有该上限的接口所在层提供，两侧必须逐字相同。</param>
    /// <param name="fetchPage">按游标取一页；<c>null</c> 游标表示从第一页开始。</param>
    /// <param name="ct">调用方的取消。</param>
    internal static async IAsyncEnumerable<TItem> ReadByKeysetAsync<TItem, TCursor>(
        int chunkSize,
        int limit,
        string overLimitMessage,
        Func<TCursor?, int, CancellationToken, Task<(IReadOnlyList<TItem> Items, TCursor? Next)>> fetchPage,
        [EnumeratorCancellation] CancellationToken ct)
        where TCursor : class
    {
        if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize), "分页大小必须为正数");

        TCursor? cursor = null;
        var seen = 0;

        while (true)
        {
            var (items, next) = await fetchPage(cursor, chunkSize, ct).ConfigureAwait(false);
            if (items.Count == 0) yield break;

            foreach (var item in items)
            {
                seen++;
                EnsureCapacity(seen, limit, overLimitMessage);
                yield return item;
            }

            // 不满一页就是读完了：省掉一次必然为空的往返。
            if (items.Count < chunkSize) yield break;

            // 满页必须给出下一个游标。游标为空在方言里等于「从头开始」，
            // 那正是这套壳要防的重复读——宁可当场失败，也不要静默重读一遍。
            cursor = next ?? throw new InvalidOperationException(
                "键集分页满页但方言没有给出下一个游标：拒绝静默从头重读");
        }
    }
}
