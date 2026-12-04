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
        await LateFailureIsObservedAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 抛「结果未知」之后，那条消息仍会把失败写进它自己的任务；等待方已经走了，没人再读它。
    /// 没人读 = <c>TaskExceptionHolder.m_isHandled</c> 为 false，任务被回收时终结器就把这条异常
    /// 报成进程级 <c>UnobservedTaskException</c>，宿主日志里冒出一条谁也不认识的告警。
    ///
    /// <para>
    /// 判定不靠 GC、也不等终结器：那条通道本身不可靠——同一进程里随手丢掉的一条故障任务，
    /// 几十轮 <c>GC.Collect</c> 也可能一次事件都不发（对照实验：16 次跑 0 次事件）。
    /// 这里直接按终结器的判据断言 <c>m_isHandled</c>：为 true 才是「已观察」。故障任务本身
    /// 从挂起的 Ask 上取下来（就是超时后没人等的那条 <c>TaskCompletionSource.Task</c>），
    /// 且闸门等到 <c>OnHandlerError</c> 真的被调用才判定，所以红/绿不再取决于时机。
    /// </para>
    ///
    /// <para>
    /// 旧实现踩的就是这个：<c>tcs.Task.WaitAsync(...)</c> 超时后，WaitAsync 的 CancellationPromise
    /// 在源任务上 <c>RemoveContinuation</c>，此后这条任务再失败就没有任何读者。换成
    /// <c>Task.WhenAny</c> 一样红（它只关心谁先到，从不读源任务的异常）。
    /// </para>
    /// </summary>
    private static async Task LateFailureIsObservedAsync()
    {
        const string marker = "late-failure-probe";

        // 整个探针放在不进内联的辅助方法里，返回值只有结论：用例自己不留 system→actor→mailbox 的链。
        var (outcome, reported, faulted, detached) = await RunLateFailureProbeAsync(marker).ConfigureAwait(false);

        Check("[RAsk] 执行中失败且已超时：报「结果未知」（前置）",
            outcome == OutcomeUnknown, outcome ?? "没有抛");

        if (faulted is null)
        {
            // 装置对不上（运行时的状态机字段改名）：直接红，不静默通过。
            Check("[RAsk] 「结果未知」之后那条消息的失败被观察（不会变成 UnobservedTaskException）",
                false, "自测装置取不到 Ask 内部的任务：当前运行时的状态机字段与预期不符");
            return;
        }

        // 先认身份：读 holder 里挂着的异常，不经过 Task.Exception（那一下会顺手把任务标成已观察）。
        var fault = FaultMessagesOf(faulted);
        var observed = IsExceptionObserved(faulted);
        // 一条断言管四件事：故障确实落在这条任务上、没人在它身上留了观察者（屏障达成）、
        // 它已被标记观察（终结器不会再报）、且仍走了 OnHandlerError。
        Check("[RAsk] 「结果未知」之后那条消息的失败被观察（不会变成 UnobservedTaskException）",
            detached && observed && fault.Contains(marker, StringComparison.Ordinal) && reported == 1,
            $"m_isHandled={observed}、无观察者={detached}、失败「{fault}」、OnHandlerError {reported} 次");
    }

    /// <summary>
    /// 跑一次「执行中失败且已超时」，返回（调用方看到的异常名，OnHandlerError 上报次数，
    /// 那条没人等的故障任务，超时观察者是否已经握干净）。任务只在仍挂着异常时返回。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(string? Outcome, int Reported, Task? Faulted, bool Detached)> RunLateFailureProbeAsync(string marker)
    {
        var id = new ActorId("askprobe", "late");
        var entered = NewSignal();
        var release = NewSignal();
        // 闸门：handler 的失败被主循环收下（OnHandlerError 已调用）这一刻，才说明故障真的落地了。
        // 没有它，红/绿只取决于 GC 恰好跑在故障落地之前还是之后——本用例以前就是这样时红时绿的。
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
        Task? faulted = null;
        bool detached = false;
        try
        {
            var pending = system.AskAsync<string>(id, new HoldThenThrowProbe(entered, release, marker),
                TimeSpan.FromMilliseconds(150));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            // 趁 Ask 还挂着，把它内部那条任务取在手里：超时之后它就是「没人等的那条」。
            // 取下之后本方法一直强引用它，所以下面的断言与 GC/终结器时机彻底脱钩。
            faulted = PendingAskTask(pending);
            outcome = (await FailureOf(pending).ConfigureAwait(false))?.GetType().Name;
            // 屏障：等 WaitAsync 那个超时观察者真的从这条任务上摘掉，再让消息失败。
            // 没有它，故障落地时观察者可能还挂着（1/10 的跑法就是这样），它顺手把异常读掉，
            // 用例就绿了——红绿取决于竞态，而不是取决于被测代码。
            if (faulted is not null) detached = await WaitUntilNoObserverAsync(faulted).ConfigureAwait(false);
            release.TrySetResult();
            // 不在这里抛 TimeoutException：闸门超时就让计数断言带着实际值变红，更好读。
            await Task.WhenAny(handed.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        }
        finally
        {
            await system.DisposeAsync().ConfigureAwait(false);
        }
        return (outcome, Volatile.Read(ref reported), faulted, detached);
    }

    /// <summary>
    /// 屏障：等 <c>WaitAsync</c> 的 CancellationPromise 真的从这条任务上摘掉。
    /// 超时回调是「先让 promise 完成（调用方由此拿到超时）… 再由同一个定时器回调 Cleanup() →
    /// <c>RemoveContinuation</c>」（Task.cs 的 <c>CancellationPromise.TimerCallback</c>）：调用方
    /// 可能已经拿到超时异常、这条消息已经执行并失败，而定时器线程还没轮到摘钩。此时 promise 还挂着，
    /// 它的 <c>Invoke</c> 会读掉异常——这正是旧用例 1/10 偶然变绿的原因。
    /// 摘钩是 <c>RemoveContinuation</c>：单个观察者被换成一个空列表（不是 sentinel）。
    /// </summary>
    private static async Task<bool> WaitUntilNoObserverAsync(Task task)
    {
        var deadline = Environment.TickCount64 + 2000;
        while (HasObserver(task) && Environment.TickCount64 < deadline) await Task.Yield();
        return !HasObserver(task);
    }

    // 观察者（await 的 continuation / WaitAsync 的完成回调）挂在这条任务的 m_continuationObject 上：
    // 单个对象、或列表（摘掉的位置留 null）；摘干净之后是空 list，任务完成之后是 sentinel（一个普通 object）。
    private static bool HasObserver(Task task)
    {
        if (typeof(Task).GetField("m_continuationObject", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(task) is not { } continuation) return false;
        if (continuation.GetType() == typeof(object)) return false;          // sentinel：任务已完成
        if (continuation is System.Collections.IEnumerable entries)
        {
            foreach (var entry in entries) if (entry is not null) return true;
            return false;                                                     // 空 list / 全是 null
        }
        return true;                                                          // 单个观察者还挂着
    }

    /// <summary>
    /// 从一条挂起的 Ask 上取下它内部那条 <c>TaskCompletionSource.Task</c>——超时后没人等的就是它。
    /// 反射走状态机：await 的挂起点把跨 await 的局部变量提升成状态机 box 的字段，
    /// <c>ValueTask</c> 的私有 <c>_obj</c> 就是那个 box（没挂起过时为 null）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task? PendingAskTask<TResp>(ValueTask<TResp> pending)
    {
        object? box = typeof(ValueTask<TResp>)
            .GetField("_obj", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(pending);
        if (box is null) return null;

        var queue = new Queue<object>();
        queue.Enqueue(box);
        for (int visited = 0; queue.Count > 0 && visited < 256; visited++)
        {
            var node = queue.Dequeue();
            if (AskTaskOf(node) is { } found) return found;
            foreach (var field in node.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                object? value;
                try { value = field.GetValue(node); } catch { continue; }   // 个别字段读不出来，跳过
                if (value is null or string) continue;
                if (AskTaskOf(value) is { } hit) return hit;
                if (!value.GetType().IsPrimitive) queue.Enqueue(value);
            }
        }
        return null;
    }

    // AskItem 是 Actor 私有的 record：按类型名认它，取它位置参数生成的公开属性 Tcs.Task。
    private static Task? AskTaskOf(object node) =>
        node.GetType().Name.Contains("AskItem", StringComparison.Ordinal)
        && node.GetType().GetProperty("Tcs")?.GetValue(node) is TaskCompletionSource<object> tcs
            ? tcs.Task
            : null;

    /// <summary>终结器的判据：<c>m_isHandled</c> 为 true 才不会再被报成未观察异常。</summary>
    private static bool IsExceptionObserved(Task task) =>
        HolderField(task, "m_isHandled") is bool handled && handled;

    /// <summary>
    /// 读任务上挂着的失败异常文本。只碰 TaskExceptionHolder，不经过 <c>Task.Exception</c>/
    /// <c>Wait</c>——那些读法会顺手把任务标成已观察，把要测的东西测没了。
    /// </summary>
    private static string FaultMessagesOf(Task task)
    {
        if (HolderField(task, "m_faultExceptions") is not System.Collections.IEnumerable faults) return "";
        var messages = new List<string>();
        foreach (var fault in faults)
        {
            if (fault?.GetType().GetProperty("SourceException")?.GetValue(fault) is Exception source)
                messages.Add(source.GetType().Name + ": " + source.Message);
        }
        return string.Join(" | ", messages);
    }

    private static object? HolderField(Task task, string field) =>
        typeof(Task).GetField("m_contingentProperties", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(task) is { } contingent
            ? contingent.GetType().GetField("m_exceptionsHolder", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(contingent) is { } holder
                ? holder.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(holder)
                : null
            : null;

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
