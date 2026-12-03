using System.Globalization;
using System.Text;
using Apex.Server;

namespace Apex.Diagnostics;

/// <summary>
/// 把一份快照写成 Prometheus 文本格式（<c>text/plain; version=0.0.4</c>）。
///
/// <para>
/// 为什么要有这一层：<c>/metrics</c> 原来的 JSON 是给人和脚本看的，
/// 接 Grafana 时要么写一个导出器，要么每加一个字段就改一次仪表盘。文本格式是抓取端的通用语。
/// </para>
///
/// <para>
/// <b>这些百分位不是直方图</b>：<c>apex.*_p99_ms</c> 来自 512 个样本的环形缓冲，
/// 是「本进程最近这窗口里的 p99」，不能跨实例求和、也不能算跨时间的分位数。
/// 需要那种语义就该用直方图桶（<c>_bucket</c> + <c>le</c>），代价是每个消息号 × 每个桶一条时间线，
/// 2000 个消息号就是几万条——对游戏服来说不划算。这里选择「可读、便宜、不可聚合」，并把限制写在 HELP 里。
/// </para>
/// </summary>
public static class PrometheusText
{
    /// <summary>抓取端要的 Content-Type。version 必须带上，否则老抓取器会按 0.0.1 解析。</summary>
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    /// <summary>
    /// 写出全部指标。字段顺序固定（先计数、后延迟），方便断言与 diff。
    /// </summary>
    /// <param name="report">指标快照。</param>
    /// <param name="counters">连接/帧级计数；不给就只出 handler 与落库部分。</param>
    public static string Write(MetricsReport report, ServerCounters? counters = null)
    {
        var sb = new StringBuilder(1024);

        if (counters is { } c)
        {
            // 计数器一律带 _total 后缀：Prometheus 的 rate() 靠这个约定识别「只增」。
            Gauge(sb, "apex_connections", "当前在线连接数（含未认证）", c.Connections);
            Counter(sb, "apex_connections_accepted_total", "累计接受的连接数", c.Accepted);
            Counter(sb, "apex_connections_rejected_overflow_total",
                "因在线数或未认证名额满而被拒的连接", c.RejectedOverflow);
            Counter(sb, "apex_connections_rejected_unauthenticated_total",
                "超过 SECONDS_TO_AUTH 仍未完成鉴权的连接", c.RejectedUnauthenticated);
            Counter(sb, "apex_sessions_rate_limited_total",
                "被每连接令牌桶削掉的请求（429，只削热点消息号）", c.RateLimited);
            Counter(sb, "apex_push_dropped_total",
                "推送队列满而丢弃的推送（慢消费者）", c.SlowConsumerDropped);
            Counter(sb, "apex_frames_total", "累计处理的入站帧", c.Frames);
            Counter(sb, "apex_allocated_bytes_total",
                "进程内累计分配字节（除以 apex_frames_total 得每帧分配，是「有没有新分配热点」的唯一硬指标）",
                c.AllocatedBytes);
            // 503 与 429 是两件事：前者是节点级在途上限（不分消息号），后者是每连接每消息号配额。
            Counter(sb, "apex_request_shed_total",
                "节点级在途上限拒绝的请求（503）", c.Shed);
            // 转发的两个数必须成对出现：只有失败数时，分不清「没配转发」和「配了但全失败」。
            Counter(sb, "apex_request_forwarded_total", "成功转给 owner 节点的请求", c.Forwarded);
            Counter(sb, "apex_request_forward_failed_total", "转发失败的请求（客户端收到 503）", c.ForwardFailed);
            Counter(sb, "apex_protocol_rejected_total", "协议版本不足被拒的请求（426）", c.ProtocolRejected);
            // 0/1 的 gauge 恒在：四个跨服数全为 0 时，只能靠它区分「没装通道」与「装了但没连上」。
            Gauge(sb, "apex_mesh_installed", "宿主是否装了跨服观测源（1=装了）", c.MeshAttached ? 1 : 0);
            // 其余四个只在真装了观测源时才出现——与 /healthz 的 meshHealth 段同一口径。
            // 恒印成 0 的家族在单服部署里只会制造「这些数是不是坏了」的疑问。
            // 口径要说全：这四个数**只统计入站那一半**（对端发进来的连接与帧）。出站调用失败
            // 由 apex_request_forward_failed_total 记录；没有对端连过来时它们确实是 0。
            if (c.MeshAttached)
            {
                Gauge(sb, "apex_mesh_links", "当前已认证的跨服入站链路数", c.MeshLinks);
                Counter(sb, "apex_mesh_closes_total", "累计关闭的跨服入站链路数", c.MeshCloses);
                Counter(sb, "apex_mesh_frame_rejects_total",
                    "累计被拒的跨服入站帧（验签或拆帧失败；正常恒为 0）", c.MeshFrameRejects);
                Counter(sb, "apex_mesh_connection_rejects_total",
                    "因超过 MaxConnections 被立刻关掉的跨服入站连接数（本端坐满了）", c.MeshConnectionRejects);
                Counter(sb, "apex_mesh_close_handler_faults_total",
                    "跨服关闭事件的订阅者自己抛出的异常数", c.MeshCloseFaults);
            }
        }

        Gauge(sb, "apex_rpc_in_flight", "当前在途的 RPC 数（出站）", report.InFlightRpc);
        Counter(sb, "apex_kicked_total", "累计踢线数", report.Kicked);

        Gauge(sb, "apex_actor_mailbox_depth_max",
            "所有 Actor 邮箱深度的最大值（增长 = 有人在积压）", report.MaxMailboxDepth);
        Gauge(sb, "apex_actor_mailbox_depth_avg",
            "所有 Actor 邮箱深度的均值（与 max 一起看：max 高 avg 低 = 单个热点）",
            report.AvgMailboxDepth, decimals: true);

        // 这三个名字带 _total，就必须声明成 counter：名字说谎比没有指标更糟——
        // 抓取端会按 counter 算 rate()，而一个被声明成 gauge 的 _total 会让 rate() 静默返回 0。
        Counter(sb, "apex_dedupe_dropped_total",
            "去重表因容量满而丢弃的条目（非 0 = 有请求失去重放保护，缺陷信号）", report.DedupeDropped);
        Counter(sb, "apex_dedupe_evicted_total",
            "去重表为腾空间淘汰的条目（非 0 只说明窗口被压缩）", report.DedupeEvicted);
        Counter(sb, "apex_dedupe_expired_total",
            "窗口外同键重发被拒的次数（已回可重试错误；非 0 该查客户端重试节奏）", report.DedupeExpired);
        Gauge(sb, "apex_dedupe_entries_max", "去重表条目峰值（对着容量看余量）", report.MaxDedupeEntries);

        // 延迟指标：每个消息号一组 p50/p99/max。顺序沿用快照（p99 降序），第一个就是最慢的那个。
        for (int i = 0; i < report.Handlers.Count; i++)
        {
            var h = report.Handlers[i];
            string labels = $"msg_id=\"{h.MsgId.ToString(CultureInfo.InvariantCulture)}\"";
            Gauge(sb, "apex_handler_p50_ms",
                "handler 耗时的中位数（512 样本环形窗口，不可跨实例聚合）", h.P50Ms, labels, decimals: true);
            Gauge(sb, "apex_handler_p99_ms",
                "handler 耗时的 p99（512 样本环形窗口，不可跨实例聚合）", h.P99Ms, labels, decimals: true);
            Gauge(sb, "apex_handler_max_ms", "handler 耗时的窗口最大值", h.MaxMs, labels, decimals: true);
            Counter(sb, "apex_handler_total", "按消息号统计的处理次数", h.Count, labels);
            Counter(sb, "apex_handler_errors_total", "按消息号统计的失败次数", h.Errors, labels);
        }

        for (int i = 0; i < report.Persists.Count; i++)
        {
            var p = report.Persists[i];
            string labels = $"kind=\"{Escape(p.Kind)}\"";
            Gauge(sb, "apex_persist_p50_ms", "落库耗时的中位数（512 样本环形窗口）", p.P50Ms, labels, decimals: true);
            Gauge(sb, "apex_persist_p99_ms", "落库耗时的 p99（512 样本环形窗口）", p.P99Ms, labels, decimals: true);
            Gauge(sb, "apex_persist_max_ms", "落库耗时的窗口最大值", p.MaxMs, labels, decimals: true);
            Counter(sb, "apex_persist_total", "按类型统计的落库次数", p.Count, labels);
            Counter(sb, "apex_persist_conflicts_total", "按类型统计的乐观锁冲突次数", p.Conflicts, labels);
        }

        return sb.ToString();
    }

