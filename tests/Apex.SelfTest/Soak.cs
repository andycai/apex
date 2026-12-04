using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Apex.Actors;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Server;
using Apex.Time;
using Apex.Transport.Tcp;

namespace Apex.Demo;

/// <summary>
/// soak：用「时间」而不是「某一刻」来验证。
/// 前面 100 多条断言测的是一个请求、一次重连、20 个并发写；没有任何一条测过连续跑两分钟之后
/// 邮箱、去重表、Session 表、Actor 容器会不会随请求数一路涨上去。泄漏只会在这里露头。
/// </summary>
public static class Soak
{
    // ── 判据 ────────────────────────────────────────────────────────────────
    // 这三个数字是 loopback 上的基线，不是行业标准：跑出来的实测值比它们好很多时，
    // 说明可以收紧；差很多时说明有真缺陷。先有基线，再谈调优。
    private const double P99BudgetMs = 50;

    /// <summary>
    /// 泄漏判据看托管堆，不看工作集。工作集包含没归还给 OS 的段与原生内存，同一份代码
    /// 20s 能跑出 +36MB、120s 跑出 -2MB（GC 归还时机），拿它当判据就是拿噪声当判据。
    /// 强制回收后仍留在堆上的东西，才是「随请求数涨上去」的东西。
    /// </summary>
    private const long HeapGrowthBudgetBytes = 10L * 1024 * 1024;

    /// <summary>每个连接同时在途的请求数。太小测不出并发，太大会先把入站队列（1024）灌满。</summary>
    private const int InFlightWindow = 32;

    /// <summary>重发用的历史帧深度：必须大于 <see cref="InFlightWindow"/>，否则会重发还在途的请求。</summary>
    private const int ReplayHistory = 40;

    public static async Task RunAsync(int seconds, int clients)
    {
        if (seconds <= 0) throw new ArgumentOutOfRangeException(nameof(seconds), "soak 时长必须为正数");
        if (clients <= 0) throw new ArgumentOutOfRangeException(nameof(clients), "连接数必须为正数");

        Console.WriteLine($"== Apex v3 soak：{seconds}s / {clients} 连接 / 窗口 {InFlightWindow} ==");

        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        transport.AcceptError += ex => Console.WriteLine($"[accept-error] {ex.GetType().Name}: {ex.Message}");

        var repository = new InMemoryStateRepository<PlayerState>();
        var errors = new ConcurrentQueue<string>();
        var stats = new Stats();

        var options = new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(5),
            ActorFactory = (id, clock) => new PlayerActor(id, repository, clock, TimeSpan.FromMilliseconds(50)),
            // 短空闲超时是有意的：soak 结束时要用「Actor 数回落到 0」证明回收真的生效
            ActorIdleTimeout = TimeSpan.FromSeconds(3),
            // 0 = 不限流。压测要的是延迟与内存，不是限流行为（限流本身另有 [19][24] 在测）
            MessagesPerSecondPerConnection = 0,
            MaxConnections = clients + 8,
            // 压测连接数已知且完全可控：未认证名额就是连接数本身。
            // 这个名额是用来挡未知扫描器的，不是用来限流压测器的；不显式给的话，
            // 一大批连接同时登录会被默认百分比名额拒掉，看上去像服务捣了。
            MaxUnauthenticatedConnections = clients + 8,
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
        };

        await using var server = new ServerHost(transport, options);
        server.Error += ex => errors.Enqueue($"{ex.GetType().Name}: {ex.Message}");
        server.Notice += n => errors.Enqueue($"notice: {n}");
        LoginHandler.VerifyPassword = DemoAccounts.Verify;
        LoginHandler.VerifyTicket = SelfTestSuite.Tokens.VerifyClaims;
        LoginHandler.IssueSession = (uid, sessionId, expiresAt) =>
            SelfTestSuite.Tokens.IssueSession(uid, expiresAt, sessionId);
        server.Serializers.RegisterAll();
        server.RegisterGenerated();

        await server.StartAsync().ConfigureAwait(false);
        int port = transport.BoundPort;
        Console.WriteLine($"listening 127.0.0.1:{port}");

