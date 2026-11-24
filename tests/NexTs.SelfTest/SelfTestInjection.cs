// 自测片段 —— 构造依赖注入（[67]）。
//
// 判据不是「代码看起来从服务表取了」，而是三条能在装配期判定的行为：
//   ① 服务表按类型取实例：同一个实例进出，后写覆盖先写（宿主自测换桩靠它）。
//   ② 缺依赖在**组装期**就抛，报错里带类型全名——而不是等第一条登录消息进来才 NRE。
//   ③ 生成的构造参数真的被用上：热更模块与它的 handler 都从服务表拿 HotEcho，
//      回包值必须等于「请求值 + 注入的增量」（[67] 注入服务参与热更回包，在 Program.cs 主流程里）。

using NexTs.Server;
using NexTs.Time;

namespace NexTs.Demo;

public static partial class SelfTestSuite
{
    private static Task InjectionAsync()
    {
        // ① 同一个实例进出；后写覆盖先写
        var table = new ServerServices();
        var first = new HotEcho(1);
        table.Add(first);
        Check("[67] 服务表按类型取回同一个实例", ReferenceEquals(table.Require<HotEcho>(), first));

        var second = new HotEcho(2);
        table.Add(second);
        Check("[67] 后写覆盖先写（宿主可换桩）", ReferenceEquals(table.Require<HotEcho>(), second));

        // ② 缺失必需依赖：立刻抛，且报错能直接指向没注册的那个类型
        var empty = new ServerServices();
        Exception? missing = null;
        try { empty.Require<HotEcho>(); }
        catch (InvalidOperationException ex) { missing = ex; }
        Check("[67] 缺必需依赖立刻抛", missing is not null);
        // 钉全名而不是 nameof：nameof(HotEcho) 只是 "HotEcho"，一个只打了短名的报错也能过；
        // 缺依赖的人需要的正是完整命名空间，不然同名类一多就得手猜。
        Check("[67] 报错里带缺失类型的全名",
            missing?.Message.Contains(typeof(HotEcho).FullName!, StringComparison.Ordinal) == true
            && missing.Message.Contains("Services.Add", StringComparison.Ordinal));

        // 可选依赖（构造参数写成 T?）缺了就得到 null，不抛
        Check("[67] 可选依赖缺失得到 null", empty.GetOptional<HotEcho>() is null);

        // ③ 生成器产出的模块构造表确实按参数类型来取：空表上创建模块必须失败并点名 HotEcho，
        //    而不是悄悄 new 一个不带依赖的模块（那会把缺依赖推迟到第一条 HotPing 消息）。
        Exception? unwired = null;
        try { Generated.HotReloadModules.CreateAll(empty); }
        catch (InvalidOperationException ex) { unwired = ex; }
        Check("[67] 模块构造表缺依赖在组装期失败",
            unwired?.Message.Contains(nameof(HotEcho), StringComparison.Ordinal) == true);

        // 可选依赖（DemoHotModule 的 IClock?）：登记了就有值，没登记是 null 而不是组装失败。
        // 这两条同时也是生成器 GetOptional 分支的常驻回归 —— 它没有别的使用点了。
        var withClock = new ServerServices();
        withClock.Add(new HotEcho(1)).Add<IClock>(SystemClock.Instance);
        var wired = Generated.HotReloadModules.CreateAll(withClock).OfType<DemoHotModule>().Single();
        Check("[67] 可选依赖登记后有值", wired.LoadedAt is not null);

        var noClock = new ServerServices();
        noClock.Add(new HotEcho(1));
        var unwiredClock = Generated.HotReloadModules.CreateAll(noClock).OfType<DemoHotModule>().Single();
        Check("[67] 可选依赖缺失不阻断组装，且得到 null", unwiredClock.LoadedAt is null);

        return Task.CompletedTask;
    }
}
