using System.Diagnostics;
using System.Net;
using Apex.Demo.Proto;
using Apex.Protocol;
using Apex.Routing;
using Apex.Server;
using Apex.Time;
using Apex.Transport.Tcp;

namespace Apex.Demo;

/// <summary>
/// 热点消息的两种削峰语义（体检 #5 的最后一条出口判据）。
///
/// <para>
/// 「热点 msgId 不拖慢核心消息」这句话有两种实现，症状相同、代价完全不同，
/// 所以分开断言：<b>429</b> 是「你刷太快」（按用途配额，只削这一个消息号），
/// <b>503</b> 是「我这边满了」（节点级在途上限，削的是所有消息号）。
/// 合在一起测，就分不清线上该退避重试还是该换节点。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task HotMessageAsync()
    {
        await HotQuotaShedsOnlyItselfAsync().ConfigureAwait(false);
        await InFlightLimitRejectsFastAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 时钟冻结 + 配额 burst=5：55 条热点必须全被 429，20 条核心消息一条不少。
    /// 冻结时钟是关键——用真实时间等回填，判据就变成「机器有多快」。
    /// </summary>
    private static async Task HotQuotaShedsOnlyItselfAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            Clock = clock,
            MessagesPerSecondPerConnection = 0,   // 量的是配额层，不是连接限速层
            MessageQuotas = new Dictionary<int, MessageQuota>
            {
                [MsgIds.CitySnapshotReq] = new MessageQuota(1, 5),
            },
        });
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.CitySnapshotReq, new HotProbeHandler(), MsgIds.CitySnapshotRes);
        host.Router.Register(MsgIds.AddCoinsReq, new CoreProbeHandler(), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        const int hotCount = 60, coreCount = 20, burst = 5;
        using var client = new FrameClient(transport.BoundPort);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < Math.Max(hotCount, coreCount); i++)
        {
            if (i < hotCount)
                await client.SendAsync(MakeProto(MsgIds.CitySnapshotReq, 1000 + i, new CitySnapshotReq()))
                    .ConfigureAwait(false);
            if (i < coreCount)
                await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 5000 + i, new AddCoinsReq()))
                    .ConfigureAwait(false);
        }

        var frames = await ReadNAsync(client, hotCount + coreCount).ConfigureAwait(false);
        sw.Stop();

        int coreOk = frames.Count(f => f.MsgId == MsgIds.AddCoinsRes && !f.IsError);
        int hotOk = frames.Count(f => f.MsgId == MsgIds.CitySnapshotRes && !f.IsError);
        int hot429 = frames.Count(f => IsRateLimited(f));

        Check("[98] 热点消息的核心配额内那一小撮照常放行", hotOk == burst, $"(放行 {hotOk} 条，期望 {burst})");
        Check("[98] 超出突发额度的热点消息全被 429", hot429 == hotCount - burst,
            $"(429 {hot429} 条，期望 {hotCount - burst})");
        Check("[98] 同一连接上的核心消息一条都没被削", coreOk == coreCount,
            $"(核心成功 {coreOk}/{coreCount})");
        Check("[98] 429 计数与客户端观测一致",
            host.Snapshot().RateLimited == hotCount - burst,
            $"(服务端计 {host.Snapshot().RateLimited}，客户端观测 {hot429})");
        // 60+20 条全被拒或放行、没有任何一条排队等 5s：320ms 是宽松上界，
        // 真出现「热点把核心堵住」时这条会先红，而不是等到读超时。
        Check("[98] 削峰是即时的，核心消息没有排在热点后面", sw.ElapsedMilliseconds < 320,
            $"({sw.ElapsedMilliseconds}ms)");
    }

    /// <summary>
    /// 在途上限 = 2、两条慢请求占满名额后，<b>别的连接</b>上的请求必须立刻 503，
    /// 而不是排队等慢请求做完。排空后第一条请求必须立刻成功——没有残留名额。
    ///
    /// <para>
    /// 必须用独立连接：单连接的消费循环是串行的，慢 handler 会先把后续帧堵在管道前，
    /// 那样测出来的是「连接内串行」而不是「节点级在途上限」。
    /// </para>
    /// </summary>
    private static async Task InFlightLimitRejectsFastAsync()
    {
        const int limit = 2;
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            MessagesPerSecondPerConnection = 0,
            MaxConcurrentHandlers = limit,
        });
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.CitySnapshotReq, new GatedProbeHandler(gate.Task), MsgIds.CitySnapshotRes);
        host.Router.Register(MsgIds.AddCoinsReq, new CoreProbeHandler(), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        using var slowA = new FrameClient(transport.BoundPort);
        using var slowB = new FrameClient(transport.BoundPort);
        using var fast = new FrameClient(transport.BoundPort);
        GatedProbeHandler.Reset();   // 必须在发请求之前：先发后重置会把已进入的计数抹掉
        await slowA.SendAsync(MakeProto(MsgIds.CitySnapshotReq, 1, new CitySnapshotReq())).ConfigureAwait(false);
        await slowB.SendAsync(MakeProto(MsgIds.CitySnapshotReq, 2, new CitySnapshotReq())).ConfigureAwait(false);
        // 用 handler 入口计数确认两个名额真的被占住了：等不到就说明闸门没生效，
        // 后面 5 条 503 会全部变成「放行」，那时断言的失败信息会指向错误的方向。
        await WaitUntilAsync(() => GatedProbeHandler.Started >= limit, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        Check("[98] 两条慢请求已占满名额", GatedProbeHandler.Started == limit,
            $"(进入 handler {GatedProbeHandler.Started} 条，期望 {limit})");

        const int burstCount = 5;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < burstCount; i++)
            await fast.SendAsync(MakeProto(MsgIds.AddCoinsReq, 100 + i, new AddCoinsReq())).ConfigureAwait(false);
        var rejected = await ReadNAsync(fast, burstCount).ConfigureAwait(false);
        sw.Stop();

        int shed = rejected.Count(f => IsUnavailable(f));
        Check("[98] 名额占满时后续请求立刻 503，而不是排队", shed == burstCount,
            $"(503 {shed}/{burstCount})");
        Check("[98] 503 是立刻返回的（慢请求当时仍未完成）", sw.ElapsedMilliseconds < 500,
            $"({sw.ElapsedMilliseconds}ms，慢请求还在挂着)");
        Check("[98] shed 计数与拒绝条数一致", host.Snapshot().Shed >= burstCount,
            $"(计 {host.Snapshot().Shed} 条)");
        Check("[98] 被削的是核心消息号也一样削——在途上限不分消息号",
            rejected.All(f => f.MsgId == MsgIds.AddCoinsRes || f.IsError));

        gate.TrySetResult(true);
        // 慢请求放行后名额必须干净归还：新请求重新被受理。
        // 不能断言「下一条立刻成功」——handler 返回与网关 Exit 之间隔着一次 Actor 循环，
        // 客户端的下一次请求完全可能落在那个窗口里，收到一个合法的 503。
        // 503 的语义就是「退避后重试」，所以这里按客户端该有的行为重试，断言的是「窗口很短」。
        var recover = Stopwatch.StartNew();
        bool recovered = false;
        for (int attempt = 0; attempt < 40 && !recovered; attempt++)
        {
            await fast.SendAsync(MakeProto(MsgIds.AddCoinsReq, 9999 + attempt, new AddCoinsReq())).ConfigureAwait(false);
            using var attemptTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            int id = 9999 + attempt;
            var reply = await fast.WaitForAsync(f => f.RequestId == id, "recover", attemptTimeout.Token)
                .ConfigureAwait(false);
            recovered = !reply.IsError;
            if (!recovered) await Task.Delay(25).ConfigureAwait(false);
        }
        recover.Stop();
        Check("[98] 慢请求做完后名额干净归还，服务很快恢复",
            recovered && recover.ElapsedMilliseconds < 2000,
            $"(第 {recover.ElapsedMilliseconds}ms 恢复)");
    }

    private static bool IsUnavailable(in Frame frame)
        => frame.IsError && ErrorPayload.Decode(frame.Payload.Span).Code == ErrorCodes.Unavailable;

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
            await Task.Delay(10).ConfigureAwait(false);
    }

    private sealed class HotProbeHandler : MessageHandlerBase<CitySnapshotReq>
    {
        public override ValueTask<object?> HandleAsync(
            Apex.Sessions.Session session, CitySnapshotReq message, CancellationToken ct)
            => ValueTask.FromResult<object?>(new CitySnapshotRes());
    }

    private sealed class CoreProbeHandler : MessageHandlerBase<AddCoinsReq>
    {
        public override ValueTask<object?> HandleAsync(
            Apex.Sessions.Session session, AddCoinsReq message, CancellationToken ct)
            => ValueTask.FromResult<object?>(new AddCoinsRes { Code = 1 });
    }

    private sealed class GatedProbeHandler(Task gate) : MessageHandlerBase<CitySnapshotReq>
    {
        private static int _started;

        public static int Started => Volatile.Read(ref _started);

        public static void Reset() => Volatile.Write(ref _started, 0);

        public override async ValueTask<object?> HandleAsync(
            Apex.Sessions.Session session, CitySnapshotReq message, CancellationToken ct)
        {
            Interlocked.Increment(ref _started);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            return new CitySnapshotRes();
        }
    }
}
