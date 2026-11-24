using System.Text;

namespace NexTs.Bench;

/// <summary>
/// 按「单玩家 100 KB」铺状态。
///
/// 关于道具/任务 id：这里用确定性目录生成，没有直接引用另一个仓的 Next.Server.Config。
/// 理由是跨仓 ProjectReference 会让本仓的 verify.sh 依赖 <c>../next</c> 存在，
/// 那等于把「框架仓可独立验证」这条前提换成了「必须同时检出两个仓」。
/// 需要换成真表时用 <c>--catalog &lt;config_tbitem.bytes 所在目录&gt;</c> 覆盖。
/// 状态字节量按真实分布铺（见 <see cref="Build"/>），所以写放大与序列化成本是真实的。
/// </summary>
public static class BenchStateFactory
{
    /// <summary>目标状态大小（字节）。默认 100 KB，对应已确认的「单玩家状态 100KB」假设。</summary>
    public const int DefaultTargetBytes = 100 * 1024;

    private const int ItemCount = 100;
    private const int TroopCount = 20;
    private const int TimerCount = 30;
    private const int QuestCount = 50;
    private const int AffixesPerItem = 4;

    /// <summary>
    /// 构造一个玩家状态，并把它撑到 <paramref name="targetBytes"/>（默认 100 KB）。
    ///
    /// 怎么撑到 100 KB：先按条目数铺骨架，再按需追加道具条目直到 JSON 长度达标。
    /// 用 JSON 长度而不是猜字段宽度：BSON 与 JSON 的字节数不同，但同一量级，
    /// 而这里要的是「量级对」，不是「精确 102400」。真实大小由基准报告里的
    /// 「状态字节数（实测 BSON）」给出，不靠这个函数。
    /// </summary>
    public static BenchPlayerState Build(long uid, int targetBytes = DefaultTargetBytes)
    {
        var state = new BenchPlayerState
        {
            Uid = uid,
            Nickname = $"玩家{uid % 100000:D5}",
            CityLevel = 15,
            Power = 1_200_000 + uid % 10_000,
            Coins = 100_000,
            LoginCount = 7,
        };

        // 道具 id 取自真实 Luban 表（检出 next 仓时），否则取合成目录。
        // 用真 id 不是为了好看：真实道具表里 id 不连续、有空洞，
        // 而字典键分布会影响 BSON 文档的字段长度与索引命中率。
        var itemIds = BenchCatalog.ItemIds;
        for (int i = 0; i < ItemCount; i++)
        {
            int id = itemIds[(int)((uid * 31 + i * 17) % itemIds.Count)];
            var item = new BenchItem
            {
                Id = id,
                Count = 1 + (i * 37) % 9999,
                ExpireAt = 1_700_000_000_000 + i * 86_400_000L,
                Quality = 1 + id % 6,
                Source = $"drop:stage{id % 200}:wave{id % 13}",
            };
            for (int a = 0; a < AffixesPerItem; a++)
                item.Affixes.Add($"attr_{id % 17}_{a}={id * 7 + a}");
            state.Items.Add(item);
        }

        // 部队：20 队，每队 5 种兵
        for (int t = 0; t < TroopCount; t++)
        {
            var troop = new BenchTroop
            {
                TroopId = t + 1,
                FromX = (int)(uid % 512) + t,
                FromY = (int)(uid % 512) + t * 3,
                ToX = (int)(uid % 512) + t + 10,
                ToY = (int)(uid % 512) + t * 3 + 10,
                ArriveAt = 1_700_000_000_000 + t * 300_000L,
                ReturnAt = 1_700_000_000_000 + t * 300_000L + 600_000,
                State = t % 4,
            };
            for (int u = 0; u < 5; u++) troop.Units.Add(new BenchUnit { Id = 100 + u, Count = 500 + u * 137 + t });
            state.Troops.Add(troop);
        }

        // 定时器：建造 / 行军 / 体力 / 护盾
        string[] kinds = { "build", "march", "stamina", "shield" };
        for (int i = 0; i < TimerCount; i++)
        {
            state.Timers.Add(new BenchTimer
            {
                Id = $"t{i:D3}",
                DueAt = 1_700_000_000_000 + i * 60_000L,
                Kind = kinds[i % kinds.Length],
                Payload = $"slot={i};level={i % 10 + 1};repeat={i % 3}",
            });
        }

        for (int q = 0; q < QuestCount; q++) state.QuestProgress.Add(new BenchQuest { Id = 1000 + q, Progress = q * 13 % 100 });

        // 撑到目标字节数：加道具条目（最接近真实「背包条目多」的分布）
        int index = 0;
        while (EstimateBytes(state) < targetBytes && index < 2000)
        {
            int id = itemIds[(int)((uid * 31 + (ItemCount + index) * 17) % itemIds.Count)];
            var item = new BenchItem
            {
                Id = id,
                Count = 1 + index % 9999,
                ExpireAt = 1_700_000_000_000 + index * 3_600_000L,
                Quality = 1 + id % 6,
                Source = $"drop:stage{id % 200}:wave{id % 13}",
            };
            for (int a = 0; a < AffixesPerItem; a++)
                item.Affixes.Add($"attr_{id % 17}_{a}={id * 7 + a}");
            state.Items.Add(item);
            index++;
        }

        return state;
    }

    /// <summary>粗估字节数：逐字段累加固定宽度 + 字符串 UTF-8 长度。只用来决定「还要不要继续加道具」。</summary>
    private static int EstimateBytes(BenchPlayerState s)
    {
        int n = 256;                                            // 标量字段
        n += Utf8(s.Nickname);
        foreach (var it in s.Items)
        {
            n += 32 + Utf8(it.Source);
            foreach (var a in it.Affixes) n += 8 + Utf8(a);
        }
        foreach (var t in s.Troops) n += 64 + t.Units.Count * 16;
        foreach (var t in s.Timers) n += 24 + Utf8(t.Id) + Utf8(t.Kind) + Utf8(t.Payload);
        n += s.QuestProgress.Count * 16;
        return n;
    }

    private static int Utf8(string? s) => s is null ? 0 : Encoding.UTF8.GetByteCount(s);
}
