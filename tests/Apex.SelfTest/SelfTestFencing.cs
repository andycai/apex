using Apex.Actors;
using Apex.Persistence;
using Apex.Routing;
using Apex.Server;
using Apex.Time;

namespace Apex.Demo;

/// <summary>
/// [115] 写入围栏：租约的任期进库，旧任期的节点写不进去。
///
/// <para>
/// 这组断言防的是「租约看起来在工作、其实只管住了请求入口」：闸门能挡住新请求，
/// 却挡不住闸门关上之前已经排进邮箱的那几条——它们会在租约易手之后落库，
/// 把新持有者刚写的数据覆盖回去。围栏把最后一道判定搬到数据库那一侧，
/// 所以「旧节点还活着但已经不是主人」不再依赖旧节点自己发现问题。
/// </para>
/// <para>
/// 全部用内存仓储与 <see cref="ManualClock"/>：围栏的语义与时间、网络、驱动都无关，
/// 放到真库上跑只会让它变慢并引入偶发。
/// </para>
/// </summary>
public static class SelfTestFencing
{
    private const long Uid = 9201;

    public static async Task RunAsync()
    {
        await RepositorySemanticsAsync().ConfigureAwait(false);
        await ActorSystemWiringAsync().ConfigureAwait(false);
        await HostWiringAsync().ConfigureAwait(false);
        await SelfHealingAsync().ConfigureAwait(false);
        await UndeterminedDoesNotHealAsync().ConfigureAwait(false);
    }

    /// <summary>仓储层的围栏语义：任期只增、同任期可重写、没给任期就完全不参与。</summary>
    private static async Task RepositorySemanticsAsync()
    {
        var repo = new InMemoryStateRepository<PlayerState>();
        var key = StateKey.Of(ActorId.Player(Uid));

        // ── 1) 第一次写入带任期 7：成功 ──
        var v1 = await repo.SaveAsync(key, new PlayerState { Uid = Uid, Coins = 10 }, 0, 7, default)
            .ConfigureAwait(false);
        SelfTestSuite.Check("[115] 第一次写入带任期成功", v1 == 1, $"(version={v1})");

        // ── 2) 同一个任期再写一次：仍然成功 ──
        // 判据是「不小于」而不是「大于」：一个任期里会落库很多次（每笔经济操作一次），
        // 用「大于」会让同一个节点的第二次写入被自己挡住。
        var v2 = await repo.SaveAsync(key, new PlayerState { Uid = Uid, Coins = 20 }, v1, 7, default)
            .ConfigureAwait(false);
        SelfTestSuite.Check("[115] 同一个任期可以反复写（不是「必须更大」）", v2 == 2, $"(version={v2})");

        // ── 3) 更低任期写入：被拒，且异常带两个任期号 ──
        var fenced = await CatchAsync(() => repo.SaveAsync(key, new PlayerState { Uid = Uid, Coins = 999 }, v2, 3, default))
            .ConfigureAwait(false);
        SelfTestSuite.Check("[115] 更低任期写入被围栏拒绝", fenced is StateFencedException,
            $"(异常类型={fenced?.GetType().Name ?? "无"}）");
        SelfTestSuite.Check("[115] 围栏异常带新旧两个任期（运维要能看出是谁接手的）",
            fenced is StateFencedException f && f.WriterFence == 3 && f.StoredFence == 7,
            $"(writer={((StateFencedException?)fenced)?.WriterFence} stored={((StateFencedException?)fenced)?.StoredFence})");

        // ── 4) 被拒之后库里还是旧值 ──
        var afterFence = await repo.LoadAsync(key, default).ConfigureAwait(false);
        SelfTestSuite.Check("[115] 被围栏拒绝的写入没有改动库里的状态",
            afterFence?.State.Coins == 20 && afterFence?.Version == 2,
            $"(coins={afterFence?.State.Coins} version={afterFence?.Version})");

        // ── 5) 不带任期写入既不检查也不改库里的任期 ──
        var v3 = await repo.SaveAsync(key, new PlayerState { Uid = Uid, Coins = 30 }, v2, default)
            .ConfigureAwait(false);
        SelfTestSuite.Check("[115] 不带任期的写入照常成功", v3 == 3, $"(version={v3})");
        var stillFenced = await CatchAsync(() => repo.SaveAsync(key, new PlayerState { Uid = Uid, Coins = 40 }, v3, 3, default))
            .ConfigureAwait(false);
        SelfTestSuite.Check("[115] 不带任期的写入不会把库里的任期清掉（之后更低的任期仍被拒）",
            stillFenced is StateFencedException, $"(异常类型={stillFenced?.GetType().Name ?? "无"}）");

        // ── 6) 版本冲突仍然是版本冲突，不伪装成围栏拒绝 ──
        // 两者对调用方的指示完全不同：版本冲突可以重载重试，围栏拒绝重试一辈子也写不进去。
        var conflict = await CatchAsync(() => repo.SaveAsync(key, new PlayerState { Uid = Uid, Coins = 50 }, 1, 9, default))
            .ConfigureAwait(false);
        SelfTestSuite.Check("[115] 版本对不上时报版本冲突，而不是围栏拒绝", conflict is StateConflictException,
            $"(异常类型={conflict?.GetType().Name ?? "无"}）");
    }

