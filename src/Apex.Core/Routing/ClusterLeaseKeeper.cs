using System.Security.Cryptography;
using Apex.Actors;
using Apex.Persistence;
using Apex.Time;

namespace Apex.Routing;

/// <summary>
/// 一个节点名的租约记录。存在共享存储里，是「这个节点名当前由哪个进程顶着」的唯一权威。
///
/// 为什么是「节点名的租约」而不是「玩家的租约」：玩家的归属是算出来的（<see cref="PlayerRouter"/>），
/// 算出来的东西不需要租约，需要的是「算它的那个节点还在不在」。所以租约的粒度是节点名，
/// 一条记录管一个节点名下的全部玩家，写放大与玩家数无关。
/// </summary>
public sealed class LeaseState
{
    /// <summary>节点名，与 <see cref="PlayerRouter"/> 的环成员同名。</summary>
    public string NodeId { get; set; } = string.Empty;

    /// <summary>持有者标识：同一节点名被两个进程同时顶替时，靠它分辨谁是后来者。</summary>
    public string Holder { get; set; } = string.Empty;

    /// <summary>
    /// 持有者所在机器。用来回答「占着这个名字的是本机上上一代的我，还是另一台机器」。
    /// <para>
    /// 单独存一栏而不是从 <see cref="Holder"/> 里切字符串：切字符串等于把 holder 的格式当成契约，
    /// 而 holder 的格式是给人看的（<c>host:pid#随机尾巴</c>），随时会变；
    /// 更要紧的是同机重启后 PID 变了，比 <c>host:pid</c> 永远匹配不上「同一台机器」。
    /// </para>
    /// </summary>
    public string Machine { get; set; } = string.Empty;

    /// <summary>
    /// 任期号，每次易手 +1。<b>它只增不减，且只在别的 holder 接手时增长</b>——
    /// 有了它，「这次请求是在第几任手里处理的」才有答案，写入侧将来加 fencing 时用它。
    /// </summary>
    public long Term { get; set; }

    /// <summary>租约到期的墙钟时刻。过了这个点任何人都可以接手，这是分区恢复的唯一依据。</summary>
    public DateTimeOffset ExpiresAtUtc { get; set; }
}

/// <summary>
/// 节点名租约的持有者：定时续租，续不上就把自己判成「不再有权服务」。
///
/// 为什么用 <see cref="IStateRepository{TState}"/> 而不是另造一套：它的
/// <c>SaveAsync(key, state, expectedVersion)</c> 已经是「版本没被别人改过才写成功」的 CAS，
/// 租约需要的正是这个语义。另造一套存储接口的代价是又一个只在生产才生效的实现，
/// 而这里能直接复用 Mongo/内存两种已有实现，连测试都不用换。
///
/// 为什么续租失败要失败关闭而不是重试到成功：租约过期的含义是「别人现在可以接手了」。
/// 一个还在重试的旧持有者会与新持有者同时写同一批玩家状态——那正是租约要防的事。
/// 所以只要「当前时刻」越过自己最后一次成功的到期时间，就立刻停止服务，等重启重新竞争。
/// </summary>
public sealed class ClusterLeaseKeeper : IOwnershipGuard, IAsyncDisposable
{
    /// <summary>租约键：<c>lease:&lt;节点名&gt;</c>。与玩家状态同库不同集合前缀。</summary>
    public static StateKey KeyOf(string nodeId) => StateKey.Of(new ActorId("lease", nodeId));

    private readonly IStateRepository<LeaseState> _store;
    private readonly string _nodeId;
    private readonly string _holder;
    private readonly string _machine;
    private readonly TimeSpan _ttl;
    private readonly TimeSpan _renewEvery;
    private readonly IClock _clock;
    private readonly Action<string>? _log;

    private long _version;
    private long _term;
    private long _expiresAtTicks;
    private string? _lostReason;
    private bool _held;
    private bool _adopted;

    private const string ReleasedReason = "已释放";

    /// <summary>同一台机器上「上一个进程还占着」时等几个续租周期再放弃。</summary>
    private const int StartRetries = 3;

