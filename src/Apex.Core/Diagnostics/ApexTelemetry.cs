using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Apex.Diagnostics;

/// <summary>
/// 框架唯一的仪器入口：一条 <see cref="ActivitySource"/> 串起「收包 → 路由 → handler → 落库」，
/// 一组 <see cref="Meter"/> 指标回答「哪个 handler 慢、哪个 Actor 积压、落库抖不抖」。
/// <para>
/// 为什么放在 <c>Apex.Core</c> 而不是单独的 <c>Apex.Diagnostics</c> 工程：插桩点全在热路径里
/// （<c>Session</c> / <c>ServerHost</c> / <c>Actor</c> / 仓储）。若仪器住在另一个程序集，
/// Core 就必须引用它——而 Core 是零依赖基底，这条规则比「仪器该独立成包」更硬。
/// 所以：<b>产生端在 Core，消费端在 <c>src/Apex.Diagnostics</c></b>（<c>ILogSink</c>、
/// 控制台导出、MeterListener 快照）。两边共享的只有这里的静态字段。
/// </para>
/// <para>
/// 没有监听者时开销：<see cref="ActivitySource.StartActivity(string)"/> 与
/// <c>Counter.Add</c> 都是「检查一个布尔/调用一个空委托」的量级，不分配。
/// 这条性质是热路径能用它的前提——不要在这里加字符串插值或装箱。
/// </para>
/// </summary>
public static class ApexTelemetry
{
    /// <summary>跟踪源名。运维侧订阅这个名字即可拿到全链路。</summary>
    public const string SourceName = "Apex";

    /// <summary>指标源名。</summary>
    public const string MeterName = "Apex";

    public static readonly ActivitySource Source = new(SourceName, "1.0.0");

    public static readonly Meter Meter = new(MeterName, "1.0.0");

    /// <summary>handler 单次耗时（毫秒），tag <c>msg_id</c> 与 <c>outcome</c>（ok / error）。</summary>
    public static readonly Histogram<double> HandlerDuration =
        Meter.CreateHistogram<double>("apex.handler.duration", unit: "ms",
            description: "单个消息从进入管线到产出响应的时间");

    /// <summary>落库耗时（毫秒），tag <c>kind</c>（actor 种类）与 <c>outcome</c>。</summary>
    public static readonly Histogram<double> PersistDuration =
        Meter.CreateHistogram<double>("apex.persist.duration", unit: "ms",
            description: "一次状态写入往返存储的时间");

    /// <summary>Actor 邮箱积压深度。投递时记录，回答「谁在排队」。</summary>
    public static readonly Histogram<int> MailboxDepth =
        Meter.CreateHistogram<int>("apex.actor.mailbox_depth", unit: "{item}",
            description: "投递瞬间邮箱里还没处理的消息数");

    /// <summary>在飞 RPC 数（已发出、未收到响应）。</summary>
    public static readonly UpDownCounter<long> InFlightRpc =
        Meter.CreateUpDownCounter<long>("apex.rpc.in_flight", unit: "{request}",
            description: "已发出但还没收到响应的 RPC 数");

    /// <summary>
    /// 节点级在途上限挡回去的请求数（503）。
    /// 与 <see cref="RateLimited"/>（429）分开：一个要退避重试，一个要换节点或扩容。
    /// </summary>
    public static readonly Counter<long> Shed = Meter.CreateCounter<long>(
        "apex.request.shed", unit: "{request}", description: "在途达上限被直接拒绝的请求数");

    /// <summary>
    /// 协议版本闸挡回去的请求数（426）。只在灰度窗口里应当非零。
    /// 与 <see cref="RateLimited"/>（429）分开：一个重试没用（要更新客户端），一个重试有用。
    /// </summary>
    public static readonly Counter<long> Forwarded = Meter.CreateCounter<long>(
        "apex.request.forwarded", unit: "{request}", description: "转给 owner 节点的请求数");

    public static readonly Counter<long> ProtocolRejected = Meter.CreateCounter<long>(
        "apex.protocol.rejected", unit: "{request}", description: "客户端协议版本理解不了的消息数");

    public static readonly Counter<long> RateLimited =
        Meter.CreateCounter<long>("apex.session.rate_limited", unit: "{request}",
            description: "被限速拒绝的请求数");

    public static readonly Counter<long> Kicked =
        Meter.CreateCounter<long>("apex.session.kicked", unit: "{session}",
            description: "被顶号踢下线的连接数");