    /// <summary>容器把任期挂到每个 Actor 上：容器配了围栏，业务 Actor 不必自己知道租约。</summary>
    private static async Task ActorSystemWiringAsync()
    {
        var repo = new InMemoryStateRepository<PlayerState>();
        long? term = 7;
        await using var system = new ActorSystem(
            (id, clock) => new FenceProbeActor(id, repo, clock),
            clock: new ManualClock(DateTimeOffset.UnixEpoch),
            fence: () => term);

        var id = ActorId.Player(Uid);
        var errors = new List<Exception>();
        system.PersistError += (_, error) => { lock (errors) errors.Add(error); };

        // ── 1) 任期 7：写入照常 ──
        await system.AskAsync<long>(id, new SetCoins(11)).ConfigureAwait(false);
        var first = await repo.LoadAsync(StateKey.Of(id), default).ConfigureAwait(false);
        SelfTestSuite.Check("[115] 容器挂上围栏后 Actor 的正常写入不受影响", first?.State.Coins == 11, $"(coins={first?.State.Coins})");

        // ── 2) 任期被抬高到 9 之后回落成 3：写入被拒，且容器把它报出来 ──
        term = 9;
        await system.AskAsync<long>(id, new SetCoins(12)).ConfigureAwait(false);
        term = 3;
        // 围栏拒绝会一路抛回调用方：这是对的（不猜「到底写没写进去」），所以断言要显式接住它。
        var rejected = await AskIgnoringAsync(system, id, 13).ConfigureAwait(false);
        SelfTestSuite.Check("[115] 旧任期的写入把拒绝抛回调用方", rejected is StateFencedException,
            $"(异常类型={rejected?.GetType().Name ?? "无"}）");
        var second = await repo.LoadAsync(StateKey.Of(id), default).ConfigureAwait(false);
        SelfTestSuite.Check("[115] 旧任期的 Actor 写不进库", second?.State.Coins == 12, $"(coins={second?.State.Coins})");
        bool reported;
        lock (errors) reported = errors.Any(e => e is StateFencedException);
        SelfTestSuite.Check("[115] 围栏拒绝通过 PersistError 报到容器（宿主靠它停机）", reported,
            $"(累计 {errors.Count} 条落库失败)");
    }

