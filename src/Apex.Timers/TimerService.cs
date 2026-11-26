using Apex.Actors;
using Apex.Time;

namespace Apex.Timers;

/// <summary>定时器服务的调参。默认值按「单节点 15 万稳态、50 万容量」定，改动前先看下面每条的理由。</summary>
public sealed class TimerOptions
{
    /// <summary>
    /// 时间轮推进间隔。默认 20ms：ms 层精度目标 ±100ms，20ms 的 tick 有 5 次机会命中，
    /// 既不会因为抖动漏窗，也不会像 1ms 那样把 CPU 全花在空转上。
    /// </summary>
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// 单次 tick 最多投递条数。赛季结算可能让 50 万条在同一秒到期，
    /// 一次全投会把所有 Actor 邮箱同时打满，于是人人都因为「别人也到了」而超时。
    /// 2000 条 / 20ms = 10 万条/秒的摊平能力，远超常态。
    /// </summary>
    public int MaxDeliverPerTick { get; init; } = 2000;

    /// <summary>投递进邮箱的等待上限。超时不算失败（消息可能已入队），只记一次 Notice。</summary>
    public TimeSpan DeliveryTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 启动恢复的总上限；超过就停并报错，避免一个坏库把内存吃光。
    /// <para>
    /// 这里没有「分批装」的旋钮：<see cref="ITimerStore.LoadAllAsync"/> 一次取全，
    /// 一个真的没有分页能力的加载器上的分批参数，只会让人误以为分批生效了。
    /// 真有超过这个量的定时器，该改的是加载器，不是一个数字。
    /// </para>
    /// </summary>
    public int RecoveryLimit { get; init; } = 1_000_000;

    /// <summary>投递失败（Actor 激活失败、邮箱已关）后的重排延迟。</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 启动恢复时哪些 Actor 归本节点。null = 全部归本节点（单机部署的默认行为）。
    /// <para>
    /// 为什么恢复需要它：定时器存在**共享**的库里，而 <see cref="ITimerStore.LoadAllAsync"/> 取的是全库。
    /// 两台节点各装一遍，同一个玩家就有两份时间轮、两次投递、两份被激活的 Actor 状态——
    /// 那不是「重复执行一次」，是两个人同时在写同一份数据。
    /// </para>
    /// <para>
    /// 被跳过的那部分<b>不删除</b>（它属于别的节点），只计入 <see cref="TimerService.RecoveredSkipped"/>。
    /// 注意它与 <see cref="RecoveryLimit"/> 的相互作用：上限卡的是全库条数，所以一个横跨多节点的库
    /// 在单节点上的剩余容量比看上去少。这是如实的行为，不是可以调大数字绕过去的 bug。
    /// </para>
    /// </summary>
    public Func<Actors.ActorId, bool>? Placement { get; init; }
}

/// <summary>
/// 持久定时器服务：时间轮负责「到点」，<see cref="ITimerStore"/> 负责「不丢」。
///
/// <para>
/// <b>投递语义是 at-least-once，不是 exactly-once。</b> 到点后框架把事件投进 Actor 邮箱，
/// 但**不会**从库里删掉这条定时器——删除由业务在结算成功后调
/// <see cref="ITimerScheduler.CancelAsync"/> 完成。
/// </para>
///
/// <para>
/// 为什么选 at-least-once：
/// 定时器库与状态库是两次写（<see cref="ITimerStore"/> 的注释解释了为什么不合并），
/// 于是「删定时器」与「结算入账」不可能在同一个事务里。二选一时，
/// 丢失要靠兜底查询才能发现（兵永远在外面不回来），重复在一次幂等结算后就是空操作。
/// 失败成本不对称，所以宁可重复。
/// </para>
///
/// <para>
/// 因此业务侧有两件事是硬要求：<b>结算必须幂等</b>；<b>结算成功后必须 CancelAsync</b>。
/// 不 Cancel 的后果是每次重启都重投一次（不会丢，但会一直重投）。
/// </para>
/// </summary>
public sealed class TimerService : ITimerScheduler, IAsyncDisposable
{
    /// <summary>
    /// 把「到点」变成一件事投进 Actor 邮箱。
    ///
    /// 用委托而不是直接持有 <see cref="ActorSystem"/>：<c>ActorSystem</c> 的工厂要造出业务 Actor，
    /// 而业务 Actor 需要 <see cref="ITimerScheduler"/> 才能排定时器——直接依赖会成环。
    /// 委托让宿主能用「先声明后赋值」的顺序装配：
    /// <c>var timers = new TimerService(store, clock, (id, msg, ct) => actors!.TellAsync(id, msg, ct));</c>
    /// </summary>
    public delegate Task DeliverHandler(ActorId owner, object message, CancellationToken ct);

    private readonly DeliverHandler _deliver;
    private readonly ITimerStore _store;
    private readonly IClock _clock;
    private readonly TimerOptions _options;
    private readonly TimingWheel _wheel;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    private long _delivered;
    private long _dispatchErrors;
    private long _recovered;
    private long _recoveredSkipped;

