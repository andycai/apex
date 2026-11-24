namespace NexTs.Diagnostics;

/// <summary>
/// 结构化日志出口的抽象。**只表达「一条日志属于哪一类、带哪些字段」，不表达「写到哪」。**
/// <para>
/// 为什么要有它，而不是直接 <c>Console.WriteLine</c>：现有 <c>ServerHost.Error</c>（程序缺陷）
/// 与 <c>ServerHost.Notice</c>（预期内的拒绝）是两条语义不同的通道，宿主若各自打一行文本，
/// 运维就只能靠正则捞。这里把语义固定下来，出口（控制台/文件/远端）由宿主选。
/// </para>
/// <para>
/// 刻意不提供的三件事：级别枚举之外的分级、结构化字段的嵌套、异常链的递归格式化。
/// 这三样都属于「日志管道」的职责，框架给一个能丢进管道的最小载体就够了——
/// 真需要它们时接 OpenTelemetry，而不是在框架里长出半个日志库。
/// </para>
/// </summary>
public interface ILogSink
{
    /// <summary>写一条。实现方必须是线程安全的：它会从多个连接的消费循环里被调用。</summary>
    void Write(LogEntry entry);
}

/// <summary>日志级别。只有四档：够表达「要不要立刻叫醒人」，再多就会被随手用错。</summary>
public enum LogLevel
{
    /// <summary>正常但值得记录的事件（登录成功、摘流开始）。</summary>
    Info = 0,

    /// <summary>预期内的拒绝（限速、无权限、未认证）。不是 bug，但需要看见频率。</summary>
    Notice = 1,

    /// <summary>需要人看，但服务还能继续跑（落库冲突、慢消费被断开）。</summary>
    Warning = 2,

    /// <summary>程序缺陷或数据不可信（未处理异常、提交失败）。</summary>
    Error = 3,
}

/// <summary>一条日志。<see cref="Fields"/> 只在真的附加了字段时非 null，避免每条都分配。</summary>
public readonly record struct LogEntry(
    LogLevel Level,
    string Category,
    string Message,
    Exception? Exception = null,
    IReadOnlyList<KeyValuePair<string, object?>>? Fields = null);