    /// <summary>宿主把守卫的任期接到容器上，并把围栏拒绝变成一次可观测事件。</summary>
    private static async Task HostWiringAsync()
    {
        var repo = new InMemoryStateRepository<PlayerState>();
        var guard = new TermOwnershipGuard { Term = 7 };
        var transport = new SilentTransport();
        var server = new ServerHost(transport, new ServerOptions
        {
            ActorFactory = (id, clock) => new FenceProbeActor(id, repo, clock),
            OwnershipGuard = guard,
        });

        var id = ActorId.Player(Uid);
        var fencedEvents = new List<StateFencedException>();
        server.FencedWrite += (_, fenced) => { lock (fencedEvents) fencedEvents.Add(fenced); };

        await server.Actors!.AskAsync<long>(id, new SetCoins(21)).ConfigureAwait(false);
        SelfTestSuite.Check("[115] 宿主侧的围栏计数从 0 开始（这一笔是合法写入）", server.FencedWrites == 0,
            $"(被拒 {server.FencedWrites} 次)");

        guard.Term = 9;
        await server.Actors.AskAsync<long>(id, new SetCoins(22)).ConfigureAwait(false);
        guard.Term = 2;
        await AskIgnoringAsync(server.Actors, id, 23).ConfigureAwait(false);

        SelfTestSuite.Check("[115] 宿主把围栏拒绝计数出来（探针/日志要能看见趋势）", server.FencedWrites == 1,
            $"(被拒 {server.FencedWrites} 次)");
        bool fired;
        lock (fencedEvents) fired = fencedEvents.Count == 1 && fencedEvents[0].StoredFence == 9;
        SelfTestSuite.Check("[115] 宿主把围栏拒绝变成事件（停机编排靠它，记日志不够）", fired,
            $"(事件 {fencedEvents.Count} 次)");

        await server.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 库里的任期比手上的高，但本节点确实还持有租约（租约记录被清过/恢复到旧快照）——
    /// 这时「停机」是错的：节点会退出、被拉起、任期又从 1 开始，永远进不了库。
    /// 正确动作是把租约任期抬到库里的任期之上，让这次写入可以重试。
    /// </summary>
    private static async Task SelfHealingAsync()
    {
        var repo = new InMemoryStateRepository<PlayerState>();
        var guard = new RaisingGuard { Term = 7 };
        var server = new ServerHost(new SilentTransport(), new ServerOptions
        {
            ActorFactory = (id, clock) => new FenceProbeActor(id, repo, clock),
            OwnershipGuard = guard,
        });

        var id = ActorId.Player(Uid);
        var fencedEvents = new List<StateFencedException>();
        server.FencedWrite += (_, fenced) => { lock (fencedEvents) fencedEvents.Add(fenced); };

        await server.Actors!.AskAsync<long>(id, new SetCoins(21)).ConfigureAwait(false);
        guard.Term = 9;
        await server.Actors.AskAsync<long>(id, new SetCoins(22)).ConfigureAwait(false);

        // 走到这里：库里的任期是 9，手上的任期掉回 2（模拟租约记录被清）。
        guard.Term = 2;
        await AskIgnoringAsync(server.Actors, id, 23).ConfigureAwait(false);

        bool raised;
        lock (guard.Locked) raised = guard.Raised.Count == 1 && guard.Raised[0] == 10;
        SelfTestSuite.Check("[115] 任期落后时先尝试把租约任期抬起来（而不是直接停机）", raised,
            $"(抬过 {guard.Raised.Count} 次：{string.Join(",", guard.Raised)})");
        SelfTestSuite.Check("[115] 抬得动的时候不触发停机事件（自愈优先于退出）",
            fencedEvents.Count == 0, $"(事件 {fencedEvents.Count} 次)");
        SelfTestSuite.Check("[115] 即使自愈成功，围栏拒绝也要计数（趋势要能看见）", server.FencedWrites == 1,
            $"(被拒 {server.FencedWrites} 次)");
        SelfTestSuite.CheckEq("[115] 任期抬到「库里那一个 + 1」", guard.Term, 10L);

        var healed = await server.Actors.AskAsync<long>(id, new SetCoins(24)).ConfigureAwait(false);
        SelfTestSuite.CheckEq("[115] 抬完任期之后这笔写入真的进了库", healed, 24L);
        var stored = await repo.LoadAsync(StateKey.Of(id), CancellationToken.None).ConfigureAwait(false);
        SelfTestSuite.CheckEq("[115] 库里的数据是自愈之后那一笔", stored?.State.Coins, 24L);

        await server.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 读不清库里的任期（<c>StateFencedException.Undetermined</c>）时**不许自愈**：
    /// 不知道库里是几，抬到「未知 + 1」等于瞎猜一个更大的数字，猜小了照旧写不进去、
    /// 猜大了把别人的任期一次性跳过去。这条路只能是「按失去归属处理」。
    /// </summary>
    private static async Task UndeterminedDoesNotHealAsync()
    {
        var guard = new RaisingGuard { Term = 7 };
        var server = new ServerHost(new SilentTransport(), new ServerOptions
        {
            ActorFactory = (id, clock) => new FenceProbeActor(id, new UndeterminedRepository(), clock),
            OwnershipGuard = guard,
        });

        var fencedEvents = new List<StateFencedException>();
        server.FencedWrite += (_, fenced) => { lock (fencedEvents) fencedEvents.Add(fenced); };

        await AskIgnoringAsync(server.Actors!, ActorId.Player(Uid), 31).ConfigureAwait(false);
        await WaitFencedAsync(fencedEvents).ConfigureAwait(false);

        SelfTestSuite.Check("[115] 读不清时按失去归属处理（停机事件照发）", fencedEvents.Count == 1,
            $"(事件 {fencedEvents.Count} 次)");
        SelfTestSuite.Check("[115] 读不清的那一次也不假装确定（Determined 为假）",
            fencedEvents.Count == 1 && !fencedEvents[0].Determined);

        // 「没抬任期」这条必须排在停机之后：停机会把还在飞的自愈任务（_fencedHandling）等完。
        // 排在前面的话，任何「先发事件、再异步去抬任期」的实现都能蒙混过关——
        // 而这个文件要防的正是「把 actor 路径上的写租约挪到后台」。
        await server.DisposeAsync().ConfigureAwait(false);

        bool healed;
        lock (guard.Locked) healed = guard.Raised.Count > 0;
        SelfTestSuite.Check("[115] 读不清库里的任期时不瞎抬任期（猜一个更大的数字）", !healed,
            $"(抬过 {guard.Raised.Count} 次：{string.Join(",", guard.Raised)})");
    }

    /// <summary>
    /// 等围栏处置落定：自愈/停机走的是后台任务（<c>_fencedHandling = ...OnFencedWriteAsync(...)</c>，
    /// 停机时会 join 它），
    /// 不在 Ask 的返回路径上，所以这里要轮询而不是立刻断言。
    /// </summary>
    private static async Task WaitFencedAsync(List<StateFencedException> events)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            lock (events)
            {
                if (events.Count > 0) return;
            }
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    /// <summary>落库永远「读不清」：抛 <see cref="StateFencedException.Undetermined"/>。</summary>
    private sealed class UndeterminedRepository : IStateRepository<PlayerState>
    {
        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => Task.FromResult<StateEnvelope<PlayerState>?>(null);

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, CancellationToken ct)
            => SaveAsync(key, state, expectedVersion, null, ct);

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, long? fence,
            CancellationToken ct)
            => Task.FromException<long>(
                StateFencedException.Undetermined(key, 7, new TimeoutException("模拟：读回库里的版本/任期失败")));

        public Task DeleteAsync(StateKey key, CancellationToken ct) => Task.CompletedTask;

        public int EstimateBytes(StateKey key, PlayerState state) => -1;
    }

