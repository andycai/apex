namespace Apex.Hosting;

/// <summary>
/// 宿主的旋钮：观察窗、统计周期、日志出口、要不要接管信号。
///
/// 这里**没有**环境变量读取。读环境变量是部署形态（systemd / K8s / 裸跑）的事，
/// 框架一旦自己去读，业务仓换部署方式就得改框架——而框架不该知道部署方式。
/// </summary>
public sealed class HostOptions
{
    /// <summary>
    /// 摘流之后、停传输之前等多久。给探针轮询到 503 与负载均衡摘节点留时间。
    /// 默认 0：本地调试不该多等。生产建议 5000ms，否则滚动重启时新连接会打到正在关的节点上。
    /// </summary>
    public TimeSpan GracePeriod { get; init; } = TimeSpan.Zero;

    /// <summary>周期统计的间隔。<see cref="TimeSpan.Zero"/> 表示不打印。</summary>
    public TimeSpan StatsInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 是否接管 SIGTERM / SIGINT。测试里通常关掉：否则一次 Ctrl-C 会把同进程里
    /// 正在跑的自测宿主也摘流，失败原因看起来像产品坏了。
    /// </summary>
    public bool HandleSignals { get; init; } = true;

    /// <summary>
    /// 日志出口。框架不引日志库：宿主给一个函数就够了，接 Console、Serilog 还是
    /// 结构化管道由部署决定；框架只保证「该说的都说了」。
    /// </summary>
    public Action<string> Log { get; init; } = Console.WriteLine;
}

/// <summary>
/// 进程退出码。运维面唯一不会被人忽略的信号——日志可以没人看，退出码一定会被编排读到。
/// </summary>
public static class HostExitCodes
{
    /// <summary>排空完成，正常退出。</summary>
    public const int Ok = 0;

    /// <summary>
    /// 排空超时：还有在途写入没落库。滚动重启必须把它当失败——
    /// 否则「丢数据」与「重启成功」在编排眼里是同一件事。
    /// </summary>
    public const int DrainTimeout = 2;

    /// <summary>
    /// 本进程失去了节点归属租约：在途写入已经排空、端口已经关掉，但这次退出**不是**「滚动重启成功」。
    /// 编排看见它就该知道「这台机器不该再服务这批玩家」——否则一次被接管的退出会被当成正常重启，
    /// 编排按原节奏把它再拉起来，而它一启动就会被新持有者顶回去，来回抖。
    /// </summary>
    public const int LeaseLost = 3;
}
