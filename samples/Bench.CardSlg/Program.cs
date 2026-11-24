using System.Diagnostics;
using System.Net;
using NexTs.Actors;
using NexTs.Demo;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Persistence;
using NexTs.Persistence.Mongo;
using NexTs.Protocol;
using NexTs.Routing;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Time;
using NexTs.Transport.Tcp;

namespace NexTs.Bench;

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

        Console.WriteLine("== NexTs 卡牌+SLG 基准 ==");
        Console.WriteLine($"[bench] 数据源：{BenchCatalog.Source}");
        Console.WriteLine($"[bench] actors={cfg.Actors} connections={cfg.Connections} rate={cfg.Rate}/s 稳态={cfg.Seconds}s 预热={cfg.Warmup}s");

        IStateRepository<BenchPlayerState> storage;
        CountingRepository counting;
        if (cfg.Mongo is { Length: > 0 })
        {
            var mongo = MongoStateRepository<BenchPlayerState>.Create(new MongoOptions
            {
                ConnectionString = cfg.Mongo,
                Database = cfg.Database,
                CollectionPrefix = "bench_state",
            });
            await mongo.EnsureIndexesAsync().ConfigureAwait(false);
            counting = new CountingRepository(mongo);
            storage = counting;
            Console.WriteLine($"[bench] 存储：MongoDB {cfg.Database}");
        }
        else
        {
            counting = new CountingRepository(new InMemoryStateRepository<BenchPlayerState>());
            storage = counting;
            Console.WriteLine("[bench] 存储：内存（**写放大数字不代表 Mongo 真实成本**）");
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
            // 每个 actor 每 5s 落一次，这是真实业务的默认节奏
            ActorFactory = (id, clock) => new BenchPlayerActor(id, storage, clock, TimeSpan.FromSeconds(5)),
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

            var stats = new BenchStats();
            await DriveAsync(clients, cfg, warmup: true, stats).ConfigureAwait(false);
            Console.WriteLine($"[bench] 预热完成：{stats.Count} 条请求，actor {actors.Count} 个");

            stats = new BenchStats();
            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            long allocStart = GC.GetTotalAllocatedBytes(precise: false);
            long savesStart = counting.Saves, bytesStart = counting.Bytes;
            // 计数器是「进程启动至今」的累计值。要算稳态每帧分配，必须取窗口差分：
            // 直接读 Snapshot().BytesPerFrame 会把启动期的 BSON 注册、JIT、Luban 预解析一起摊进去。
            var before = server.Snapshot();
            var sw = Stopwatch.StartNew();

            await DriveAsync(clients, cfg, warmup: false, stats).ConfigureAwait(false);
            sw.Stop();

            int gc0End = GC.CollectionCount(0), gc1End = GC.CollectionCount(1), gc2End = GC.CollectionCount(2);
            long allocEnd = GC.GetTotalAllocatedBytes(precise: false);
            long saves = counting.Saves - savesStart, bytes = counting.Bytes - bytesStart;

            var after = server.Snapshot();
            Report(cfg, stats, sw.Elapsed, gc0End - gc0, gc1End - gc1, gc2End - gc2,
                allocEnd - allocStart, saves, bytes, counting, actors.Count, before, after);
        }
        finally
        {
            foreach (var c in clients) await c.DisposeAsync().ConfigureAwait(false);
            await server.DisposeAsync().ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// 按目标速率发请求。速率按「全部连接合计」算，不是每条连接各自算——
    /// 后者会让 connections 翻倍时总速率也翻倍，报告里的 msg/s 就不再是可比的量。
    /// </summary>
    private static async Task DriveAsync(
        List<BenchClient> clients, BenchConfig cfg, bool warmup, BenchStats stats)
    {
        double seconds = warmup ? cfg.Warmup : cfg.Seconds;
        if (seconds <= 0) return;

        double intervalMs = cfg.Connections * 1000.0 / cfg.Rate;   // 每条连接的发包间隔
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

                    long due = Stopwatch.GetTimestamp() + (long)(intervalMs / 1000.0 * Stopwatch.Frequency);
                    int wait = (int)((due - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
                    if (wait > 0) await Task.Delay(wait, CancellationToken.None).ConfigureAwait(false);
                }
            });
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    private static void Report(
        BenchConfig cfg, BenchStats stats, TimeSpan elapsed,
        int gc0, int gc1, int gc2, long allocated, long saves, long bytes,
        CountingRepository counting, int actorCount, ServerCounters before, ServerCounters after)
    {
        var lat = stats.LatencySnapshot();
        double throughput = stats.Count / elapsed.TotalSeconds;
        double writeMbPerSec = bytes / elapsed.TotalSeconds / (1024 * 1024);
        double docKb = counting.AverageDocumentBytes / 1024;

        Console.WriteLine();
        Console.WriteLine("== 结果 ==");
        Console.WriteLine($"数据源        {BenchCatalog.Source}");
        Console.WriteLine($"吞吐          {throughput:F0} msg/s（目标 {cfg.Rate}，{stats.Count} 条 / {elapsed.TotalSeconds:F1}s）");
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
        Console.WriteLine($"落库吞吐      {writeMbPerSec:F2} MB/s");
        // 写放大按「每次业务请求把多少字节搬到存储」算。不用 Mongo 的 serverStatus：
        // 那会把 WiredTiger 压缩比与 journal 一起算进来，数字大但无法归因。
        double perRequestKb = bytes / Math.Max(1, stats.Count) / 1024.0;
        double perActorKb5s = counting.DistinctStates == 0 ? 0
            : bytes / 1024.0 / counting.DistinctStates / Math.Max(0.001, elapsed.TotalSeconds) * 5;
        Console.WriteLine($"落库/请求     {perRequestKb:F2} KB");
        Console.WriteLine($"落库/actor    {perActorKb5s:F2} KB 每 5s（判据 <5KB 才算过关）");
        Console.WriteLine($"连接数        {after.Connections}（接受 {after.Accepted}，拒连 {after.RejectedUnauthenticated + after.RejectedOverflow}，限速 {after.RateLimited}）");
        Console.WriteLine($"慢消费者丢弃  {after.SlowConsumerDropped}");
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
    public string Database { get; private init; } = "nexts_bench";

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
                case "--seconds": cfg = cfg.With(seconds: int.Parse(Value())); break;
                case "--warmup": cfg = cfg.With(warmup: int.Parse(Value())); break;
                case "--mongo": cfg = cfg.With(mongo: Value()); break;
                case "--database": cfg = cfg.With(database: Value()); break;
                default:
                    Console.WriteLine($"未知参数：{args[i]}");
                    break;
            }
        }
        return cfg;
    }

    private BenchConfig With(int? actors = null, int? connections = null, int? rate = null,
        int? seconds = null, int? warmup = null, string? mongo = null, string? database = null)
        => new()
        {
            Actors = actors ?? Actors,
            Connections = connections ?? Connections,
            Rate = rate ?? Rate,
            Seconds = seconds ?? Seconds,
            Warmup = warmup ?? Warmup,
            Mongo = mongo ?? Mongo,
            Database = database ?? Database,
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