    /// <summary>测试用的最小 Actor：只做「改一个数字并落库」，把落库路径本身当成被测对象。</summary>
    private sealed class FenceProbeActor : ActorBase<PlayerState>
    {
        public FenceProbeActor(ActorId id, IStateRepository<PlayerState> repository, IClock clock)
            : base(id, repository, clock)
        {
        }

        protected override ValueTask<object?> HandleAsync(object message, CancellationToken ct)
            => HandleAsyncCore(message, ct);

        private async ValueTask<object?> HandleAsyncCore(object message, CancellationToken ct)
        {
            if (message is not SetCoins set) return null;
            State.Uid = long.Parse(Id.Key);
            State.Coins = set.Value;
            // CommitAsync 在没有脏标记时直接返回：它靠 MarkDirty 判断「这次真改了东西」，
            // 漏掉这一句会让第二次之后的写入静默不落库（这一组断言第一版就是这么假绿的）。
            MarkDirty();
            await CommitAsync(ct).ConfigureAwait(false);
            return State.Coins;
        }
    }

    /// <summary>能把任期当成开关拨的守卫；<see cref="Term"/> 为 null 表示「这个部署没有租约」。</summary>
    private sealed class TermOwnershipGuard : IOwnershipGuard
    {
        public bool IsHeld => true;
        public string? LostReason => null;
        public long? Term { get; set; }
    }

    /// <summary>能抬任期的守卫：模拟「还持有租约，但库里的任期更高」。</summary>
    private sealed class RaisingGuard : IOwnershipGuard
    {
        public object Locked { get; } = new();
        public bool IsHeld => true;
        public string? LostReason => null;
        public long? Term { get; set; }
        public List<long> Raised { get; } = new();

        public Task<bool> RaiseTermAsync(long atLeast, CancellationToken ct)
        {
            lock (Locked)
            {
                if (atLeast <= (Term ?? 0)) return Task.FromResult(true);
                Raised.Add(atLeast);
                Term = atLeast;
                return Task.FromResult(true);
            }
        }
    }

    /// <summary>不接任何连接：这组断言只关心 Actor 与仓储，不关心网络。</summary>
    private sealed class SilentTransport : Apex.Transport.ITransport
    {
        public void Attach(Apex.Transport.ITransportSink sink) { }
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed record SetCoins(long Value);

    /// <summary>问一条消息并接住预期会抛的异常；围栏拒绝本来就该抛回调用方。</summary>
    private static async Task<Exception?> AskIgnoringAsync(ActorSystem system, ActorId id, long coins)
    {
        try
        {
            await system.AskAsync<long>(id, new SetCoins(coins)).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task<Exception?> CatchAsync(Func<Task<long>> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
