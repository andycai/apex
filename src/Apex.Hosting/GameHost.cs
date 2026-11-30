using System.Runtime.InteropServices;
using Apex.Server;

namespace Apex.Hosting;

/// <summary>
/// 进程级生命周期：等停机信号 → 摘流 → 观察窗 → 停传输排空 → 给出退出码。
///
/// 只管「什么时候开始关、关完报什么码」。装配（actor 工厂、handler、中间件、仓储）仍归调用方：
/// 框架不该知道有哪些业务，宿主也不该替业务决定状态存在哪。
///
/// 单独抽出来是因为这段最容易「假成」：
/// 走 <c>ProcessExit</c> 时运行时只给很短的窗口就终止进程，排空被拦腰截断，退出码却还是 0。
/// 部署系统发的正是 SIGTERM，所以「看起来支持优雅停机」与「真的把在途写入排完了」之间，
/// 差的正好是这段代码。
/// </summary>
public sealed class GameHost
{
    private readonly ServerHost _server;
    private readonly HostOptions _options;
    private readonly CancellationTokenSource _stop = new();
    private string _reason = "外部请求";
    private int _requested;
    private int _exitCode = HostExitCodes.Ok;

    public GameHost(ServerHost server, HostOptions? options = null)
    {
        _server = server;
        _options = options ?? new HostOptions();
    }

    /// <summary>被托管的服务端。装配阶段（注册 handler / 中间件）仍要用它。</summary>
    public ServerHost Server => _server;

    /// <summary>已经摘流：新连接被拒、<c>/healthz</c> 回 503，但已连会话照常收发。</summary>
    public bool IsDraining => _server.IsDraining;

    /// <summary>
    /// 请求停机。<paramref name="reason"/> 只进日志，用来区分 SIGTERM / SIGINT / 管理指令——
    /// 「谁让它停的」是事后排查的第一个问题。
    /// </summary>
    public void RequestShutdown(string reason, int exitCode = HostExitCodes.Ok)
    {
        // 连按两次 Ctrl-C、信号与健康检查同时触发都很常见：摘流只该发生一次。
        if (Interlocked.Exchange(ref _requested, 1) == 1) return;
        Volatile.Write(ref _exitCode, exitCode);
        Volatile.Write(ref _reason, reason);
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// 等到停机请求，然后摘流、等观察窗、排空，返回进程退出码。
    ///
    /// 前置条件：<c>server.StartAsync()</c> 已完成。顺序不能反——
    /// 端口要先打印出去进这个等待，否则运维手里的端口号可能是错的。
    /// </summary>
    public async Task<int> RunUntilShutdownAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        using (var signals = _options.HandleSignals ? RegisterSignals() : null)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 停机请求或外部取消，都走同一条收尾路径
            }
        }

        _options.Log($"[host] 收到 {Volatile.Read(ref _reason)}，开始摘流");
        // 先摘流：探针立刻回 503，负载均衡据此把本节点从池里摘掉。
        _server.BeginDraining();

        if (_options.GracePeriod > TimeSpan.Zero)
        {
            _options.Log($"[host] 观察窗 {_options.GracePeriod.TotalMilliseconds:0}ms（等探针被轮询到）");
            try { await Task.Delay(_options.GracePeriod, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { } // 观察窗被外部取消 = 立刻停，不是错误
        }

        // 停机契约（见 ServerHost.StopAsync）：失败如实上抛、保留 Actor 所有权、由调用方重试。
        // 只等一次就退出，等于把「库抖了几秒」变成「最近一个落库周期的改动全部丢掉」。
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await _server.StopAsync().ConfigureAwait(false);
                _options.Log(attempt == 1 ? "[host] 排空完成" : $"[host] 排空完成（第 {attempt} 次尝试）");
                // 排空走完，但「为什么停」决定了这次退出算不算成功：失去归属租约不是重启，
                // 把一个被接管的进程报成 0 会让编排按正常节奏再拉一次，然后立刻被顶回去。
                return Volatile.Read(ref _exitCode);
            }
            catch (Exception ex) when (attempt < _options.StopAttempts)
            {
                _options.Log($"[host] 第 {attempt}/{_options.StopAttempts} 次停机没有完成（{Describe(ex)}），"
                    + $"{StopRetryDelay.TotalSeconds:0} 秒后重试");
                await Task.Delay(StopRetryDelay).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 次数用尽：还有在途写入或最终落库没完成。退出码必须让编排看得见，
                // 否则滚动重启会在丢数据的同时报成功。
                // 这会盖掉「为什么停」的退出码（例如失去归属的 3）：两个信号都重要，
                // 但「有写入没落库」是更需要立刻处理的那个。日志里两个都写出来，别让 3 悄悄消失。
                Volatile.Write(ref _exitCode, HostExitCodes.DrainTimeout);
                _options.Log(
                    $"[host] 排空超时：仍有在途写入未完成（在线 {_server.Snapshot().Connections} 条，"
                    + $"尝试 {attempt} 次，最后一次 {Describe(ex)}），"
                    + $"退出码按超时算（{HostExitCodes.DrainTimeout}），停机原因是 {Volatile.Read(ref _reason)}");
                return HostExitCodes.DrainTimeout;
            }
        }
    }

    /// <summary>两次停机尝试之间等多久：给依赖（库、网络）一点恢复时间，又不至于拖住编排的 kill 宽限期。</summary>
    private static readonly TimeSpan StopRetryDelay = TimeSpan.FromSeconds(1);

    private static string Describe(Exception ex) => ex is AggregateException { InnerExceptions.Count: > 0 } agg
        ? $"{agg.InnerExceptions.Count} 个实例未落定，首个原因 {agg.InnerExceptions[0].GetType().Name}: {agg.InnerExceptions[0].Message}"
        : $"{ex.GetType().Name}: {ex.Message}";

    private IDisposable RegisterSignals()
    {
        // SIGINT 必须走 Console.CancelKeyPress：.NET 的 Console 自己装了 SIGINT 处理，
        // 再注册一条 PosixSignal 会被它吞掉（实测：注册了也不再回调，进程停在那里不动）。
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true; // 别让运行时直接杀进程：排空还没做
            RequestShutdown("SIGINT");
        };
        Console.CancelKeyPress += onCancel;

        // SIGTERM 走 PosixSignal：部署系统发的正是它，而 ProcessExit 的窗口太短。
        var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            RequestShutdown("SIGTERM");
        });

        return new SignalScope(onCancel, sigterm);
    }

    private sealed class SignalScope : IDisposable
    {
        private readonly ConsoleCancelEventHandler _onCancel;
        private readonly PosixSignalRegistration _sigterm;

        public SignalScope(ConsoleCancelEventHandler onCancel, PosixSignalRegistration sigterm)
        {
            _onCancel = onCancel;
            _sigterm = sigterm;
        }

        public void Dispose()
        {
            Console.CancelKeyPress -= _onCancel;
            _sigterm.Dispose();
        }
    }
}
