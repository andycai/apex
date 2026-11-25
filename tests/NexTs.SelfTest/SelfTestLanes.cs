using System.Diagnostics;
using System.Net;
using NexTs.Demo.Proto;
using NexTs.Protocol;
using NexTs.Routing;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

/// <summary>
/// 并发 lane 的语义断言。
///
/// <para>
/// 这里所有的判据都是<b>相对</b>的：同一台机器上先量串行、再量并行，比较两者，
/// 而不是断言「必须小于 80ms」。绝对门槛在有别的进程抢 CPU 时会假红，而相对比较
/// 在同样的负载下仍然成立——被比较的两段代码付一样的机器税。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private const int LaneDelayMs = 60;

    private static async Task LanesAsync()
    {
        var serialRun = await LaneElapsedAsync(declare: false, laneCap: 4, count: 4).ConfigureAwait(false);
        var parallelRun = await LaneElapsedAsync(declare: true, laneCap: 4, count: 4).ConfigureAwait(false);
        var cappedRun = await LaneElapsedAsync(declare: true, laneCap: 2, count: 4).ConfigureAwait(false);
        double serial = serialRun.Elapsed, parallel = parallelRun.Elapsed, capped = cappedRun.Elapsed;

        // 串行基线：4 个 60ms 的请求必须接近 240ms。这条同时是下面两条的标尺，
        // 它自己错了（比如 handler 没真的慢）会让「并行更快」变成无意义的比较。
        Check($"[71] 未声明并发时只读请求确实是串行（4×{LaneDelayMs}ms，实测 {serial:0}ms）",
            serial > LaneDelayMs * 2.5, $"({serial:0}ms)");

        // 下面三条用「同时有几个 handler 在跑」而不是耗时才下结论：耗时里混着
        // 线程池唤醒延迟，同一台机器上会差出 80ms，而并发数是被信号量直接决定的。
        Check($"[71] 未声明并发时同时最多 1 个 handler（实测峰值 {serialRun.Peak}）",
            serialRun.Peak == 1, $"(峰值 {serialRun.Peak})");
        Check($"[71] 声明并发后 4 个 handler 同时在跑（实测峰值 {parallelRun.Peak}）",
            parallelRun.Peak == 4, $"(峰值 {parallelRun.Peak})");
        Check($"[71] 上限 2 时同时最多 2 个 handler（实测峰值 {cappedRun.Peak}）",
            cappedRun.Peak == 2, $"(峰值 {cappedRun.Peak})");

        Check($"[71] 声明并发后同样 4 个请求明显更快（{serial:0}ms → {parallel:0}ms）",
            parallel < serial * 0.6, $"(串行 {serial:0}ms，并行 {parallel:0}ms)");

        // 耗时只做粗判：上限生效时它必然明显慢于并行。上界不设「必须比串行快 20%」——
        // 两轮 60ms 加上唤醒延迟足够贴到串行附近，那种判据量的是机器而不是代码。
        Check($"[71] 并发上限 2 后总耗时明显长于并行（{parallel:0}ms → {capped:0}ms）",
            capped > parallel * 1.4,
            $"(并行 {parallel:0}ms，上限 2 时 {capped:0}ms，串行 {serial:0}ms)");

        await LaneBarrierAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 量一组只读请求的总耗时。<paramref name="declare"/> 决定这个 MsgId 有没有进
    /// <see cref="ServerOptions.ConcurrentLaneMsgIds"/>——同一份代码、同一个 handler，
    /// 唯一的差别就是契约里那一行声明。
    /// </summary>
    private static async Task<(double Elapsed, int Peak)> LaneElapsedAsync(bool declare, int laneCap, int count)
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            ConcurrentLaneMsgIds = declare ? new[] { MsgIds.GetProfileReq } : Array.Empty<int>(),
            MaxLaneConcurrency = laneCap,
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        var slow = new SlowReadHandler();
        host.Router.Register(MsgIds.GetProfileReq, slow, MsgIds.GetProfileRes);
        host.Router.Register(MsgIds.AddCoinsReq, new RecordingWriteHandler(null), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        try
        {
            using var client = new FrameClient(transport.BoundPort);
            // 先空跑一帧：第一帧还要付连接建立与 JIT 的钱，混进测量就是给「并行更快」作假。
            await client.SendAsync(MakeProto(MsgIds.GetProfileReq, 9000, new GetProfileReq())).ConfigureAwait(false);
            await client.WaitForAsync(f => f.MsgId == MsgIds.GetProfileRes && f.RequestId == 9000, "warmup")
                .ConfigureAwait(false);

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
                await client.SendAsync(MakeProto(MsgIds.GetProfileReq, i + 1, new GetProfileReq())).ConfigureAwait(false);

            // 逐个 WaitForAsync 是错的：并发下应答乱序到达，等 reqId=1 的过程中
            // 会把已经收到的 2、3、4 当成「不匹配」丢掉。这里按到达顺序收，直到集齐。
            var seen = new HashSet<int>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (seen.Count < count)
            {
                var frame = await client.ReadAsync(timeout.Token).ConfigureAwait(false);
                if (frame.MsgId == MsgIds.GetProfileRes && frame.RequestId > 0 && frame.RequestId <= count)
                    seen.Add(frame.RequestId);
            }
            return (sw.Elapsed.TotalMilliseconds, Volatile.Read(ref slow.PeakConcurrency));
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 屏障：写请求不能与它之前到达的只读请求并行。
    /// 允许并行的后果是同一条连接上「刚读到的余额」和「刚写下的余额」互相覆盖，
    /// 而这种错在压测里看不出来——只会表现为偶发的数值回退。
    /// </summary>
    private static async Task LaneBarrierAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            ConcurrentLaneMsgIds = new[] { MsgIds.GetProfileReq },
            // 上限放大到 4，让「写请求插到读请求中间」这件事有机会发生——
            // 上限 1 时它会被容量限制挡住，测出来的绿是假的。
            MaxLaneConcurrency = 4,
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        var slow = new SlowReadHandler();
        var write = new RecordingWriteHandler(slow);
        host.Router.Register(MsgIds.GetProfileReq, slow, MsgIds.GetProfileRes);
        host.Router.Register(MsgIds.AddCoinsReq, write, MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        try
        {
            using var client = new FrameClient(transport.BoundPort);
            await client.SendAsync(MakeProto(MsgIds.GetProfileReq, 1, new GetProfileReq())).ConfigureAwait(false);
            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            bool readSeen = false, writeSeen = false;
            while (!readSeen || !writeSeen)
            {
                var frame = await client.ReadAsync(timeout.Token).ConfigureAwait(false);
                if (frame.MsgId == MsgIds.GetProfileRes && frame.RequestId == 1) readSeen = true;
                if (frame.MsgId == MsgIds.AddCoinsRes && frame.RequestId == 2) writeSeen = true;
            }

            Check("[71] 写请求等前面的只读请求跑完（屏障生效）",
                Volatile.Read(ref write.SawReadFinished) == 1,
                "(写 handler 在只读请求完成前就开始了)");
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class SlowReadHandler : MessageHandlerBase<GetProfileReq>
    {
        public int Finished;
        /// <summary>同时进入 handler 的最大个数。这是「并发上限」唯一不被调度延迟污染的证词。</summary>
        public int PeakConcurrency;
        private int _concurrent;

        public override async ValueTask<object?> HandleAsync(Session session, GetProfileReq message, CancellationToken ct)
        {
            int now = Interlocked.Increment(ref _concurrent);
            int peak;
            while (now > (peak = Volatile.Read(ref PeakConcurrency))
                   && Interlocked.CompareExchange(ref PeakConcurrency, now, peak) != peak)
            {
            }

            await Task.Delay(LaneDelayMs, ct).ConfigureAwait(false);
            Interlocked.Decrement(ref _concurrent);
            Interlocked.Increment(ref Finished);
            return new GetProfileRes();
        }
    }

    private sealed class RecordingWriteHandler : MessageHandlerBase<AddCoinsReq>
    {
        private readonly SlowReadHandler? _read;
        public int SawReadFinished;

        public RecordingWriteHandler(SlowReadHandler? read) => _read = read;

        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
        {
            // 只读 handler 的计数从 0 走到 1 = 它已经跑完。写 handler 进来时它必须已经 > 0；
            // 否则就是「写插到了读前面」，同一连接上的读后写会读到旧值。
            int finished = _read is null ? 1 : Volatile.Read(ref _read.Finished);
            Volatile.Write(ref SawReadFinished, finished);
            return ValueTask.FromResult<object?>(new AddCoinsRes { Code = 1 });
        }
    }
}
