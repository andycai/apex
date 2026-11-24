using NexTs.Server;
using NexTs.Time;

namespace NexTs.Diagnostics;

/// <summary>
/// 把 <c>ServerHost</c> 的两条事件通道（<c>Error</c> = 程序缺陷、<c>Notice</c> = 预期内的拒绝）
/// 转成 <see cref="ILogSink"/> 上的 <see cref="LogEntry"/>。
/// <para>
/// **只做转接，不改变语义**：<c>Error</c> 仍然是 Error、<c>Notice</c> 仍然是 Notice。
/// 之所以不合并成一档，是因为它们的处理方式不同——<c>Error</c> 要叫醒人，
/// <c>Notice</c> 只该进统计（否则一个被刷限速的连接就能让告警通道失效）。
/// </para>
/// <para>
/// 用法：<c>using var bridge = DiagnosticsBridge.Attach(server, sink);</c>
/// <see cref="Dispose"/> 会摘掉订阅，避免宿主换 sink 时旧 sink 继续收到日志。
/// </para>
/// </summary>
public sealed class DiagnosticsBridge : IDisposable
{
    private readonly ServerHost _server;
    private readonly ILogSink _sink;
    private readonly Action<Exception> _onError;
    private readonly Action<string> _onNotice;

    private DiagnosticsBridge(ServerHost server, ILogSink sink)
    {
        _server = server;
        _sink = sink;
        _onError = ex => sink.Write(new LogEntry(LogLevel.Error, "server", ex.Message, ex));
        // Notice 的消息里已经带了连接号与原因；这里不再补字段，补了反而和文本重复两遍。
        _onNotice = message => sink.Write(new LogEntry(LogLevel.Notice, "server", message));
        _server.Error += _onError;
        _server.Notice += _onNotice;
    }

    public static DiagnosticsBridge Attach(ServerHost server, ILogSink sink) => new(server, sink);

    public void Dispose()
    {
        _server.Error -= _onError;
        _server.Notice -= _onNotice;
    }
}

/// <summary>控制台出口。<see cref="IncludeFields"/> 关掉时只打级别 + 分类 + 消息。</summary>
public sealed class ConsoleLogSink : ILogSink
{
    private readonly object _gate = new();
    private readonly IClock? _clock;

    /// <param name="clock">
    /// 要打时间戳时必须给。不给就不打时间——**这里不会偷偷读墙钟**：
    /// 架构规则要求 src/ 下只有 <c>Time/</c> 与 <c>Persistence.Mongo/</c> 能回答「现在几点」，
    /// 而日志时间戳恰好是测试里必须能拨动的（否则断言的输出永远不稳定）。
    /// </param>
    public ConsoleLogSink(
        bool includeFields = true,
        bool includeTimestamp = false,
        IClock? clock = null)
    {
        if (includeTimestamp && clock is null)
            throw new ArgumentException("要打时间戳就必须注入 IClock", nameof(clock));
        IncludeFields = includeFields;
        IncludeTimestamp = includeTimestamp;
        _clock = clock;
    }

    public bool IncludeFields { get; }
    public bool IncludeTimestamp { get; }

    public void Write(LogEntry entry)
    {
        // 拼串放在锁里：多连接的消费循环会并发进来，交错的两半行比丢一条更难查。
        lock (_gate)
        {
            if (IncludeTimestamp)
                Console.Write(_clock!.UtcNow.ToString("HH:mm:ss.fff") + " ");
            Console.Write(Prefix(entry.Level));
            Console.Write(' ');
            Console.Write(entry.Message);
            if (IncludeFields && entry.Fields is { Count: > 0 } fields)
            {
                foreach (var field in fields)
                {
                    Console.Write(' ');
                    Console.Write(field.Key);
                    Console.Write('=');
                    Console.Write(field.Value);
                }
            }

            Console.WriteLine();
            if (entry.Exception is { } ex)
                Console.WriteLine(ex.ToString());
        }
    }

    private static string Prefix(LogLevel level) => level switch
    {
        LogLevel.Info => "[info]",
        LogLevel.Notice => "[notice]",
        LogLevel.Warning => "[warn]",
        LogLevel.Error => "[error]",
        _ => "[log]",
    };
}