    public static readonly Counter<long> SlowConsumerDropped =
        Meter.CreateCounter<long>("apex.session.slow_consumer", unit: "{session}",
            description: "因发送队列堵塞被断开的连接数");

    public static readonly Counter<long> PushDropped =
        Meter.CreateCounter<long>("apex.push.dropped", unit: "{frame}",
            description: "出站推送队列满而被丢弃的帧数（连接还在，只是跟不上）");

    /// <summary>
    /// 登记瞬间去重表里的条目数。<see cref="Histogram{T}"/> 而不是 gauge：
    /// 这里没有后台采样循环（见 RequestDeduplicator 的容量闸门），
    /// 数字就是在「一次请求被记下来」那一刻量的。峰值接近容量上限，就是该调容量的时机。
    /// </summary>
    public static readonly Histogram<int> DedupeEntries =
        Meter.CreateHistogram<int>("apex.dedupe.entries", unit: "{item}",
            description: "登记一条新请求时去重表里的条目数（峰值反映离容量上限还有多远）");

    /// <summary>
    /// 因表满被挤掉的**已完成**条目。非 0 不是错误：它只说明配置的重放窗口
    /// 在实际吞吐下退化成「最近 N 条」，有效窗口 = Capacity / 每秒请求数。
    /// </summary>
    public static readonly Counter<long> DedupeEvicted =
        Meter.CreateCounter<long>("apex.dedupe.evicted", unit: "{request}",
            description: "去重表满而挤掉的已完成响应数（重放窗口被容量压缩，不是错误）");

    /// <summary>
    /// 因表里全是在执行的条目而放弃登记的请求数。**非 0 就是缺陷信号**：
    /// 这些请求没有任何重放保护，客户端重发会真的再执行一次。
    /// 两个成因：并发在飞超过容量，或者大量 handler 挂住不返回。
    /// </summary>
    public static readonly Counter<long> DedupeDropped =
        Meter.CreateCounter<long>("apex.dedupe.dropped", unit: "{request}",
            description: "未获重放保护的请求数（并发在飞超过去重容量或 handler 挂住，非 0 即缺陷）");

    /// <summary>
    /// 窗口外的同键重发（D1：不重放、也不重新执行，回可重试错误）。非 0 说明有客户端
    /// 在拿已经出窗口的幂等键重试——该查它的重试节奏，而不是去查去重表。
    /// </summary>
    public static readonly Counter<long> DedupeExpired =
        Meter.CreateCounter<long>("apex.dedupe.expired", unit: "{request}",
            description: "窗口外同键重发被拒的次数（可重试错误，不重新执行）");

    public static readonly Counter<long> OutboxApplied = Meter.CreateCounter<long>(
        "apex.outbox.applied", unit: "{op}", description: "外部副作用投递成功并删掉记录的笔数");

    public static readonly Counter<long> OutboxFailed = Meter.CreateCounter<long>(
        "apex.outbox.failed", unit: "{op}", description: "外部副作用投递失败、留待重试的笔数");

    public static readonly Counter<long> OutboxDiscarded = Meter.CreateCounter<long>(
        "apex.outbox.discarded", unit: "{op}",
        description: "恢复时因状态版本没到而丢弃的笔数（写 outbox 后崩溃，那笔操作从未发生）");

    public static readonly Counter<long> PersistFailures =
        Meter.CreateCounter<long>("apex.actor.persist_failures", unit: "{failure}",
            description: "后台落库失败次数（内存状态可能已领先于库，数据正在丢）");

    /// <summary>仓储调用因瞬时故障重试的次数。它突然上涨时，落库延迟与失败率会一起抬头。</summary>
    public static readonly Counter<long> PersistenceRetries =
        Meter.CreateCounter<long>("apex.persist.retries", unit: "{retry}",
            description: "仓储调用遇到瞬时故障后的重试次数");

    /// <summary>熔断窗口内被直接拒绝的仓储调用数（没有发生任何往返）。</summary>
    public static readonly Counter<long> PersistenceCircuitOpen =
        Meter.CreateCounter<long>("apex.persist.circuit_open", unit: "{call}",
            description: "因熔断被快速失败的仓储调用数");