    /// <summary>「记录看起来过期了」之后最多再观察几轮，超过就判成时钟或活锁。</summary>
    private const int TakeoverProbes = 2;

    /// <summary>
    /// Start/Stop 的互斥。重复 Start 会叠出两个续租循环（各自拿同一个版本号 CAS，互相把对方打成冲突）；
    /// Stop 与 DisposeAsync 并发时也会重复释放。
    /// </summary>
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CancellationTokenSource? _loopCts;
    private Task? _loop;

    /// <param name="holder">持有者标识，建议 <c>进程名@主机名:pid</c>。同一节点名被顶替时靠它分辨。</param>
    /// <param name="ttl">租约时长。续租间隔取它的三分之一，所以容忍连续两次续租失败。</param>
    /// <param name="machineName">机器标识，只用来区分「本机上一代」与「另一台机器」。不传就从 <paramref name="holder"/> 的冒号前缀推断。</param>
    public ClusterLeaseKeeper(
        IStateRepository<LeaseState> store,
        string nodeId,
        string holder,
        TimeSpan ttl,
        IClock clock,
        Action<string>? log = null,
        TimeSpan? renewEvery = null,
        string? machineName = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(holder);
        ArgumentNullException.ThrowIfNull(clock);
        if (ttl < TimeSpan.FromSeconds(1))
            throw new ArgumentOutOfRangeException(nameof(ttl), ttl, "租约时长至少 1 秒：再短就会把网络抖动当成节点死亡");
        var every = renewEvery ?? TimeSpan.FromTicks(ttl.Ticks / 3);
        if (every <= TimeSpan.Zero || every >= ttl)
            throw new ArgumentOutOfRangeException(nameof(renewEvery), every, "续租间隔必须大于 0 且小于租约时长");

        _store = store;
        _nodeId = nodeId;
        // 持有者身份必须**全局唯一**，而不只是可读：两个进程同一毫秒启动、同一台机器、PID 还正好重复时，
        // 相同的 holder 字符串会让两边都把对方的记录认成「这是我自己的」，于是双双认为租约归自己。
        // 机器与 PID 保留在前面是为了人能看懂，随机尾巴保证唯一。
        _holder = $"{holder}#{NewInstanceSuffix()}";
        _machine = string.IsNullOrWhiteSpace(machineName) ? MachineOf(holder) : machineName;
        _ttl = ttl;
        _renewEvery = every;
        _clock = clock;
        _log = log;
    }

    public string NodeId => _nodeId;

    public string Holder => _holder;

    private static string NewInstanceSuffix()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    /// <summary>从 <c>host:pid</c> 形状的 holder 里取机器名（取不到就用整串）。</summary>
    private static string MachineOf(string holder)
    {
        var colon = holder.LastIndexOf(':');
        return colon > 0 ? holder[..colon] : holder;
    }

    /// <summary>这条记录是不是「本机上的某个进程」持有的（用来区分「自己重启过」与「别的机器顶着」）。</summary>
    public bool IsSameMachine(LeaseState state)
        => !string.IsNullOrEmpty(state.Machine) && string.Equals(state.Machine, _machine, StringComparison.Ordinal);

    /// <summary>当前任期号。易手时 +1，是「第几任持有者」的唯一标识。</summary>
    public long Term => Interlocked.Read(ref _term);

    /// <summary>显式实现：接口上的是 <c>long?</c>（没有租约 = 不设围栏），实现类上是非空的 <c>long</c>。</summary>
    long? IOwnershipGuard.Term => Term;