    public TimerService(DeliverHandler deliver, ITimerStore store, IClock clock, TimerOptions? options = null)
    {
        _deliver = deliver;
        _store = store;
        _clock = clock;
        _options = options ?? new TimerOptions();
        _wheel = new TimingWheel(clock);

        if (_options.TickInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "TickInterval 必须为正数");
        if (_options.MaxDeliverPerTick <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDeliverPerTick 必须为正数");
    }

    /// <summary>已投递条数（累计）。</summary>
    public long DeliveredCount => Interlocked.Read(ref _delivered);

    /// <summary>投递失败次数（累计）。持续非零说明有 Actor 一直激活不了。</summary>
    public long DispatchErrors => Interlocked.Read(ref _dispatchErrors);

    /// <summary>启动恢复时从库里读回的条数。</summary>
    public long RecoveredCount => Interlocked.Read(ref _recovered);

    /// <summary>
    /// 启动恢复时因为「不归本节点」而留在库里的条数。零表示单机部署（或整个库都归本机）。
    /// 这个数必须能看见：它与 <see cref="RecoveredCount"/> 加起来才是库里真正有多少条，
    /// 而「恢复 300 条」在两个节点上意味着两种完全不同的集群状态。
    /// </summary>
    public long RecoveredSkipped => Interlocked.Read(ref _recoveredSkipped);

    /// <summary>时间轮里当前排定的条数（不等于库里的条数：已到点未取消的仍在库里）。</summary>
    public int ScheduledCount => _wheel.Count;

    /// <summary>投递异常出口（Actor 激活失败等）。宿主应挂到日志。</summary>
    public event Action<Exception>? Error;

    /// <summary>启动恢复：把库里所有定时器重新装进时间轮。必须在 <see cref="RunAsync"/> 之前调。</summary>
    public async Task RecoverAsync(CancellationToken ct = default)
    {
        // 用 LoadAll 而不是「扫已到期的」：只装已到期的会让「停服前刚排的 2 小时行军令」
        // 重启后永不触发——兵永远在外面不回来，而兑底查询也只能在玩家自己拉主城时才发现。
        // 超过 RecoveryLimit 会抛而不是截断，宁可直接启动失败也不要静默丢定时器。
        var all = await _store.LoadAllAsync(_options.RecoveryLimit, ct).ConfigureAwait(false);
        int skipped = 0;
        foreach (var item in all)
        {
            // 不归本节点的定时器留在库里：删掉它等于把另一个节点的玩家兵令吃掉了。
            if (_options.Placement is not null && !_options.Placement(item.Owner))
            {
                skipped++;
                continue;
            }
            _wheel.Add(item.Owner, item.Timer.TimerId, item.Timer.DueAtUtc, item.Timer.Payload);
        }

        Interlocked.Add(ref _recovered, all.Count - skipped);
        Interlocked.Add(ref _recoveredSkipped, skipped);
    }

    /// <summary>启动推进循环。恢复必须先做完，否则恢复期间到点的定时器会漏掉一次投递。</summary>
    public Task RunAsync()
    {
        if (_loop is not null) throw new InvalidOperationException("TimerService 已经启动过了");
        _loop = LoopAsync();
        return _loop;
    }

    private async Task LoopAsync()
    {
        var ct = _stop.Token;
        using var timer = new PeriodicTimer(_options.TickInterval);
        var due = new List<(ActorId Owner, string TimerId, string Payload)>(_options.MaxDeliverPerTick);

        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                due.Clear();
                int fired;
                try
                {
                    fired = _wheel.Advance(
                        _clock.UtcNow,
                        (owner, timerId, payload) => due.Add((owner, timerId, payload)),
                        _options.MaxDeliverPerTick);
                }
                catch (Exception ex)
                {
                    Error?.Invoke(ex);
                    continue;
                }

                if (fired == 0) continue;
                await DispatchAsync(due, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task DispatchAsync(List<(ActorId Owner, string TimerId, string Payload)> due, CancellationToken ct)
    {
        // 并发投递但不无限并发：邮箱满的 Actor 会让 TellAsync 等背压，
        // 串行投递时一个卡住的 Actor 就把后面所有人的定时器一起拖住。
        const int Parallelism = 64;
        using var gate = new SemaphoreSlim(Parallelism, Parallelism);
        var tasks = new List<Task>(due.Count);

        foreach (var (owner, timerId, payload) in due)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            tasks.Add(DeliverOneAsync(owner, timerId, payload, gate, ct));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task DeliverOneAsync(
        ActorId owner, string timerId, string payload, SemaphoreSlim gate, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_options.DeliveryTimeout);

            // 不在这里删库：删除是业务的动作（结算成功后 CancelAsync）。
            // 这里删的话，「已投递但还没处理」那一刻崩进程就永久丢了这条事件。
            await _deliver(owner, new TimerFired(timerId, payload), cts.Token).ConfigureAwait(false);
            Interlocked.Increment(ref _delivered);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _dispatchErrors);
            Error?.Invoke(ex);
            // 投递失败（Actor 激活失败 / 邮箱已关）→ 重排，别让这条事件凭空消失。
            _wheel.Add(owner, timerId, _clock.UtcNow.UtcDateTime + _options.RetryDelay, payload);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask ScheduleAsync(
        ActorId owner, string timerId, DateTimeOffset dueAt, string payload, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(timerId))
            throw new ArgumentException("timerId 不能为空", nameof(timerId));

        // 先落库再进时间轮：反过来的话，库写失败时时间轮里已经有一条只在内存里的定时器，
        // 它会在本进程内照常触发而重启后消失——「我说了会到」这句话就成了假的。
        await _store.SaveAsync(
            owner, new ScheduledTimer { TimerId = timerId, DueAtUtc = dueAt.UtcDateTime, Payload = payload }, ct)
            .ConfigureAwait(false);

        _wheel.Add(owner, timerId, dueAt.UtcDateTime, payload);
    }

    public async ValueTask CancelAsync(ActorId owner, string timerId, CancellationToken ct)
    {
        await _store.DeleteAsync(owner, timerId, ct).ConfigureAwait(false);
        _wheel.Remove(owner, timerId);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _stop.Dispose();
    }
}
