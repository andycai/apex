using Apex.Sessions;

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
    /// 单次命令的超时。所有命令（含 Lua）都受它约束：超时就是抛异常，由调用方按各自的故障姿态处置
    /// （去重表拒绝执行、配额表放行、分布表按「不知道」处理）。
    /// </summary>
    public TimeSpan OperationTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 去重条目存活多久。窗口从占位那一刻开始，完成时再从完成那一刻重起算一次
    /// （让重放有一个完整窗口的寿命）；**重放本身不续期**——续期会让一个持续重试的
    /// 幂等键永远不过期，等于没有窗口。
    /// </summary>
    public TimeSpan DedupeTtl { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 窗口过后条目还留多久当「墓碑」。窗口外的同键重发必须被拒（D1），但 Redis 的键
    /// 有 TTL，键一消失同键就被当成第一次再执行——那不是「窗口外拒绝」，是「窗口外双扣」。
    ///
    /// <para>
    /// 所以过期条目改成先标墓碑、再留一段时间：<c>窗口内 = 重放</c>、
    /// <c>窗口外且墓碑还在 = Expired（可重试错误）</c>、<c>墓碑也没了 = 只能重新执行</c>。
    /// 第三段是存储有界的必然，默认 10 分钟覆盖客户端对账 + 换键重提的典型时长。
    /// 墓碑只留 <c>expires</c> 字段（响应帧在判定过期时删掉），成本是一个小 hash。
    /// </para>
    /// <para>
    /// 默认值直接引用 <see cref="RequestDeduplicator.DefaultExpiryRetention"/>：进程内表与 Redis
    /// 必须用同一条时间界（<c>window + retain</c>），**不要**在这里另写一个常量。
    /// </para>
    /// </summary>
    public TimeSpan DedupeExpiryRetention { get; set; } = RequestDeduplicator.DefaultExpiryRetention;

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
        if (DedupeExpiryRetention <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(DedupeExpiryRetention),
                "DedupeExpiryRetention 必须为正数：0 等于「窗口一过就允许重新执行」，那是 D1 明确拒绝的");
    }
}
