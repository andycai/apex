namespace Apex.Persistence.MySql;

/// <summary>
/// Native AOT 下拒绝启动 MySQL 仓储的唯一判定点，与 <c>MongoAotGuard</c> 同一位置、同一目的。
///
/// <para>
/// MySqlConnector 本身是纯托管实现，但它**不是 AOT-ready** 的：它的连接串解析、
/// 结果集映射与 <c>AllowPublicKeyRetrieval</c> 等路径上有反射与
/// <c>MakeGenericMethod</c>，裁剪后会以 <c>MissingMethodException</c> 或者更糟的
/// 「字段映射到 0 个成员」形式出现。后者是**静默丢数据**：状态写进去读回来是空对象。
/// </para>
///
/// <para>
/// 因为状态快照用的是 <see cref="System.Text.Json"/> 而非驱动反射，序列化这一段是安全的；
/// 但驱动内部不保证，所以宁可开不了机也不要半好不坏。判据与 Mongo 一致：
/// AOT 发布件带 <c>--mysql-probe</c> 必须打出这句话并以非 0 退出（见 <c>scripts/aot.sh</c>）。
/// </para>
/// </summary>
internal static class MySqlAotGuard
{
    public static void Ensure()
    {
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) return;
        throw new PlatformNotSupportedException(
            "MySQL 存储在 Native AOT 下不可用：MySqlConnector 的连接串解析与结果映射依赖运行时反射，" +
            "裁剪后可能把状态写成空对象（静默丢数据）。请用 JIT 发布跑 MySQL，或用内存仓储跑 AOT。" +
            "详见 README「Native AOT 发布件」小节。");
    }
}
