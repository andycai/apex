using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace NexTs.Diagnostics;

/// <summary>
/// 框架唯一的仪器入口：一条 <see cref="ActivitySource"/> 串起「收包 → 路由 → handler → 落库」，
/// 一组 <see cref="Meter"/> 指标回答「哪个 handler 慢、哪个 Actor 积压、落库抖不抖」。
/// <para>
/// 为什么放在 <c>NexTs.Core</c> 而不是单独的 <c>NexTs.Diagnostics</c> 工程：插桩点全在热路径里
/// （<c>Session</c> / <c>ServerHost</c> / <c>Actor</c> / 仓储）。若仪器住在另一个程序集，
/// Core 就必须引用它——而 Core 是零依赖基底，这条规则比「仪器该独立成包」更硬。
/// 所以：<b>产生端在 Core，消费端在 <c>src/NexTs.Diagnostics</c></b>（<c>ILogSink</c>、
/// 控制台导出、MeterListener 快照）。两边共享的只有这里的静态字段。
/// </para>
/// <para>
/// 没有监听者时开销：<see cref="ActivitySource.StartActivity(string)"/> 与
/// <c>Counter.Add</c> 都是「检查一个布尔/调用一个空委托」的量级，不分配。
/// 这条性质是热路径能用它的前提——不要在这里加字符串插值或装箱。
/// </para>
/// </summary>
public static class NexTsTelemetry
{
    /// <summary>跟踪源名。运维侧订阅这个名字即可拿到全链路。</summary>
    public const string SourceName = "NexTs";

    /// <summary>指标源名。</summary>
    public const string MeterName = "NexTs";

    public static readonly ActivitySource Source = new(SourceName, "1.0.0");

    public static readonly Meter Meter = new(MeterName, "1.0.0");

    /// <summary>handler 单次耗时（毫秒），tag <c>msg_id</c> 与 <c>outcome</c>（ok / error）。</summary>
    public static readonly Histogram<double> HandlerDuration =
        Meter.CreateHistogram<double>("nexts.handler.duration", unit: "ms",
            description: "单个消息从进入管线到产出响应的时间");

    /// <summary>落库耗时（毫秒），tag <c>kind</c>（actor 种类）与 <c>outcome</c>。</summary>
    public static readonly Histogram<double> PersistDuration =
        Meter.CreateHistogram<double>("nexts.persist.duration", unit: "ms",
            description: "一次状态写入往返存储的时间");

    /// <summary>Actor 邮箱积压深度。投递时记录，回答「谁在排队」。</summary>
    public static readonly Histogram<int> MailboxDepth =
        Meter.CreateHistogram<int>("nexts.actor.mailbox_depth", unit: "{item}",
            description: "投递瞬间邮箱里还没处理的消息数");

    /// <summary>在飞 RPC 数（已发出、未收到响应）。</summary>
    public static readonly UpDownCounter<long> InFlightRpc =
        Meter.CreateUpDownCounter<long>("nexts.rpc.in_flight", unit: "{request}",
            description: "已发出但还没收到响应的 RPC 数");

    public static readonly Counter<long> RateLimited =
        Meter.CreateCounter<long>("nexts.session.rate_limited", unit: "{request}",
            description: "被限速拒绝的请求数");

    public static readonly Counter<long> Kicked =
        Meter.CreateCounter<long>("nexts.session.kicked", unit: "{session}",
            description: "被顶号踢下线的连接数");

    public static readonly Counter<long> SlowConsumerDropped =
        Meter.CreateCounter<long>("nexts.session.slow_consumer", unit: "{session}",
            description: "因发送队列堵塞被断开的连接数");

    public static readonly Counter<long> PushDropped =
        Meter.CreateCounter<long>("nexts.push.dropped", unit: "{frame}",
            description: "出站推送队列满而被丢弃的帧数（连接还在，只是跟不上）");

    public static readonly Counter<long> OutboxApplied = Meter.CreateCounter<long>(
        "nexts.outbox.applied", unit: "{op}", description: "外部副作用投递成功并删掉记录的笔数");

    public static readonly Counter<long> OutboxFailed = Meter.CreateCounter<long>(
        "nexts.outbox.failed", unit: "{op}", description: "外部副作用投递失败、留待重试的笔数");

    public static readonly Counter<long> OutboxDiscarded = Meter.CreateCounter<long>(
        "nexts.outbox.discarded", unit: "{op}",
        description: "恢复时因状态版本没到而丢弃的笔数（写 outbox 后崩溃，那笔操作从未发生）");

    public static readonly Counter<long> PersistFailures =
        Meter.CreateCounter<long>("nexts.actor.persist_failures", unit: "{failure}",
            description: "后台落库失败次数（内存状态可能已领先于库，数据正在丢）");

    /// <summary>
    /// 客户端上报的战斗摘要与服务端重算不一致的次数。正常恒为 0；
    /// 一旦上升，要么是客户端改了数值，要么是两端规则/定点实现已经开始漂移——
    /// 后者的表现与前者完全一样，所以这个计数器必须能单独看到，不能只看日志。
    /// </summary>
    public static readonly Counter<long> BattleMismatch =
        Meter.CreateCounter<long>("nexts.battle.mismatch", unit: "{battle}",
            description: "客户端上报的战斗摘要与服务端重算不一致的场次");

    /// <summary>开一条 handler 跟踪。没有监听者时返回 null，调用方必须判空。</summary>
    public static Activity? StartHandler(int msgId, long uid)
    {
        if (!Source.HasListeners()) return null;
        var activity = Source.StartActivity("handler", ActivityKind.Server);
        if (activity is null) return null;
        activity.SetTag("nexts.msg_id", msgId);
        if (uid != 0) activity.SetTag("nexts.uid", uid);
        return activity;
    }

    /// <summary>开一条落库跟踪。没有监听者时返回 null。</summary>
    public static Activity? StartPersist(string kind, string actorId)
    {
        if (!Source.HasListeners()) return null;
        var activity = Source.StartActivity("persist", ActivityKind.Client);
        if (activity is null) return null;
        activity.SetTag("nexts.actor_kind", kind);
        activity.SetTag("nexts.actor_id", actorId);
        return activity;
    }
}