    /// <summary>
    /// 把任期抬到至少 <paramref name="atLeast"/>（只在确实持有租约时）。写库走 CAS，冲突重试。
    /// <para>
    /// 用在「状态上的任期比手里的租约还新」这一种情形：库里的租约记录被清掉之后，
    /// 重新拿到的任期会从 1 开始，而状态上的任期可能已经是 12。这时拒绝服务不是正确反应
    /// （数据没坏、租约也没被别人拿走），正确的反应是<b>抬到 13</b> 并继续——
    /// 否则节点会陷入「写不进去 → 退出 → 重新拉起 → 又从 1 开始」的崩溃循环。
    /// </para>
    /// </summary>
    public async Task<bool> RaiseTermAsync(long atLeast, CancellationToken ct)
    {
        if (!IsHeld) return false;
        var key = KeyOf(_nodeId);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var current = await _store.LoadAsync(key, ct).ConfigureAwait(false);
            if (current is null) return false;                       // 记录没了：这不是「抬任期」能修的，交给上层
            var record = current.Value.State;
            if (!string.Equals(record.Holder, _holder, StringComparison.Ordinal)) return false;
            if (record.Term >= atLeast)
            {
                // 已经够了：只是本进程手里那份旧了，对齐即可，不必写库。
                Adopt(record.Term, current.Value.Version, record.ExpiresAtUtc);
                return true;
            }

            var next = new LeaseState
            {
                NodeId = record.NodeId,
                Holder = record.Holder,
                Machine = record.Machine,
                Term = atLeast,
                ExpiresAtUtc = _clock.UtcNow + _ttl,
            };
            try
            {
                var version = await _store.SaveAsync(key, next, current.Value.Version, null, ct).ConfigureAwait(false);
                Adopt(atLeast, version, next.ExpiresAtUtc);
                SafeLog($"[lease] 任期抬到 {atLeast}（库里的状态记着更高的任期，租约记录却只能给到 {record.Term}——" +
                        "多半是租约记录被清过或恢复到旧快照）");
                return true;
            }
            catch (StateConflictException)
            {
                // 别人刚改过这条记录：重读再看一次，不猜。
            }
        }

