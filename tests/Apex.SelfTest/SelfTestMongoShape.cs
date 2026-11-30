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
