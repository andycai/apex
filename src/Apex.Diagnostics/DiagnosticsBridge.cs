using Apex.Server;
using Apex.Time;

namespace Apex.Diagnostics;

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

    private readonly int _noticesPerSecond;
    private readonly IClock? _clock;
    private readonly object _budgetGate = new();
    private long _budgetWindow;
    private int _budgetUsed;
    private int _suppressed;
    private volatile bool _disposed;

    private DiagnosticsBridge(ServerHost server, ILogSink sink, int noticesPerSecond, IClock? clock)
    {
        _server = server;
        _sink = sink;
        _noticesPerSecond = noticesPerSecond;
        _clock = clock;
        _onError = ex => Emit(new LogEntry(LogLevel.Error, "server", ex.Message, ex));
        // Notice 的消息里已经带了连接号与原因；这里不再补字段，补了反而和文本重复两遍。
        _onNotice = WriteNotice;
        _server.Error += _onError;
        _server.Notice += _onNotice;
    }

    /// <param name="noticesPerSecond">
    /// Notice 的上界。<c>0</c> = 不限（默认，兼容既有调用）。
    /// <para>
    /// 为什么要上界：归属拒绝、限速拒绝、断连都在**热路径**上，一个被刷的连接能每秒产生几千条，
    /// 而 sink 里通常有一把锁——它会把整台机器的日志一起拖慢，症状是"服务变慢了但 CPU 不高"。
    /// </para>
    /// <para>
    /// 超出预算的部分不静默丢弃：**下一条 notice 到来时**补一行「另有 N 条…被省略」，
    /// 关闭时把还没报的补出来。承诺要说准：notice 洪峰结束后如果一条都不再来，
    /// 那个计数要等到下一次 notice 或进程退出才出现——所以两处都要有。
    /// </para>
    /// </param>
    /// <param name="clock">
    /// 限速窗口用的时钟。**必须显式给**：架构规则要求只有 <c>Time/</c> 与 <c>Persistence.*</c>
    /// 能回答「现在几点」，而限速窗口一旦偷偷读墙钟，测试里就只能靠 sleep 等窗口翻页。
    /// </param>
    public static DiagnosticsBridge Attach(
        ServerHost server, ILogSink sink, int noticesPerSecond = 0, IClock? clock = null)
    {
        if (noticesPerSecond > 0 && clock is null)
            throw new ArgumentException(
                "限速需要一个时钟（IClock）：不传就得读墙钟，而只有 Time/ 与 Persistence.* 允许读墙钟。",
                nameof(clock));
        return new DiagnosticsBridge(server, sink, noticesPerSecond, clock);
    }

    private void WriteNotice(string message)
    {
        // 关闭窗口里还在飞的那几条：计数已经不再有人读，写成下一行只会让日志看起来像没关干净。
        if (_disposed) return;
        if (_noticesPerSecond <= 0)
        {
            Emit(new LogEntry(LogLevel.Notice, "server", message));
            return;
        }

        // 锁里只做计数，**不在锁里调 sink**：sink 是外部代码（控制台、文件、网络出口），
        // 它抛异常或阻塞时，把锁一起带进坑里是自找的；而且锁序会变成「预算锁 → sink 内部锁」。
        bool allowed;
        int dropped;
        lock (_budgetGate)
        {
            long now = _clock!.UtcNow.ToUnixTimeSeconds();
            if (now != _budgetWindow)
            {
                _budgetWindow = now;
                _budgetUsed = 0;
                dropped = _suppressed;
                _suppressed = 0;
            }
            else
            {
                dropped = 0;
            }

            allowed = _budgetUsed < _noticesPerSecond;
            if (allowed) _budgetUsed++;
            else _suppressed++;
        }

        if (dropped > 0)
            Emit(new LogEntry(LogLevel.Notice, "server",
                $"[notice] 另有 {dropped} 条 notice 因速率超限（{_noticesPerSecond}/s）被省略"));

        if (allowed)
            Emit(new LogEntry(LogLevel.Notice, "server", message));
    }

    /// <summary>
    /// 唯一出口：已释放就丢，sink 抛 <see cref="ObjectDisposedException"/> 就吞。
    /// <para>
    /// 为什么要统一：<c>Error</c> 的调用点大量在 <c>catch</c> 块里（宿主把自己的异常转过来），
    /// sink 在那时抛出去会把原始异常吃掉——症状是「日志里只剩一个无关的 ObjectDisposedException」。
    /// 两个通道的待遇也必须一致，否则「Notice 安全、Error 危险」这件事靠读代码才看得出来。
    /// </para>
    /// </summary>
    private void Emit(in LogEntry entry)
    {
        if (_disposed) return;
        try
        {
            _sink.Write(entry);
        }
        catch (ObjectDisposedException)
        {
            // 出口已经关了；这一条丢掉的代价远小于把它抛回宿主的热路径。
        }
    }

    public void Dispose()
    {
        _server.Error -= _onError;
        _server.Notice -= _onNotice;
        // 洪峰末尾那几条不能等到「下一条 notice」——它可能永远不来（进程正退出）。
        int pending;
        lock (_budgetGate)
        {
            _disposed = true;
            pending = _suppressed;
            _suppressed = 0;
        }
        // 关闭路径上唯一还允许发生的事就是把这行补写出去（刻意不过 Emit：它会被 _disposed 挡掉）。
        // 仍有一个固有窗口：已经通过预算判定、正在 _sink.Write 前的线程，可能在这之后才写完，
        // 于是「省略 N 条」出现在它们之前。这个窗口修不掉（要修就得让写入串行化），
        // 影响的也只是日志顺序，所以在这里认领它、不改代码。
        // sink 可能比 bridge 先关
        // （宿主手工 Dispose 的顺序不归这里管），那一下的 ObjectDisposedException 会从
        // using 作用域退出点冒出来，盖掉真正的停机原因——所以只在这一处吞掉它。
        if (pending > 0)
        {
            try
            {
                _sink.Write(new LogEntry(LogLevel.Notice, "server",
                    $"[notice] 关闭时另有 {pending} 条 notice 因速率超限（{_noticesPerSecond}/s）被省略"));
            }
            catch (ObjectDisposedException)
            {
                // 尽力而为：出口已经关了，这行补不出去也不影响停机。
            }
        }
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
