namespace NexTs.Persistence.Mongo;

/// <summary>
/// Native AOT 下拒绝启动 MongoDB 仓储的唯一判定点。两个仓储构造函数都调它。
///
/// <para>
/// 实测（osx-arm64 / 驱动 3.14.1 / ILC 8.0.27）两种结局都不能接受：
/// 不裁剪时启动就炸 <c>MissingMethodException: No suitable constructor found for serializer type:
/// 'MongoDB.Bson.Serialization.Serializers.StringSerializer'</c>；
/// 把 MongoDB.Bson/MongoDB.Driver 声明成 TrimmerRootAssembly 之后崩得更少、但错得更狠——
/// <c>BsonClassMap.AutoMap()</c> 映射到 0 个成员，写入只落一个驱动自动生成的 ObjectId <c>_id</c>，
/// <c>state/version/updatedAt</c> 全丢，读回来是 null。那是**静默丢数据**。
/// </para>
///
/// <para>
/// 所以这里宁可开不了机：AOT 用内存仓储、MongoDB 用 JIT 发布，两条路各自都验过。
/// 判据在 <c>scripts/aot.sh</c>：AOT 发布件带 <c>--mongo-probe</c> 必须打出这句话并以非 0 退出。
/// </para>
/// </summary>
internal static class MongoAotGuard
{
    public static void Ensure()
    {
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) return;
        throw new PlatformNotSupportedException(
            "MongoDB 存储在 Native AOT 下不可用：驱动的 BSON 类映射依赖运行时反射，裁剪后会把状态写成空文档（静默丢数据）。" +
            "请用 JIT 发布跑 MongoDB，或用内存仓储跑 AOT。详见 README「Native AOT 发布件」小节。");
    }
}
