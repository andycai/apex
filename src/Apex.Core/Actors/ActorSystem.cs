using System.Collections.Concurrent;
using Apex.Diagnostics;
using Apex.Time;

namespace Apex.Actors;

/// <summary>按 ActorId 持有唯一实例，直到停止和最终落库成功后才释放所有权。</summary>
public sealed class ActorSystem : IAsyncDisposable
{
    private sealed class Slot
    {
        public readonly Lazy<IActor> Actor;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
        /// <summary>已上报过的那次「卡住」的起始时间戳：同一段卡死只报一次，否则每轮扫描都刷一条。</summary>
        public long ReportedSince;
        public Slot(Func<IActor> factory) { Actor = new Lazy<IActor>(factory); }
    }

    private readonly Func<ActorId, IClock, IActor> _factory;
    private readonly Func<long?>? _fence;

    /// <summary>
    /// <see cref="StopAllAsync"/> 不带参数时整轮停机的时限；null = 不限（容器单独使用时的旧语义）。
    /// 宿主把排空时限传进来：最终落库与排空是同一个「停机要多久」的预算。
    /// </summary>
    private readonly TimeSpan? _stopTimeout;

    /// <summary>
    /// 停机时同时在停的实例上限。串行停的话，一个卡住的实例会挡住排在它后面的全部落库；
    /// 不设上限的话，几千个实例同时落库会把连接池一次挤满（Plan 02 基准里见过 12748 条池溢出）。
    /// </summary>
    private const int StopParallelism = 32;
    private readonly ConcurrentDictionary<ActorId, Slot> _actors = new();
    private readonly TimeSpan _idleTimeout;
    private readonly int _maxActors;
    private readonly IClock _clock;
    private readonly Task _sweeper;
    private readonly Task _watchdog;
    private readonly TimeSpan _stuckThreshold;
    private long _stuckDetections;
    private readonly CancellationTokenSource _stopCts = new();
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private readonly object _admission = new();
    private bool _stopping;
    private bool _disposed;
    private bool _disposeComplete;

    public event Action<ActorId, Exception>? ActorError;

    /// <summary>
    /// 汇总每个 Actor 的落库失败。
    /// <para>
    /// 以前只有 <see cref="Actor.PersistError"/>，而容器从不订阅：业务方不显式接上就什么也看不到。
    /// 实测过一次 12,748 条 <c>MongoWaitQueueFullException</c> 被完全吞掉，日志里一个字都没有，
    /// 唯一的外部症状是「写放大数字忽然变得特别好看」——数据正在丢，指标却最漂亮。
    /// </para>
    /// </summary>
    public event Action<ActorId, Exception>? PersistError;

    /// <summary>落库失败累计次数。与 <see cref="PersistError"/> 两条出口，方便运维取指标而不订阅。</summary>
    public long PersistFailures => Interlocked.Read(ref _persistFailures);

    /// <summary>最近一次落库失败，没有失败时为 null。</summary>
    public Exception? LastPersistError => Volatile.Read(ref _lastPersistError);

    public int Count => _actors.Count;

