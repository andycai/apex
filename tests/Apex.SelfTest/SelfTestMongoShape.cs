// 自测片段 —— 状态类型存不存得进 MongoDB（[RShape]）。不需要 mongod：判的是类型，不是数据。
using Apex.Persistence.Mongo;
using MongoDB.Bson;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static void MongoShapeChecks()
    {
        CheckEq("[RShape] 字符串键字典、列表、标量：形状合法", MongoShapeGuard.FindProblems(typeof(ShapeOk)).Count, 0);

        var direct = MongoShapeGuard.FindProblems(typeof(ShapeIntKey));
        Check("[RShape] 顶层 int 键字典被点名（带成员路径）",
            direct.Count == 1 && direct[0].Contains("ByNumber"), string.Join("；", direct));

        var nested = MongoShapeGuard.FindProblems(typeof(ShapeNested));
        Check("[RShape] 列表元素里的 long 键字典也被点名",
            nested.Count == 1 && nested[0].Contains("Items[]"), string.Join("；", nested));

        var inValue = MongoShapeGuard.FindProblems(typeof(ShapeDictValue));
        Check("[RShape] 字典值里嵌套的 int 键字典也被点名", inValue.Count == 1, string.Join("；", inValue));

        // 为什么要按类型判：空字典照样序列化得过去，按样本判对这种错是盲的。
        bool emptyPasses = true;
        try { _ = new ShapeIntKey().ToBsonDocument(); }
        catch (Exception) { emptyPasses = false; }
        Check("[RShape] 空的 int 键字典序列化不报错（样本检查看不见它）", emptyPasses);

        bool filledThrows = false;
        try { _ = new ShapeIntKey { ByNumber = { [1] = "x" } }.ToBsonDocument(); }
        catch (Exception) { filledThrows = true; }
        Check("[RShape] 同一类型放进一条之后序列化才炸（这就是要提前拦的那一下）", filledThrows);

        bool rejected = false;
        try { MongoShapeGuard.Verify(typeof(ShapeIntKey)); }
        catch (InvalidOperationException ex) { rejected = ex.Message.Contains("ByNumber"); }
        Check("[RShape] Verify 拒绝并在消息里点名成员", rejected);

        // 接口型集合有两种序列化形态，判错哪一种都会让守卫在业务仓启动时自己炸掉：
        //   ① 泛型 IList<T>/IEnumerable<T>/ISet<T>：数组型序列化器（已验证，回归覆盖）；
        //   ② 非泛型 IList/IEnumerable 这类：驱动包一层「隐含实现」的序列化器，它同时像字典又像数组，
        //      实现类不是字典时去读 DictionaryRepresentation 会抛 NotSupportedException（实测 3.14.1）。
        foreach (var (name, type) in new (string, Type)[]
        {
            ("IList<T>", typeof(ShapeInterfaceList)),
            ("IReadOnlyList<T>", typeof(ShapeInterfaceReadOnlyList)),
            ("IEnumerable<T>", typeof(ShapeInterfaceEnumerable)),
            ("ISet<T>", typeof(ShapeInterfaceSet)),
            ("IDictionary<string,T>", typeof(ShapeInterfaceDictionary)),
            ("IList（非泛型）", typeof(ShapeNonGenericList)),
            ("IEnumerable（非泛型）", typeof(ShapeNonGenericEnumerable)),
        })
        {
            IReadOnlyList<string>? found = null;
            string? crash = null;
            try { found = MongoShapeGuard.FindProblems(type); }
            catch (Exception ex) { crash = ex.GetType().Name; }
            Check($"[RShape] 接口型成员 {name}：守卫不抛异常、形状合法",
                crash is null && found!.Count == 0, crash ?? string.Join("；", found!));
        }

        // 拆包之后仍要往里走：接口型集合里套的 int 键字典照样被点名。
        var wrapped = MongoShapeGuard.FindProblems(typeof(ShapeInterfaceNested));
        Check("[RShape] 接口型集合元素里的 int 键字典也被点名",
            wrapped.Count == 1 && wrapped[0].Contains("Rows[]"), string.Join("；", wrapped));
        var wrappedDict = MongoShapeGuard.FindProblems(typeof(ShapeInterfaceDictNested));
        Check("[RShape] IDictionary<string,T> 的值里的 int 键字典也被点名",
            wrappedDict.Count == 1 && wrappedDict[0].Contains("ByName[]"), string.Join("；", wrappedDict));
    }

    private sealed class ShapeInterfaceList { public IList<int> Values { get; set; } = new List<int>(); }

    private sealed class ShapeNonGenericList
    {
        public System.Collections.IList Values { get; set; } = new System.Collections.ArrayList();
    }

    private sealed class ShapeNonGenericEnumerable
    {
        public System.Collections.IEnumerable Values { get; set; } = new System.Collections.ArrayList();
    }

    private sealed class ShapeInterfaceReadOnlyList
    {
        public IReadOnlyList<string> Values { get; set; } = new List<string>();
    }

    private sealed class ShapeInterfaceEnumerable { public IEnumerable<long> Values { get; set; } = new List<long>(); }

    private sealed class ShapeInterfaceSet { public ISet<string> Values { get; set; } = new HashSet<string>(); }

    private sealed class ShapeInterfaceDictionary
    {
        public IDictionary<string, int> ByName { get; set; } = new Dictionary<string, int>();
    }

    private sealed class ShapeInterfaceNested
    {
        public IList<ShapeIntKey> Rows { get; set; } = new List<ShapeIntKey>();
    }

    private sealed class ShapeInterfaceDictNested
    {
        public IDictionary<string, ShapeIntKey> ByName { get; set; } = new Dictionary<string, ShapeIntKey>();
    }

    private sealed class ShapeOk
    {
        public Dictionary<string, int> ByName { get; set; } = new();
        public List<string> Tags { get; set; } = new();
        public long Coins { get; set; }
    }

    private sealed class ShapeIntKey
    {
        public Dictionary<int, string> ByNumber { get; set; } = new();
    }

    private sealed class ShapeNested
    {
        public List<ShapeLongKey> Items { get; set; } = new();
    }

    private sealed class ShapeLongKey
    {
        public Dictionary<long, int> Counts { get; set; } = new();
    }

    private sealed class ShapeDictValue
    {
        public Dictionary<string, Dictionary<int, int>> Grid { get; set; } = new();
    }
}
