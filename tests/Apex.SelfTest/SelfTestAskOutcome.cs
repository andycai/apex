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
using System.Reflection;
using System.Runtime.CompilerServices;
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
        await LateFailureIsReportedAsync().ConfigureAwait(false);
        await EveryAskHasItsOwnTimerAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 结果未知之后，那条消息自己的失败仍然必须有个去处。
    /// <para>
    /// 旧实现靠一条 <c>TaskCompletionSource.Task</c> 当等待器：<c>tcs.Task.WaitAsync(...)</c> 超时后
    /// WaitAsync 的 CancellationPromise 会 <c>RemoveContinuation</c>，此后这条任务再失败就没有任何读者，
    /// 于是终结器把它报成 <c>UnobservedTaskException</c>——旧用例要靠反射去它身上补一次标记。
    /// 现在等待器是池化的 <c>IValueTaskSource</c>，失败只进 handler 与 <c>OnHandlerError</c>，
    /// 没有 Task 可漏，用例因此只剩两件事要证：失败照常上报；等待器里真的不再有 Task。
    /// </para>
    /// </summary>
    private static async Task LateFailureIsReportedAsync()
    {
        const string marker = "late-failure-probe";

        // 先证明这张网自己是会红的：故意漏读一条失败的 Task，同一套 GC 扫一遍必须抓到它。
        // 没有这一条，「0 次未观察异常」也可能是装置失灵（旧版本就踩过：GC 时 system 还被探针抓着）。
        DropFaultedTask();
        var controlCaught = ForceGcSweep();

        // 整个探针放在不进内联的辅助方法里，返回值只有结论：用例自己不留 system→actor→mailbox 的链。
        var (outcome, reported) = await RunLateFailureProbeAsync(marker).ConfigureAwait(false);
        // 探针返回后 system 与等待器才真正没有强引用，GC 才有资格把「没人读的故障任务」报出来。
        // 放在探针内部跑等于什么都没测（那时 system 还活着）。
        var unobserved = ForceGcSweep();
        Check("[RAsk] GC 网自检：故意漏读的失败 Task 会被报到 UnobservedTaskException",
            controlCaught >= 1, $"自检抓到 {controlCaught} 条");
        // 结构性检查：等待器类型里没有 Task，就没有「没人读的故障任务」这种东西。
        var (waiterFound, noTask) = WaiterHasNoTask();

        Check("[RAsk] 执行中失败且已超时：报「结果未知」（前置）",
            outcome == OutcomeUnknown, outcome ?? "没有抛");

        if (!waiterFound)
        {
            // 装置对不上（等待器改了名或搬了家）：直接红，不静默通过。
            Check("[RAsk] 装置自检：找得到 Ask 的等待器类型",
                false, "自测装置找不到 Ask 的等待器类型：它被改名或搬家了，这条断言需要跟着改");
            return;
        }

        // 一条断言管三件事：等待器类型里没有任何 Task（结构性：没有 Task 就没有可漏的任务），
        // 失败走了 OnHandlerError 恰好一次，且强制 GC 之后 TaskScheduler 没有报出未观察异常（运行时兜底）。
        // 「没有 Task」这一条只看得见直接字段与一层内联结构体：藏在堆分配的对象或异常里就看不见，
        // 所以它是必要条件而不是完备证明。
        Check("[RAsk] 「结果未知」之后那条消息的失败不会变成 UnobservedTaskException",
            noTask && reported == 1 && unobserved == 0,
            $"等待器内无 Task={noTask}、OnHandlerError {reported} 次、未观察异常 {unobserved} 次");
    }

    /// <summary>漏读一条失败的 Task：只用来验证下面那张 GC 网真的会红。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DropFaultedTask()
        => _ = Task.FromException(new InvalidOperationException("gc-net-self-test"));

    /// <summary>在探针返回之后跑：三轮 GC + 终结器，数一数 TaskScheduler 报出的未观察异常。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ForceGcSweep()
    {
        int unobserved = 0;
        void OnUnobserved(object? _, UnobservedTaskExceptionEventArgs e) => Interlocked.Increment(ref unobserved);
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            return Volatile.Read(ref unobserved);
        }
        finally { TaskScheduler.UnobservedTaskException -= OnUnobserved; }
    }

    /// <summary>
    /// 每一条排队中的请求都必须真的挂着自己的计时器。两条路会把它弄丢：
    /// ① 计时器比单调钟的截止时刻提前零点几毫秒响（<c>CancelAfter</c> 只收整毫秒，<c>DeadlineAfter</c> 不收），
    ///    <c>Fire</c> 看到「没到点」就 return 的话，这一代再无计时器；
    /// ② 上一代的炮真的取消了 CTS，而 <c>Cancel()</c> 会顺手拆掉本 CTS 上排着的 timer。
    /// 两条路都会让等待器失去唯一出口（超时），调用方被一条永不返回的 Ask 钉住。
    /// 用一条被占住的处理队列连续跑短超时，任何一轮丢计时器都会在宽限内等不到结局。
    /// 宽限与全仓同口径（APEX_WAIT_MS，至少 15s）：满负载下「慢」不会被算成「丢」。
    /// 第一次丢就停（丢计时器是持续性故障，再等 199 轮只是把 CI 拖到小时级）。
    /// </summary>
    private static async Task EveryAskHasItsOwnTimerAsync()
    {
        var repo = new InMemoryStateRepository<PlayerState>();
        var system = new ActorSystem((id, clock) => new AskProbeActor(id, repo, clock));
        var id = new ActorId("askprobe", "timer");
        try
        {
            var entered = NewSignal();
            var release = NewSignal();
            // 摆着不动的这一发要给足时间：下面几百轮真的在等超时（定时器粒度 ~15ms），跑完可能要几秒。
            var holding = system.AskAsync<string>(id, new HoldProbe(entered, release), TimeSpan.FromMinutes(5));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            var lost = 0;
            var wrong = 0;
            var graceMs = WaitGraceMs();
            for (var i = 0; i < 200; i++)
            {
                var timeoutMs = 1 + (i % 3);
                var pending = system.AskAsync<string>(id, new HoldProbe(NewSignal(), NewSignal()),
                    TimeSpan.FromMilliseconds(timeoutMs));
                // 宽限与全仓同口径：只有「计时器根本没挂上」才会跨过它，慢机器不会误报。
                var grace = TimeSpan.FromMilliseconds(timeoutMs + graceMs);
                Exception? failure = null;
                try
                {
                    failure = await FailureOf(pending).WaitAsync(grace).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // 宽限内没结束 = 这一发的计时器丢了，不是「超时被正确上报」。
                }
                if (failure is null) { lost++; break; }   // 丢计时器是持续性故障，第一轮就够定案
                else if (failure is not TimeoutException) wrong++;
            }

            CheckEq("[RAsk] 排队的请求都以 TimeoutException 结束（不是别的失败）", wrong, 0);
            CheckEq("[RAsk] 短超时连发 200 轮，没有一条请求丢掉计时器而永不返回", lost, 0);

            release.TrySetResult();
            await holding.AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        finally
        {
            try { await system.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
    }

    private static int WaitGraceMs()
    {
        var raw = Environment.GetEnvironmentVariable("APEX_WAIT_MS");
        var configured = int.TryParse(raw, out var ms) ? ms : 0;
        return Math.Min(Math.Max(configured, 15000), 60000);
    }

    /// <summary>
    /// 跑一次「执行中失败且已超时」，返回（调用方看到的异常名，OnHandlerError 上报次数）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(string? Outcome, int Reported)> RunLateFailureProbeAsync(string marker)
    {
        var id = new ActorId("askprobe", "late");
        var entered = NewSignal();
        var release = NewSignal();
        // 闸门：handler 的失败被主循环收下（OnHandlerError 已调用）这一刻，才说明故障真的落地了。
        var handed = NewSignal();
        int reported = 0;
        var system = new ActorSystem((key, clock) =>
            new AskProbeActor(key, new InMemoryStateRepository<PlayerState>(), clock,
                ex =>
                {
                    if (!ex.Message.Contains(marker, StringComparison.Ordinal)) return;
                    Interlocked.Increment(ref reported);
                    handed.TrySetResult();
                }));
        string? outcome;
        var pending = default(ValueTask<string>);
        try
        {
            pending = system.AskAsync<string>(id, new HoldThenThrowProbe(entered, release, marker),
                TimeSpan.FromMilliseconds(150));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            outcome = (await FailureOf(pending).ConfigureAwait(false))?.GetType().Name;
            release.TrySetResult();
            // 不在这里抛 TimeoutException：闸门超时就让计数断言带着实际值变红，更好读。
            await Task.WhenAny(handed.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        }
        finally
        {
            await system.DisposeAsync().ConfigureAwait(false);
            // 断开状态机对 system 的强引用：否则它活到本方法的状态机被回收为止，
            // 返回后那几轮 GC 里终结器根本没有机会报未观察异常（网恒绿 = 没测）。
            pending = default;
            system = null!;
        }
        return (outcome, Volatile.Read(ref reported));
    }

    /// <summary>
    /// Ask 的等待器里还有没有 Task：旧实现是一条 <c>TaskCompletionSource.Task</c>，超时后没人读，
    /// 任务失败就变成 <c>UnobservedTaskException</c>；现在的等待器是池化的 <c>IValueTaskSource</c>。
    /// 按类型名找 Actor 私有的 AskItem，连它的字段一起看：直挂的 Task、或内联在结构体里的 Task。
    /// 引用类型字段不再往里走——等待器持有着 Actor，Actor 里本来就有主循环的 Task。
    /// </summary>
    private static (bool Probed, bool Value) WaiterHasNoTask()
    {
        // 不用 Assembly.GetTypes()：check_arch 的零反射规则会红，而且这里只需要一个确定的类型名。
        var waiter = typeof(ActorSystem).Assembly.GetType("Apex.Actors.ActorBase`1+AskItem");
        if (waiter is null) return (false, false);
        foreach (var field in waiter.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (IsTaskish(field.FieldType)) return (true, false);
            // 只看结构体字段（Task 可能被结构体内联）：引用类型字段不再往里走，那是宿主（Actor 里有主循环的 Task）。
            if (!field.FieldType.IsValueType) continue;
            foreach (var nested in field.FieldType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                if (IsTaskish(nested.FieldType)) return (true, false);
        }
        return (true, true);
    }

    private static bool IsTaskish(Type type) =>
        typeof(Task).IsAssignableFrom(type) || type.Name.StartsWith("TaskCompletionSource", StringComparison.Ordinal);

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
        private readonly Action<Exception>? _onHandlerError;

        public AskProbeActor(ActorId id, IStateRepository<PlayerState> repository, IClock clock,
            Action<Exception>? onHandlerError = null)
            : base(id, repository, clock, TimeSpan.FromHours(1)) => _onHandlerError = onHandlerError;

        /// <summary>把主循环收下的 handler 故障递给用例：证明失败确实被上报，而不是被谁吞了。</summary>
        protected override void OnHandlerError(Exception ex) => _onHandlerError?.Invoke(ex);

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