        // ── A：负载之前先验一次「重发不重复执行」，作为基准值 ──
        const string dedupAccount = "soak-dedup";
        long dedupUid = DemoUids.Of(dedupAccount);
        long baselineCoins = await AddCoinsTwiceAsync(port, dedupAccount, 100, "[29] 重发不重复执行（负载前）")
            .ConfigureAwait(false);
        SelfTestSuite.CheckEq($"[29] 首次 AddCoins 从 0 开始（uid={dedupUid}）", baselineCoins, 1L);
        await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);

        // ── B：持续混合流量 ──
        long heapStart = MeasureHeap();
        long rssStart = MeasureRss();
        // 分配量而不是堆大小：堆只告诉你「现在占多少」，分配速率告诉你 GC 在搬多少垃圾。
        // 两者中间隔着回收，只看堆会得出「没有分配」的错误结论。
        long allocStart = GC.GetTotalAllocatedBytes(precise: true);
        using var soakCts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 60));
        var duration = TimeSpan.FromSeconds(seconds);
        var workers = new Task[clients];
        for (int i = 0; i < clients; i++)
        {
            string account = $"soak-{i}";
            workers[i] = Task.Run(() => WorkerAsync(port, account, duration, stats, soakCts.Token));
        }

        using var monitorCts = new CancellationTokenSource();
        var monitor = MonitorAsync(stats, server, monitorCts.Token);

        await Task.WhenAll(workers).ConfigureAwait(false);
        monitorCts.Cancel();
        await monitor.ConfigureAwait(false);

        // ── C：负载之后 ──
        await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        long heapEnd = MeasureHeap();
        long rssEnd = MeasureRss();
        var (p50, p99, max, samples) = stats.Percentiles();

        Console.WriteLine($"  发出 {stats.Sent} / 收到 {stats.Received} / 重发 {stats.Duplicates} 帧");
        Console.WriteLine($"  被拒 {stats.Rejected} 帧（单独计数，不进延迟样本）");
        Console.WriteLine($"  吞吐 {stats.Sent / (double)seconds:F0} msg/s");
        Console.WriteLine($"  延迟 p50 {p50:F1}ms  p99 {p99:F1}ms  max {max:F1}ms（{samples} 样本）");
        Console.WriteLine($"  托管堆 {(heapStart / 1024.0 / 1024.0):F1}MB → {(heapEnd / 1024.0 / 1024.0):F1}MB" +
            $"（RSS 参考 {(rssStart / 1024.0 / 1024.0):F1}MB → {(rssEnd / 1024.0 / 1024.0):F1}MB）");

        long allocEnd = GC.GetTotalAllocatedBytes(precise: true);
        long allocBytes = allocEnd - allocStart;
        long frames = Math.Max(1, stats.Sent + stats.Received);
        Console.WriteLine($"  分配 {(allocBytes / 1024.0 / 1024.0):F1}MB / 每帧 {(double)allocBytes / frames:F0}B" +
            $"（进程内客户端+服务端合计；GC gen0 {GC.CollectionCount(0)} 次、gen2 {GC.CollectionCount(2)} 次）");

        SelfTestSuite.Check("[29] soak 期间无服务端错误", errors.IsEmpty,
            $"({errors.Count} 条，首条：{(errors.TryPeek(out var first) ? first : "")})");
        SelfTestSuite.Check("[29] 所有连接都登录成功", stats.LoginFailed == 0, $"({stats.LoginFailed} 个失败)");
        SelfTestSuite.Check("[29] 没有连接被服务端判为慢消费者", stats.ServerClosed == 0, $"({stats.ServerClosed} 个)");
        SelfTestSuite.Check("[29] 请求不丢帧（收到 == 发出）", stats.Received == stats.Sent,
            $"(发出 {stats.Sent}，收到 {stats.Received})");
        SelfTestSuite.Check($"[29] p99 <= {P99BudgetMs}ms", samples > 0 && p99 <= P99BudgetMs, $"(p99 {p99:F1}ms)");
        // 拒绝路径必须真的被走到过，否则下面那条「被拒不进延迟样本」在没有任何被拒时也是一条恒绿的断言。
        SelfTestSuite.Check("[29] 拒绝路径真的被走到（被拒帧单独计数）", stats.Rejected > 0, $"(被拒 {stats.Rejected} 帧)");
        SelfTestSuite.Check("[29] 被拒应答不进延迟样本",
            stats.Samples == stats.Received - stats.Rejected,
            $"(样本 {stats.Samples}，被拒 {stats.Rejected}，收到 {stats.Received})");
        SelfTestSuite.Check("[29] 托管堆增长 <= 10MB（无随请求增长的残留）", heapEnd - heapStart <= HeapGrowthBudgetBytes,
            $"(增长 {(heapEnd - heapStart) / 1024.0 / 1024.0:F1}MB)");

        // 同一 uid 在新连接上再写一次：Actor 期间已被回收过，值必须从仓储读回到 1 再加 1
        long afterCoins = await AddCoinsTwiceAsync(port, dedupAccount, 200, "[29] 重发不重复执行（负载后）")
            .ConfigureAwait(false);
        SelfTestSuite.CheckEq($"[29] Actor 回收后状态从仓储接上（uid={dedupUid}）", afterCoins, 2L);

        // 连接都关了，空闲回收必须把自己收拾干净——这两条红了就是容器或注册表在泄漏
        Console.WriteLine("  等待空闲回收（sweep 5s + idle 3s + 余量）…");
        await Task.Delay(TimeSpan.FromSeconds(12)).ConfigureAwait(false);
        SelfTestSuite.CheckEq("[29] Session 绑定表回落到 0", server.Players.Count, 0);
        SelfTestSuite.CheckEq("[29] Actor 容器在空闲回收后归零", server.Actors!.Count, 0);
    }

    /// <summary>
    /// 纯客户端压测：连一个**已经在别的进程里跑着**的服务端，只量客户端这边的行为。
    /// 存在的理由只有一个——分配归因。同一进程里量到的「每帧 N 字节」是客户端+服务端合计，
    /// 拆不开；分成两个进程之后，客户端自报一份，服务端的从 /healthz 的
    /// allocatedBytes/frames 里取，两边才是可比的数字。
    /// </summary>
    /// <remarks>
    /// 凭据的第二项是**密码**（服务端打印的 <c>interop-cred=账号:密码</c>），不是会话票：
    /// 票由服务进程内的随机密钥签出，跨进程根本签不出来；密码走的是 PBKDF2 那条生产路径。
    /// </remarks>
    public static async Task RunClientAsync(int port, int seconds, int clients, IReadOnlyList<(string Account, string Credential)> creds)
    {
        if (seconds <= 0) throw new ArgumentOutOfRangeException(nameof(seconds), "时长必须为正数");
        if (clients <= 0) throw new ArgumentOutOfRangeException(nameof(clients), "连接数必须为正数");
        if (clients > creds.Count)
            throw new ArgumentException($"凭据不够：{clients} 个连接只有 {creds.Count} 份", nameof(creds));

        Console.WriteLine($"== Apex v3 load：{seconds}s / {clients} 连接 → 127.0.0.1:{port} ==");
        var stats = new Stats();
        long allocStart = GC.GetTotalAllocatedBytes(precise: true);
        var duration = TimeSpan.FromSeconds(seconds);
        using var cts = new CancellationTokenSource();
        var workers = new List<Task>(clients);
        for (int i = 0; i < clients; i++)
        {
            // 一个连接一张票：同一 uid 的第二次登录会把上一条连接踢掉，
            // 那样「N 个连接」实际只有 1 个在跑，吞吐与分配都成了假的。
            var (account, token) = creds[i];
            workers.Add(Task.Run(() => WorkerAsync(port, account, duration, stats, cts.Token, token)));
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        long allocEnd = GC.GetTotalAllocatedBytes(precise: true);
        long allocBytes = allocEnd - allocStart;
        long frames = Math.Max(1, stats.Sent + stats.Received);
        Console.WriteLine($"  发出 {stats.Sent} / 收到 {stats.Received} / 登录失败 {stats.LoginFailed}" +
                          $"（超时 {stats.LoginTimeout} / 拒连 {stats.LoginRefused} / 凭据被拒 {stats.LoginRejected}" +
                          $" / 其它 {stats.LoginFailed - stats.LoginTimeout - stats.LoginRefused - stats.LoginRejected}）");
        Console.WriteLine($"  被拒 {stats.Rejected} 帧（单独计数，不进延迟样本）");
        Console.WriteLine($"  吞吐 {stats.Sent / (double)seconds:F0} msg/s");
        var (p50, p99, max, samples) = stats.Percentiles();
        Console.WriteLine($"  延迟 p50 {p50:F1}ms  p99 {p99:F1}ms  max {max:F1}ms（{samples} 样本）");
        Console.WriteLine($"  客户端分配 {(allocBytes / 1024.0 / 1024.0):F1}MB / 每帧 {(double)allocBytes / frames:F0}B");
        SelfTestSuite.Check("[66] load 场景所有连接都登录成功", stats.LoginFailed == 0, $"({stats.LoginFailed} 个失败)");
        SelfTestSuite.Check("[66] load 场景请求不丢帧", stats.Received == stats.Sent,
            $"(发出 {stats.Sent}，收到 {stats.Received})");
    }

    /// <summary>
    /// 同一帧连发两次，返回第一次的响应值；并断言第二次没有把状态再改一遍。
    /// 去重表按 (uid, 连接, MsgId, RequestId) 记账，所以两次必须在同一条连接上。
    /// </summary>
    private static async Task<long> AddCoinsTwiceAsync(int port, string account, int reqId, string label)
    {
        using var conn = new FrameClient(port);
        await conn.SendAsync(SelfTestSuite.MakeProto(MsgIds.C2G_LoginRequest, 1, SelfTestSuite.Cred(account))).ConfigureAwait(false);
        await conn.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "G2C_LoginResponse")
            .ConfigureAwait(false);

        byte[] frame = SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, reqId, new AddCoinsReq { Delta = 1 });
        await conn.SendAsync(frame).ConfigureAwait(false);
        long first = await ReadCoinsAsync(conn, reqId).ConfigureAwait(false);

        await conn.SendAsync(frame).ConfigureAwait(false);   // 同一帧重发：必须回放缓存，而不是再扣一次
        long second = await ReadCoinsAsync(conn, reqId).ConfigureAwait(false);

        SelfTestSuite.CheckEq(label, second, first);
        return first;
    }

    private static async Task<long> ReadCoinsAsync(FrameClient conn, int reqId)
    {
        var frame = await conn.WaitForAsync(
            f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == reqId, "AddCoinsRes").ConfigureAwait(false);
        return AddCoinsRes.Parser.ParseFrom(frame.Payload.ToArray()).Coins;
    }

    /// <summary>一个连接：登录一次，然后在途窗口之内持续发请求，读到响应就记一次延迟。</summary>
    private static async Task WorkerAsync(
        int port, string account, TimeSpan duration, Stats stats, CancellationToken ct,
        string? externalCredential = null)
    {
        FrameClient conn;
        Frame login;
        try
        {
            // 连接本身也要在 try 里：300 条连接同时建的时候内核会拒掉几条（backlog/端口），
            // 而一条拒连曾把整轮测量打断——那时连「有几个连不进来」这个数字都拿不到。
            conn = new FrameClient(port);
            // 外部凭据：跨进程压测时客户端没有签名密钥（密钥在服务进程里随机生成），
            // 服务端打印的是「账号:密码」，所以走密码校验那条生产路径。
            // 曾经把它当票塞进 Ticket 字段——服务端按票验签必然失败，回一个
            // G2C_LoginResponse{Error=TokenExpired}，而下面只比对 MsgId，于是
            // uid=0 一路跑到尾：登录「成功」、每条请求都撞认证闸门、
            // 「发出==收到」还成立（401 也是应答），压测数字全是拒绝路径的。
            var loginReq = externalCredential is null
                ? SelfTestSuite.Cred(account)
                : SelfTestSuite.Cred(account, externalCredential);
            await conn.SendAsync(SelfTestSuite.MakeProto(MsgIds.C2G_LoginRequest, 1, loginReq), ct)
                .ConfigureAwait(false);
            login = await conn.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "G2C_LoginResponse", ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.Net.Sockets.SocketException
                                       or OperationCanceledException)
        {
            // 登录没成就直接退出这个 worker：让 soak 在末尾的判据里报「有几个连不进来」，
            // 而不是用一个未处理异常把整轮测量打断——后者连数字都拿不到。
            if (ex is TimeoutException) Interlocked.Increment(ref stats.LoginTimeout);
            else if (ex is System.Net.Sockets.SocketException) Interlocked.Increment(ref stats.LoginRefused);
            Interlocked.Increment(ref stats.LoginFailed);
            return;
        }
        // 登录成功之后才接管释放：连接是在 try 里建的，失败路径没有可释放的东西
        using var _conn = conn;

        // 应答回来 ≠ 登录成功：密码错/票失效是业务错误码，帧照样答得出来。
        // 不查这一下，压测会在「全部未认证」的状态下跑完并自报一切正常。
        var loginRes = G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray());
        if (loginRes.Error != ErrorCode.Unspecified || loginRes.PlayerId == 0)
        {
            Interlocked.Increment(ref stats.LoginRejected);
            Interlocked.Increment(ref stats.LoginFailed);
            return;
        }
        long uid = loginRes.PlayerId;

        var pending = new ConcurrentDictionary<int, long>();
        // 故意打成被拒的那几条请求的 RequestId：它们的应答要计数，但不能进延迟直方图。
        var rejectedProbes = new ConcurrentDictionary<int, byte>();
        using var window = new SemaphoreSlim(InFlightWindow, InFlightWindow);
        // 每个 worker 自己一份取消源：排空之后靠它叫停读者，否则 await 读者会一直等到外层超时
        using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = workerCts.Token;
        bool closed = false;

        var reader = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                Frame frame;
                try
                {
                    frame = await conn.ReadAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
                {
                    Volatile.Write(ref closed, true);
                    Interlocked.Increment(ref stats.ServerClosed);
                    return;
                }
                // 去重回放的响应、或已被回收的请求：没有主的帧直接丢掉，不能当成延迟样本
                if (!pending.TryRemove(frame.RequestId, out var startedAt)) continue;
                Interlocked.Increment(ref stats.Received);
                // 「识别」与「处置」分开：识别无条件做，处置才决定进不进延迟样本。
                // 合成一句的话，判据会和被测行为同源——旧行为（拒绝也记延迟）下那条
                // 「样本 == 收到 - 被拒」的等式照样成立，用例永远绿（实测踩过）。
                // 业务拒绝（幂等键非法）回的是「正常帧 + Code=400」，不是 IsError，两种都要认。
                bool rejected = frame.IsError || rejectedProbes.TryRemove(frame.RequestId, out _);
                if (rejected) Interlocked.Increment(ref stats.Rejected);
                // 被拒的应答不进延迟直方图：它证明的是「服务端按约定拒了」，不是「服务端慢」。
                // 混进去的话，一次限流/参数错误爆发就能把 p99 说成「服务端卡了」，
                // 而真正慢的那几次被一堆毫秒级的拒绝样本冲淡——两头都失真。
                if (rejected)
                {
                    window.Release();
                    continue;
                }
                stats.Record(SystemClock.Instance.TimestampMs - startedAt);
                Interlocked.Increment(ref stats.Samples);
                window.Release();
            }
        });

        // 环里放最近若干帧的原始字节，用来制造「重发一份早已答过的请求」
        var history = new byte[64][];
        int reqId = 2;
        long endAt = SystemClock.Instance.TimestampMs + (long)duration.TotalMilliseconds;
        try
        {
            while (SystemClock.Instance.TimestampMs < endAt && !Volatile.Read(ref closed))
            {
                await window.WaitAsync(ct).ConfigureAwait(false);
                if (Volatile.Read(ref closed)) { window.Release(); break; }
                int id = reqId++;
                byte[] frame = id % 7 == 0
                    ? SelfTestSuite.MakeProto(MsgIds.GetProfileReq, id, new GetProfileReq { Uid = uid })
                    : SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, id, new AddCoinsReq { Delta = 1 });
                // 每 13 条塞一条必定被拒的请求（幂等键非法 = 业务码 400，见 [41]）：
                // 不制造被拒，就永远没人回答「被拒的应答有没有被当成延迟样本」。
                if (id % 13 == 0)
                {
                    rejectedProbes[id] = 0;
                    frame = SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, id,
                        new AddCoinsReq { Delta = 1, IdemKey = "$where" });
                }

                pending[id] = SystemClock.Instance.TimestampMs;
                history[id % 64] = frame;
                await conn.SendAsync(frame, ct).ConfigureAwait(false);
                Interlocked.Increment(ref stats.Sent);

                // 重发一份 40 个请求之前的帧：那份要么还在去重窗口里（回放缓存），
                // 要么已被淘汰（真的再执行一次）。两种结果都不该让服务端出错。
                if (id > ReplayHistory && id % 11 == 0)
                {
                    var old = history[(id - ReplayHistory) % 64];
                    if (old is not null)
                    {
                        await conn.SendAsync(old, ct).ConfigureAwait(false);
                        Interlocked.Increment(ref stats.Duplicates);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            Volatile.Write(ref closed, true);
            Interlocked.Increment(ref stats.ServerClosed);
        }

        // 收尾：等在途的都答完再断，否则「收到 == 发出」会因为最后 32 个请求永远差一点
        long drainUntil = SystemClock.Instance.TimestampMs + 5000;
        while (!pending.IsEmpty && SystemClock.Instance.TimestampMs < drainUntil)
            await Task.Delay(20, CancellationToken.None).ConfigureAwait(false);

        workerCts.Cancel();   // 读者只靠取消退出（它在等下一帧，没有帧可等了）
        try { await reader.ConfigureAwait(false); } catch (Exception) { }
    }

    private static async Task MonitorAsync(Stats stats, ServerHost server, CancellationToken ct)
    {
        long startedAt = SystemClock.Instance.TimestampMs;
        long lastSent = 0;
        long lastAt = startedAt;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            long now = SystemClock.Instance.TimestampMs;
            long sent = Interlocked.Read(ref stats.Sent);
            long received = Interlocked.Read(ref stats.Received);
            double rate = (sent - lastSent) / Math.Max(1, now - lastAt) * 1000.0;
            lastSent = sent;
            lastAt = now;

            Console.WriteLine(
                $"  t={(now - startedAt) / 1000,4}s {rate,6:F0} msg/s  在途={sent - received}  " +
                $"actors={server.Actors?.Count ?? 0}  players={server.Players.Count}  " +
                $"heap={GC.GetTotalMemory(false) / 1024.0 / 1024.0:F1}MB(含垃圾)  " +
                $"rss={MeasureRss() / 1024.0 / 1024.0:F0}MB");
        }
    }

    private static long MeasureHeap()
    {
        // forceFullCollection: true 会先做完整回收再返回大小，否则量到的是垃圾而不是残留
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private static long MeasureRss()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var p = Process.GetCurrentProcess();
        p.Refresh();
        return p.WorkingSet64;
    }

    private sealed class Stats
    {
        // 延迟用固定大小的毫秒直方图，不存样本：存全量样本会把「测量工具」自己的内存
        // 算到被测服务身上（245 万个 double ≈ 33MB，正好把泄漏判据撑红）。
        private const int Buckets = 5000;
        private readonly long[] _histogram = new long[Buckets + 1];
        private readonly object _gate = new();
        private long _maxMs;

        public long Sent;
        public long Received;
        public long Duplicates;
        public long ServerClosed;
        /// <summary>被拒的应答（错误帧）：单独计数，不进延迟直方图。</summary>
        public long Rejected;
        /// <summary>真正进延迟直方图的样本数。与 <see cref="Rejected"/> 互斥，两者相加应等于收到。</summary>
        public long Samples;
        /// <summary>登录就没成的连接：与「跑到一半被断」分开，否则看输出不知道是入口还是中途。</summary>
        public long LoginFailed;
        /// <summary>登录窗口内没等到应答：多半是测量端自己排队，不是服务端拒了你。</summary>
        public long LoginTimeout;
        /// <summary>连接就被拒了：入口/名额/上限问题，与服务端负载无关。</summary>
        public long LoginRefused;
        /// <summary>应答回来了但凭据不对（密码错/票失效）：这条连接后面每条请求都会被闸门拒掉。</summary>
        public long LoginRejected;

        public void Record(long ms)
        {
            int bucket = (int)Math.Min(ms, Buckets);
            lock (_gate)
            {
                _histogram[bucket]++;
                if (ms > _maxMs) _maxMs = ms;
            }
        }

        public (double P50, double P99, double Max, long Count) Percentiles()
        {
            lock (_gate)
            {
                long total = 0;
                foreach (var n in _histogram) total += n;
                if (total == 0) return (0, 0, 0, 0);

                return (At(total, 0.50), At(total, 0.99), _maxMs, total);
            }
        }

        /// <summary>第 q 分位落在哪个毫秒桶里（累计计数第一次越过分位点）。</summary>
        private double At(long total, double q)
        {
            long target = (long)Math.Ceiling(total * q);
            long seen = 0;
            for (int ms = 0; ms <= Buckets; ms++)
            {
                seen += _histogram[ms];
                if (seen >= target) return ms;
            }
            return Buckets;
        }
    }
}
