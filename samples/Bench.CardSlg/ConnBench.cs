using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Transport.Tcp;

namespace NexTs.Bench;

/// <summary>
/// 连接数标定：一条连接在服务端要花多少内存，以及到哪个量级开始崩。
///
/// <para>
/// 为什么单独一个基准：<c>--rate</c> 那套测的是吞吐，连接数是另一个维度——
/// 2 万条连接全部空闲时，框架的成本全在 Session、Actor 邮箱的<b>不发生</b>上，
/// 吞吐基准一个字都测不到。
/// </para>
/// <para>
/// <b>这一份是在同一个进程里同时当服务端和客户端</b>，所以报了连接数 n 就意味着
/// 进程里要开 2n 个 fd（服务端已接纳的连接 + 客户端的 socket）。真实的线上是
/// 服务端只开 n 个。报告里两个数分开写，别把 2n 当成服务端需求。
/// </para>
/// <para>
/// 连接不登录：登录要跑 PBKDF2（21 万轮，约 33ms/次），2 万次就是 11 分钟 CPU，
/// 量到的会是密码哈希的吞吐而不是连接的内存。代价是未认证连接会被扫描器清理，
/// 所以这里把 <c>UnauthenticatedTimeout</c> 放到 30 分钟。
/// </para>
/// </summary>
internal static class ConnBench
{
    /// <summary>
    /// 同时发起连接的批大小。
    ///
    /// <para>
    /// 不能一把全发：SYN 队列（macOS <c>kern.ipc.somaxconn</c> 默认 128）装不下时，
    /// 内核默默丢掉多余的 SYN，症状是客户端 connect 挂到自己超时，而服务端看起来一切正常。
    /// 实测 512 一批在 macOS 上要 136 秒才开 1390 条。
    /// </para>
    /// </summary>
    private const int WaveSize = 64;

    /// <summary>单条连接的重试次数。SYN 被丢掉时重试是唯一解——内核不会告诉你它丢了。</summary>
    private const int ConnectAttempts = 3;

    /// <summary>
    /// 客户端 socket 缓冲区。
    ///
    /// <para>
    /// 空闲连接的标定里它不是被测对象，而是<b>干扰项</b>：默认 128 KB 的窗口
    /// 让每条连接占掉大量内核 mbuf，几千条就把机器的网络内存吃光，
    /// 于是失败出现在 socket() 而不是「服务端扛不住」。压到 8 KB 后
    /// 同样的机器能多开数倍连接——这正说明失败来自客户端侧的内核账本。
    /// </para>
    /// </summary>
    private const int SocketBufferBytes = 8 * 1024;

    public static async Task<bool> RunAsync(int count, int holdSeconds)
    {
        Console.WriteLine("== 连接数标定 ==");
        Console.WriteLine($"[conn] 目标连接数 {count}，保持 {holdSeconds}s（本进程同时扮演服务端与客户端，fd 需求约 {2L * count}）");

        long rssBefore = GC.GetTotalMemory(forceFullCollection: true);
        long wsBefore = Environment.WorkingSet;

        // backlog 要跟着目标连接数走。内核会取 min(backlog, somaxconn)，
        // 所以这个值在 macOS 上会被 128 卡住——那条限制只能由部署侧解决，
        // 基准里靠「小批 + 重试」绕过去，不能靠改代码绕过内核。
        var transport = new TcpServerTransport(IPAddress.Loopback, 0, backlog: Math.Max(TcpServerTransport.DefaultBacklog, count),
            socketBufferBytes: SocketBufferBytes);
        var options = new ServerOptions
        {
            MaxConnections = count + 64,
            // 未认证名额默认是 MaxConnections/4，2 万连接时要把它抬到满，
            // 否则三分之二的连接会被提前拒掉，量到的内存是「那三分之一的」。
            MaxUnauthenticatedConnections = count + 64,
            // 扫描器会清掉未认证连接；这个基准不登录，所以给它足够长的窗口
            UnauthenticatedTimeout = TimeSpan.FromMinutes(30),
            // 空闲连接不该被心跳以外的任何东西碰
            IdleTimeout = TimeSpan.FromMinutes(30),
            MessagesPerSecondPerConnection = 0,
            RequireAuthentication = false,
        };
        await using var server = new ServerHost(transport, options);
        await server.StartAsync(CancellationToken.None).ConfigureAwait(false);
        int port = transport.BoundPort;   // 端口在传输层，不在 ServerHost

        var clients = new List<TcpClient>(count);
        var errors = new List<string>();
        var sw = Stopwatch.StartNew();
        long openedAtFirstReject = 0;

        for (int i = 0; i < count; i += WaveSize)
        {
            int wave = Math.Min(WaveSize, count - i);
            var tasks = new Task<TcpClient?>[wave];
            for (int j = 0; j < wave; j++)
                tasks[j] = TryOpenAsync(port, ConnectAttempts, errors);

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            foreach (var tcp in results)
            {
                if (tcp is null)
                {
                    if (openedAtFirstReject == 0) openedAtFirstReject = clients.Count;
                    continue;
                }
                clients.Add(tcp);
            }

            // 每一波给服务端一点时间把 pending 队列搬空，否则下一波撞上的还是同一个上限
            await Task.Delay(10).ConfigureAwait(false);

            if (clients.Count + errors.Count >= count) break;
        }

        sw.Stop();
        int opened = clients.Count;

        // 等一轮扫描器 + 让 GC 把启动期的垃圾收掉
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var counters = server.Snapshot();
        long wsAfter = Environment.WorkingSet;
        long managedAfter = GC.GetTotalMemory(forceFullCollection: true);

        double perConnWs = opened == 0 ? 0 : (wsAfter - wsBefore) / (double)opened;
        double perConnManaged = opened == 0 ? 0 : (managedAfter - rssBefore) / (double)opened;

        Console.WriteLine();
        Console.WriteLine("== 结果 ==");
        Console.WriteLine($"打开连接      {opened} / {count}（耗时 {sw.Elapsed.TotalSeconds:F1}s，含 {opened / Math.Max(1, WaveSize) + 1} 波）");
        Console.WriteLine($"服务端接纳    {counters.Accepted}（当前 {counters.Connections}，拒连 {counters.RejectedUnauthenticated + counters.RejectedOverflow}）");
        Console.WriteLine($"常驻内存      {wsBefore / (1024.0 * 1024):F0} MB → {wsAfter / (1024.0 * 1024):F0} MB");
        Console.WriteLine($"每连接常驻    {perConnWs / 1024:F1} KB（工作集差分，含客户端侧那半个 fd）");
        Console.WriteLine($"每连接托管    {perConnManaged / 1024:F1} KB（托管堆差分；负数说明启动期垃圾被回收，属正常）");
        if (errors.Count > 0)
        {
            Console.WriteLine($"首个失败于    第 {openedAtFirstReject} 条连接之后");
            foreach (var e in errors) Console.WriteLine($"  {e}");
        }

        // 保持一段时间：观察 60s 内是否有连接被空闲/心跳扫描器悄悄掐掉
        await Task.Delay(TimeSpan.FromSeconds(holdSeconds)).ConfigureAwait(false);
        var held = server.Snapshot();
        Console.WriteLine($"保持 {holdSeconds}s 后  {held.Connections} 条仍在（掉线 {opened - held.Connections}）");

        foreach (var tcp in clients) tcp.Dispose();
        await Task.Delay(500).ConfigureAwait(false);

        // 判据：全部打开、保持期零掉线、每连接常驻 < 64 KB。
        // 64 KB 是个宽上限：一条连接如果花了 1MB，2 万条就是 20 GB，那台机器根本不存在。
        bool allOpened = opened == count;
        bool noneDropped = held.Connections >= opened;
        bool memoryOk = perConnWs < 64 * 1024;
        Console.WriteLine($"{(allOpened ? "PASS" : "FAIL")} 目标连接数全部建立（{opened}/{count}）");
        Console.WriteLine($"{(noneDropped ? "PASS" : "FAIL")} 保持 {holdSeconds}s 期间不掉线（{opened - held.Connections} 掉）");
        Console.WriteLine($"{(memoryOk ? "PASS" : "FAIL")} 每连接常驻内存 < 64 KB（实测 {perConnWs / 1024:F1} KB）");
        bool ok = allOpened && noneDropped && memoryOk;
        Console.WriteLine(ok ? "== 连接数标定通过 ==" : "== 连接数标定未通过 ==");
        return ok;
    }

