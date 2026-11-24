#if BENCH_REAL_CONFIG
using Next.Server.Config;
#endif

namespace NexTs.Bench;

/// <summary>
/// 道具目录：优先用真实 Luban 表（背包/道具/任务），没有就用合成目录。
///
/// 为什么允许退化：真表在另一个仓（<c>../next/Server/Config</c>）。
/// 把它变成硬依赖，本仓的 <c>verify.sh</c> 就再也没法单独跑绿——
/// 「框架仓能独立验证」比「基准数据一定是真表」更值钱，所以走条件编译：
/// 检出 next 仓时用真表，没有时用合成目录，并在报告里**明确打印用了哪个**。
/// 报告里不打印数据来源的基准数字，读者没法判断它能不能代表真机。
/// </summary>
public static class BenchCatalog
{
#if BENCH_REAL_CONFIG
    private static Tables? _tables;
    private static bool _tried;

    public static bool UseRealTables
    {
        get { Ensure(); return _tables is not null; }
    }

    public static string Source
    {
        get
        {
            Ensure();
            return _tables is null
                ? "合成目录（未检出 Next.Server.Config）"
                : $"Luban 真表：item {_tables.TbItem.DataList.Count} 件 / task {_tables.TbTask.DataList.Count} 条 / mail {_tables.TbMailContent.DataList.Count} 条";
        }
    }

    /// <summary>道具 id 池。真表在时用它，长度就是真实条目数。</summary>
    public static IReadOnlyList<int> ItemIds
    {
        get
        {
            Ensure();
            if (_tables is null) return FallbackItemIds;
            var ids = new int[_tables.TbItem.DataList.Count];
            for (int i = 0; i < ids.Length; i++) ids[i] = _tables.TbItem.DataList[i].Id;
            return ids;
        }
    }

    private static void Ensure()
    {
        if (_tried) return;
        _tried = true;
        try
        {
            if (!ConfigTables.IsLoaded) ConfigTables.Load();
            _tables = ConfigTables.Tables;
        }
        catch (Exception ex)
        {
            // 真表加载失败不算基准失败：打印原因，退回合成目录，报告里标出来
            Console.WriteLine($"[bench] 真表加载失败，改用合成目录：{ex.GetType().Name}: {ex.Message}");
            _tables = null;
        }
    }
#else
    public static bool UseRealTables => false;

    public static string Source => "合成目录（本构建未引用 Next.Server.Config）";

    public static IReadOnlyList<int> ItemIds => FallbackItemIds;
#endif

    private static readonly int[] FallbackItemIds = BuildFallback(5000);

    private static int[] BuildFallback(int count)
    {
        var ids = new int[count];
        for (int i = 0; i < count; i++) ids[i] = 100_000 + i;
        return ids;
    }
}
