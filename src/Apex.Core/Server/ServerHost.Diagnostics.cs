namespace Apex.Server;

public sealed partial class ServerHost
{
    /// <summary>
    /// 是否已开始摘流。编排系统（/healthz、负载均衡）据此把本节点从池里摘掉，
    /// 而不是等传输层真的关掉——这中间那几个 RTT 正是「新连接打到正在退出的进程上」的窗口。
    /// </summary>
    public bool IsDraining => _stopping;

    /// <summary>
    /// 摘流：只置标志，不停传输也不排空。给编排系统一个观察窗（先让探针回 503、让负载均衡
    /// 把节点摘掉），随后再调 <see cref="StopAsync"/> 停传输并排空。重复调用无副作用。
    /// 摘流期间已经连上的连接照常收发：砍掉它们等于把正在玩的人踢下线，那不是停机，是事故。
    /// </summary>
    public void BeginDraining()
    {
        lock (_stopGate) _stopping = true;
    }

    public event Action<Exception>? Error;

    /// <summary>
    /// 预期内的拒绝（连接超限、慢消费者被踢）。它们不是程序缺陷，但运维必须看得见。
    /// 和 <see cref="Error"/> 分开：混在一起时，告警要么被正常拒绝刷爆，要么把真异常一起降级。
    /// <para>
    /// 没订阅方时不再静默丢：框架会把这条写到 stderr 并计入 <see cref="NoticesUnsubscribed"/>。
    /// 线上最常见的形态恰恰是「订阅忘了接上」——那时所有拒绝都安静地发生，只有计数能揭出来。
    /// </para>
    /// </summary>
    public event Action<string>? Notice;

    private long _noticesRaised;
    private long _noticesUnsubscribed;
    private long _noticeSinkFailures;

    /// <summary>框架抛出的 Notice 条数，不论有没有人订阅。</summary>
    public long NoticesRaised => Interlocked.Read(ref _noticesRaised);

    /// <summary>抛出去时没有任何订阅方的 Notice 条数（改造前这些是静默丢的）。</summary>
    public long NoticesUnsubscribed => Interlocked.Read(ref _noticesUnsubscribed);

    /// <summary>订阅方自己抛异常的次数。异常被隔离在单个订阅者内，不影响其他订阅者收到这条。</summary>
    public long NoticeSinkFailures => Interlocked.Read(ref _noticeSinkFailures);

    /// <summary>
    /// 抛一条 Notice。所有出口都必须走这里：直接对事件取 <c>?.Invoke</c> 会绕过计数与兜底日志，
    /// 于是「没人订阅」就又变回静默丢（这是 S0-3 的根因）。
    /// </summary>
    private void Notify(string text)
    {
        Interlocked.Increment(ref _noticesRaised);
        if (Notice is not { } sinks)
        {
            // 静默丢是这里唯一不能接受的选项：拒绝发生了，总得在某个地方留下痕迹。
            Interlocked.Increment(ref _noticesUnsubscribed);
            Console.Error.WriteLine($"[notice] {text}");
            return;
        }
        // 逐个订阅者兜底：一个坏订阅者不该让别人的告警消失，也不该让业务路径抛出。
        foreach (var one in sinks.GetInvocationList())
        {
            try { ((Action<string>)one)(text); }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _noticeSinkFailures);
                Console.Error.WriteLine($"[notice] 订阅方抛出异常（其余订阅方照常收到）：{ex.GetType().Name}: {ex.Message}（{text}）");
            }
        }
    }
}
