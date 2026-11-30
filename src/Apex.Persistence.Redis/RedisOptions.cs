namespace Apex.Persistence.Redis;

/// <summary>
/// Redis 连接与超时。和 <c>MongoOptions</c>/<c>MySqlOptions</c> 一个形状：可改的公开属性 + 显式校验，
/// 校验放在这里而不是散在宿主里，是为了「配错就在启动时失败」只写一遍。
/// </summary>
public sealed class RedisOptions
{
    /// <summary>StackExchange.Redis 连接串，如 <c>127.0.0.1:6379</c> 或 <c>redis:6379,password=x</c>。</summary>
    public string ConnectionString { get; set; } = "127.0.0.1:6379";

    /// <summary>
    /// 所有键的前缀。多个环境共用一个 Redis 实例时必须分开：
    /// 去重表撞键的后果是「别的环境的请求被当成重放」，症状只在灰度时出现。
    /// </summary>
    public string KeyPrefix { get; set; } = "apex";

    /// <summary>
    /// 单次命令的超时。它同时是「租约时长必须大于单次操作超时」那条校验的输入，
    /// 所以别把它调得比租约还大——那等于允许一次续租拖到租约过期之后才返回。
    /// </summary>
    public TimeSpan OperationTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>去重条目存活多久。等于重放窗口：过了这个点的重发会被当成新请求执行。</summary>
    public TimeSpan DedupeTtl { get; set; } = TimeSpan.FromMinutes(2);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
            throw new ArgumentException("RedisOptions.ConnectionString 不能为空", nameof(ConnectionString));
        if (string.IsNullOrWhiteSpace(KeyPrefix))
            throw new ArgumentException("RedisOptions.KeyPrefix 不能为空", nameof(KeyPrefix));
        if (OperationTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(OperationTimeout), "OperationTimeout 必须为正数");
        if (DedupeTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(DedupeTtl), "DedupeTtl 必须为正数");
    }
}
