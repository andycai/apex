using Apex.Demo.Generated;
using Apex.Hosting;
using Apex.Server;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Routing;
using Apex.Time;

namespace Apex.Demo;

/// <summary>
/// 自测用的可切换归属闸门：把「失去租约」变成一个开关，而不是等 TTL 真的过去。
/// <para>
/// 它存在的理由和 <see cref="ManualClock"/> 一样：闸门的行为必须有一条断言钉住，
/// 否则「失去归属时请求会被拒」就只是代码阅读得出的结论——删掉 ServerHost 里那段判断，没人会红。
/// </para>
/// </summary>
public sealed class SwitchableOwnershipGuard : IOwnershipGuard
{
    private string? _lostReason;

    public bool IsHeld => Volatile.Read(ref _lostReason) is null;

    public string? LostReason => Volatile.Read(ref _lostReason);

    public void Lose(string reason) => Volatile.Write(ref _lostReason, reason);

    public void Regain() => Volatile.Write(ref _lostReason, null);
}

/// <summary>
/// [109] 归属租约：拿到 / 冲突 / 过期接手 / 续租中断即关闸 / 释放让接手立刻发生。
///
/// 这一组断言防的是「租约看起来在工作、其实不设防」：状态都在内存仓储里，
/// 时间由 <see cref="ManualClock"/> 推，所以每条判据都能在毫秒内跑出来。
/// </summary>
public static class SelfTestLease
{
    /// <summary>
    /// 一个会把续租写坏掉的仓储：模拟「存储层单次调用超时」。
    /// <para>
    /// 为什么必须测这一条：续租里的 <c>OperationCanceledException</c> 有两种来源——
    /// 自己停机取消了循环，和存储层单次调用超时。当成同一种处理，续租循环会静默退出，
    /// 而 <c>IsHeld</c> 还是 true，于是这台机器会一直自认为主人、直到别人接手并双写。
    /// </para>
    /// </summary>
    private sealed class BreakingStore(IStateRepository<LeaseState> inner) : IStateRepository<LeaseState>
    {
        public bool Break { get; set; }

        public Task<StateEnvelope<LeaseState>?> LoadAsync(StateKey key, CancellationToken ct)
            => inner.LoadAsync(key, ct);

        public Task<long> SaveAsync(StateKey key, LeaseState state, long expectedVersion, long? fence, CancellationToken ct)
        {
            if (Break) throw new OperationCanceledException("模拟：存储层单次调用超时（不是停机）");
            return inner.SaveAsync(key, state, expectedVersion, ct);
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => inner.DeleteAsync(key, ct);
    }

    /// <summary>
    /// 一个会挂住的仓储：写库不返回也不抛，直到令牌被取消——模拟「存储层卡在网络上」。
    /// 这类失败抛的仍是 <see cref="OperationCanceledException"/>，但取消的原因是这个类自己给的到期上界，
    /// 不是「进程要停机」；两者混在一起处理，续租循环就会静默退出而闸门还开着。
    /// </summary>
    /// <summary>
    /// 「写生效了、响应丢了」：第一次续租写库真正落地，但接口抛出版本冲突。
    /// 这是分布式存储里最常见的假冲突——把它的当成本地被接手，等于让一个健康节点自己下线。
    /// </summary>
    private sealed class ConflictOnceStore(IStateRepository<LeaseState> inner) : IStateRepository<LeaseState>
    {
        public int Armed;

        /// <summary>读回也失败（存储整体在抖）：这时不能判成「被接手」。</summary>
        public int BreakReadBack;

        /// <summary>读回挂住不返回：只能靠读回自己的上界收场，不能把停机无限拖住。</summary>
        public int HangRead;

        public Task<StateEnvelope<LeaseState>?> LoadAsync(StateKey key, CancellationToken ct)
        {
            if (Volatile.Read(ref BreakReadBack) == 1)
                throw new InvalidOperationException("模拟：读回也超时（存储整体在抖）");
            if (Volatile.Read(ref HangRead) == 1)
                return HangAsync(ct);
            return inner.LoadAsync(key, ct);
        }

