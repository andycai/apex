using System.Threading.Channels;
using Google.Protobuf;
using Apex.Actors;
using Apex.Persistence;
using Apex.Time;
using Apex.Demo;
using Apex.Demo.Proto;
using Apex.Protocol;
using Apex.Routing;
using Apex.Sessions;

namespace Apex.Bench;

/// <summary>
/// 分配归因：把「每帧 N 百字节」拆成一个个可指名道姓的构造。
///
/// <para>
/// 为什么需要它：`alloc.sh` 只能给出一个总数，而总数不能指导优化——
/// 到底是 protobuf 的报文字节、还是每次发送新建的 CTS、还是 actor 的一次 Ask 往返，
/// 三者的处置方式完全不同（前者是业务必须付的，后两者是框架白付的）。
/// 这里对每个怀疑对象单独跑若干轮，直接量出每次多少字节。
/// </para>
/// <para>
/// 判据口径（判据 8 的重新定义）：**框架侧**每帧分配 &lt; 200B。
/// protobuf 报文的构造与序列化属于业务侧，单列，不计入这条判据，
/// 但它有下限，写在这里是为了让「框架侧还剩多少可压」有参照。
/// </para>
/// <para>
/// 口径分两类：同步构造用<b>线程级</b>计数（噪声最低）；
/// 跨线程的（actor Ask/Tell、Channel 往返）只能用<b>进程级</b>计数，
/// 所以那几项跑在静默进程里、串行 await，任何后台活动都会算进它们头上。
/// </para>
/// </summary>
internal static class AllocAttr
{
    private const int Rounds = 100_000;
    private const int AsyncRounds = 2_000;

    public static async Task<bool> RunAsync()
    {
        InMemoryStateRepository<PlayerState>.DefaultTypeInfo = DemoJson.Default.PlayerState;

        Console.WriteLine("== 分配归因（同步项 10 万次 / 异步项 2000 次） ==");
        var rows = new List<(string Name, double Bytes, string Kind)>
        {
            ("每次发送：CreateLinkedTokenSource + CancelAfter", MeasureCts(), "框架"),
            ("每次发送：new CTS + CancelAfter（不链）", MeasurePlainCts(), "框架"),
            ("每次发送：复用同一 CTS 反复 CancelAfter", MeasureReusedCts(), "框架"),
            ("每次发送：ArrayPool 租还 64B", MeasurePool(), "框架"),
            ("每次发送：帧编码（Rent + WriteTo + Return）", MeasureFrameEncode(), "框架"),
            ("每次入站：Channel 写 + 读一个 13B 帧", MeasureChannel(), "框架"),
            ("每次 await：已完成的 ValueTask", MeasureAwait(), "框架"),
            ("每次请求：AddCoinsReq 反序列化", MeasureDeserialize(), "业务"),
            ("每次响应：AddCoinsRes 序列化", MeasureSerialize(), "业务"),
            ("每次请求：new MessageContext（Items 惰性）", MeasureContext(), "框架"),
            ("每次发送：TaskCompletionSource + WaitAsync（对照：Ask 已不再走这条）", await MeasureTcsWaitAsync().ConfigureAwait(false), "框架"),
            ("每次 Ask：Actor 只读往返（GetProfile，不落库）", await MeasureActorAskAsync("读").ConfigureAwait(false), "框架"),
            ("每次 Ask：Actor 写往返（AddCoins，含 CommitAsync）", await MeasureActorAskAsync("写").ConfigureAwait(false), "框架"),
            ("每次 Ask：直接调 actor.AskAsync（绕过 ActorSystem，读）", await MeasureDirectAskAsync("读").ConfigureAwait(false), "框架"),
            ("每次 Ask：直接调 actor.AskAsync（绕过 ActorSystem，写）", await MeasureDirectAskAsync("写").ConfigureAwait(false), "框架"),
            ("每次 Ask：空 Actor 往返（纯框架，无业务）", await MeasureEchoAskAsync().ConfigureAwait(false), "框架"),
        };

        Console.WriteLine();
        Console.WriteLine("| 构造 | 每次分配 | 归属 |");
        Console.WriteLine("| --- | --- | --- |");
        foreach (var row in rows)
            Console.WriteLine($"| {row.Name} | {row.Bytes:0.0} B | {row.Kind} |");

        double framework = rows.Where(r => r.Kind == "框架").Sum(r => r.Bytes);
        double business = rows.Where(r => r.Kind == "业务").Sum(r => r.Bytes);
        Console.WriteLine();
        Console.WriteLine($"  框架侧合计 {framework:0} B / 业务侧合计 {business:0} B");
        Console.WriteLine("  与 alloc.sh 的「服务端每帧分配」对照：那个数含业务序列化 + 整条管线；" +
                          "两边对齐说明账本完整，差得多说明还有没点名的大头。");

        // 阶段 2 的两条判据（`.mozi/reports/2026-12-08-perf-and-slim.md`）：
        // 空 Actor 往返 ≤ 600B 是「Ask 等待器池化」这一刀的目标；框架侧合计只打印不判——
        // 它把入站/编码/反序列化这些各管一段的项加在一起，不是一个能单独负责的数字。
        double echoAsk = rows.First(r => r.Name.Contains("空 Actor 往返", StringComparison.Ordinal)).Bytes;
        bool ok = echoAsk <= 600;
        Console.WriteLine($"  判据：空 Actor 往返 {echoAsk:0.0} B ≤ 600B → {(ok ? "✓" : "✗")}");
        Console.WriteLine(ok
            ? "== 归因完成 =="
            : "== 归因完成：空 Actor 往返超过 600B（阶段 2 判据） ==");
        return ok;
    }

