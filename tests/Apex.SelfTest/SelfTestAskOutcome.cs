// 自测片段 —— Ask 的超时语义与请求去重（[RAsk]）。
//
// 一次 Ask 超时有两种完全不同的真相：消息还在排队（撤回即可，永远不会执行，重试安全），
// 或者消息已经开始执行（可能成功也可能失败，重试就是扣两次款）。以前两种都抛同一个
// TimeoutException，排队中的那条还会在稍后照样执行；宿主再把去重键放掉，同一个 RequestId
// 的重发就把同一笔操作做第二遍。
//
// 新类型一律按名字判断：修复前的代码里没有 ActorOutcomeUnknownException，这批用例要能在
// 修复前编译并变红，才证明它们钉住了东西。
using System.Net;
using Apex.Actors;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Server;
using Apex.Sessions;
using Apex.Time;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private const string OutcomeUnknown = "ActorOutcomeUnknownException";

    private static async Task AskOutcomeAsync()
    {
        await AskTimeoutSemanticsAsync().ConfigureAwait(false);
        await OutcomeUnknownIsNotReplayedAsync().ConfigureAwait(false);
        await ShedReleasesDedupeKeyAsync().ConfigureAwait(false);
    }

    private static async Task AskTimeoutSemanticsAsync()
    {
        var repo = new InMemoryStateRepository<PlayerState>();
        var system = new ActorSystem((id, clock) => new AskProbeActor(id, repo, clock));
        var id = new ActorId("askprobe", "semantics");
        try
        {
            // ① 排队中超时：撤回，永远不执行
            var entered = NewSignal();
            var release = NewSignal();
            var holding = system.AskAsync<string>(id, new HoldProbe(entered, release), TimeSpan.FromSeconds(10));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var queued = await FailureOf(system.AskAsync<int>(id, new BumpProbe(), TimeSpan.FromMilliseconds(100)))
                .ConfigureAwait(false);
            Check("[RAsk] 排队中超时抛普通超时（可以安全重试）",
                queued is TimeoutException && queued.GetType().Name != OutcomeUnknown,
                queued?.GetType().Name ?? "没有抛");
            release.TrySetResult();
            await holding.AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            CheckEq("[RAsk] 排队中超时的消息之后不会再执行",
                await system.AskAsync<int>(id, new ReadProbe()).ConfigureAwait(false), 0);

            // ② 执行中超时：结果未知
            var entered2 = NewSignal();
            var release2 = NewSignal();
            var running = await FailureOf(
                    system.AskAsync<string>(id, new HoldProbe(entered2, release2), TimeSpan.FromMilliseconds(150)))
                .ConfigureAwait(false);
            Check("[RAsk] 执行中超时报「结果未知」，不是普通超时",
                running?.GetType().Name == OutcomeUnknown, running?.GetType().Name ?? "没有抛");
            release2.TrySetResult();

            // ③ 类型不符：不能静默变成 default
            var mismatch = await FailureOf(system.AskAsync<int>(id, new TextProbe())).ConfigureAwait(false);
            Check("[RAsk] 应答类型不符时抛 InvalidCastException（不是静默返回 0）",
                mismatch is InvalidCastException, mismatch?.GetType().Name ?? "返回了 default");

            // ④ Ask 自己：必然等到超时，要当场拒绝
            var self = await system.AskAsync<string>(id, new AskSelfProbe(system), TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            CheckEq("[RAsk] Actor 在处理消息时 Ask 自己当场被拒，而不是等到超时", self, nameof(InvalidOperationException));
        }
        finally
        {
            await system.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>handler 等 Actor 等到超时而 Actor 已在执行：同一个 RequestId 的重发不能再执行一次。</summary>
    private static async Task OutcomeUnknownIsNotReplayedAsync()
    {
        var entered = NewSignal();
        var release = NewSignal();
        int executions = 0;
        var (server, transport) = await ProbeHostAsync(
            maxConcurrentHandlers: 0,
            host => async (_, _) =>
            {
                Interlocked.Increment(ref executions);
                await host.Actors!.AskAsync<string>(new ActorId("askprobe", "dedupe"), new HoldProbe(entered, release),
                    TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
                return new AddCoinsRes { Coins = 1 };
            }).ConfigureAwait(false);
        try
        {
            using var client = new FrameClient(transport.BoundPort);
            await LoginProbeAsync(client, "askprobe-dedupe").ConfigureAwait(false);

            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 5, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            var first = await TryWaitForAsync(client, f => f.RequestId == 5).ConfigureAwait(false);
            Check("[RAsk] 结果未知时回一个错误帧（而不是挂着）",
                first is { } f1 && (f1.Flags & FrameFlags.Error) != 0, first is null ? "没有应答" : "flags=" + first.Value.Flags);

            // 让 Actor 把那条消息做完：此刻「第一次」已经真实生效了
            release.TrySetResult();
            await Task.Delay(100).ConfigureAwait(false);

            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 5, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            var second = await TryWaitForAsync(client, f => f.RequestId == 5).ConfigureAwait(false);
            CheckEq("[RAsk] 结果未知的请求原样重发不会再执行一次", Volatile.Read(ref executions), 1);
            Check("[RAsk] 重发拿到的是同一个错误（去重表缓存了「结果未知」）",
                second is { } f2 && (f2.Flags & FrameFlags.Error) != 0,
                second is null ? "没有应答" : "flags=" + second.Value.Flags);
        }
        finally
        {
            release.TrySetResult();
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>被节点在途上限拒掉的请求不能把去重键留在「执行中」：否则退避后的重发会被静默吞掉。</summary>
    private static async Task ShedReleasesDedupeKeyAsync()
    {
        var holding = NewSignal();
        var release = NewSignal();
        int calls = 0;
        var (server, transport) = await ProbeHostAsync(
            maxConcurrentHandlers: 1,
            _ => async (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    holding.TrySetResult();
                    await release.Task.ConfigureAwait(false);
                }
                return new AddCoinsRes { Coins = 1 };
            }).ConfigureAwait(false);
        try
        {
            using var busy = new FrameClient(transport.BoundPort);
            using var retrying = new FrameClient(transport.BoundPort);
            await LoginProbeAsync(busy, "askprobe-busy").ConfigureAwait(false);
            await LoginProbeAsync(retrying, "askprobe-retry").ConfigureAwait(false);

            // 占住唯一的在途名额
            await busy.SendAsync(MakeProto(MsgIds.AddCoinsReq, 10, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            await holding.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            await retrying.SendAsync(MakeProto(MsgIds.AddCoinsReq, 11, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            var shed = await TryWaitForAsync(retrying, f => f.RequestId == 11).ConfigureAwait(false);
            CheckEq("[RAsk] 在途满时请求被拒（503）",
                shed is { } s && (s.Flags & FrameFlags.Error) != 0 ? ErrorPayload.Decode(s.Payload.Span).Code : -1,
                (int)ErrorCodes.Unavailable);

            release.TrySetResult();
            await TryWaitForAsync(busy, f => f.RequestId == 10).ConfigureAwait(false);

            await retrying.SendAsync(MakeProto(MsgIds.AddCoinsReq, 11, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            var retried = await TryWaitForAsync(retrying, f => f.RequestId == 11).ConfigureAwait(false);
            Check("[RAsk] 被拒的请求退避后原样重发会真正执行（去重键没有卡在「执行中」）",
                retried is { } r && (r.Flags & FrameFlags.Error) == 0,
                retried is null ? "重发被静默吞掉" : "flags=" + retried.Value.Flags);
        }
        finally
        {
            release.TrySetResult();
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<(ServerHost Server, TcpServerTransport Transport)> ProbeHostAsync(
        int maxConcurrentHandlers, Func<ServerHost, Func<Session, object, ValueTask<object?>>> handler)
    {
        var repo = new InMemoryStateRepository<PlayerState>();
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var server = new ServerHost(transport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            MaxConcurrentHandlers = maxConcurrentHandlers,
            ActorFactory = (id, clock) => id.Kind == "askprobe"
                ? new AskProbeActor(id, repo, clock)
                : new PlayerActor(id, repo, clock, TimeSpan.FromMilliseconds(60)),
        });
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        server.Router.Register(MsgIds.AddCoinsReq, new RpcProbeHandler(handler(server)), MsgIds.AddCoinsRes);
        await server.StartAsync().ConfigureAwait(false);
        return (server, transport);
    }

    private static async Task LoginProbeAsync(FrameClient client, string account)
    {
        await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred(account))).ConfigureAwait(false);
        await client.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, account + " login")
            .ConfigureAwait(false);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<Exception?> FailureOf<T>(ValueTask<T> pending)
    {
        try { await pending.ConfigureAwait(false); return null; }
        catch (Exception ex) { return ex; }
    }

    private sealed record HoldProbe(TaskCompletionSource Entered, TaskCompletionSource Release);
    private sealed record BumpProbe;
    private sealed record ReadProbe;
    private sealed record TextProbe;
    private sealed record AskSelfProbe(ActorSystem System);

    private sealed class AskProbeActor : ActorBase<PlayerState>
    {
        private int _count;

        public AskProbeActor(ActorId id, IStateRepository<PlayerState> repository, IClock clock)
            : base(id, repository, clock, TimeSpan.FromHours(1)) { }

        protected override async ValueTask<object?> HandleAsync(object message, CancellationToken ct)
        {
            switch (message)
            {
                case HoldProbe hold:
                    hold.Entered.TrySetResult();
                    await hold.Release.Task.ConfigureAwait(false);
                    return "held";
                case BumpProbe:
                    return ++_count;
                case ReadProbe:
                    return _count;
                case TextProbe:
                    return "text";
                case AskSelfProbe askSelf:
                    try
                    {
                        await askSelf.System.AskAsync<int>(Id, new BumpProbe(), TimeSpan.FromMilliseconds(300), ct)
                            .ConfigureAwait(false);
                        return "no-throw";
                    }
                    catch (Exception ex) { return ex.GetType().Name; }
                default:
                    throw new InvalidOperationException($"未知探针消息: {message.GetType().Name}");
            }
        }
    }
}
