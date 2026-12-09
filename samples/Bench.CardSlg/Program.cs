using System.Diagnostics;
using System.Net;
using MongoDB.Driver;
using Apex.Actors;
using Apex.Demo;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Persistence.Mongo;
using Apex.Protocol;
using Apex.Routing;
using Apex.Server;
using Apex.Sessions;
using Apex.Time;
using Apex.Transport.Tcp;

namespace Apex.Bench;

/// <summary>
/// 卡牌 + SLG 真实业务基准。
///
/// 它回答的问题不是「框架能跑多快」，而是「按真实状态大小、真实 Mongo、真实 handler 链，
/// 单节点能扛多少在线」。README 里那张表量的是传输天花板（内存仓储、空 handler、空状态），
/// 那个数字不能用来定机器规格——这一份才是。
///
/// 用法：
///   --mongo mongodb://127.0.0.1:27017   真库（不给则内存仓储，报告里会标明）
///   --actors 20000                      玩家数
///   --connections 64                    客户端连接数（一条连接压多个玩家）
///   --seconds 60                        稳态时长（不含预热）
///   --rate 5000                         目标消息速率 msg/s
///   --warmup 10                         预热时长
///   --runs 1                            重复轮次（多轮取 median 由脚本做）
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var cfg = BenchConfig.Parse(args);

        if (cfg.TimerBench > 0)
            return await TimerBench.RunAsync(cfg.TimerBench, cfg.TimerSpread).ConfigureAwait(false) ? 0 : 1;

        if (cfg.PushBench > 0)
            return await PushBench.RunAsync(cfg.PushMembers, cfg.PushBench, cfg.PushRate).ConfigureAwait(false) ? 0 : 1;

        if (cfg.AllocAttr)
            return await AllocAttr.RunAsync().ConfigureAwait(false) ? 0 : 1;

        if (cfg.ConnBench > 0)
            return await ConnBench.RunAsync(cfg.ConnBench, cfg.ConnHold).ConfigureAwait(false) ? 0 : 1;

        if (cfg.BattleBench > 0)
            return await BattleBench.RunAsync(cfg.BattleBench, cfg.BattleUnits).ConfigureAwait(false) ? 0 : 1;

        if (cfg.BattleVectors)
        {
            foreach (var line in NextBattle.Core.BattleVectors.Manifest())
                Console.WriteLine(line);
            return 0;
        }

        Console.WriteLine("== Apex 卡牌+SLG 基准 ==");
        Console.WriteLine($"[bench] 数据源：{BenchCatalog.Source}");
        // 分进程档的客户端一半：连别人的端口，不在本进程建服务端。
        // 必须在这里早退：只要本进程也起了服务端，两个进程就又开始抢同一批核，
        // 而「抢核」正是同进程数字不可用的全部原因（README：同进程 8.6 万 vs 分进程 51 万）。
        if (cfg.ConnectPort > 0) return await ConnectModeAsync(cfg).ConfigureAwait(false);

        Console.WriteLine($"[bench] actors={cfg.Actors} connections={cfg.Connections} rate={(cfg.Rate > 0 ? cfg.Rate + "/s" : "饱和（不限速）")} 稳态={cfg.Seconds}s 预热={cfg.Warmup}s");

        IStateRepository<BenchPlayerState> storage;
        CountingRepository counting;
        if (cfg.Mongo is { Length: > 0 })
        {
            if (cfg.Partitioned)
            {
                var partitionRepo = MongoPartitionedStateRepository<BenchPlayerState>.Create(new MongoOptions
                {
                    ConnectionString = cfg.Mongo,
                    Database = cfg.Database,
                    CollectionPrefix = "bench_part",
                    // 默认池是 100 / 队列 500，在「每个 actor 各自落库」的写法下不够用：
                    // 实测 2000 actor 时队列溢满、抛 MongoWaitQueueFullException 而那一轮状态没落库。
                    MaxConnectionPoolSize = cfg.MongoPool,
                    MaxConnecting = cfg.MongoPool,
                });
                await partitionRepo.EnsureIndexesAsync("player").ConfigureAwait(false);
                counting = new CountingRepository(partitionRepo);
                storage = counting;
                Console.WriteLine($"[bench] 存储：MongoDB {cfg.Database}（分区写，集合 bench_part_player）");
            }
            else
            {
                var mongo = MongoStateRepository<BenchPlayerState>.Create(new MongoOptions
                {
                    ConnectionString = cfg.Mongo,
                    Database = cfg.Database,
                    CollectionPrefix = "bench_state",
                    MaxConnectionPoolSize = cfg.MongoPool,
                    MaxConnecting = cfg.MongoPool,
                });
                await mongo.EnsureIndexesAsync().ConfigureAwait(false);
                counting = new CountingRepository(mongo);
                storage = counting;
                Console.WriteLine($"[bench] 存储：MongoDB {cfg.Database}（整份写）");
            }
        }
        else
        {
            counting = new CountingRepository(new InMemoryStateRepository<BenchPlayerState>());
            storage = counting;
            Console.WriteLine("[bench] 存储：内存（**写放大数字不代表 Mongo 真实成本**）");
        }

        // outbox：存副作用记录。--outbox 关着时两个都不传，
        // 这样「开 / 不开」两轮的差别只有这一个变量。
        CountingOutboxStore? outboxCounter = null;
        IOutboxStore? outboxStore = null;
        IOutboxSink? outboxSink = null;
        if (cfg.Outbox)
        {
            var inner = cfg.Mongo is { Length: > 0 }
                ? (IOutboxStore)MongoOutboxStore.Create(new MongoOptions
                {
                    ConnectionString = cfg.Mongo,
                    Database = cfg.Database,
                })
                : new InMemoryOutboxStore();
            if (inner is MongoOutboxStore mongoOutbox)
                await mongoOutbox.EnsureIndexesAsync().ConfigureAwait(false);
            outboxCounter = new CountingOutboxStore(inner);
            outboxStore = outboxCounter;
            // 基准的消费端什么都不做：要量的是 outbox 的写入成本，
            // 真发邮件会把「下游延迟」混进数字里。
            outboxSink = new NoopBenchSink();
            Console.WriteLine($"[bench] outbox：开（{(cfg.Mongo is { Length: > 0 } ? "MongoDB" : "内存")}）");
        }

        // 跨 Actor 合批：把 N 个 Actor 的脏分区合成一次 bulkWrite。
        // 不开时是「每个 Actor 每轮各发一次只带 2 个文档的 bulkWrite」，
        // 实测 2000 Actor 会把 Mongo 连接池占满并抛 MongoWaitQueueFullException 而状态没落库。
        StateWriteBatcher<BenchPlayerState>? writeBatcher = null;
        if (cfg.WriteBatch > 0)
        {
            if (storage is not IPartitionedStateBatchWriter<BenchPlayerState> batchWriter)
            {
                Console.WriteLine($"[bench] --write-batch {cfg.WriteBatch} 被忽略：当前存储不支持批量写（需要 --partitioned）");
            }
            else
            {
                // 合批的失败处理按整批走：一次 bulkWrite 抛异常只表示「整批没连上库」，
                // 重试的是整批而不是拆成 N 次单写（那等于把合批退化成没做）。
                writeBatcher = new StateWriteBatcher<BenchPlayerState>(
                    new ResilientPartitionedStateBatchWriter<BenchPlayerState>(batchWriter),
                    new StateWriteBatcherOptions
                    {
                        MaxBatchSize = cfg.WriteBatch,
                        Window = TimeSpan.FromMilliseconds(cfg.WriteBatchWindow),
                    });
                Console.WriteLine($"[bench] 落库合批：上限 {cfg.WriteBatch} 个 Actor / 窗口 {cfg.WriteBatchWindow}ms");
            }
        }

        // 登录复用演示仓的 LoginHandler，所以三个静态注入点必须给它
        LoginHandler.VerifyPassword = DemoAccounts.Verify;
        LoginHandler.VerifyTicket = DemoAuth.Tokens.VerifyClaims;
        LoginHandler.IssueSession = (uid, sid, exp) => DemoAuth.Tokens.IssueSession(uid, exp, sid);

        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        transport.AcceptError += ex => Console.WriteLine($"[accept-error] {ex.GetType().Name}: {ex.Message}");

        var options = new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(5),
            // 基准里每条请求都是独立的，去重表只是走过场；窗口调小让它别占内存
            RequestDeduplicationWindow = TimeSpan.FromSeconds(5),
            // 每个 actor 每 5s 落一次，这是真实业务的默认节奏。
            // 落库失败在框架里是静默的（FlushAsync 吞异常、只发 PersistError 事件），
            // 这里必须自己挂上去：首次实测就是因此发现「100 个 actor 一个都没落库」而进程毫不知情。
            ActorFactory = (id, clock) =>
            {
                var actor = new BenchPlayerActor(id, storage, clock, TimeSpan.FromSeconds(5),
                    outbox: outboxStore, outboxSink: outboxSink, writeBatcher: writeBatcher);
                actor.PersistError += (failed, ex) =>
                    Console.WriteLine($"[persist-error] {failed}: {ex.GetType().Name}: {ex.Message}");
                return actor;
            },
            ActorIdleTimeout = TimeSpan.FromMinutes(10),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            // 客户端自己控速，别被框架的每连接限速截断
            MessagesPerSecondPerConnection = 0,
            MaxConnections = cfg.Connections + 8,
            RequireAuthentication = true,
        };

        var server = new ServerHost(transport, options);
        server.Error += ex => Console.WriteLine($"[error] {ex}");
        server.Actors!.ActorError += (id, ex) => Console.WriteLine($"[actor-error] {id}: {ex.Message}");

        server.Serializers.RegisterAll();
        server.RegisterGenerated();                       // 登录（演示仓）
        var actors = server.Actors!;
        server.Router.Register(MsgIds.CitySnapshotReq, new CitySnapshotHandler(actors), MsgMeta.ResponseOf(MsgIds.CitySnapshotReq));
        server.Router.Register(MsgIds.MarchOrderReq, new MarchOrderHandler(actors), MsgMeta.ResponseOf(MsgIds.MarchOrderReq));
        server.Router.Register(MsgIds.MarchSettleReq, new MarchSettleHandler(actors), MsgMeta.ResponseOf(MsgIds.MarchSettleReq));
        server.Router.Register(MsgIds.MailPullReq, new MailPullHandler(actors), MsgMeta.ResponseOf(MsgIds.MailPullReq));

        await server.StartAsync().ConfigureAwait(false);
        int port = transport.BoundPort;
        Console.WriteLine($"[bench] listening 127.0.0.1:{port}");

        // 分进程档的服务端一半：只服务，不自己压自己。
        if (cfg.ServeOnly) return await ServeUntilAsync(server, port).ConfigureAwait(false);

        // 预热：把状态铺开。20k × 100KB = 2GB 的首次落库成本不该算进稳态
        var clients = new List<BenchClient>(cfg.Connections);
        try
        {
            for (int i = 0; i < cfg.Connections; i++)
            {
                var client = BenchClient.Connect("127.0.0.1", port);
                await client.LoginAsync($"bench{i}", DemoAccounts.DemoPassword, CancellationToken.None)
                    .ConfigureAwait(false);
                clients.Add(client);
            }
            Console.WriteLine($"[bench] {clients.Count} 条连接已登录");

            // 先把每个 actor 都激活一次，别把「首次落库」摊进稳态。
            // 不预载的话，随机 uid 要到第 3–4 轮请求才把 2000 个 actor 覆盖完，
            // 而首次落库要写全部分区（4 个固定 + 每队一个），那笔代价会被当成稳态写放大。
            await PreloadAsync(clients, cfg, counting).ConfigureAwait(false);

            // 等「全部 actor 的首次落库」真正完成，再开始计数。
            // 新 actor 的第一次落库必然写全部分区（4 个固定 + 每队一个），
            // 那是初始化代价而不是稳态写放大。不设这道屏障就只能靠猜等待时间，
            // 实测上会漏掉最后一批首次落库，把「分区写/次」报到 10+ 而不是 1~2。
            var settle = Stopwatch.StartNew();
            while (actors.Count < cfg.Actors && settle.Elapsed < TimeSpan.FromSeconds(90))
                await Task.Delay(250).ConfigureAwait(false);
            // 再等「全部 actor 的首次落库」写完。
            // 新 actor 的第一次落库必然写全部分区（4 个固定 + 每队一个），
            // 那是初始化代价而不是稳态写放大。不设这道屏障就只能靠猜等待时间，
            // 实测上会漏掉最后一批首次落库，把「分区写/次」报到 10+ 而不是 1~2。
            // 屏障判据用「已落库的不同状态数」：它跟存储实现无关。
            settle.Restart();
            while (counting.DistinctStates < cfg.Actors && settle.Elapsed < TimeSpan.FromSeconds(90))
            {
                await Task.Delay(250).ConfigureAwait(false);
                if ((int)settle.Elapsed.TotalSeconds % 5 == 0 && (int)(settle.Elapsed.TotalMilliseconds % 1000) < 250)
                    Console.WriteLine($"[bench][diag] t={settle.Elapsed.TotalSeconds:F0}s actors={actors.Count} " +
                        $"saves={counting.Saves} stores={counting.DistinctStates} loads={counting.Loads} writes={counting.PartitionWrites}");
            }
            // 再等一个落库周期，让最后一笔脏标记清干净
            await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
            Console.WriteLine($"[bench] 预载完成：actor {actors.Count} 个，已落库 {counting.DistinctStates} 个（耗时 {settle.Elapsed.TotalSeconds:F1}s）");

            var stats = new BenchStats();
            await DriveAsync(clients, cfg, warmup: true, stats).ConfigureAwait(false);
            Console.WriteLine($"[bench] 预热完成：{stats.Count} 条请求，actor {actors.Count} 个");

            stats = new BenchStats();
            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            long allocStart = GC.GetTotalAllocatedBytes(precise: false);
            long savesStart = counting.Saves, bytesStart = counting.Bytes;
            long writesStart = counting.PartitionWrites;
            // 计数器是「进程启动至今」的累计值。要算稳态每帧分配，必须取窗口差分：
            // 直接读 Snapshot().BytesPerFrame 会把启动期的 BSON 注册、JIT、Luban 预解析一起摊进去。
            // 分区写条数同理：预载阶段每个 actor 的首次落库要写 24 个分区，
            // 那个数字算进去会把「分区写/次」从 1~2 报到 8+。
            var before = server.Snapshot();
            var sw = Stopwatch.StartNew();

            await DriveAsync(clients, cfg, warmup: false, stats).ConfigureAwait(false);
            sw.Stop();

            int gc0End = GC.CollectionCount(0), gc1End = GC.CollectionCount(1), gc2End = GC.CollectionCount(2);
            long allocEnd = GC.GetTotalAllocatedBytes(precise: false);
            long saves = counting.Saves - savesStart, bytes = counting.Bytes - bytesStart;
            long partitionWrites = counting.PartitionWrites - writesStart;

            var after = server.Snapshot();
            Report(cfg, stats, sw.Elapsed, gc0End - gc0, gc1End - gc1, gc2End - gc2,
                allocEnd - allocStart, saves, bytes, partitionWrites, counting, actors.Count, before, after,
                outboxCounter);
        }
        finally
        {
            foreach (var c in clients) await c.DisposeAsync().ConfigureAwait(false);
            await server.DisposeAsync().ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// 分进程档的服务端一半：只服务，不自压。
    /// 退出只认 SIGTERM / SIGINT——**不能用 stdin 关闭当停止信号**：CI 与管道下的标准输入
    /// 天然是 /dev/null，读一次就 EOF，服务端会在客户端连上来之前就退掉（实测：Connection refused）。
    /// 四小时硬上限只是防孤儿进程，正常路径是脚本发 SIGTERM。
    /// </summary>
    private static async Task<int> ServeUntilAsync(ServerHost server, int port)
    {
        Console.WriteLine($"[bench][serve] port={port}");
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGTERM,
            ctx => { ctx.Cancel = true; stop.TrySetResult(); });
        using var intr = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGINT,
            ctx => { ctx.Cancel = true; stop.TrySetResult(); });

        // 每 500ms 取一次服务端计数，并留住最近 10s 的样本。
        // 为什么要窗口：整个进程生命周期的每帧分配会把启动期的 JIT、BSON 注册、
        // 首笔落库一起摸进去（实测 38KB/帧，比稳态高两个数量级），那个数字回答不了
        // 「稳态每帧多少垃圾」。客户端的稳态一般 ≥10s，于是这个窗口能对上它。
        var samples = new List<(DateTime At, ServerCounters Snap)>(26);
        using var samplerStop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!samplerStop.IsCancellationRequested)
            {
                lock (samples)
                {
                    samples.Add((DateTime.UtcNow, server.Snapshot()));
                    while (samples.Count > 2 && (DateTime.UtcNow - samples[0].At).TotalSeconds > 20)
                        samples.RemoveAt(0);
                }
                try { await Task.Delay(500, samplerStop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        });

        await Task.WhenAny(stop.Task, Task.Delay(TimeSpan.FromHours(4))).ConfigureAwait(false);
        await samplerStop.CancelAsync().ConfigureAwait(false);
        await sampler.ConfigureAwait(false);

        try
        {
            var snap = server.Snapshot();
            double lifetimePerFrame = snap.Frames == 0 ? 0 : (double)snap.AllocatedBytes / snap.Frames;
            Console.WriteLine($"服务端处理帧数 {snap.Frames}");
            Console.WriteLine($"服务端累计分配 {(double)snap.AllocatedBytes / (1024 * 1024):F1} MB");
            Console.WriteLine($"服务端分配/帧 {lifetimePerFrame:F0} B（整个进程生命周期，含启动期）");
            // 取「至少 10s 前」的最新一份样本：那才是稳态窗口。不足 10s（短轮次）就取最老的一份。
            (DateTime At, ServerCounters Snap)? baseSample = null;
            lock (samples)
            {
                foreach (var s in samples)
                    if ((DateTime.UtcNow - s.At).TotalSeconds >= 10) baseSample = s;
                if (baseSample is null && samples.Count > 0) baseSample = samples[0];
            }
            if (baseSample is { } w)
            {
                long dFrames = snap.Frames - w.Snap.Frames;
                long dBytes = snap.AllocatedBytes - w.Snap.AllocatedBytes;
                double seconds = (DateTime.UtcNow - w.At).TotalSeconds;
                double windowPerFrame = dFrames == 0 ? 0 : (double)dBytes / dFrames;
                Console.WriteLine($"服务端分配/帧 {windowPerFrame:F0} B（最近 {seconds:F1}s 窗口，{dFrames} 帧）");
                Console.WriteLine($"服务端入站速率 {(seconds > 0 ? dFrames / seconds : 0):F0} msg/s（同窗口）");
            }
            Console.WriteLine($"Actor 实例    {server.Actors?.Count ?? 0}");
            Console.WriteLine($"连接数        {snap.Connections}（接受 {snap.Accepted}，拒连 {snap.RejectedUnauthenticated + snap.RejectedOverflow}）");
            Console.WriteLine($"GC            gen0={GC.CollectionCount(0)} gen1={GC.CollectionCount(1)} gen2={GC.CollectionCount(2)}");
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
        return 0;
    }

    /// <summary>
    /// 分进程档的客户端一半：只压别人，不在本进程建服务端。
    /// 这里的吐吞是「发出并收回」的闭合回路速率，延迟含两次回环与客户端自身调度；
    /// 服务端每帧分配、连接数、接受数由服务端进程自己在他那头打。
    /// </summary>
    private static async Task<int> ConnectModeAsync(BenchConfig cfg)
    {
        Console.WriteLine($"[bench][client] 连 127.0.0.1:{cfg.ConnectPort}，connections={cfg.Connections} "
            + $"rate={(cfg.Rate > 0 ? cfg.Rate + "/s" : "饱和（不限速）")} 稳态={cfg.Seconds}s 预热={cfg.Warmup}s");
        var clients = new List<BenchClient>(cfg.Connections);
        try
        {
            for (int i = 0; i < cfg.Connections; i++)
            {
                var client = BenchClient.Connect("127.0.0.1", cfg.ConnectPort);
                await client.LoginAsync($"bench{i}", DemoAccounts.DemoPassword, CancellationToken.None)
                    .ConfigureAwait(false);
                clients.Add(client);
            }
            Console.WriteLine($"[bench][client] {clients.Count} 条连接已登录");

            // 分进程档不做 PreloadAsync 的「等全部落库」屏障：那道屏障靠服务端进程里的
            // 仓储计数器，跨进程拿不到。激活成本让它落在预热里，稳态从预热之后算起。
            var stats = new BenchStats();
            await DriveAsync(clients, cfg, warmup: true, stats).ConfigureAwait(false);
            Console.WriteLine($"[bench][client] 预热完成：{stats.Count} 条请求");

            stats = new BenchStats();
            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            long allocStart = GC.GetTotalAllocatedBytes(precise: false);
            var sw = Stopwatch.StartNew();
            await DriveAsync(clients, cfg, warmup: false, stats).ConfigureAwait(false);
            sw.Stop();

            var lat = stats.LatencySnapshot();
            double throughput = stats.Count / sw.Elapsed.TotalSeconds;
            Console.WriteLine();
            Console.WriteLine("== 结果（客户端侧）==");
            Console.WriteLine($"吞吐          {throughput:F0} msg/s（{(cfg.Rate > 0 ? $"目标 {cfg.Rate}" : "饱和（不限速，闭合回路）")}，{stats.Count} 条 / {sw.Elapsed.TotalSeconds:F1}s）");
            Console.WriteLine($"延迟 p50      {lat.P50:F2} ms");
            Console.WriteLine($"延迟 p99      {lat.P99:F2} ms");
            Console.WriteLine($"延迟 max      {lat.Max:F2} ms");
            Console.WriteLine($"错误          {stats.Errors}");
            Console.WriteLine($"客户端 GC     gen0={GC.CollectionCount(0) - gc0} gen1={GC.CollectionCount(1) - gc1} gen2={GC.CollectionCount(2) - gc2}");
            Console.WriteLine($"客户端分配    {(GC.GetTotalAllocatedBytes(precise: false) - allocStart) / (1024.0 * 1024.0):F1} MB（只有压测客户端，服务端在另一个进程）");
        }
        finally
        {
            foreach (var c in clients) await c.DisposeAsync().ConfigureAwait(false);
        }
        return 0;
    }

    /// <summary>
    /// 每个 actor 各发一条只读请求，把它们全部激活。
    ///
    /// **必须分波**：激活后的第一轮落库要写全部分区（4 个固定 + 每队一个，共 24 个），
    /// 2000 个 actor 同时来就是 48000 个文档、约 280 MB，一次打下去会把 Mongo 连接池
    /// 和 Actor 邮箱一起堵死（实测：12748 条 MongoWaitQueueFullException +
    /// AskAsync 5s 超时）。分波后每一波等它落完再发下一波，既避免雪崩，
    /// 又保证「测量开始时已无待写的首笔」。
    /// </summary>
    private static async Task PreloadAsync(List<BenchClient> clients, BenchConfig cfg,
        CountingRepository counting)
    {
        if (cfg.Actors <= 0) return;
        const int WaveSize = 200;

        for (long start = 1; start <= cfg.Actors; start += WaveSize)
        {
            long end = Math.Min(start + WaveSize - 1, cfg.Actors);
            var workers = Task.Run(async () =>
            {
                var pending = new List<Task>();
                for (long uid = start; uid <= end; uid++)
                {
                    var client = clients[(int)((uid - start) % clients.Count)];
                    pending.Add(client.CallAsync<CitySnapshotRes>(MsgIds.CitySnapshotReq,
                        new CitySnapshotReq { Uid = uid }, CancellationToken.None));
                }
                await Task.WhenAll(pending).ConfigureAwait(false);
            });

            try
            {
                await workers.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[bench] 预载 [{start},{end}] 失败：{ex.GetType().Name}: {ex.Message}");
                return;
            }

            // 等这一波落库完成再发下一波
            var wait = Stopwatch.StartNew();
            while (counting.DistinctStates < end && wait.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(100).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 按目标速率发请求。速率按「全部连接合计」算，不是每条连接各自算——
    /// 后者会让 connections 翻倍时总速率也翻倍，报告里的 msg/s 就不再是可比的量。
    ///
    /// **`--rate 0` 是不限速档**：每条连接发完就发下一条（闭合回路），量到的是
    /// 「这个连接数下能跑多快」，而不是「我们让它跑多快」。限速档的 msg/s 恒等于目标值，
    /// 拿它当上限是一种循环论证。
    /// </summary>
    private static async Task DriveAsync(
        List<BenchClient> clients, BenchConfig cfg, bool warmup, BenchStats stats)
    {
        double seconds = warmup ? cfg.Warmup : cfg.Seconds;
        if (seconds <= 0) return;

        double intervalMs = cfg.Rate > 0 ? cfg.Connections * 1000.0 / cfg.Rate : 0;   // 0 = 不限速
        long deadline = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
        using var cts = new CancellationTokenSource();

        var workers = new Task[clients.Count];
        for (int i = 0; i < clients.Count; i++)
        {
            int slot = i;
            workers[i] = Task.Run(async () =>
            {
                var client = clients[slot];
                var rng = new XorShift((ulong)(slot + 1) * 0x9E3779B97F4A7C15UL);
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    long uid = 1 + (long)(rng.Next() % (ulong)cfg.Actors);
                    // 4 种业务按 4:2:1:2 混合：读多写少，符合真实 SLG
                    int pick = (int)(rng.Next() % 9);
                    long started = Stopwatch.GetTimestamp();
                    try
                    {
                        if (pick < 4)
                        {
                            await client.CallAsync<CitySnapshotRes>(MsgIds.CitySnapshotReq,
                                new CitySnapshotReq { Uid = uid }, cts.Token).ConfigureAwait(false);
                        }
                        else if (pick < 6)
                        {
                            long arrive = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 30_000;
                            await client.CallAsync<MarchOrderRes>(MsgIds.MarchOrderReq,
                                new MarchOrderReq
                                {
                                    Uid = uid,
                                    TroopId = 1 + (int)(rng.Next() % 20),
                                    TargetX = 100, TargetY = 200, ArriveAt = arrive,
                                    IdemKey = $"{slot}-{rng.Next()}",
                                }, cts.Token).ConfigureAwait(false);
                        }
                        else if (pick < 7)
                        {
                            await client.CallAsync<MarchSettleRes>(MsgIds.MarchSettleReq,
                                new MarchSettleReq { MarchId = 1 + (int)(rng.Next() % 20), Uid = uid },
                                cts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            await client.CallAsync<MailPullRes>(MsgIds.MailPullReq,
                                new MailPullReq { Page = 1, Uid = uid }, cts.Token).ConfigureAwait(false);
                        }
                        if (warmup) stats.RecordCount();
                        else stats.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, pick);
                    }
                    catch (Exception ex) when (!warmup)
                    {
                        stats.RecordError(ex);
                    }

                    if (intervalMs > 0)
                    {
                        long due = Stopwatch.GetTimestamp() + (long)(intervalMs / 1000.0 * Stopwatch.Frequency);
                        int wait = (int)((due - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
                        if (wait > 0) await Task.Delay(wait, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            });
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    private static void Report(
        BenchConfig cfg, BenchStats stats, TimeSpan elapsed,
        int gc0, int gc1, int gc2, long allocated, long saves, long bytes, long partitionWrites,
        CountingRepository counting, int actorCount, ServerCounters before, ServerCounters after,
        CountingOutboxStore? outbox)
    {
        var lat = stats.LatencySnapshot();
        double throughput = stats.Count / elapsed.TotalSeconds;
        double writeMbPerSec = bytes / elapsed.TotalSeconds / (1024 * 1024);
        double docKb = counting.AverageDocumentBytes / 1024;

        Console.WriteLine();
        Console.WriteLine("== 结果 ==");
        Console.WriteLine($"数据源        {BenchCatalog.Source}");
        Console.WriteLine($"吞吐          {throughput:F0} msg/s（{(cfg.Rate > 0 ? $"目标 {cfg.Rate}" : "饱和（不限速，闭合回路）")}，{stats.Count} 条 / {elapsed.TotalSeconds:F1}s）");
        Console.WriteLine($"延迟 p50      {lat.P50:F2} ms");
        Console.WriteLine($"延迟 p99      {lat.P99:F2} ms");
        Console.WriteLine($"延迟 max      {lat.Max:F2} ms");
        Console.WriteLine($"错误          {stats.Errors}");
        Console.WriteLine($"GC            gen0={gc0} gen1={gc1} gen2={gc2}");
        Console.WriteLine($"进程分配      {allocated / (1024.0 * 1024.0):F1} MB（含服务端与压测客户端，同一进程）");
        // 服务端自身的每帧分配：取稳态窗口的设备端差分，避开压测客户端（同进程）与启动期开销。
        long framesDelta = after.Frames - before.Frames;
        double serverBytesPerFrame = framesDelta == 0
            ? 0
            : (double)(after.AllocatedBytes - before.AllocatedBytes) / framesDelta;
        Console.WriteLine($"服务端分配/帧 {serverBytesPerFrame:F0} B（窗口内 {after.Frames - before.Frames} 帧）");
        Console.WriteLine($"Actor 实例    {actorCount}（状态文档均 {docKb:F1} KB，覆盖 {counting.DistinctStates} 个）");
        Console.WriteLine($"落库次数      {saves}（{saves / elapsed.TotalSeconds:F0}/s）");
        if (counting.BatchCalls > 0)
        {
            // 往返次数才是合批省下来的东西：字节一个都没少（那是写放大判据的事），
            // 而每条往返都要占一个连接、一次网络 RTT、一次驱动状态机。
            Console.WriteLine($"落库往返      {counting.BatchCalls}（{counting.BatchCalls / elapsed.TotalSeconds:F0}/s），"
                + $"平均每批 {(double)saves / counting.BatchCalls:F1} 个 Actor，单批最大 {counting.MaxBatch}");
        }
        Console.WriteLine($"落库吞吐      {writeMbPerSec:F2} MB/s");
        // 写放大按「每次业务请求把多少字节搬到存储」算。不用 Mongo 的 serverStatus：
        // 那会把 WiredTiger 压缩比与 journal 一起算进来，数字大但无法归因。
        double perRequestKb = bytes / Math.Max(1, stats.Count) / 1024.0;
        double perActorKb5s = counting.DistinctStates == 0 ? 0
            : bytes / 1024.0 / counting.DistinctStates / Math.Max(0.001, elapsed.TotalSeconds) * 5;
        Console.WriteLine($"落库/请求     {perRequestKb:F2} KB");
        Console.WriteLine($"落库/actor    {perActorKb5s:F2} KB 每 5s（判据 <5KB 才算过关）");
        if (saves > 0) Console.WriteLine($"分区写/次     {(double)partitionWrites / saves:F2} 个");
        foreach (var (partition, average) in counting.PartitionSizes())
            Console.WriteLine($"  分区 {partition,-10} {average,10:F0} B");
        Console.WriteLine($"连接数        {after.Connections}（接受 {after.Accepted}，拒连 {after.RejectedUnauthenticated + after.RejectedOverflow}，限速 {after.RateLimited}）");
        Console.WriteLine($"慢消费者丢弃  {after.SlowConsumerDropped}");
        if (outbox is not null)
        {
            // outbox 的写入不进状态仓储的计数里：不单独列出来，就会得出
            // 「开 outbox 没有代价」这个结论，而它每次结算要多一次文档往返。
            double outboxMb = outbox.Bytes / elapsed.TotalSeconds / (1024 * 1024);
            Console.WriteLine($"outbox 写入   {outbox.Ops} 笔 / {outbox.Bytes / 1024.0:F0} KB（{outboxMb:F2} MB/s）");
            Console.WriteLine($"outbox 删除   {outbox.Deletes}（应 ≈ 写入笔数：投递成功即删）");
            Console.WriteLine($"outbox 合计   {(bytes + outbox.Bytes) / elapsed.TotalSeconds / (1024 * 1024):F2} MB/s（含状态与 outbox）");
            Console.WriteLine($"outbox 均摊   {outbox.Bytes / (double)Math.Max(1, stats.Count):F0} B 每请求");
        }
        else
        {
            Console.WriteLine("outbox        未开启（对照轮）");
        }
        Console.WriteLine($"常驻内存      {Environment.WorkingSet / (1024.0 * 1024.0):F0} MB");
        Console.WriteLine($"托管堆        {GC.GetTotalMemory(false) / (1024.0 * 1024.0):F1} MB");
    }
}

internal sealed class BenchConfig
{
    public int Actors { get; private init; } = 2000;
    public int Connections { get; private init; } = 64;
    public int Rate { get; private init; } = 5000;
    public int Seconds { get; private init; } = 60;
    public int Warmup { get; private init; } = 10;
    public string? Mongo { get; private init; }
    public string Database { get; private init; } = "apex_bench";
    public bool Partitioned { get; private init; }
    public int MongoPool { get; private init; } = 200;

    /// <summary>
    /// 只起服务端（分进程档的一半）：打出 `[bench][serve] port=N` 后等 SIGTERM（或 stdin 关闭）。
    /// 吞吐类判据必须分进程量——同进程里客户端与服务端抢同一批核，量到的是「谁先拿到核」。
    /// </summary>
    public bool ServeOnly { get; private init; }

    /// <summary>大于 0 时只当压测客户端，连这个端口（分进程档的另一半）。</summary>
    public int ConnectPort { get; private init; }

    /// <summary>大于 0 时只跑时间轮基准，不建服务端。容量判据（10 万条抖动 &lt;100ms）走这条。</summary>
    public int TimerBench { get; private init; }

    public int TimerSpread { get; private init; } = 10;

    /// <summary>大于 0 时只跑推送分组基准（秒）。判据：200 人组 1 万帧/s、p99 &lt; 10ms。</summary>
    public int PushBench { get; private init; }

    public int PushMembers { get; private init; } = 200;

    public int PushRate { get; private init; } = 50;

    /// <summary>只跑分配归因（每帧 876B 拆到构造级），不建服务端。</summary>
    public bool AllocAttr { get; private init; }

    /// <summary>开启 outbox（结算时多记一笔副作用）。用它跑「开 / 不开」两轮对比写放大。</summary>
    public bool Outbox { get; private init; }

    /// <summary>
    /// 落库合批上限（0 = 关，每个 Actor 各写各的）。
    /// 用它跑「开 / 关」两轮，判据是往返次数下降而写放大一个字节都不变。
    /// </summary>
    public int WriteBatch { get; private init; }

    /// <summary>合批窗口（毫秒）。这是纯人为延迟，直接加在每次落库上。</summary>
    public int WriteBatchWindow { get; private init; } = 2;

    /// <summary>大于 0 时只跑连接数标定（连接数 = 该值）。判据：全部建立、保持期零掉线、每连接 &lt; 64 KB。</summary>
    public int ConnBench { get; private init; }

    /// <summary>连接数标定里保持连接的秒数。</summary>
    public int ConnHold { get; private init; } = 10;

    /// <summary>大于 0 时只跑单场战斗重算基准（轮数）。判据：p99 &lt; 5ms。</summary>
    public int BattleBench { get; private init; }

    /// <summary>打印黄金向量清单（跨平台逐行比对用）。</summary>
    public bool BattleVectors { get; private init; }

    /// <summary>战斗基准里的单位数（一半对一半）。</summary>
    public int BattleUnits { get; private init; } = 12;

    public static BenchConfig Parse(string[] args)
    {
        var cfg = new BenchConfig();
        for (int i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : "";
            switch (args[i])
            {
                case "--actors": cfg = cfg.With(actors: int.Parse(Value())); break;
                case "--connections": cfg = cfg.With(connections: int.Parse(Value())); break;
                case "--rate": cfg = cfg.With(rate: int.Parse(Value())); break;
                case "--serve": cfg = cfg.With(serveOnly: true); break;
                case "--connect": cfg = cfg.With(connectPort: int.Parse(Value())); break;
                case "--seconds": cfg = cfg.With(seconds: int.Parse(Value())); break;
                case "--warmup": cfg = cfg.With(warmup: int.Parse(Value())); break;
                case "--mongo": cfg = cfg.With(mongo: Value()); break;
                case "--database": cfg = cfg.With(database: Value()); break;
                case "--partitioned": cfg = cfg.With(partitioned: true); break;
                case "--mongo-pool": cfg = cfg.With(mongoPool: int.Parse(Value())); break;
                case "--timer-bench": cfg = cfg.With(timerBench: int.Parse(Value())); break;
                case "--timer-spread": cfg = cfg.With(timerSpread: int.Parse(Value())); break;
                case "--push-bench": cfg = cfg.With(pushBench: int.Parse(Value())); break;
                case "--push-members": cfg = cfg.With(pushMembers: int.Parse(Value())); break;
                case "--push-rate": cfg = cfg.With(pushRate: int.Parse(Value())); break;
                case "--alloc-attr": cfg = cfg.With(allocAttr: true); break;
                case "--outbox": cfg = cfg.With(outbox: true); break;
                case "--write-batch": cfg = cfg.With(writeBatch: int.Parse(Value())); break;
                case "--write-batch-window": cfg = cfg.With(writeBatchWindow: int.Parse(Value())); break;
                case "--conn-bench": cfg = cfg.With(connBench: int.Parse(Value())); break;
                case "--conn-hold": cfg = cfg.With(connHold: int.Parse(Value())); break;
                case "--battle-bench": cfg = cfg.With(battleBench: int.Parse(Value())); break;
                case "--battle-units": cfg = cfg.With(battleUnits: int.Parse(Value())); break;
                case "--battle-vectors": cfg = cfg.With(battleVectors: true); break;
                default:
                    Console.WriteLine($"未知参数：{args[i]}");
                    break;
            }
        }
        return cfg;
    }

    private BenchConfig With(int? actors = null, int? connections = null, int? rate = null,
        int? seconds = null, int? warmup = null, string? mongo = null, string? database = null,
        bool? partitioned = null, int? mongoPool = null, int? timerBench = null, int? timerSpread = null,
        int? pushBench = null, int? pushMembers = null, int? pushRate = null, bool? allocAttr = null,
        bool? outbox = null, int? writeBatch = null, int? writeBatchWindow = null,
        int? connBench = null, int? connHold = null,
        int? battleBench = null, int? battleUnits = null, bool? battleVectors = null,
        bool? serveOnly = null, int? connectPort = null)
        => new()
        {
            Actors = actors ?? Actors,
            Connections = connections ?? Connections,
            Rate = rate ?? Rate,
            Seconds = seconds ?? Seconds,
            Warmup = warmup ?? Warmup,
            Mongo = mongo ?? Mongo,
            Database = database ?? Database,
            Partitioned = partitioned ?? Partitioned,
            MongoPool = mongoPool ?? MongoPool,
            TimerBench = timerBench ?? TimerBench,
            TimerSpread = timerSpread ?? TimerSpread,
            PushBench = pushBench ?? PushBench,
            PushMembers = pushMembers ?? PushMembers,
            PushRate = pushRate ?? PushRate,
            AllocAttr = allocAttr ?? AllocAttr,
            Outbox = outbox ?? Outbox,
            WriteBatch = writeBatch ?? WriteBatch,
            WriteBatchWindow = writeBatchWindow ?? WriteBatchWindow,
            ConnBench = connBench ?? ConnBench,
            ConnHold = connHold ?? ConnHold,
            BattleBench = battleBench ?? BattleBench,
            BattleVectors = battleVectors ?? BattleVectors,
            BattleUnits = battleUnits ?? BattleUnits,
            ServeOnly = serveOnly ?? ServeOnly,
            ConnectPort = connectPort ?? ConnectPort,
        };
}

internal sealed class BenchStats
{
    private readonly List<double> _latency = new(1 << 20);
    private readonly object _gate = new();
    private int _errors;
    private int _count;

    public int Count => Volatile.Read(ref _count);
    public int Errors => Volatile.Read(ref _errors);

    public void Record(double ms, int _)
    {
        lock (_gate) _latency.Add(ms);
        Interlocked.Increment(ref _count);
    }

    /// <summary>预热阶段只计条数：预热包含状态首次成型与 2GB 首写，混进分位值会让 p99 无意义。</summary>
    public void RecordCount() => Interlocked.Increment(ref _count);

    public void RecordError(Exception ex)
    {
        Interlocked.Increment(ref _errors);
        if (Errors <= 3) Console.WriteLine($"[bench] 请求失败：{ex.GetType().Name}: {ex.Message}");
    }

    public (double P50, double P99, double Max) LatencySnapshot()
    {
        double[] sorted;
        lock (_gate) sorted = _latency.ToArray();
        if (sorted.Length == 0) return (0, 0, 0);
        Array.Sort(sorted);
        return (sorted[sorted.Length / 2], sorted[(int)(sorted.Length * 0.99)], sorted[^1]);
    }
}

/// <summary>确定性 PRNG：每个 worker 一个种子，出问题能复现同一个负载序列。</summary>
internal struct XorShift
{
    private ulong _state;
    public XorShift(ulong seed) => _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
    public ulong Next()
    {
        _state ^= _state << 13;
        _state ^= _state >> 7;
        _state ^= _state << 17;
        return _state;
    }
}