    private static double Measure(Action action)
    {
        action(); // 预热：JIT、静态构造、池子首轮
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Rounds; i++) action();
        long after = GC.GetAllocatedBytesForCurrentThread();
        return (after - before) / (double)Rounds;
    }

    /// <summary>
    /// 跨线程项只能用进程级计数：一条 Ask 的续体跑在 actor 的循环里，
    /// 线程级计数器在那里读到的是另一个线程的账，会给出负数一样的荒谬值。
    /// 所以这里串行 await，把「同时进行的另一条链路」这个噪声源掐掉。
    /// </summary>
    private static async Task<double> MeasureAsync(Func<Task> operation)
    {
        await operation().ConfigureAwait(false);   // 预热：JIT、actor 创建、首轮落库
        long before = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < AsyncRounds; i++) await operation().ConfigureAwait(false);
        long after = GC.GetTotalAllocatedBytes(precise: true);
        return (after - before) / (double)AsyncRounds;
    }

    private static double MeasureCts() => Measure(() =>
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        _ = cts.Token;
    });

    private static double MeasurePlainCts() => Measure(() =>
    {
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        _ = cts.Token;
    });

    /// <summary>同一条连接上「一帧发完再发下一帧」，所以 CTS 可以复用（不取消就一直通用）。</summary>
    private static double MeasureReusedCts()
    {
        using var cts = new CancellationTokenSource();
        return Measure(() =>
        {
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            _ = cts.Token;
        });
    }

    private static double MeasurePool() => Measure(() =>
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64);
        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
    });

    private static double MeasureFrameEncode()
    {
        // 载荷提到循环外：放在 lambda 里等于把「造测试数据」的分配算进编码成本（实测多算 56B）。
        var payload = new byte[32];
        return Measure(() =>
        {
            var frame = new Frame(FrameFlags.RpcRequest, 1, 1, payload);
            var buffer = FrameCodec.Rent(frame, FrameCodec.DefaultMaxFrameSize, out _);
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        });
    }

    private static double MeasureChannel()
    {
        var channel = Channel.CreateBounded<InboundFrame>(new BoundedChannelOptions(4096)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });
        var payload = new byte[32];
        return Measure(() =>
        {
            channel.Writer.TryWrite(new InboundFrame(FrameFlags.RpcRequest, 1, 1, payload));
            channel.Reader.TryRead(out _);
        });
    }

    private static double MeasureAwait()
    {
        return Measure(() => CompletedAsync().GetAwaiter().GetResult());

        static async ValueTask CompletedAsync() => await ValueTask.CompletedTask;
    }

    private static double MeasureDeserialize()
    {
        // 载荷必须提到循环外：写在 lambda 里会把造测试数据的分配算进反序列化成本。
        var bytes = new AddCoinsReq { Delta = 1 }.ToByteArray();
        return Measure(() => _ = Serializer.Deserialize(MsgIds.AddCoinsReq, bytes));
    }

    private static double MeasureSerialize() =>
        Measure(() => _ = Serializer.Serialize(MsgIds.AddCoinsRes, new AddCoinsRes { Code = 0, Coins = 1 }));

    /// <summary>
    /// 每帧必付的上下文对象。`Items` 是随构造无条件 new 的字典——
    /// 绝大多数消息一条都不用，却每条都要付它。
    /// </summary>
    private static double MeasureContext() => Measure(() =>
        _ = new MessageContext { MsgId = MsgIds.AddCoinsReq, RequestId = 1, Flags = FrameFlags.RpcRequest });

    /// <summary>
    /// Ask 的最小成本：一只 TCS + 一次带超时的 WaitAsync。
    /// 它跟 actor 无关，所以这项与下面两项的差值就是邮箱/句柄/续体的开销。
    /// </summary>
    private static Task<double> MeasureTcsWaitAsync() => MeasureAsync(async () =>
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult(null);
        _ = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    });

    /// <summary>
    /// 一次真实的 actor Ask 往返。
    /// <paramref name="kind"/> 为「读」时只取快照，为「写」时走 AddCoins → CommitAsync，
    /// 两者的差就是「一次提交」的净成本（内存仓储，所以只是状态拷贝 + 元数据）。
    /// </summary>
    /// <summary>
    /// 绕过 ActorSystem 直接问一个手工造的 Actor：与上一项的差就是容器的成本
    /// （Lazy 查找、admission 锁、SemaphoreSlim 准入、装饰器委托）。
    /// </summary>
    private static Task<double> MeasureDirectAskAsync(string kind)
    {
        var repository = new InMemoryStateRepository<PlayerState>(DemoJson.Default.PlayerState);
        var actor = new PlayerActor(ActorId.Player(778), repository, SystemClock.Instance, TimeSpan.FromSeconds(30));

        return kind == "读"
            ? MeasureAsync(async () => _ = await actor.AskAsync<ProfileDto>(new GetProfile()).ConfigureAwait(false))
            : MeasureAsync(async () =>
                _ = await actor.AskAsync<CoinsDto>(new AddCoins(1, string.Empty)).ConfigureAwait(false));
    }

    /// <summary>
    /// 纯框架的 Ask 成本：一个什么都不做的 Actor，扣掉业务快照与提交。
    /// 与上一项的差就是「业务自己付的那部分」，这一项才是判据 8 要压的东西。
    /// </summary>
    private static Task<double> MeasureEchoAskAsync()
    {
        var repository = new InMemoryStateRepository<PlayerState>(DemoJson.Default.PlayerState);
        var actor = new EchoActor(ActorId.Player(779), repository, SystemClock.Instance);
        return MeasureAsync(async () => _ = await actor.AskAsync<object?>("ping").ConfigureAwait(false));
    }

    private sealed class EchoActor : ActorBase<PlayerState>
    {
        public EchoActor(ActorId id, IStateRepository<PlayerState> repository, IClock clock)
            : base(id, repository, clock, TimeSpan.FromSeconds(30)) { }

        protected override ValueTask<object?> HandleAsync(object message, CancellationToken ct)
            => new((object?)null);
    }

    private static Task<double> MeasureActorAskAsync(string kind)
    {
        var repository = new InMemoryStateRepository<PlayerState>(DemoJson.Default.PlayerState);
        var actors = new ActorSystem(
            (id, clock) => new PlayerActor(id, repository, clock, TimeSpan.FromSeconds(30)));
        var id = ActorId.Player(777);

        return kind == "读"
            ? MeasureAsync(async () => _ = await actors.AskAsync<ProfileDto>(id, new GetProfile()).ConfigureAwait(false))
            : MeasureAsync(async () =>
                _ = await actors.AskAsync<CoinsDto>(id, new AddCoins(1, string.Empty)).ConfigureAwait(false));
    }

    /// <summary>与宿主同一套注册（生成器产物），否则量的是另一个实现。</summary>
    private static readonly SerializerRegistry Serializer =
        new SerializerRegistry().RegisterAll();
}
