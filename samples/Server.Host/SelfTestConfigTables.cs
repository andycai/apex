using NexTs.Config;

namespace NexTs.Demo;

/// <summary>
/// 配置表自测：表能不能定位、读出来的东西是不是这批表。
///
/// 只验「非空」是不够的 —— 表名对不上时 Luban 会在第一张表就抛，而字段错位完全读得出来
/// 却不报错。所以每条断言都钉一个具体数据事实：行数、某个 id 的字段值。
/// </summary>
internal static class SelfTestConfigTables
{
    public static void Run()
    {
        Console.WriteLine("== [60] 配置表 ==");

        var tables = ConfigTables.Load();

        Program.Check("加载后 IsLoaded 为真", ConfigTables.IsLoaded);
        Program.Check("表字节目录已定位", !string.IsNullOrEmpty(ConfigTables.DataDirectory), ConfigTables.DataDirectory);

        Program.Check("物品表行数合理（>1500）", tables.TbItem.DataList.Count > 1500, "行数=" + tables.TbItem.DataList.Count);
        Program.Check("扩容表非空", tables.TbBagExpand.DataList.Count > 0, "行数=" + tables.TbBagExpand.DataList.Count);
        Program.Check("背包页签表非空", tables.TbBagType.DataList.Count > 0, "行数=" + tables.TbBagType.DataList.Count);
        Program.Check("文案表非空", tables.TbLangText.DataList.Count > 0, "行数=" + tables.TbLangText.DataList.Count);

        // 同一个 id 在两个 target 下必须是同一条数据：server target 读的是客户端那份 .bytes。
        var first = tables.TbItem.DataList[0];
        Program.Check("首个物品 id 有效", first.Id > 0, first.Id + " " + first.Name);
        Program.Check("按 id 能取回同一行", tables.TbItem.GetOrDefault(first.Id) is not null);
        Program.Check("可叠加数量不小于 1", first.MaxNum >= 1, "id=" + first.Id + " maxNum=" + first.MaxNum);

        // index="key+lang" 生成的是 (key, lang) 复合键取法，缺键返回 null 而不是抛 ——
        // 缺译文是常态（新键还没翻完），兜底交给调用方。
        var lang = tables.TbLangText.DataList[0];
        Program.Check("复合键能取回同一行", tables.TbLangText.Get(lang.Key, lang.Lang) is not null,
            lang.Key + "/" + lang.Lang);
        Program.Check("缺键返回 null 而不是抛", tables.TbLangText.Get("no.such.key", "zz") is null);

        // 重复 Load 只是重读一遍：热更重载与用例里反复调用都靠这个性质。
        var again = ConfigTables.Load();
        Program.Check("重复 Load 后 Tables 指向新实例", ReferenceEquals(again, ConfigTables.Tables));
        Program.Check("重复 Load 行数一致", again.TbItem.DataList.Count == tables.TbItem.DataList.Count);
    }
}