    /// <summary>
    /// 快照当前所有 Actor，按「正在跑多久」降序、其次邮箱深度降序，取前 <paramref name="limit"/> 个。
    /// <para>
    /// 排序的用意是让 <see cref="int.MaxValue"/> 这种 limit 也有意义：出事的那个 Actor
    /// 一定在最前面。按 Id 排的话，2000 个 Actor 里今天卡住的那一个要翻页才能看到。
    /// </para>
    /// <para>
    /// 只读、不激活：<see cref="Slot.Actor"/> 是 <see cref="Lazy{T}"/>，这里刻意用
    /// <c>IsValueCreated</c> 判断——为了一次诊断把 2000 个 Actor 全实例化（各自去加载一份状态）
    /// 是「观测行为把系统压垮」的经典形态。
    /// </para>
    /// </summary>
    public IReadOnlyList<ActorSnapshot> Describe(int limit = 200)
    {
        var rows = new List<ActorSnapshot>(Math.Min(_actors.Count, 256));
        foreach (var pair in _actors)
        {
            Slot slot = pair.Value;
            // 没实例化的槽没有邮箱也没有在途消息，只报「有人在等它」这一个事实。
            if (!slot.Actor.IsValueCreated)
            {
                rows.Add(new ActorSnapshot(pair.Key, Volatile.Read(ref slot.Users), -1, -1, 0, null, null, null));
                continue;
            }

            IActor actor = slot.Actor.Value;
            long since = actor.InFlightSince;
            // ElapsedMs 返回 double（两个时间戳之差 ÷ 频率）；毫秒级诊断不需要小数，截断即可。
            long inFlightMs = since == 0 ? 0 : (long)MonotonicTimer.ElapsedMs(since, MonotonicTimer.GetTimestamp());
            rows.Add(new ActorSnapshot(
                pair.Key,
                Volatile.Read(ref slot.Users),
                actor.MailboxDepth,
                // 只有真序列化的实现才会在这里付一次分配；InMemory 读的是已有字节。
                actor.StateBytes,
                inFlightMs,
                actor.InFlightMessage,
                actor.ActivationError?.Message,
                actor.CommitError?.Message));
        }

        rows.Sort(static (a, b) =>
        {
            int byFlight = b.InFlightMs.CompareTo(a.InFlightMs);
            return byFlight != 0 ? byFlight : b.MailboxDepth.CompareTo(a.MailboxDepth);
        });
        if (rows.Count > limit) rows.RemoveRange(limit, rows.Count - limit);
        return rows;
    }

    /// <summary>
    /// 卡死点名：Actor、正在处理的消息类型、已经住了多少毫秒。
    /// <para>
    /// 为什么需要它：业务 handler 里一次同步等待、一次慢查询、一个死循环，
    /// 表现都是「这个玩家的请求不回了」，而进程还活着、CPU 也许只有 5%。
    /// 没有看门狗时唯一的现场是玩家投诉；有它时是日志里一行带 ActorId 与消息类型的告警。
    /// </para>
    /// </summary>
    public event Action<ActorId, string, long>? ActorStuck;

    /// <summary>被看门狗点名的次数（累计）。正常恒为 0。</summary>
    public long StuckDetections => Interlocked.Read(ref _stuckDetections);