    /// <summary>
    /// 建立一条连接，失败时重试，并把<b>最后一次的真实异常</b>记下来。
    ///
    /// <para>
    /// 全吞异常的版本把「EMFILE」「Connection refused」「TimedOut」写成同一句话，
    /// 而这三种原因的处置完全不同：前者要抬 fd 上限、中者服务端没在听、后者是内核
    /// SYN 队列在丢包。基准报错必须能区分它们，否则「连不上」会变成唯一的结论。
    /// </para>
    /// <para>
    /// 用 <c>await</c> 而不是阻塞 <c>Wait</c>：一批几十个连接同时阻塞会把线程池
    /// 的线程一个个占住，测量的就不再是连接建立速度，而是线程池扩容速度。
    /// </para>
    /// </summary>
    private static async Task<TcpClient?> TryOpenAsync(int port, int attempts, List<string> errors)
    {
        string? last = null;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            // 构造必须包在 try 里：拿 fd 发生在 new TcpClient()，不是 ConnectAsync。
            // 放在外面的话「文件表满」会直接穿出去把整个进程崩掉，而不是被记成
            // 「第 N 条之后平台到顶」——而后者才是基准要的结论。
            TcpClient? tcp = null;
            try
            {
                tcp = new TcpClient();
                tcp.NoDelay = true;
                // 缓冲区必须在 connect 之前设：这是窗口协商的输入，连上之后再改只影响本地读缓冲。
                // 空闲连接不需要几十 KB 的滑动窗口，而每条连接的内核 mbuf 是硬上限
                // （macOS 实测 5000 条以上就开始 "requests for memory denied"，
                // 表现为 socket() 直接 ENFILE）。基准只需要「连上并保持」，
                // 所以把窗口压到能收一个心跳的大小。
                tcp.ReceiveBufferSize = SocketBufferBytes;
                tcp.SendBufferSize = SocketBufferBytes;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await tcp.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
                return tcp;
            }
            catch (Exception ex)
            {
                last = $"{ex.GetType().Name}: {ex.Message}";
                tcp?.Dispose();
            }
            // 文件表 / 内核网络内存耗尽不会因为等 20ms 就好转，
            // 重试只是把「平台到顶」推迟几秒，让人误以为是偶发失败。
            if (last is not null && (last.Contains("(23)") || last.Contains("(24)")))
                break;

            // 退让一下：立刻重试通常撞上同一个满队列
            await Task.Delay(20 * (attempt + 1)).ConfigureAwait(false);
        }

        lock (errors)
        {
            if (errors.Count < 5) errors.Add($"connect 失败（重试 {attempts} 次）：{last}");
        }
        return null;
    }
}