        return false;
    }

    /// <summary>最后一次续租成功的到期时刻，运维用它判断「还剩多久就会被别人接手」。</summary>
    public DateTimeOffset ExpiresAtUtc =>
        new(Interlocked.Read(ref _expiresAtTicks), TimeSpan.Zero);

    /// <summary>
    /// 现在能不能服务自己名下的玩家。
    /// <para>
    /// 这是「已经拿到并且还握着」，不是「没被夺走过」：从构造到 <see cref="StartAsync"/> 成功之间必须是
    /// false，否则一个压根没去抢租约的进程也会对外声称自己是主人——那正是这道闸门要防的第一种情形。
    /// </para>
    /// </summary>
    /// <remarks>
    /// 除了「拿到过且没被夺走」，还必须「还没到期」。只看 <c>_held</c> 时，
    /// 到期这件事只有下一个续租 tick 才会被发现；线程池饥饿或一次长 GC 就能让 tick 迟到，
    /// 而库里那份租约到点即失效、别人接手以后照样生效——那段时间里本进程会一直宣称自己是主人。
    /// 这个判断在请求热路径上，只多一次比较。
    /// </remarks>
    public bool IsHeld => Volatile.Read(ref _held) && _clock.UtcNow < ExpiresAtUtc;

    public string? LostReason => Volatile.Read(ref _lostReason);

    /// <summary>日志 sink 抛异常的次数（只说明观测管道有问题，与租约状态无关）。</summary>
    public long LogFailures => Interlocked.Read(ref _logFailures);

    /// <summary>续租尝试次数与失败次数，作为单调指标暴露给探针。</summary>
    public long RenewAttempts => Interlocked.Read(ref _renewAttempts);

    public long RenewFailures => Interlocked.Read(ref _renewFailures);

    /// <summary>
    /// 释放租约时写库失败的次数。非零意味着「每次停机都没能把租约提前作废」，
    /// 别人只能等 TTL——这不算故障，但必须看得见，否则「释放总是失败」只会留下几行转瞬即逝的日志。
    /// </summary>
    public long ReleaseFailures => Interlocked.Read(ref _releaseFailures);

    private long _renewAttempts;
    private long _logFailures;
    private long _renewFailures;
    private long _releaseFailures;

    /// <summary>
    /// 拿到租约并开始续租。拿不到就抛——两个进程顶同一个节点名时必须当场停一个，
    /// 让它带着人话退出，而不是两边都觉得自己是主人然后互相覆盖状态。
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            // 重复 Start 会叠出两个续租循环：两个循环拿同一个版本号 CAS，会把对方打成「被接手」。
            if (_loop is not null) await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
            await StartCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        await AcquireAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _held, true);
        Volatile.Write(ref _lostReason, null);
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = RenewLoopAsync(_loopCts.Token);
        ObserveLoop(_loop);
        _log?.Invoke($"[lease] 拿到节点「{_nodeId}」的租约（term={Term}，到期 {ExpiresAtUtc:HH:mm:ss}，持有者 {_holder}）");
    }

    /// <summary>
    /// 续租循环是这个类里 <see cref="IsHeld"/> 唯一的事实来源，所以它不能「静默 faulted」：
    /// 循环体里只接住了存储失败，逃得出来的还有日志 sink（输出管道关闭时 <c>Console.WriteLine</c> 会抛
    /// <see cref="IOException"/>）与订阅者回调。任务一旦 faulted 而没人观测，续租就停了而闸门还开着。
    /// 这里做最后一道兜底：任何逃出来的异常都关闸。
    /// </summary>
    private void ObserveLoop(Task loop)
        => _ = loop.ContinueWith(
            finished =>
            {
                if (!finished.IsFaulted) return;
                var ex = finished.Exception?.GetBaseException();
                try { Lose($"节点「{_nodeId}」的续租循环异常退出：{ex?.Message}，本进程不再有权服务它的玩家"); }
                catch (Exception inner) { Interlocked.Increment(ref _renewFailures); _ = inner; }
            },
            CancellationToken.None,
            // 不要 ExecuteSynchronously：这个 continuation 会调 Lose → 宿主 RequestShutdown →
            // 停机链路，而它可能正跑在续租线程上。让它在默认调度器上跑，把停机链路移出那条栈。
            TaskContinuationOptions.None,
            TaskScheduler.Default);

    /// <summary>释放租约（把到期时间推到过去），让别的进程立刻能接手，不必等 TTL。</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        // 先关闸再等循环：停机期间不该有一瞬间仍然对外声称「我还握着租约」。
        // 已经失去归属时不要把原因覆盖成「已释放」——那会让日志里「被抢」这件事消失。
        if (Volatile.Read(ref _held)) Volatile.Write(ref _held, false);
        if (_loopCts is not null)
        {
            await _loopCts.CancelAsync().ConfigureAwait(false);
            // 等循环退出时不传调用方的 ct：停机本来就该等它收尾，何况释放靠的是下面的写库。
            if (_loop is not null)
            {
                try
                {
                    await _loop.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 正常停机就是这样结束的
                }
                catch (Exception ex)
                {
                    // 循环已经 faulted 且被 ObserveLoop 关过闸：这里再抛一次只会让停机也失败。
                    SafeLog($"[lease] 续租循环带着异常结束：{ex.Message}");
                }
            }
        }
        if (Volatile.Read(ref _lostReason) == ReleasedReason) return;
        // 从没抢到过（被拒启动的进程走到这里）：手里没有版本号，写下去只会是一条覆盖别人的瞎写，
        // 而且会打出一句「已被别人接手」——它从没持有过，那句话只会让读日志的人去追一个不存在的接管。
        if (!Volatile.Read(ref _adopted)) return;
        try
        {
            // 释放不重试也不重抢：目的是「别让它继续有效」，别人已经接手时写失败反而正合意。
            await _store.SaveAsync(KeyOf(_nodeId), new LeaseState
            {
                NodeId = _nodeId,
                Holder = _holder,
                Machine = _machine,
                Term = Term,
                ExpiresAtUtc = _clock.UtcNow - TimeSpan.FromSeconds(1),
            }, _version, ct).ConfigureAwait(false);
            Volatile.Write(ref _held, false);
            Volatile.Write(ref _lostReason, ReleasedReason);
            SafeLog($"[lease] 已释放节点「{_nodeId}」的租约（term={Term}），别的进程可以立刻接手");
        }
        catch (StateConflictException)
        {
            SafeLog($"[lease] 释放时发现节点「{_nodeId}」已被别人接手，跳过释放");
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _releaseFailures);
            // 释放失败只能靠 TTL 兜底，记一笔就够，不该让停机流程因此失败。
            // 连 OperationCanceledException 也接：它在这里的代表是「存储层这一次调用超时」，
            // 而停机路径上抛异常的含义是「数据库连不上时进程关不掉」——正是最需要它退出的那一刻。
            SafeLog($"[lease] 释放失败（第 {ReleaseFailures} 次，将等租约自然到期）：{ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _loopCts?.Dispose();
        _lifecycle.Dispose();
    }

    private async Task AcquireAsync(CancellationToken ct)
    {
        var probes = 0;
        for (var attempt = 1; ; attempt++)
        {
            var key = KeyOf(_nodeId);
            var env = await _store.LoadAsync(key, ct).ConfigureAwait(false);
            var now = _clock.UtcNow;
            if (env is null)
            {
                var fresh = new LeaseState
                {
                    NodeId = _nodeId, Holder = _holder, Machine = _machine, Term = 1, ExpiresAtUtc = now + _ttl,
                };
                try
                {
                    var v = await _store.SaveAsync(key, fresh, 0, ct).ConfigureAwait(false);
                    Adopt(fresh.Term, v, fresh.ExpiresAtUtc);
                    return;
                }
                catch (StateConflictException ex)
                {
                    if (attempt < StartRetries) continue; // 同时有人建，回到循环顶部按已有记录判断
                    throw Exhausted(ex);
                }
            }

            var entry = env.GetValueOrDefault();
            var current = entry.State;
            var mine = string.Equals(current.Holder, _holder, StringComparison.Ordinal);
            if (mine)
            {
                // 同一个进程重启：延续任期，不制造一次假的「易手」
                var renewed = new LeaseState
                {
                    NodeId = _nodeId, Holder = _holder, Machine = _machine, Term = current.Term, ExpiresAtUtc = now + _ttl,
                };
                try
                {
                    var v = await _store.SaveAsync(key, renewed, entry.Version, ct).ConfigureAwait(false);
                    Adopt(renewed.Term, v, renewed.ExpiresAtUtc);
                    return;
                }
                catch (StateConflictException ex)
                {
                    if (attempt < StartRetries) continue;
                    throw Exhausted(ex);
                }
            }

            // 时钟 sanity：租约存的是绝对时刻，两台机器的钟差超过一个 TTL 就互相都听不懂对方——
            // 一边永远抢不到、一边永远接不了手，而两边日志都只说「别人占着」。这种时候要报时钟，
            // 不是报「有别的进程」（那是另一回事，会把运维引到错的方向）。
            if (current.ExpiresAtUtc - now > _ttl + _renewEvery)
                throw new InvalidOperationException(
                    $"节点「{_nodeId}」的租约到期时间 {current.ExpiresAtUtc:O} 比本机现在 {now:O} 晚了 "
                    + $"{(current.ExpiresAtUtc - now).TotalSeconds:F0} 秒，超过「一个租约时长 + 一个续租间隔」。"
                    + "两台机器的时钟差太大，续租与接手都会互相听不懂——先校准时钟（NTP），再启动。");

            if (current.ExpiresAtUtc > now)
            {
                var remaining = current.ExpiresAtUtc - now;
                // 同一台机器上的上一个进程（崩溃重启的常见形状）：它大概已经死了，但「大概」不能当判据。
                // 正确的做法是等它过期，而不是立刻抢——立刻抢就会在它其实还活着时制造双写。
                if (IsSameMachine(current) && attempt <= SameMachineRetries)
                {
                    _log?.Invoke(
                        $"[lease] 节点「{_nodeId}」的租约还在 {current.Holder} 手里（{remaining.TotalSeconds:F0}s 后到期），"
                        + $"是本机上一个进程；等它过期再接手（第 {attempt}/{SameMachineRetries} 次）");
                    await Task.Delay(_renewEvery, ct).ConfigureAwait(false);
                    continue;
                }

                throw new InvalidOperationException(
                    $"节点「{_nodeId}」的租约还在 {current.Holder} 手里（term={current.Term}，{remaining.TotalSeconds:F0}s 后到期）。"
                    + "同一个节点名同时起两个进程，它们会分别往同一批玩家状态写——这是租约存在的唯一理由，所以这里直接拒绝启动。"
                    + (IsSameMachine(current)
                        ? "它在本机上：刚崩过的话重跑同一条命令即可（它会在到期后自动接手）；"
                          + "确实还有一个进程在跑就用 ps 确认，再决定等它退出，还是换个节点名。"
                        : "它在别的机器上：要么等它过期，要么把 proto/topology.json 里这个节点名的归属改掉并重新编译"
                          + "（--node 是跨服 mesh 名，改它对租约没有影响）。"));
            }

            // 「看起来过期了」不等于「真的过期了」：本机的钟比它快一个 TTL，活人的租约也会看起来过期，
            // 这时接手就是双写。活着的持有者一定会在这一个续租间隔里把记录改掉，所以先等一个间隔
            // 再读一次版本：变了就说明它还活着（或者我们的钟快了），不接手。
            // 这个等待只在真正要走接手这条路时付费；探测有上界，否则钟快的那台会在这里永远等下去。
            if (probes < TakeoverProbes)
            {
                probes++;
                await Task.Delay(_renewEvery, ct).ConfigureAwait(false);
                var confirm = await _store.LoadAsync(key, ct).ConfigureAwait(false);
                if (confirm is null || confirm.Value.Version != entry.Version)
                {
                    _log?.Invoke(
                        $"[lease] 节点「{_nodeId}」的租约记录在等这一个续租间隔里被改过（term={current.Term}）："
                        + "持有者还活着，或本机时钟偏快——不接手");
                    continue;
                }
            }
            else
            {
                throw new InvalidOperationException(
                    $"节点「{_nodeId}」的租约看起来已过期（{current.ExpiresAtUtc:O}），"
                    + $"但连着 {TakeoverProbes} 次都在一个续租间隔里被改过：持有者还活着，或本机的钟比它快。"
                    + "先校准时钟（NTP）；确认那个进程真的死了再启动。");
            }

            // 前任确实过期：接手，任期 +1。这一步的 CAS 保证同一时刻只有一个进程能接上。
            var taken = new LeaseState
            {
                NodeId = _nodeId, Holder = _holder, Machine = _machine, Term = current.Term + 1, ExpiresAtUtc = now + _ttl,
            };
            try
            {
                var v = await _store.SaveAsync(key, taken, entry.Version, ct).ConfigureAwait(false);
                Adopt(taken.Term, v, taken.ExpiresAtUtc);
                _log?.Invoke(
                    $"[lease] 接手节点「{_nodeId}」：前任 {current.Holder} 的租约在 {current.ExpiresAtUtc:HH:mm:ss} 到期，任期 {current.Term} → {taken.Term}");
                return;
            }
            catch (StateConflictException ex)
            {
                if (attempt < StartRetries) continue; // 有别人先接了，重来一轮看新情况
                throw Exhausted(ex);
            }
        }
    }

    /// <summary>同一台机器上等前任到期最多等几轮：一个完整 TTL 的轮数再加两次余量。</summary>
    private int SameMachineRetries
        => (int)Math.Ceiling(_ttl.TotalMilliseconds / Math.Max(1, _renewEvery.TotalMilliseconds)) + 2;

    /// <summary>连续版本冲突耗尽后的出口：说明库里有人在同时抢同一个节点名。</summary>
    private InvalidOperationException Exhausted(StateConflictException inner)
        => new(
            $"抢节点「{_nodeId}」的租约连续 {StartRetries} 次版本冲突：库里有人在同时抢，或存储一直在超时重试。"
            + "先确认同一节点名只有一个进程在启动，再重试。", inner);

    private void Adopt(long term, long version, DateTimeOffset expiresAtUtc)
    {
        Interlocked.Exchange(ref _term, term);
        Interlocked.Exchange(ref _version, version);
        Interlocked.Exchange(ref _expiresAtTicks, expiresAtUtc.UtcTicks);
        Volatile.Write(ref _adopted, true);
    }

    private async Task RenewLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_renewEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                // 这里读裸标志而不是 IsHeld：IsHeld 还看时钟，用它当「循环该不该继续」的条件，
                // 到期那一刻循环会静默 return，连「为什么停」都留不下来。到期由下面 remaining<=0 那条处理。
                if (!Volatile.Read(ref _held)) return;
                Interlocked.Increment(ref _renewAttempts);
                try
                {
                    var now = _clock.UtcNow;
                    // 「到期必关闸」得是个真上界：存储单次调用自己带超时（Mongo 默认 5s），
                    // 若它比剩余时间还长，续租会在租约已经过期之后才返回，这一轮就算「成功」也毫无意义。
                    // 所以这次写库用一个以到期时刻为上限的令牌，超了就当失败处理。
                    var remaining = ExpiresAtUtc - now;
                    if (remaining <= TimeSpan.Zero)
                    {
                        Interlocked.Increment(ref _renewFailures);
                        Lose($"节点「{_nodeId}」的租约在 {ExpiresAtUtc:O} 到期，续租还没赶上，本进程不再有权服务它的玩家");
                        return;
                    }

                    using var expiry = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    expiry.CancelAfter(remaining);
                    var next = new LeaseState
                    {
                        NodeId = _nodeId, Holder = _holder, Machine = _machine, Term = Term, ExpiresAtUtc = now + _ttl,
                    };
                    var v = await _store.SaveAsync(KeyOf(_nodeId), next, Interlocked.Read(ref _version), expiry.Token)
                        .ConfigureAwait(false);
                    Adopt(next.Term, v, next.ExpiresAtUtc);
                }
                catch (StateConflictException)
                {
                    Interlocked.Increment(ref _renewFailures);
                    // 「版本冲突」不等于「被接手」：写生效了但响应超时，本地没有 Adopt，
                    // 库里那份其实还写着我们自己的 holder（holder 带随机尾巴，判等是精确的）。
                    // 这种情形直接退出 3，等于让一个健康节点自己下线、还让编排以为发生了劫持。
                    // 读回这次探测自己要有保护：它就落在 catch 块里，抛出去不会回流到兄弟 catch，
                    // 而是直接离开循环 —— 一次网络抖动就能把健康节点打成「失去归属」并让宿主 exit 3，
                    // 正好违反「存储抖动与被抢不是一回事」这条契约。
                    // 令牌名义上也用独立的一个：停机令牌会把读回打断成「取消」，把原因污染成「被取消」；
                    // 但它必须有上界，否则卡住的存储会让停机无限等下去。
                    StateEnvelope<LeaseState>? current;
                    try
                    {
                        using var probe = new CancellationTokenSource(_renewEvery);
                        current = await _store.LoadAsync(KeyOf(_nodeId), probe.Token).ConfigureAwait(false);
                    }
                    catch (Exception probeEx)
                    {
                        SafeLog($"[lease] 节点「{_nodeId}」续租冲突后读回失败，按本轮失败处理（下个周期再试）：{probeEx.Message}");
                        continue;
                    }

                    if (current is null)
                    {
                        // 记录被清空/集合被重建，与「被另一个进程接手」是两种事实，排查方向正好相反。
                        Lose($"节点「{_nodeId}」的租约记录已不存在（被清理或集合被重建），本进程不再有权服务它的玩家");
                        return;
                    }

                    if (string.Equals(current.Value.State.Holder, _holder, StringComparison.Ordinal))
                    {
                        Adopt(current.Value.State.Term, current.Value.Version, current.Value.State.ExpiresAtUtc);
                        SafeLog($"[lease] 节点「{_nodeId}」的续租响应超时但写已生效，读回后继续（term={Term}）");
                        continue;
                    }

                    // 真被接手：任期已经过去，此刻起不能再服务任何人。
                    Lose($"节点「{_nodeId}」的租约被另一个进程接手（term={Term}），本进程不再有权服务它的玩家");
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // 只有这一种取消是「我们自己要停了」。其余取消（存储层的单次调用超时）
                    // 必须走下面的失败路径——把它当成停机，续租循环会静默退出而 IsHeld 还是 true。
                    // 但「我们真的要停了」的前提是 StopAsync 已经先关闸。若调用方把宿主的令牌
                    // （SIGTERM 哨兵之类）直接传给了 StartAsync，就没人关过闸——那样静默 return
                    // 等于「续租停了而 IsHeld 还是 true」，正是这个类存在的理由所要防的双写。
                    if (Volatile.Read(ref _held))
                        Lose($"节点「{_nodeId}」的续租循环被取消（StartAsync 传入的令牌触发），本进程不再有权服务它的玩家");
                    return;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _renewFailures);
                    // 续租失败的判据只有一个：自己的到期时间过没过。没过就还能撑着等下个 tick，
                    // 过了就必须停——再撑下去就是与新持有者同时写同一批状态。
                    if (_clock.UtcNow >= ExpiresAtUtc)
                    {
                        Lose($"节点「{_nodeId}」的租约在 {ExpiresAtUtc:O} 到期且续租一直失败（{ex.Message}），本进程不再有权服务它的玩家");
                        return;
                    }

                    SafeLog(
                        $"[lease] 续租失败（第 {RenewFailures} 次，还剩 {(ExpiresAtUtc - _clock.UtcNow).TotalSeconds:F1}s 到期）：{ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 来自 WaitForNextTickAsync。StopAsync/Dispose 会先关闸再取消，所以这时 IsHeld 已经是 false；
            // 若还开着，那是调用方把宿主的令牌（SIGTERM 哨兵之类）直接传给了 StartAsync——
            // 谁都没关过闸，静默退出就等于「续租停了而 IsHeld 还是 true」。这跟内层那条是同一个坑的第二个入口。
            if (Volatile.Read(ref _held))
                Lose($"节点「{_nodeId}」的续租循环被取消（StartAsync 传入的令牌触发），本进程不再有权服务它的玩家");
        }
    }

    /// <summary>
    /// 失去归属时触发一次（<c>term</c> 已经过去，这个进程不再有权服务任何玩家）。
    /// 订阅方最该做的事是「让进程退出」而不是「继续回 503」：一个只会回 503 的进程
    /// 既不该继续占着端口，也不该等人来重启。参数是给人看的原因。
    /// </summary>
    public event Action<string>? Lost;

    /// <summary>
    /// 打一行日志，但绝不让它成为新的失败源。生产里 sink 就是 <c>Console.WriteLine</c>：
    /// 观测管道坏掉不等于失去归属——它只说明「日志没人看得到」，而按「被接管」退出会让一个健康节点
    /// 从轮转里消失，把一次 stdout 故障升级成一次故障腾挪。代价是：日志断了就只剩探针计数，
    /// 所以 <see cref="LogFailures"/> 必须出现在 /debug/config 里（它在）。
    /// stdout 被重定向到一个已经关掉的管道时会抛 <see cref="IOException"/>，而这里每一处
    /// 都落在「正在关闸 / 正在停机 / 正在释放」的路径上，抛出去的结果是进程以 CLR 默认码终止，
    /// 想让人看见的那句话反而永远打不出来。
    /// </summary>
    private void SafeLog(string message)
    {
        try
        {
            _log?.Invoke(message);
        }
        catch (Exception)
        {
            // 单独记一笔：RenewFailures 是「续租失败」这个事实的探针指标，
            // 把「日志管道坏了」也记进去，一个续租全成功的节点会让它一直涨（而且测试用它当信号）。
            Interlocked.Increment(ref _logFailures);
        }
    }

    private void Lose(string reason)
    {
        Volatile.Write(ref _held, false);
        Volatile.Write(ref _lostReason, reason);
        // 关闸这件事不能因为「日志写不出去」而失败：Lose 是失败路径本身，
        // 在生产里 log 就是 Console.WriteLine，输出管道关闭时会抛 IOException。
        SafeLog($"[lease] 失去归属：{reason}");
        // 逐个订阅者调用：一个订阅者抛异常不该让其余的收不到通知（与 CrossServerNode 的
        // ConnectionClosed 同一条教训）。这里也不再向外抛——续租循环已经处在该关闸的路径上了。
        var handlers = Lost;
        if (handlers is null) return;
        foreach (var one in handlers.GetInvocationList())
        {
            try
            {
                ((Action<string>)one)(reason);
            }
            catch (Exception ex)
            {
                SafeLog($"[lease] 失去归属的通知订阅者抛了异常：{ex.Message}");
            }
        }
    }
}
