using MySqlConnector;

namespace Apex.Persistence.MySql;

/// <summary>
/// MySQL 适配器的连接与表名约定。与 <c>MongoOptions</c> 一一对应，方便两个实现互相替换时只改一处。
/// </summary>
public sealed class MySqlOptions
{
    /// <summary>连接串。库必须在里面（<c>Database=</c>）：适配器不会自己 <c>USE</c>。</summary>
    public string ConnectionString { get; init; } = "Server=127.0.0.1;Port=3306;User ID=root;Database=apex";

    /// <summary>
    /// 表名前缀，最终表名是 <c>{prefix}_state_{type}</c> / <c>{prefix}_partition</c> / …
    /// 只允许 <c>[A-Za-z0-9_]</c>：表名不能参数化，只能靠白名单挡注入。
    /// </summary>
    public string TablePrefix { get; init; } = "apex";

    /// <summary>
    /// 单次操作超时。没有它，驱动在连不上/等元数据锁时会一直挂着，Actor 的落库永远不返回。
    /// 同时用作 <c>ConnectionTimeout</c> 与 <c>DefaultCommandTimeout</c>。
    /// </summary>
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 连接池上限。语义与 <c>MongoOptions.MaxConnectionPoolSize</c> 相同：上千个 Actor 同一轮 flush
    /// 时，真正的解法是跨 Actor 合批，抬池只能缓解。
    /// </summary>
    public int MaxPoolSize { get; init; } = 100;

    /// <summary>
    /// 表结构版本记在**状态表的一行**（<c>id = "__schema"</c>）上，而不是单独的
    /// <c>{prefix}_schema</c> 表。默认 <c>false</c>：独立账本表更干净（业务表会被删、会被重建，
    /// 版本记录不该跟着消失）。
    /// <para>
    /// 打开它的唯一理由是部署环境不批新表：只给了既有几张表的 DDL 权限时，独立账本表建不出来，
    /// 而"永远手工迁移"意味着版本号迟早和代码不一致，且没人能证明一致。
    /// </para>
    /// <para>
    /// 代价：状态表被 DROP 重建时，状态**和**版本记录一起没了，那时
    /// <c>SchemaTooNewException</c> 的保护也一起失效（库看起来比代码旧）。选它就要接受这一条。
    /// </para>
    /// </summary>
    public bool SchemaVersionOnStateTable { get; init; }
}

/// <summary>
/// 连接串的唯一构造点。所有适配器都从这里拿连接串，避免「某个类忘了设超时」这种不对称。
/// </summary>
internal static class MySqlSession
{
    /// <summary>
    /// <para>
    /// <c>UseAffectedRows = true</c> 是本适配器**正确性的一部分**，不是调优项。
    /// </para>
    /// <para>
    /// MySqlConnector 默认 <c>false</c>（等价于 MySQL 的 CLIENT_FOUND_ROWS）：一条没有实际改动数据的
    /// <c>UPDATE</c> 也会报「1 行受影响」。而分区写入用
    /// <c>INSERT … ON DUPLICATE KEY UPDATE … IF(version &lt;= @expected, …)</c> 做乐观锁，
    /// 「版本对不上就一个字段都不改」正是冲突时发生的事——在 found-rows 语义下它会报 1，
    /// 冲突被当成成功，静默丢写。改成 changed-rows 之后：插入 1、更新 2、什么都没改 0。
    /// （MySQL 手册原话：<i>1 if the row is inserted as a new row, 2 if an existing row is updated,
    /// and 0 if an existing row is set to its current values</i>。）
    /// </para>
    /// </summary>
    internal static MySqlConnectionStringBuilder Builder(MySqlOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ConnectionString))
            throw new ArgumentException("MySqlOptions.ConnectionString 不能为空", nameof(options));

        var builder = new MySqlConnectionStringBuilder(options.ConnectionString);
        var seconds = (uint)Math.Max(1, (int)Math.Ceiling(options.OperationTimeout.TotalSeconds));
        builder.ConnectionTimeout = seconds;
        // 命令超时比操作超时多 1 秒：OperationTimeout 由 LinkedTimeout 的 CTS 执行，
        // 两条计时同时到点会让「是谁先到的」变成竞态——有时抛 OperationCanceledException、
        // 有时抛驱动的 MySqlException，上层就没法稳定区分「我方超时」与「调用方取消」。
        // 留一秒余量，CTS 稳定先到。
        builder.DefaultCommandTimeout = seconds + 1;
        if (options.MaxPoolSize > 0) builder.MaximumPoolSize = (uint)options.MaxPoolSize;
        builder.UseAffectedRows = true;
        return builder;
    }

    internal static string ConnectionString(MySqlOptions options) => Builder(options).ConnectionString;

    /// <summary>
    /// 写进库的时间一律是 UTC，并且以 <see cref="DateTimeKind.Unspecified"/> 交给驱动：
    /// MySQL 的 <c>DATETIME</c> 不存时区，驱动对 <c>Local</c> 的处理又随版本变化，
    /// 显式去掉 Kind 才能保证「读回来的是什么就是什么」。读的时候反过来补上 Utc。
    /// </summary>
    internal static DateTime Utc(DateTimeOffset value) => Utc(value.UtcDateTime);

    internal static DateTime Utc(DateTime value) => DateTime.SpecifyKind(
        value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime(), DateTimeKind.Unspecified);

    internal static DateTime UtcNow() => DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);

    /// <summary>
    /// 读回来补上 Utc。注意返回的是 <see cref="DateTime"/>，而 <c>AuditEntry.AtUtc</c>、
    /// <c>BattleRecording.RecordedAtUtc</c>、<c>TimerFired</c> 那边是 <see cref="DateTimeOffset"/>——
    /// 类型边界不一样，调用点要显式包一层 <c>new DateTimeOffset(...)</c>，不能靠隐式转换糊过去。
    /// </summary>
    internal static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>
    /// 调用方的 ct 和操作超时取先到者：两边都要生效。
    /// 实现只有一份，在两个适配器共享的 <see cref="PersistenceSkeleton"/> 里；这里保留个短名字，
    /// 是因为 21 个调用点都在这个工程里，没必要每个都写全限定名。
    /// </summary>
    internal static CancellationTokenSource LinkedTimeout(CancellationToken ct, TimeSpan timeout)
        => PersistenceSkeleton.LinkedTimeout(ct, timeout);

    internal static MySqlParameter Param(string name, MySqlDbType type, object? value)
        => new(name, type) { Value = value ?? DBNull.Value };
}