    /// <summary>超过多久算卡住（默认 30s）。</summary>
    public TimeSpan StuckThreshold => _stuckThreshold;

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        // 扫描间隔取阈值的一半，最短 200ms：太密只是空转，太疏则「卡 30s」要 45s 才被发现。
        var interval = TimeSpan.FromTicks(Math.Max(
            TimeSpan.FromMilliseconds(200).Ticks, _stuckThreshold.Ticks / 2));
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                foreach (var kv in _actors)
                {
                    var slot = kv.Value;
                    if (!slot.Actor.IsValueCreated) continue;
                    long since = slot.Actor.Value.InFlightSince;
                    if (since == 0)
                    {
                        Volatile.Write(ref slot.ReportedSince, 0);
                        continue;
                    }
                    // 同一段卡死只报一次：每轮都报的话，一个真卡死会被自己的告警刷没。
                    if (Volatile.Read(ref slot.ReportedSince) == since) continue;
                    long elapsed = (long)MonotonicTimer.ElapsedMs(since, MonotonicTimer.GetTimestamp());
                    if (elapsed < (long)_stuckThreshold.TotalMilliseconds) continue;

                    Volatile.Write(ref slot.ReportedSince, since);
                    Interlocked.Increment(ref _stuckDetections);
                    ApexTelemetry.ActorStuck.Add(1, new KeyValuePair<string, object?>("apex.kind", kv.Key.Kind));
                    ActorStuck?.Invoke(kv.Key, slot.Actor.Value.InFlightMessage ?? "?", elapsed);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 因容器满而被退休的实例数。它上涨 = 同时在内存里的玩家比 MaxActors 多，
    /// 该调的是内存预算或 MaxActors，而不是把缓存 TTL 改小。
    /// </summary>
    public long Evictions => Interlocked.Read(ref _evictions);

    private long _evictions;

    private long _persistFailures;
    private Exception? _lastPersistError;

    /// <param name="maxActors">
    /// 同时驻留的 Actor 上限，0 = 不限。超限时按「最久没活动的空闲实例」退休
    /// （走 StopAsync：内存状态必须先落库，光从字典删掉不叫释放）。
    /// 这不是限流：没有可退休的实例时它拒绝新 Actor——另一种做法是把内存涨到 OOM。
    /// </param>
    /// <param name="fence">
    /// 落库时要声明的任期（租约的 <c>Term</c>），<c>null</c> = 不设围栏。
    /// 每次落库都调用一次，不要在启动时求值后缓存：租约会在两次落库之间易手。
    /// </param>
    public ActorSystem(
        Func<ActorId, IClock, IActor> factory,
        TimeSpan? idleTimeout = null,
        IClock? clock = null,
        int maxActors = 0,
        TimeSpan? stuckThreshold = null,
        Func<long?>? fence = null,
        TimeSpan? stopTimeout = null)
    {
        _fence = fence;
        _stopTimeout = stopTimeout is { } budget && budget <= TimeSpan.Zero
            ? throw new ArgumentOutOfRangeException(nameof(stopTimeout), "停机时限必须为正（不限请传 null）")
            : stopTimeout;
        _factory = factory;
        _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(10);
        _clock = clock ?? SystemClock.Instance;
        _maxActors = maxActors < 0
            ? throw new ArgumentOutOfRangeException(nameof(maxActors), "Actor 上限不能为负（不限请用 0）")
            : maxActors;
        _stuckThreshold = stuckThreshold is null || stuckThreshold <= TimeSpan.Zero
            ? TimeSpan.FromSeconds(30)
            : stuckThreshold.Value;
        _sweeper = SweepLoopAsync(_stopCts.Token);
        _watchdog = WatchdogLoopAsync(_stopCts.Token);
    }

    /// <summary>
    /// 每个新建的 Actor 都在这里接上落库失败上报。
    /// 必须在容器层接，而不是让业务自己接：漏接的后果是静默丢数据，
    /// 而漏接是不会被任何测试发现的（测试里的仓储永远不失败）。
    /// </summary>
    private IActor Track(IActor actor)
    {
        // 围栏在这里挂、而不是在工厂里：容器是唯一知道「这个部署有没有租约」的地方，
        // 让每个 Actor 自己去拿租约的组织方式，结果一定是有的挂了、有的没挂，而没挂不会报错。
        if (_fence is not null) actor.Fence = _fence;
        actor.PersistError += OnPersistError;
        return actor;
    }

    private void OnPersistError(ActorId id, Exception error)
    {
        Interlocked.Increment(ref _persistFailures);
        ApexTelemetry.PersistFailures.Add(1);
        Volatile.Write(ref _lastPersistError, error);
        PersistError?.Invoke(id, error);
    }

    // ValueTask<bool> 与 ValueTask 是两个 struct，没有隐式转换，所以这里只能包一层。
    // 它只在真的挂起时才装箱，热路径上仍比一只委托便宜。
    public async ValueTask TellAsync(ActorId id, object message, CancellationToken ct = default)
        => await RunAsync<bool>(id, message, null, isAsk: false, ct).ConfigureAwait(false);

    /// <summary>
    /// 非阻塞投递：返回 false 表示「现在送不进去」（未激活且容器已满 / 准入忙碌 / 邮箱满），
    /// 调用方负责重试。与 <see cref="TellAsync"/> 的差别只有「不等待」这一件事。
    /// <para>
    /// 它会同步创建未激活的槽位（否则「离线玩家的定时器」永远没机会唤醒 Actor），
    /// 但<b>不会在这里退休空闲实例</b>：退休要 <c>await StopAsync</c>（得先落库），
    /// 那会把这个本意非阻塞的入口变回阻塞的。容器满时返回 false，等清理器腾出位置后重试。
    /// </para>
    /// </summary>
    public bool TryTell(ActorId id, object message)
    {
        if (_stopping || _disposed) return false;

        Slot? slot;
        lock (_admission)
        {
            if (_stopping || _disposed) return false;
            if (!_actors.TryGetValue(id, out slot!))
            {
                if (_maxActors > 0 && _actors.Count >= _maxActors) return false;
                slot = _actors.GetOrAdd(id, new Slot(() => Track(_factory(id, _clock))));
            }
        }

        // 准入门只在「正在被别人准入」的那几微秒里抢不到；抢不到就算了，不是失败。
        if (!slot.Gate.Wait(0)) return false;
        IActor actor;
        try
        {
            lock (_admission)
            {
                if (_stopping || _disposed) return false;
                if (!_actors.TryGetValue(id, out var current) || !ReferenceEquals(current, slot)) return false;
            }
            actor = slot.Actor.Value;
        }
        finally { slot.Gate.Release(); }

        return actor.TryTell(message);
    }

    public ValueTask<TResp> AskAsync<TResp>(
        ActorId id, object message, TimeSpan? timeout = null, CancellationToken ct = default)
        => RunAsync<TResp>(id, message, timeout, isAsk: true, ct);

    /// <summary>
    /// 容器的准入 + 调用 + 退出记账。
    /// <para>
    /// 参数是消息本身而不是 <c>Func&lt;IActor, ValueTask&lt;TResult&gt;&gt;</c>：那个委托每次调用都要
    /// new 一份闭包，实测「直接问 Actor」与「经容器问」每请求差 560B，其中一半是这个委托。
    /// 传消息 + 一个 bool 的代价是零分配。
    /// </para>
    /// </summary>
    private async ValueTask<TResult> RunAsync<TResult>(
        ActorId id, object message, TimeSpan? timeout, bool isAsk, CancellationToken ct)
    {
        // 调用方自己也是一个 Actor 时（handler 里问另一个 Actor），这条边要记下来：
        // 成环时双方会一直等到 Ask 超时，5s 内两边都停摆，而日志里只有两条超时。
        var caller = ActorCallContext.Current;
        // 自己问自己：要等自己处理完当前这条才轮得到它，必然等到超时（还会把成环检测绕过去）。
        if (isAsk && caller is { } me && me == id)
            throw new InvalidOperationException(
                $"Actor {id} 在处理消息时 Ask 了自己：它要等当前消息处理完才轮得到这一条，必然等到超时。"
                + "直接调用本类的方法，或改用 TellAsync 排到后面。");
        while (true)
        {
            Slot slot;
            IActor? evicted = null;
            ActorId evictedId = default;
            lock (_admission)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_stopping) throw new InvalidOperationException("Actor 容器正在停止");
                // 快路径先 TryGetValue：GetOrAdd(键, 工厂) 即使命中也要造一个闭包 + 委托（实测 ~72B/次）
                if (!_actors.TryGetValue(id, out slot!))
                {
                    if (_maxActors > 0 && _actors.Count >= _maxActors)
                    {
                        evicted = EvictOldestIdleLocked(out evictedId);
                        if (evicted is null)
                            throw new InvalidOperationException(
                                $"Actor 容器已满（{_maxActors}），且没有空闲实例可以退休：调大 MaxActors，或者查一下是不是有大量 Actor 卡在长任务上");
                        Interlocked.Increment(ref _evictions);
                    }

                    var created = new Slot(() => Track(_factory(id, _clock)));
                    slot = _actors.GetOrAdd(id, created);
                }
            }

            // 退休放到锁外：StopAsync 要跑完主循环并落库，可能在锁里等上几毫秒
            if (evicted is not null)
            {
                try { await evicted.StopAsync().ConfigureAwait(false); }
                catch (Exception ex) { ActorError?.Invoke(evictedId, ex); }
            }

            await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
            IActor actor;
            try
            {
                lock (_admission)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_stopping) throw new InvalidOperationException("Actor 容器正在停止");
                    if (!_actors.TryGetValue(id, out var current) || !ReferenceEquals(current, slot)) continue;
                    actor = slot.Actor.Value;
                    Interlocked.Increment(ref slot.Users);
                }
            }
            finally { slot.Gate.Release(); }

            // 生命周期门只保护准入；业务等待期间不持锁，跨 Actor 调用仍可前进。
            try
            {
                if (!isAsk)
                {
                    await actor.TellAsync(message, ct).ConfigureAwait(false);
                    return default!;
                }

                if (caller is { } self && self != id) EnterWait(self, id);
                return await actor.AskAsync<TResult>(message, timeout, ct).ConfigureAwait(false);
            }
            finally
            {
                if (caller is { } self && self != id) ExitWait(self, id);
                if (Interlocked.Decrement(ref slot.Users) == 0)
                {
                    // 提交失败的实例同样必须换掉：它的内存状态可能落后于库，
                    // 留着复用就是让下一笔扣款建在错的那份余额上。
                    if (actor.ActivationError is not null || actor.CommitError is not null)
                    {
                        // 清理和新准入共用锁；最后一次退出后，可能已有新调用占用同一槽位。
                        var retired = false;
                        lock (_admission)
                            if (Volatile.Read(ref slot.Users) == 0)
                                retired = _actors.TryRemove(new KeyValuePair<ActorId, Slot>(id, slot));
                        // 掩出字典只是不再复用它，不等于它已经停下：它的主循环和 PeriodicTimer
                        // 还在跑，会把那份「不确定」的内存状态在库恢复后写回去，而且是背着容器写的。
                        // StopAsync 会 await 主循环，所以不能放在 _admission 里。
                        if (retired)
                        {
                            try { await actor.StopAsync().ConfigureAwait(false); }
                            catch (Exception ex) { ActorError?.Invoke(id, ex); }
                        }
                    }
                }
            }
        }
    }

    /// <summary>Actor 之间「谁在等谁」的当前边。一个 Actor 单线程处理消息，所以每个源点最多一条边。</summary>
    private readonly ConcurrentDictionary<ActorId, ActorId> _waitingOn = new();

    /// <summary>成环检测的最大跳数：超过它就不是「环」而是「很长的链」，那种链该拆，不该在这里判。</summary>
    private const int MaxWaitHops = 16;

    private void EnterWait(ActorId from, ActorId to)
    {
        // 沿 to 的等待链往上走，撞到 from 就是环：再等下去双方都要等到超时，
        // 而超时的表现（INVALID_REQUEST 还是 500）跟「死锁」长得完全不一样。
        var cursor = to;
        for (int hop = 0; hop < MaxWaitHops; hop++)
        {
            if (cursor == from)
                throw new InvalidOperationException(
                    $"Actor 等待成环：{from} 正在等 {to}，而 {to} 的等待链已经绕回 {from}。"
                    + "把其中一个调用改成 TellAsync（单向），或者把互相依赖的那部分状态合并到一个 Actor 里");
            if (!_waitingOn.TryGetValue(cursor, out var next)) break;
            cursor = next;
        }
        _waitingOn[from] = to;
    }

    private void ExitWait(ActorId from, ActorId to)
        => _waitingOn.TryRemove(new KeyValuePair<ActorId, ActorId>(from, to));

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(5).Ticks, _idleTimeout.Ticks / 2));
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                foreach (var kv in _actors)
                {
                    var slot = kv.Value;
                    if (!slot.Actor.IsValueCreated || !await slot.Gate.WaitAsync(0, ct).ConfigureAwait(false)) continue;
                    try
                    {
                        if (Volatile.Read(ref slot.Users) != 0) continue;
                        if (_clock.UtcNow.UtcDateTime - slot.Actor.Value.LastActiveUtc < _idleTimeout) continue;
                        var stopping = slot.Actor.Value.StopAsync();
                        try
                        {
                            // 等最终落库期间一直握着槽门（回收完成前不能建第二个实例），所以这一等必须能被打断：
                            // 一次永不返回的写会让清扫器连同槽门一起挂死，销毁容器时 await 清扫器就无限等，
                            // 有界停机从此失效。
                            await stopping.WaitAsync(ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            // 容器正在销毁：不再替这次停止占着槽门。它在后台照常跑完，
                            // StopAllAsync 随后接着等同一次停止（ActorBase.StopAsync 对并发调用串行），不会再起一份。
                            ObserveFault(stopping);
                            return;
                        }
                        _actors.TryRemove(new KeyValuePair<ActorId, Slot>(kv.Key, slot));
                    }
                    catch (Exception ex) { ActorError?.Invoke(kv.Key, ex); }
                    finally { slot.Gate.Release(); }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 找出最久没活动的空闲实例，从字典里摘掉（调用方持 <see cref="_admission"/>）。
    /// 只用 <c>Gate.Wait(0)</c> 跳过正在被用的实例：空闲回收器用同一把门，抢不到就换下一个，
    /// 锁里不能等。摘掉之后由调用方在锁外 StopAsync——摘掉不等于停下。
    /// </summary>
    private IActor? EvictOldestIdleLocked(out ActorId evictedId)
    {
        evictedId = default;
        Slot? victimSlot = null;
        var victimLastActive = DateTime.MaxValue;

        foreach (var kv in _actors)
        {
            var slot = kv.Value;
            if (!slot.Actor.IsValueCreated) continue;
            if (!slot.Gate.Wait(0)) continue;
            try
            {
                if (Volatile.Read(ref slot.Users) != 0) continue;
                var lastActive = slot.Actor.Value.LastActiveUtc;
                if (lastActive >= victimLastActive) continue;
                victimLastActive = lastActive;
                victimSlot = slot;
                evictedId = kv.Key;
            }
            finally { slot.Gate.Release(); }
        }

        if (victimSlot is null) return null;
        return _actors.TryRemove(new KeyValuePair<ActorId, Slot>(evictedId, victimSlot))
            ? victimSlot.Actor.Value
            : null;
    }

    /// <summary>
    /// 停掉全部实例并完成最终落库。失败（含超时）的实例留在容器里，调用方修好依赖后再调一次即可重试。
    ///
    /// <para>
    /// <paramref name="timeout"/> 是整轮的时限（不给就用构造时的 <c>stopTimeout</c>，两者都没有则不限）。
    /// 以前没有时限：一次永不返回的写（库挂住、驱动卡死）会让停机永远挂着，宿主连「排空超时」都报不出来。
    /// 过了时限的实例记一条 <see cref="TimeoutException"/>，它后台那次停止照常跑完——
    /// 下一轮重试会接着等它（<c>ActorBase.StopAsync</c> 对并发调用是串行的），而不是再起一份。
    /// </para>
    /// </summary>
    public async Task StopAllAsync(TimeSpan? timeout = null)
    {
        await _stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_admission) _stopping = true;
            var budget = timeout ?? _stopTimeout;
            if (budget is { } positive && positive <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout), "停机时限必须为正（不限请传 null）");
            long deadline = budget is { } b ? _clock.TimestampMs + (long)b.TotalMilliseconds : long.MaxValue;

            var failures = new ConcurrentQueue<(ActorId Id, Exception Error)>();
            await Parallel.ForEachAsync(
                _actors.ToArray(),
                new ParallelOptions { MaxDegreeOfParallelism = StopParallelism },
                async (kv, _) =>
                {
                    try { await StopSlotAsync(kv.Key, kv.Value, deadline).ConfigureAwait(false); }
                    catch (Exception ex) { failures.Enqueue((kv.Key, ex)); }
                }).ConfigureAwait(false);

            // 事件放在并发段之外按顺序发：订阅方（宿主日志、自测）不必为停机路径做线程安全。
            foreach (var (id, error) in failures) ActorError?.Invoke(id, error);
            if (!failures.IsEmpty)
                throw new AggregateException("Actor 最终落库失败，保留实例以便重试", failures.Select(f => f.Error));
        }
        finally
        {
            lock (_admission) _stopping = false;
            _stopGate.Release();
        }
    }

    private async Task StopSlotAsync(ActorId id, Slot slot, long deadline)
    {
        // 槽门的等待同样算在整轮时限里：门可能正被空闲清扫器握着，而它在等一次永不返回的写。
        // 这里无限等，「有界停机」就从第一个这样的槽开始重新变成无限挂起。
        if (deadline == long.MaxValue)
        {
            await slot.Gate.WaitAsync().ConfigureAwait(false);
        }
        else
        {
            long wait = deadline - _clock.TimestampMs;
            if (wait <= 0 || !await slot.Gate.WaitAsync(TimeSpan.FromMilliseconds(wait)).ConfigureAwait(false))
                throw new TimeoutException($"Actor {id} 的槽门在停机时限内没有等到（它正在被停止或回收），保留实例以便重试");
        }
        try
        {
            // 等这个槽上在途的调用退出。以前靠一只 TaskCompletionSource 在 0→1 时重建来通知，
            // 代价是每个请求都 new 一只 TaskCompletionSource（实测 72B/次）。
            // 停机路径上轮询 5ms 没人介意，热路径上能一个字节都不付。
            long usersDeadline = Math.Min(_clock.TimestampMs + 10_000, deadline);
            while (Volatile.Read(ref slot.Users) != 0)
            {
                if (_clock.TimestampMs > usersDeadline)
                    throw new TimeoutException($"Actor {id} 的在途调用在停机时限内没有退出，不写一份可能过期的状态");
                await Task.Delay(5).ConfigureAwait(false);
            }
            if (slot.Actor.IsValueCreated)
            {
                // 先看时限、再动手：StopAsync 一调用就封邮箱并开始最终落库。时限已过才发现并报超时，
                // 等于给排在后面的每个实例都白白发起一次写——并发上限（StopParallelism）形同虚设，
                // 而库慢、脏实例多，恰好是这个上限要防的场景。
                long remaining = deadline == long.MaxValue ? long.MaxValue : deadline - _clock.TimestampMs;
                if (remaining <= 0)
                    throw new TimeoutException($"Actor {id} 在整轮停机时限内没轮到，没有开始停止，保留实例以便重试");

                var stopping = slot.Actor.Value.StopAsync();
                if (deadline == long.MaxValue)
                {
                    await stopping.ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        await stopping.WaitAsync(TimeSpan.FromMilliseconds(remaining)).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // 「时限到了」与「停止本身抛了 TimeoutException」长得一样：已经结束的按它自己的结果走
                        //（成功就继续，失败就抛它真正的异常）。
                        if (stopping.IsCompleted)
                        {
                            await stopping.ConfigureAwait(false);
                        }
                        else
                        {
                            // 不等它，但也不能让它的失败变成没人观察的异常：下一轮重试会再等同一次停止。
                            ObserveFault(stopping);
                            throw new TimeoutException($"Actor {id} 的最终落库在停机时限内没有完成，保留实例以便重试");
                        }
                    }
                }
            }
            _actors.TryRemove(new KeyValuePair<ActorId, Slot>(id, slot));
        }
        finally { slot.Gate.Release(); }
    }

    /// <summary>不再等这个任务了，但它之后的失败也不能变成没人观察的异常。</summary>
    private static void ObserveFault(Task task)
        => _ = task.ContinueWith(
            static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    public async ValueTask DisposeAsync()
    {
        lock (_admission)
        {
            if (_disposeComplete) return;
            _disposed = true;
        }
        // StopAll 后容器仍可复用，只有 Dispose 才终止空闲回收循环。
        // 清扫器唯一的长等待（最终落库）可被这一取消打断，所以下面的 await 不会无限挂起。
        _stopCts.Cancel();
        await _sweeper.ConfigureAwait(false);
        await _watchdog.ConfigureAwait(false);
        // 失败不会标成完成；调用方修复仓储后可再次 Dispose/StopAll 重试。
        await StopAllAsync().ConfigureAwait(false);
        lock (_admission) _disposeComplete = true;
    }
}

/// <summary>
/// 一个 Actor 在诊断端点里的样子。刻意不含状态对象本身：
/// 诊断接口不该能把玩家状态读出来，那是一次没有审计的越权读。
/// </summary>
/// <param name="Id">Actor 标识。</param>
/// <param name="Users">此刻有多少调用者握着它的准入闸（>0 说明有人在排队进来）。</param>
/// <param name="MailboxDepth">邮箱积压条数；-1 = 该实现不报。</param>
/// <param name="StateBytes">状态在存储侧的字节数；-1 = 该实现不报（Mongo/MySQL 每次都要序列化一遍）。</param>
/// <param name="InFlightMs">正在处理的那条消息已经跑了多久，0 = 空闲。</param>
/// <param name="InFlightMessage">正在处理的消息类型名。</param>
/// <param name="ActivationError">激活失败根因，非 null 说明这个实例已废。</param>
/// <param name="CommitError">提交失败根因，非 null 说明内存状态可能领先于库。</param>
public readonly record struct ActorSnapshot(
    ActorId Id,
    int Users,
    int MailboxDepth,
    int StateBytes,
    long InFlightMs,
    string? InFlightMessage,
    string? ActivationError,
    string? CommitError);