    /// <summary>
    /// 被看门狗点名的 Actor 次数（一条消息在一个 Actor 里待超过阈值）。
    /// 正常恒为 0；上升 = 某个 handler 里有同步等待、死循环，或者一次查询慢到 30s 以上。
    /// </summary>
    public static readonly Counter<long> ActorStuck =
        Meter.CreateCounter<long>("apex.actor.stuck", unit: "{actor}",
            description: "一条消息在 Actor 内停留超过看门狗阈值的次数");

    /// <summary>
    /// 客户端上报的战斗摘要与服务端重算不一致的次数。正常恒为 0；
    /// 一旦上升，要么是客户端改了数值，要么是两端规则/定点实现已经开始漂移——
    /// 后者的表现与前者完全一样，所以这个计数器必须能单独看到，不能只看日志。
    /// </summary>
    public static readonly Counter<long> BattleMismatch =
        Meter.CreateCounter<long>("apex.battle.mismatch", unit: "{battle}",
            description: "客户端上报的战斗摘要与服务端重算不一致的场次");

    /// <summary>
    /// 录像写失败。正常恒为 0。
    ///
    /// <para>
    /// 单独一个计数器的理由：录像丢失是**延迟暴露**的失败——今天丢了没人知道，
    /// 三个月后玩家申诉才发现那场战斗查不清。不埋一个当场就能报警的指标，
    /// 这个功能会一直「看起来在工作」。
    /// </para>
    /// </summary>
    public static readonly Counter<long> BattleRecordingFailed =
        Meter.CreateCounter<long>("apex.battle.recording_failed", unit: "{battle}",
            description: "战斗录像写入失败的场次（正常恒为 0，上升意味着申诉时查不到原始证据）");

    /// <summary>
    /// 审计写入失败的次数。
    /// <para>
    /// 正常恒 0。它非 0 的含义很具体：「有运维动作没有留下记录」。
    /// 因为审计是只追加的不能让运维动作等它，所以失败只能计数而不能回滚。
    /// </para>
    /// </summary>
    public static readonly Counter<long> AuditFailed =
        Meter.CreateCounter<long>("apex.audit.failed", unit: "{entry}",
            description: "审计落地失败的条数（非 0 表示有运维动作没有被记录下来）");

    /// <summary>
    /// 每个密钥编号验过的票数（标签 <c>kid</c>）。
    /// <para>
    /// 轮换能不能收尾就看它：旧编号归零 = 再没有存量票是它签的，可以删钥匙。
    /// 没有这个计数，旧钥匙只能“永远先留着”，而那等于从未轮换过。
    /// 只在全部验签/验期/吐销检查通过后计数——伪造票也把旧编号顶上去，会让收尾判断错方向。
    /// </para>
    /// </summary>
    public static readonly Counter<long> TokenKidUsed =
        Meter.CreateCounter<long>("apex.token.kid_used", unit: "{token}",
            description: "各密钥编号验过的票数；旧编号归零即可下线该密钥");

    /// <summary>
    /// 票里带的编号不在当前密钥环里的次数。
    /// <para>
    /// 这个数上一跳就该报警：它最常见的成因不是伪造，而是「刚轮换完，某台机器没收到新配置」，
    /// 表现就是那片玩家突然全部登不上。当成伪造来看，排查会往安全方向跑偏。
    /// </para>
    /// </summary>
    public static readonly Counter<long> TokenUnknownKid =
        Meter.CreateCounter<long>("apex.token.unknown_kid", unit: "{token}",
            description: "票里的密钥编号不在当前密钥环里的次数（轮换后配置未下发会表现为大面积掉线）");

    /// <summary>开一条 handler 跟踪。没有监听者时返回 null，调用方必须判空。</summary>
    public static Activity? StartHandler(int msgId, long uid)
    {
        if (!Source.HasListeners()) return null;
        var activity = Source.StartActivity("handler", ActivityKind.Server);
        if (activity is null) return null;
        activity.SetTag("apex.msg_id", msgId);
        if (uid != 0) activity.SetTag("apex.uid", uid);
        return activity;
    }

    /// <summary>开一条落库跟踪。没有监听者时返回 null。</summary>
    public static Activity? StartPersist(string kind, string actorId)
    {
        if (!Source.HasListeners()) return null;
        var activity = Source.StartActivity("persist", ActivityKind.Client);
        if (activity is null) return null;
        activity.SetTag("apex.actor_kind", kind);
        activity.SetTag("apex.actor_id", actorId);
        return activity;
    }
}