    private static void Counter(StringBuilder sb, string name, string help, long value, string? labels = null)
        => Sample(sb, name, "counter", help, value.ToString(CultureInfo.InvariantCulture), labels);

    private static void Gauge(
        StringBuilder sb, string name, string help, long value, string? labels = null)
        => Sample(sb, name, "gauge", help, value.ToString(CultureInfo.InvariantCulture), labels);

    private static void Gauge(
        StringBuilder sb, string name, string help, double value, string? labels = null, bool decimals = false)
        => Sample(sb, name, "gauge", help,
            value.ToString(decimals ? "0.00" : "0", CultureInfo.InvariantCulture), labels);

    /// <summary>
    /// 一条指标 = HELP + TYPE + 样本。
    /// <para>
    /// 带着同一组标签重复写 HELP/TYPE 是合法的（后面的覆盖前面的），这里不按名字去重：
    /// 去重需要维护一张已见集合，而这个方法的输出永远只有几 KB。
    /// </para>
    /// </summary>
    private static void Sample(
        StringBuilder sb, string name, string type, string help, string value, string? labels)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
        sb.Append(name);
        if (!string.IsNullOrEmpty(labels)) sb.Append('{').Append(labels).Append('}');
        sb.Append(' ').Append(value).Append('\n');
    }

    /// <summary>
    /// 标签值里的引号、反斜杠与换行是唯一能破坏整行结构的东西：
    /// 一个 <c>kind</c> 里混进换行，后面的所有指标都会被解析成垃圾。
    /// </summary>
    internal static string Escape(string value)
    {
        if (value.AsSpan().IndexOfAny("\\\"\n\r") < 0) return value;
        return value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
    }
}
