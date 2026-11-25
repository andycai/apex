namespace Apex.Persistence.MySql;

/// <summary>
/// Native AOT 下 MySQL 仓储的启动自检。<b>它拦的不是驱动，是我们自己的序列化。</b>
///
/// <para>
/// 与 <c>MongoAotGuard</c> 看着像同一件事，实测结论相反：MySqlConnector 2.6.2 在 AOT 下可用
/// ——连接的建立、建表 DDL、参数化读写、结果集映射全部正常，实测证据见 <c>scripts/aot.sh</c> 的
/// MySQL 段（AOT 发布件带 <c>--mysql</c> 跑完整自测，723 条全绿）。它只带
/// <c>IsTrimmable</c> 与 <c>RequiresUnreferencedCode</c>，没有 <c>RequiresDynamicCode</c>。
/// </para>
///
/// <para>
/// 真正会在 AOT 下炸的是<b>状态快照的 JSON 序列化</b>：没有 <see cref="System.Text.Json.JsonTypeInfo"/>
/// 时走的是反射重载，而 AOT 启动时就把反射式 JSON 关掉了，于是每次落库都抛
/// <c>InvalidOperationException: Reflection-based serialization has been disabled</c>——
/// 而且是在 Actor 提交路径上抛，表现为「所有经济操作提交失败、Actor 逐个停机」。
/// </para>
///
/// <para>
/// 所以这道检查的判定条件是「AOT <b>且</b>没交元数据」，不是「AOT」。交了就放行，
/// 这是 MySQL 与 MongoDB 的关键差异：Mongo 那边驱动自身依赖反射，没有补救办法（裁剪后
/// <c>BsonClassMap.AutoMap()</c> 映射到 0 个成员，写进去只剩 <c>_id</c>，是<b>静默丢数据</b>）；
/// 我们自己的 JSON 只要宿主给一次元数据就没有反射依赖。错误形态也不同：这里是启动即失败，
/// 那里是写成功但读回来是空的。
/// </para>
/// </summary>
internal static class MySqlAotGuard
{
    /// <summary>单份状态仓储：宿主该给的是一个 <see cref="System.Text.Json.Serialization.Metadata.JsonTypeInfo{T}"/>。</summary>
    public static void RequireTypeInfo(string typeName, System.Text.Json.Serialization.Metadata.JsonTypeInfo? typeInfo)
    {
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) return;   // JIT：反射可用
        if (typeInfo is not null) return;                                                   // 宿主已交元数据：零反射

        throw new PlatformNotSupportedException(
            $"MySQL 状态存储 {typeName} 在 Native AOT 下需要 JSON 序列化元数据：请设置 " +
            $"MySqlStateRepository<{typeName}>.DefaultTypeInfo = <source-gen 上下文>.Default.{typeName}，" +
            "或把它作为构造参数传进来。AOT 下反射式 JSON 被关闭，不交元数据会在每次落库时抛 " +
            "「Reflection-based serialization has been disabled」——那是在 Actor 提交路径上，" +
            "表现为所有经济操作提交失败。详见 README「Native AOT 发布件」小节。");
    }

    /// <summary>分区状态仓储：分区体类型是运行时才知道的，所以宿主要交的是带 resolver 的 Options。</summary>
    public static void RequireJsonOptions(string typeName, System.Text.Json.JsonSerializerOptions? options)
    {
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) return;
        if (options is not null) return;

        throw new PlatformNotSupportedException(
            $"MySQL 分区状态存储 {typeName} 在 Native AOT 下需要 JSON 序列化元数据：分区体的类型由 " +
            "BodyTypeOf(partition) 在运行时给出，所以要交带 resolver 的序列化配置，设置 " +
            $"MySqlPartitionedStateRepository<{typeName}>.DefaultJsonOptions = <source-gen 上下文>.Default.Options，" +
            "或把它作为构造参数传进来。AOT 下反射式 JSON 被关闭，不交元数据会在每次落库时抛 " +
            "「Reflection-based serialization has been disabled」——那是在 Actor 提交路径上，" +
            "表现为所有经济操作提交失败。详见 README「Native AOT 发布件」小节。");
    }
}
