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
        await AskOutcomeActorOnlyAsync().ConfigureAwait(false);
        // 下面两条要起一个带登录处理器的宿主，依赖整套自测之前注册好的序列化器与路由：
        // 不能单独跑，只在整套里执行。
        await OutcomeUnknownIsNotReplayedAsync().ConfigureAwait(false);
        await ShedReleasesDedupeKeyAsync().ConfigureAwait(false);
    }

    /// <summary>只依赖 Actor 本身的几条：不起宿主，可以单独重跑（<c>--ask-outcome-only</c>）。</summary>
    private static async Task AskOutcomeActorOnlyAsync()
    {
        await AskTimeoutSemanticsAsync().ConfigureAwait(false);
        await CommitFailureIsUnknownAsync().ConfigureAwait(false);
        await SealedActorRejectsQueuedAsync().ConfigureAwait(false);
        await LateFailureIsObservedAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 抛「结果未知」之后，那条消息仍会把失败写进它自己的任务；等待方已经走了，没人再读它。
    /// 任务被回收时就成了「没人观察的异常」，进程级事件里冒出一条谁也不认识的告警。
    ///
    /// <para>
    /// 为什么这条能红绿对照：把 <c>AskAsync</c> 的 <c>tcs.Task.WaitAsync(...)</c> 换成
    /// <c>Task.WhenAny(tcs.Task, Task.Delay(...))</c> 之后再跑，这条就变红——WhenAny 的观察者
    /// 只关心谁先到、从不读源任务的异常（实测：WaitAsync 0 次，WhenAny 1 次）。
    /// </para>
    /// </summary>
    private static async Task LateFailureIsObservedAsync()
    {
        const string marker = "late-failure-probe";
        int ours = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> onUnobserved = (_, e) =>
        {
            if (!e.Exception.Flatten().InnerExceptions.Any(x => x.Message.Contains(marker, StringComparison.Ordinal)))
                return;                        // 别的组件的未观察异常不替它吞掉
            Interlocked.Increment(ref ours);
            e.SetObserved();
        };
        TaskScheduler.UnobservedTaskException += onUnobserved;
        try
        {
            var id = new ActorId("askprobe", "late");
            var system = new ActorSystem((key, clock) =>
                new AskProbeActor(key, new InMemoryStateRepository<PlayerState>(), clock));
            try
            {
                var entered = NewSignal();
                var release = NewSignal();
                var pending = system.AskAsync<string>(id, new HoldThenThrowProbe(entered, release, marker),
                    TimeSpan.FromMilliseconds(150));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var failure = await FailureOf(pending).ConfigureAwait(false);
                Check("[RAsk] 执行中失败且已超时：报「结果未知」（前置）",
                    failure?.GetType().Name == OutcomeUnknown, failure?.GetType().Name ?? "没有抛");
                release.TrySetResult();
            }
            finally
            {
                await system.DisposeAsync().ConfigureAwait(false);
            }

            // 让它变成垃圾，再逼一次终结器：只有没人读过的故障任务才会触发进程级事件。
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(50).ConfigureAwait(false);
            }
            CheckEq("[RAsk] 「结果未知」之后那条消息的失败被观察（不会变成 UnobservedTaskException）",
                Volatile.Read(ref ours), 0);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }
    }

    /// <summary>
    /// 行内提交失败：库可能已经写进去了（请求发出、响应没回来），这是「结果未知」而不是普通失败。
    /// 报成普通失败，宿主会把它当成「没发生」放掉去重键，同一个 RequestId 的重发就再执行一遍。
    /// </summary>
    private static async Task CommitFailureIsUnknownAsync()
    {
        var repo = new SwitchableFailRepository(new InMemoryStateRepository<PlayerState>());
        var id = new ActorId("askprobe", "commit");
        var actor = new AskProbeActor(id, repo, SystemClock.Instance);
        try
        {
            CheckEq("[RAsk] 预热：不落库的加数照常执行", await actor.AskAsync<int>(new BumpProbe()), 1);

            repo.FailSaves = true;
            var failure = await FailureOf(actor.AskAsync<string>(new CommitProbe(), TimeSpan.FromSeconds(5)))
                .ConfigureAwait(false);
            Check("[RAsk] 落库失败可能已写入时抛「结果未知」，不是普通失败",
                failure?.GetType().Name == OutcomeUnknown && failure.InnerException is IOException,
                (failure?.GetType().Name ?? "没有抛") + " ← " + (failure?.InnerException?.GetType().Name ?? "无 inner"));
            Check("[RAsk] 「结果未知」仍然是 TimeoutException（只认超时的旧调用方照常接住）",
                failure is TimeoutException);

            // 实例封死：下一笔当场失败。若报成超时，宿主会把它误判成「结果未知」；
            // 若真的执行，就会被改成「成功」——两种都不行。
            var sealedFailure = await FailureOf(actor.AskAsync<int>(new BumpProbe())).ConfigureAwait(false);
            Check("[RAsk] 提交失败后新请求当场被拒（InvalidOperationException，不是超时）",
                sealedFailure is InvalidOperationException && sealedFailure is not TimeoutException,
                sealedFailure?.GetType().Name ?? "没有抛");
            CheckEq("[RAsk] 被拒的消息没有执行", actor.Count, 1);
        }
        finally
        {
            try { await actor.StopAsync().ConfigureAwait(false); } catch (Exception) { }
        }
    }

    /// <summary>
    /// 提交失败发生在一条消息执行中途：它后面已经排队的 Ask 不能再执行（它们的改动同样落不了库），
    /// 必须当场以「实例已废」失败——确定的失败，宿主可以放手让客户端重试。
    /// </summary>
    private static async Task SealedActorRejectsQueuedAsync()
    {
        var repo = new SwitchableFailRepository(new InMemoryStateRepository<PlayerState>());
        var id = new ActorId("askprobe", "sealed");
        var actor = new AskProbeActor(id, repo, SystemClock.Instance);
        try
        {
            var entered = NewSignal();
            var release = NewSignal();
            var holding = actor.AskAsync<string>(new HoldProbe(entered, release), TimeSpan.FromSeconds(10));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            repo.FailSaves = true;
            var failing = actor.AskAsync<string>(new CommitProbe(), TimeSpan.FromSeconds(10));
            var queued = actor.AskAsync<int>(new BumpProbe(), TimeSpan.FromSeconds(10));
            release.TrySetResult();

            CheckEq("[RAsk] 封死前的最后一条消息照常完成",
                await holding.AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false), "held");
            var fail = await FailureOf(failing).ConfigureAwait(false);
            Check("[RAsk] 触发封死的那条报「结果未知」或封死原因，但不吞成成功",
                fail is not null, fail?.GetType().Name ?? "返回了成功");

            var queuedFailure = await FailureOf(queued).ConfigureAwait(false);
            Check("[RAsk] 封死后排队的消息当场失败，不是超时/结果未知",
                queuedFailure is InvalidOperationException
                && queuedFailure is not TimeoutException
                && queuedFailure.Message.Contains("提交失败", StringComparison.Ordinal),
                queuedFailure?.GetType().Name ?? "执行了");
            CheckEq("[RAsk] 封死后排队的消息没有执行（这条用例里没有别的 Bump，计数必须是 0）", actor.Count, 0);
        }
        finally
        {
            try { await actor.StopAsync().ConfigureAwait(false); } catch (Exception) { }
        }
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
    private sealed record HoldThenThrowProbe(TaskCompletionSource Entered, TaskCompletionSource Release, string Message);
    private sealed record BumpProbe;
    private sealed record CommitProbe;

    /// <summary>写盘可以按需失败的仓储：故障只发生在「写」上，读照常。</summary>
    private sealed class SwitchableFailRepository(IStateRepository<PlayerState> inner)
        : IStateRepository<PlayerState>
    {
        public volatile bool FailSaves;

        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => inner.LoadAsync(key, ct);

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, long? fence, CancellationToken ct)
            => FailSaves
                ? Task.FromException<long>(new IOException("注入的落库故障"))
                : inner.SaveAsync(key, state, expectedVersion, fence, ct);

        public Task DeleteAsync(StateKey key, CancellationToken ct) => inner.DeleteAsync(key, ct);
    }
    private sealed record ReadProbe;
    private sealed record TextProbe;
    private sealed record AskSelfProbe(ActorSystem System);

    private sealed class AskProbeActor : ActorBase<PlayerState>
    {
        private int _count;

        public AskProbeActor(ActorId id, IStateRepository<PlayerState> repository, IClock clock)
            : base(id, repository, clock, TimeSpan.FromHours(1)) { }

        /// <summary>BumpProbe 执行过的次数。封死后实例不能再 Ask，只能从外面读它。</summary>
        public int Count => _count;

        protected override async ValueTask<object?> HandleAsync(object message, CancellationToken ct)
        {
            switch (message)
            {
                case HoldProbe hold:
                    hold.Entered.TrySetResult();
                    await hold.Release.Task.ConfigureAwait(false);
                    return "held";
                case HoldThenThrowProbe boom:
                    boom.Entered.TrySetResult();
                    await boom.Release.Task.ConfigureAwait(false);
                    throw new InvalidOperationException(boom.Message);
                case BumpProbe:
                    return ++_count;
                case CommitProbe:
                    State.Coins += 1;
                    MarkDirty();
                    await CommitAsync(ct).ConfigureAwait(false);
                    return "committed";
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