        private static async Task<StateEnvelope<LeaseState>?> HangAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return null;
        }

        public async Task<long> SaveAsync(StateKey key, LeaseState state, long expectedVersion, long? fence, CancellationToken ct)
        {
            var written = await inner.SaveAsync(key, state, expectedVersion, ct).ConfigureAwait(false);
            if (expectedVersion > 0 && Interlocked.Exchange(ref Armed, 0) == 1)
                throw new StateConflictException(key, expectedVersion, written);
            return written;
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => inner.DeleteAsync(key, ct);
    }

    private sealed class HangingStore(IStateRepository<LeaseState> inner) : IStateRepository<LeaseState>
    {
        public bool Hang { get; set; }

        public Task<StateEnvelope<LeaseState>?> LoadAsync(StateKey key, CancellationToken ct)
            => inner.LoadAsync(key, ct);

        public async Task<long> SaveAsync(StateKey key, LeaseState state, long expectedVersion, long? fence, CancellationToken ct)
        {
            if (Hang) await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return await inner.SaveAsync(key, state, expectedVersion, ct).ConfigureAwait(false);
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => inner.DeleteAsync(key, ct);
    }

    private static async Task<Frame?> TryWaitAsync(FrameClient client, Func<Frame, bool> predicate, string label)
    {
        try
        {
            return await client.WaitForAsync(predicate, label).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<string> TryStartAsync(ClusterLeaseKeeper keeper)
    {
        try
        {
            await keeper.StartAsync().ConfigureAwait(false);
            return string.Empty;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> done, TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        while (DateTime.UtcNow < deadline)
        {
            if (done()) return true;
            await Task.Delay(25).ConfigureAwait(false);
        }
        return done();
    }

    public static async Task RunAsync(FrameTransport clientTransport)
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var store = new InMemoryStateRepository<LeaseState>();

        // ── 1) 拿到租约：term=1，未过期 ──
        await using var first = new ClusterLeaseKeeper(
            store, "node-1", "host-a:1", TimeSpan.FromSeconds(9), clock);
        await first.StartAsync().ConfigureAwait(false);
        SelfTestSuite.Check("[109] 拿到租约后可以服务", first.IsHeld);
        SelfTestSuite.CheckEq("[109] 首任任期号", first.Term, 1);
        SelfTestSuite.Check("[109] 到期时间在租约时长之后", first.ExpiresAtUtc > clock.UtcNow);
        SelfTestSuite.Check("[109] 持有者标识带随机尾巴（两个进程不会撞成同一个身份）",
            first.Holder.StartsWith("host-a:1#", StringComparison.Ordinal) && first.Holder.Length > "host-a:1#".Length,
            $"（实际：{first.Holder}）");

        // ── 2) 同一个节点名再起一个进程：必须当场拒绝 ──
        await using var intruder = new ClusterLeaseKeeper(
            store, "node-1", "host-b:2", TimeSpan.FromSeconds(9), clock);
        var conflict = string.Empty;
        try
        {
            await intruder.StartAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            conflict = ex.Message;
        }
        SelfTestSuite.Check("[109] 同名节点起第二个进程被拒（并说清该改什么）",
            conflict.Contains("host-a:1", StringComparison.Ordinal)
            && conflict.Contains("--node", StringComparison.Ordinal),
            $"（实际：{conflict}）");
        SelfTestSuite.Check("[109] 被拒的那个没有拿到服务权", !intruder.IsHeld);

        // ── 2b) 同一台机器上的上一代（崩溃重启的常见形状）──
        // 判据不是「立刻抢」（那会在它其实还活着时双写），而是「等它过期再接手」；
        // 而且不能把「本机的上一代」报成「别的机器」，那会把运维引去查另一台机器。
        var sameStore = new InMemoryStateRepository<LeaseState>();
        var sameClock = new ManualClock(DateTimeOffset.UnixEpoch);
        var sameLogs = new List<string>();
        await using var oldProc = new ClusterLeaseKeeper(
            sameStore, "node-9", "host-x:11", TimeSpan.FromSeconds(1), sameClock,
            sameLogs.Add, renewEvery: TimeSpan.FromMilliseconds(40), machineName: "host-x");
        await oldProc.StartAsync().ConfigureAwait(false);
        await using var newProc = new ClusterLeaseKeeper(
            sameStore, "node-9", "host-x:12", TimeSpan.FromSeconds(1), sameClock,
            sameLogs.Add, renewEvery: TimeSpan.FromMilliseconds(40), machineName: "host-x");
        var sameMachine = await TryStartAsync(newProc).ConfigureAwait(false);
        SelfTestSuite.Check("[109] 同机上一代还占着时会先等它过期，而不是立刻抢",
            sameLogs.Exists(l => l.Contains("等它过期再接手", StringComparison.Ordinal)),
            $"（实际日志：{string.Join(" | ", sameLogs)}）");
        SelfTestSuite.Check("[109] 等不到过期而放弃时，原因说清是「本机上」",
            sameMachine.Contains("本机上", StringComparison.Ordinal), $"（实际：{sameMachine}）");
        SelfTestSuite.Check("[109] 被判失败的那个进程没有拿到服务权", !newProc.IsHeld);
        await oldProc.StopAsync().ConfigureAwait(false);
        await using var afterRestart = new ClusterLeaseKeeper(
            sameStore, "node-9", "host-x:13", TimeSpan.FromSeconds(1), sameClock,
            machineName: "host-x", renewEvery: TimeSpan.FromMilliseconds(40));
        SelfTestSuite.Check("[109] 上一代释放后本机新进程能接手（不必等 TTL 也不用换机器）",
            string.IsNullOrEmpty(await TryStartAsync(afterRestart).ConfigureAwait(false)) && afterRestart.IsHeld);

        // ── 3) 进程死掉：到期后另一个进程接手，任期 +1 ──
        clock.Advance(TimeSpan.FromSeconds(30));
        await using var successor = new ClusterLeaseKeeper(
            store, "node-1", "host-c:3", TimeSpan.FromSeconds(9), clock);
        await successor.StartAsync().ConfigureAwait(false);
        SelfTestSuite.Check("[109] 前任过期后可以接手", successor.IsHeld);
        SelfTestSuite.CheckEq("[109] 接手时任期 +1（不是重复用旧任期）", successor.Term, 2);

        // ── 4) 旧进程再想续租：CAS 失败 → 立刻关闸 ──
        clock.Advance(TimeSpan.FromSeconds(6));
        // 等 LostReason 而不是等 !IsHeld：IsHeld 现在还看时钟，过期本身就会让它变假，
        // 那样子后面那句「原因里带节点名」会在续租循环还没跑到 CAS 之前就去读 null。
        SelfTestSuite.Check("[109] 租约被别人接手后旧进程立刻停止服务",
            await WaitUntilAsync(() => first.LostReason is not null, TimeSpan.FromSeconds(5)).ConfigureAwait(false)
            && !first.IsHeld);
        SelfTestSuite.Check("[109] 失去归属的原因里带节点名（运维要找得到）",
            first.LostReason?.Contains("node-1", StringComparison.Ordinal) == true, $"（实际：{first.LostReason}）");

        // ── 5) 释放：不必等 TTL，立刻可接手 ──
        var now = clock.UtcNow;
        await successor.StopAsync().ConfigureAwait(false);
        var leaseDoc = (await store.LoadAsync(ClusterLeaseKeeper.KeyOf("node-1"), CancellationToken.None)
            .ConfigureAwait(false))!.Value.State;
        SelfTestSuite.Check("[109] 释放把到期时间推到过去（别人不用等 TTL）",
            leaseDoc.ExpiresAtUtc < now, $"（到期 {leaseDoc.ExpiresAtUtc:O}，现在 {now:O}）");

        // ── 5b) 任期可以往上抬：租约记录被清过/恢复到旧快照时，库里的任期可能比手上高 ──
        // 不抬的后果是死循环：每笔写入都被围栏拒绝 → 退出 → 被拉起 → 任期又从 1 开始。
        var raiseStore = new InMemoryStateRepository<LeaseState>();
        var raiseClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using (var raisable = new ClusterLeaseKeeper(
            raiseStore, "node-9", "host-e:5", TimeSpan.FromSeconds(30), raiseClock))
        {
            await raisable.StartAsync().ConfigureAwait(false);
            var raised = await raisable.RaiseTermAsync(13, CancellationToken.None).ConfigureAwait(false);
            SelfTestSuite.Check("[109] 持有租约时能把任期抬到指定值", raised && raisable.Term == 13,
                $"（成功={raised}，任期={raisable.Term}）");
            var raisedDoc = (await raiseStore.LoadAsync(ClusterLeaseKeeper.KeyOf("node-9"), CancellationToken.None)
                .ConfigureAwait(false))!.Value.State;
            SelfTestSuite.CheckEq("[109] 抬任期写进了库（不是只改了内存）", raisedDoc.Term, 13L);

            // 别人接手之后就不该再抬：那时「抬任期」等于帮新持有者伪造任期。
            var key = ClusterLeaseKeeper.KeyOf("node-9");
            var current = (await raiseStore.LoadAsync(key, CancellationToken.None).ConfigureAwait(false))!.Value;
            await raiseStore.SaveAsync(key, new LeaseState
            {
                NodeId = current.State.NodeId,
                Holder = "somebody-else#deadbeef",
                Machine = "host-z",
                Term = 14,
                ExpiresAtUtc = current.State.ExpiresAtUtc,
            }, current.Version, CancellationToken.None).ConfigureAwait(false);
            var afterSteal = await raisable.RaiseTermAsync(20, CancellationToken.None).ConfigureAwait(false);
            SelfTestSuite.Check("[109] 席位不在手上时拒绝抬任期", !afterSteal,
                $"（返回 {afterSteal}，任期 {raisable.Term}）");
        }

        // ── 6) 续租真的在跑（不然「续租失败会关闸」永远测不到） ──
        var renewStore = new InMemoryStateRepository<LeaseState>();
        var renewClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using var renewing = new ClusterLeaseKeeper(
            renewStore, "node-2", "host-d:4", TimeSpan.FromSeconds(1), renewClock,
            renewEvery: TimeSpan.FromMilliseconds(80));
        await renewing.StartAsync().ConfigureAwait(false);
        SelfTestSuite.Check("[109] 续租循环确实发起了续租",
            await WaitUntilAsync(() => renewing.RenewAttempts > 0, TimeSpan.FromSeconds(3)).ConfigureAwait(false),
            $"（尝试 {renewing.RenewAttempts} 次）");
        SelfTestSuite.Check("[109] 续租成功时不掉闸门", renewing.IsHeld && renewing.RenewFailures == 0);

        // ── 7a) 存储层挂住 ≠ 停机：写库被「到期上界」掐断时也必须关闸，而且原因要说「一直失败」 ──
        // 顺序是关键：先推到一个「还剩不少但不多」的时刻，让续租卡在写库上；
        // 再跨过到期点，此时那次写库才被到期上界取消——它抛的 OCE 与「进程要停机」长得一样，
        // 正是曾被静默吞掉的那条路。先推过到期点再测，命中的是「到头来没赶上」那条分支，是假绿。
        var hangInner = new InMemoryStateRepository<LeaseState>();
        var hanging = new HangingStore(hangInner);
        var breakClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using var victim = new ClusterLeaseKeeper(
            hanging, "node-3", "host-e:5", TimeSpan.FromSeconds(1), breakClock,
            renewEvery: TimeSpan.FromMilliseconds(80));
        await victim.StartAsync().ConfigureAwait(false);
        SelfTestSuite.Check("[109] 续租卡住前仍在服务", victim.IsHeld);
        hanging.Hang = true;
        breakClock.Advance(TimeSpan.FromMilliseconds(300)); // 剩余 700ms：够卡住，但还没到期
        SelfTestSuite.Check("[109] 续租真的发出去了（挂在写库上，不是没跑）",
            await WaitUntilAsync(() => victim.RenewAttempts > 0, TimeSpan.FromSeconds(3)).ConfigureAwait(false),
            $"（尝试 {victim.RenewAttempts} 次）");
        SelfTestSuite.Check("[109] 还没到期时写库卡住不掉闸门（一次存储超时不等于失去归属）", victim.IsHeld);
        breakClock.Advance(TimeSpan.FromMilliseconds(1200)); // 跨过到期点，那次写库还挂着
        SelfTestSuite.Check("[109] 写库卡到过了到期点，闸门必须关上（不能静默退出续租循环）",
            await WaitUntilAsync(() => victim.LostReason is not null, TimeSpan.FromSeconds(10)).ConfigureAwait(false),
            $"（尝试 {victim.RenewAttempts} 次，失败 {victim.RenewFailures} 次，原因 {victim.LostReason}）");
        SelfTestSuite.Check("[109] 关闸原因说的是「一直失败」，而不是「被接手」",
            victim.LostReason is not null && victim.LostReason.Contains("一直失败", StringComparison.Ordinal),
            victim.LostReason ?? "（null）");
        SelfTestSuite.Check("[109] 关闸时记下了续租失败次数（不是无声无息）", victim.RenewFailures > 0);
        hanging.Hang = false; // 故障结束：停机释放要能写进去

        // ── 7d) 外部令牌取消必须关闸（同一个坑的第二个入口） ──
        var tokenInner = new InMemoryStateRepository<LeaseState>();
        var tokenClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using var tokenVictim = new ClusterLeaseKeeper(
            tokenInner, "node-3t", "host-h:8", TimeSpan.FromSeconds(1), tokenClock,
            renewEvery: TimeSpan.FromMilliseconds(80));
        using var external = new CancellationTokenSource();
        await tokenVictim.StartAsync(external.Token).ConfigureAwait(false);
        SelfTestSuite.Check("[109] 传外部令牌启动时照常拿到租约", tokenVictim.IsHeld);
        external.Cancel();
        SelfTestSuite.Check("[109] 外部令牌取消后续租停了，闸门也必须关（不能静默退出）",
            await WaitUntilAsync(() => tokenVictim.LostReason is not null, TimeSpan.FromSeconds(5)).ConfigureAwait(false),
            tokenVictim.LostReason ?? "（null）");

        // ── 7e) 续租循环异常退出（日志 sink 抛 IOException）也必须关闸 ──
        // 关键在时机：必须让循环在**租约还没到期**的时候 faulted。否则时钟一过到期点，
        // IsHeld 本来就为 false，断言「闸门关上了」与循环到底有没有 faulted 无关——那是假绿。
        // 所以这里用 ttl=30s、续租 1s，时钟只推 1.5s：唯一的出路就是异常。
        var noisyInner = new InMemoryStateRepository<LeaseState>();
        var noisy = new BreakingStore(noisyInner);
        var noisyClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using var noisyVictim = new ClusterLeaseKeeper(
            noisy, "node-3x", "host-i:9", TimeSpan.FromSeconds(30), noisyClock,
            log: message =>
            {
                if (message.Contains("续租失败", StringComparison.Ordinal))
                    throw new IOException("模拟：日志管道已关闭");
            },
            renewEvery: TimeSpan.FromSeconds(1));
        await noisyVictim.StartAsync().ConfigureAwait(false);
        noisy.Break = true;
        noisyClock.Advance(TimeSpan.FromMilliseconds(1500)); // 远未到期：闸门只能靠异常这条路关上
        // 语义就是这一条：日志管道坏掉不是失去归属。sink 抛出去只能记进 LogFailures，
        // 否则一次 stdout 故障会让健康节点按「被接管」退出——把观测故障升级成节点腾挪。
        SelfTestSuite.Check("[109] 日志管道抛异常不会让续租循环退出（观测故障不等于失去归属）",
            await WaitUntilAsync(() => noisyVictim.LogFailures > 0, TimeSpan.FromSeconds(5)).ConfigureAwait(false)
            && noisyVictim.IsHeld,
            $"（logFailures={noisyVictim.LogFailures}，held={noisyVictim.IsHeld}，原因 {noisyVictim.LostReason}）");
        SelfTestSuite.Check("[109] 日志故障不计入续租失败（两个计数的口径不混）",
            noisyVictim.RenewFailures > 0 && noisyVictim.LogFailures > 0);
        noisy.Break = false;

        // ── 7f) 到期时间到了但续租 tick 还没跑：IsHeld 必须立刻回答 false ──
        // tick 会迟到（线程池饥饿、一次长 GC），而库里的租约到点就失效。只看「拿到过」的
        // 实现会在这段时间里继续对外宣称自己是主人。
        var stalledInner = new InMemoryStateRepository<LeaseState>();
        var stalledClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using var stalled = new ClusterLeaseKeeper(
            stalledInner, "node-3s", "host-j:10", TimeSpan.FromSeconds(1), stalledClock,
            renewEvery: TimeSpan.FromMilliseconds(500)); // 真实计时器 500ms 才 tick 一次，断言在此之前跑完
        await stalled.StartAsync().ConfigureAwait(false);
        SelfTestSuite.Check("[109] 到期前算持有", stalled.IsHeld);
        stalledClock.Advance(TimeSpan.FromSeconds(2)); // 跨过到期点，但没有任何 tick 发生
        SelfTestSuite.Check("[109] 到期后即使续租 tick 没跑，也不算持有（库里那份已经可以被人接手）",
            !stalled.IsHeld);

        // ── 7g) 「写生效了但响应丢了」不是被接手 ──
        var lostAckInner = new InMemoryStateRepository<LeaseState>();
        var lostAck = new ConflictOnceStore(lostAckInner);
        var lostAckClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using var survivor = new ClusterLeaseKeeper(
            lostAck, "node-3c", "host-k:11", TimeSpan.FromSeconds(2), lostAckClock,
            renewEvery: TimeSpan.FromSeconds(1));
        await survivor.StartAsync().ConfigureAwait(false);
        lostAck.Armed = 1;
        lostAckClock.Advance(TimeSpan.FromMilliseconds(1200));
        SelfTestSuite.Check("[109] 续租写生效但响应丢了，不判成被接手",
            await WaitUntilAsync(() => survivor.RenewFailures > 0, TimeSpan.FromSeconds(3)).ConfigureAwait(false)
            && survivor.IsHeld,
            $"（失败 {survivor.RenewFailures} 次，held={survivor.IsHeld}，原因 {survivor.LostReason}）");
        SelfTestSuite.Check("[109] 假冲突之后还能接着续租（读回了自己的记录）",
            await WaitUntilAsync(() => survivor.RenewAttempts > 2, TimeSpan.FromSeconds(3)).ConfigureAwait(false)
            && survivor.IsHeld);

        // ── 7h) 冲突之后连读回都失败：按本轮失败处理，不能把健康节点打成失去归属 ──
        var shakyInner = new InMemoryStateRepository<LeaseState>();
        var shaky = new ConflictOnceStore(shakyInner);
        var shakyClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using var shaker = new ClusterLeaseKeeper(
            shaky, "node-3d", "host-l:12", TimeSpan.FromSeconds(30), shakyClock,
            renewEvery: TimeSpan.FromSeconds(1));
        await shaker.StartAsync().ConfigureAwait(false);
        shaky.Armed = 1;
        Volatile.Write(ref shaky.BreakReadBack, 1);
        shakyClock.Advance(TimeSpan.FromMilliseconds(1200));
        SelfTestSuite.Check("[109] 冲突后读回也失败时，仍算持有（存储抖动不等于被接手）",
            await WaitUntilAsync(() => shaker.RenewFailures > 0, TimeSpan.FromSeconds(3)).ConfigureAwait(false)
            && shaker.IsHeld,
            $"（失败 {shaker.RenewFailures} 次，held={shaker.IsHeld}，原因 {shaker.LostReason}）");
        Volatile.Write(ref shaky.BreakReadBack, 0);

        // ── 7i) 读回挂住：靠读回自己的上界收场，不能把循环/停机拖住 ──
        var stuckInner = new InMemoryStateRepository<LeaseState>();
        var stuck = new ConflictOnceStore(stuckInner);
        var stuckClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using var stucker = new ClusterLeaseKeeper(
            stuck, "node-3e", "host-m:13", TimeSpan.FromSeconds(30), stuckClock,
            renewEvery: TimeSpan.FromMilliseconds(400));
        await stucker.StartAsync().ConfigureAwait(false);
        stuck.Armed = 1;
        Volatile.Write(ref stuck.HangRead, 1);
        stuckClock.Advance(TimeSpan.FromMilliseconds(500));
        SelfTestSuite.Check("[109] 读回挂住时上界把它收掉，仍算持有",
            await WaitUntilAsync(() => stucker.RenewFailures > 0, TimeSpan.FromSeconds(5)).ConfigureAwait(false)
            && stucker.IsHeld,
            $"（失败 {stucker.RenewFailures} 次，held={stucker.IsHeld}，原因 {stucker.LostReason}）");
        Volatile.Write(ref stuck.HangRead, 0);

        // ── 7b) 失去归属要能被外部听见：宿主靠它让进程退出，而不是继续回 503 ──
        // 用一个全新的 keeper：上面那个已经失去过归属了，拿它测「恰好一次」只会测到「早就发过了」。
        var notifyInner = new InMemoryStateRepository<LeaseState>();
        var notifying = new BreakingStore(notifyInner);
        var notifyClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using var witness = new ClusterLeaseKeeper(
            notifying, "node-3n", "host-g:7", TimeSpan.FromSeconds(1), notifyClock,
            renewEvery: TimeSpan.FromMilliseconds(80));
        var heard = new List<string>();
        witness.Lost += heard.Add;
        await witness.StartAsync().ConfigureAwait(false);
        SelfTestSuite.Check("[109] 还没失去归属时不会通知任何人", heard.Count == 0);
        notifying.Break = true;
        notifyClock.Advance(TimeSpan.FromSeconds(3));
        SelfTestSuite.Check("[109] 失去归属时通知订阅者（宿主据此走停机编排）",
            await WaitUntilAsync(() => heard.Count > 0, TimeSpan.FromSeconds(5)).ConfigureAwait(false));
        // 续租循环已经退出，不会再触发第二次：重复通知会让宿主重复请求停机（虽然它是幂等的）。
        await Task.Delay(200).ConfigureAwait(false);
        SelfTestSuite.Check("[109] 通知只发一次",
            heard.Count == 1 && heard[0].Contains("本进程不再有权服务", StringComparison.Ordinal),
            $"（收到 {heard.Count} 次：{string.Join(" | ", heard)}）");
        notifying.Break = false;
        SelfTestSuite.Check("[109] 失去归属的退出码不是 0，也不与排空超时重合",
            HostExitCodes.LeaseLost != HostExitCodes.Ok
            && HostExitCodes.LeaseLost != HostExitCodes.DrainTimeout);

        // ── 7c) 「到期才发现没赶上」是另一条分支，文案必须不同（运维看日志就知道是哪种） ──
        var lateInner = new InMemoryStateRepository<LeaseState>();
        var lateC = new BreakingStore(lateInner);
        var lateClock = new ManualClock(DateTimeOffset.UnixEpoch);
        await using var late = new ClusterLeaseKeeper(
            lateC, "node-3b", "host-f:6", TimeSpan.FromSeconds(1), lateClock,
            renewEvery: TimeSpan.FromMilliseconds(80));
        await late.StartAsync().ConfigureAwait(false);
        lateC.Break = true;
        lateClock.Advance(TimeSpan.FromSeconds(3)); // 一步跨过到期点：续租再也没机会成功
        SelfTestSuite.Check("[109] 一步跨过到期点时关闸，原因说的是「还没赶上」",
            await WaitUntilAsync(() => late.LostReason is not null, TimeSpan.FromSeconds(5)).ConfigureAwait(false)
            && late.LostReason is not null
            && late.LostReason.Contains("还没赶上", StringComparison.Ordinal),
            late.LostReason ?? "（null）");
        lateC.Break = false;

        // ── 7b) 探针口径：状态码与 body 必须是同一件事 ──
        SelfTestSuite.Check("[109] 摘流与失租对负载均衡是同一件事",
            HealthProbe.IsUnready(true, null)
            && HealthProbe.IsUnready(false, () => true)
            && !HealthProbe.IsUnready(false, () => false)
            && !HealthProbe.IsUnready(false, null));
        var unreadyBody = HealthProbe.Json(ServerCounters.Empty, 7000, false, null, unready: true);
        var readyBody = HealthProbe.Json(ServerCounters.Empty, 7000, false, null, unready: false);
        SelfTestSuite.Check("[109] 不健康时 body 不能还写着 ok:true（只看 body 的探针会当它是好的）",
            unreadyBody.Contains("\"ok\":false", StringComparison.Ordinal)
            && unreadyBody.Contains("\"ready\":false", StringComparison.Ordinal)
            && readyBody.Contains("\"ok\":true", StringComparison.Ordinal)
            && readyBody.Contains("\"ready\":true", StringComparison.Ordinal),
            $"（实际：{unreadyBody}）");

        // ── 8) 闸门本身：失去归属时 ServerHost 必须回 503，而不是照常执行 ──
        var guard = SelfTestSuite.OwnershipGuard;
        // 走当前这一轮用的传输：自测会在 tcp/ws/kcp 上各跑一遍，直接用 TCP 连 ws 端口只会读到天书。
        using var client = FrameClient.For(SelfTestSuite.BoundPort, clientTransport);
        try
        {
            await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.C2G_LoginRequest, 9100,
                SelfTestSuite.Cred("tom"))).ConfigureAwait(false);
            var loginFrame = await client.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 9100, "G2C_LoginResponse")
                .ConfigureAwait(false);
            var login = G2C_LoginResponse.Parser.ParseFrom(loginFrame.Payload.ToArray());
            SelfTestSuite.CheckEq("[109] 有归属时登录正常", login.Error, ErrorCode.Unspecified);

            guard.Lose("单测：租约被另一个进程接手");
            await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.GetProfileReq, 9101, new GetProfileReq()))
                .ConfigureAwait(false);
            // 等不到回包也是「闸门没生效」的一种表现：这里必须把超时降级成一条 FAIL，
            // 而不是让整个套件抛出去——那会让后面的断言一条都跑不到，失败信息也丢了原因。
            var rejectedFrame = await TryWaitAsync(
                client, f => f.RequestId == 9101, "被拒的 GetProfile 回包").ConfigureAwait(false);
            var rejected = rejectedFrame is null
                ? new ErrorPayload(-1, "没有回任何帧")
                : (rejectedFrame.Value.Flags & FrameFlags.Error) != 0
                    ? ErrorPayload.Decode(rejectedFrame.Value.Payload.Span)
                    : new ErrorPayload(-2, "回了正常应答（闸门没拦住）");
            SelfTestSuite.CheckEq("[109] 失去归属后请求被拒（503 = 这台机器现在不该服务任何人）",
                rejected.Code, ErrorCodes.Unavailable);
            SelfTestSuite.Check("[109] 回给客户端的话是固定的（不回显内部状态）",
                rejected.Message.Contains("请重连", StringComparison.Ordinal)
                && !rejected.Message.Contains("host-", StringComparison.Ordinal),
                $"（实际：{rejected.Message}）");

            guard.Regain();
            await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.GetProfileReq, 9102, new GetProfileReq()))
                .ConfigureAwait(false);
            var okFrame = await TryWaitAsync(
                client, f => f.MsgId == MsgIds.GetProfileRes && f.RequestId == 9102, "GetProfileRes")
                .ConfigureAwait(false);
            SelfTestSuite.Check("[109] 重获归属后请求恢复（闸门是开关，不是一次性熔断）",
                okFrame is not null && GetProfileRes.Parser.ParseFrom(okFrame.Value.Payload.ToArray()).Code == 0);
        }
        finally
        {
            guard.Regain();
        }
    }
}
