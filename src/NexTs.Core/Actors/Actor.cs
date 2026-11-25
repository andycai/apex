using System.Threading.Channels;
using NexTs.Diagnostics;
using NexTs.Persistence;
using NexTs.Time;
using NexTs.Timers;

namespace NexTs.Actors;

/// <summary>Actor 唯一标识。同一 Id 的所有消息永远落到同一个邮箱，天然串行。</summary>
public readonly record struct ActorId(string Kind, string Key)
{
    public static ActorId Player(long uid) => new("player", uid.ToString());
    public static ActorId Room(long roomId) => new("room", roomId.ToString());
    public override string ToString() => $"{Kind}:{Key}";
}

public interface IActor
{
    ActorId Id { get; }
    DateTime LastActiveUtc { get; }
    ValueTask TellAsync(object message, CancellationToken ct);
    ValueTask<TResp> AskAsync<TResp>(object message, TimeSpan? timeout = null, CancellationToken ct = default);
    Task StopAsync();

    /// <summary>激活失败的根因；非 null 说明这个实例已废，容器应该把它换掉而不是继续复用它。</summary>
    Exception? ActivationError { get; }

    /// <summary>
    /// 提交（同步落库）失败的根因；非 null 说明内存状态可能已经领先于库，
    /// 继续用它服务等于拿一份来历不明的状态扣款。容器同样必须换掉实例。
    /// </summary>
    Exception? CommitError { get; }

    /// <summary>
    /// 后台落库失败。容器用它做汇总上报——不放进接口的话，容器只能靠反射或强制
    /// 向下转型才能接上，而漏接的后果是静默丢数据。
    /// <para>
    /// 默认实现是空订阅器：<see cref="ActorBase{TState}"/> 会覆盖它，而只实现
    /// <see cref="IActor"/> 的最小替身（测试里的假 Actor）不必为此多写一行。
    /// </para>
    /// </summary>
    event Action<ActorId, Exception>? PersistError
    {
        add { }
        remove { }
    }
}

/// <summary>
/// 单线程状态 Actor：一个 Channel + 单 reader，连接之间并行、同一 Actor 内严格串行。
/// 状态是普通 POCO（不是 protobuf 生成类），由 IStateRepository 负责持久化。
/// </summary>
public abstract class ActorBase<TState> : IActor where TState : class, new()
{
    private abstract record WorkItem;
    private sealed record TellItem(object Message) : WorkItem;
    private sealed record AskItem(object Message, TaskCompletionSource<object> Tcs) : WorkItem;
    // 定时落库也排进邮箱：State 的读写全部收敛到单 reader，避免定时器与业务并发
    private sealed record FlushItem : WorkItem;

    private readonly IStateRepository<TState> _repository;
    private readonly IClock _clock;
    private readonly Channel<WorkItem> _mailbox;
    private Task? _runTask;
    private readonly object _startGate = new();
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private bool _deactivated;
    private readonly CancellationTokenSource _stopCts = new();
    private readonly TimeSpan _persistInterval;
    private readonly TimeSpan _askTimeout;
    private bool _dirty;

    /// <summary>
    /// 本次激活是不是「库里没有、用了 <see cref="OnCreateDefault"/> 的默认值」。
    /// 业务钩子靠它区分「新号」与「老号」，不必再去猜某个字段是不是 0。
    /// </summary>
    private bool _isNewState;

    /// <summary>
    /// 脏分区清单。只在「状态实现了 <see cref="IPartitionedState"/> 且仓储支持增量写」时有用。
    /// 用 HashSet 而不是位图：分区集合是业务定义的，框架不该硬编码数量上限。
    /// 每轮 flush 后清空，所以它的稳态大小等于「这一轮改过的分区数」，不是全部分区数。
    /// </summary>
    private readonly HashSet<string> _dirtyPartitions = new(StringComparer.Ordinal);

    /// <summary>真 = 整份状态脏了（默认值，也是没实现分区的状态的唯一形态）。</summary>
    private bool _dirtyAll = true;

    /// <summary>构造期算一次：运行期热路径上不再做类型判断。</summary>
    private readonly IPartitionedStateRepository<TState>? _partitioned;

    /// <summary>定时器入口；null = 宿主没配定时器服务，业务调用会拿到明确报错而不是静默不排。</summary>
    private readonly ITimerScheduler? _timers;
    private Exception? _lastPersistError;
    private long _version;
    private Exception? _activationError;
    // 与 _activationError 分开：激活失败是「没读到状态」，提交失败是「写没写进去不确定」。
    // 两者都必须封死实例，但只有后者禁止 StopAsync 再 flush 一次。
    private Exception? _commitError;
    private StateConflictException? _flushConflict;

    public ActorId Id { get; }
    public DateTime LastActiveUtc { get; private set; }

    /// <summary>只给子类读；写入必须在 HandleAsync 内完成，避免外部并发改状态。</summary>
    protected TState State { get; private set; } = new();

    /// <summary>真 = 本次激活用的是 <see cref="OnCreateDefault"/> 的默认值（库里没有这份状态）。</summary>
    protected bool IsNewState => _isNewState;

    public event Action<ActorId, Exception>? PersistError;

    /// <summary>邮箱默认容量；满了让调用方等（背压），不丢消息也不无限涨内存。</summary>
    public const int DefaultMailboxCapacity = 4096;

    protected ActorBase(
        ActorId id,
        IStateRepository<TState> repository,
        IClock clock,
        TimeSpan? persistInterval = null,
        TimeSpan? askTimeout = null,
        int mailboxCapacity = DefaultMailboxCapacity,
        ITimerScheduler? timers = null)
    {
        Id = id;
        _repository = repository;
        _timers = timers;
        // 构造期就把「仓储支持增量写、但状态类型没实现分区」这种错配挡住。
        // 放运行期的话，症状是「配置了增量写却一直没有效果」，没有任何报错。
        _partitioned = repository as IPartitionedStateRepository<TState>;
        if (_partitioned is not null && !typeof(IPartitionedState).IsAssignableFrom(typeof(TState)))
            throw new ArgumentException(
                $"仓储 {repository.GetType().Name} 要求状态类型实现 {nameof(IPartitionedState)}，但 {typeof(TState).Name} 没实现",
                nameof(repository));
        // 没有 `?? SystemClock.Instance`：可选参数会把「宿主忘了把时钟传下来」
        // 变成一次静默降级，而静默降级只在手工钟下暴露——那正是没人测的那条路径。
        _clock = clock;
        LastActiveUtc = _clock.UtcNow.UtcDateTime;
        _persistInterval = persistInterval ?? TimeSpan.FromSeconds(5);
        // 零或负的落库周期会让 RunLoopAsync 里的 PeriodicTimer 构造抛 ArgumentOutOfRangeException，
        // 而那个异常会被包成「Actor 最终落库失败」——把「参数写错」伪装成「存储坏了」。
        // 在构造期直接拒：报错点离错误的人最近。
        if (_persistInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(persistInterval), "落库周期必须为正数（不落库请用 MarkDirty 之外的手段）");
        _askTimeout = askTimeout ?? TimeSpan.FromSeconds(5);
        if (mailboxCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(mailboxCapacity), "邮箱容量必须为正数");
        _mailbox = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(mailboxCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            // FullMode.Wait 是本类背压的根基：写满时 Tell/Ask 等，而不是丢消息或让队列无限长。
            // 注意它只在异步写入时生效，TryWrite 仍然直接返回 false。
            FullMode = BoundedChannelFullMode.Wait,
        });

    }

    /// <summary>
    /// 激活：先加载状态，再把控制权交给派生类。
    ///
    /// 这里刻意不是 <c>virtual</c>——加载状态一旦能被派生类覆盖或被遗忘（override 了钩子却没调 base），
    /// 表现是「State 永远是 new TState() 的空对象、落库照常写、读回来却是空的」，
    /// 而任何一层都不会报错。这类静默丢数据必须由编译器挡住，不能靠纪律。
    /// </summary>
    private async ValueTask ActivateStateAsync(CancellationToken ct)
    {
        var loaded = await _repository.LoadAsync(StateKey.Of(Id), ct).ConfigureAwait(false);
        State = loaded?.State ?? OnCreateDefault();
        _version = loaded?.Version ?? 0;
        // 新状态必须在激活时标脏。历史上这里要求业务代码自己 MarkDirty，
        // 于是「在 OnCreateDefault 里把 Uid 填好、激活钩子里用 `Uid == 0` 判别」
        // 这种写法会让状态永远不落库：判别为假 → 不标脏 → 只读操作也不标脏 → 永远不写入。
        // 实测症状：100 个 actor 全被激活、0 个落库，而且一层都不报错。
        if (loaded is null)
        {
            _isNewState = true;
            MarkDirty();
        }
        await OnActivatedAsync(ct).ConfigureAwait(false);
    }

    /// <summary>状态已就绪（或已用 <see cref="OnCreateDefault"/> 铺好）之后的钩子。</summary>
    protected virtual ValueTask OnActivatedAsync(CancellationToken ct) => ValueTask.CompletedTask;

    /// <summary>当前落库版本号；0 = 还没写进去过。</summary>
    public long Version => _version;

    protected virtual TState OnCreateDefault() => new();

    /// <summary>返回 null 表示不回包；返回对象即作为 Ask 的结果。</summary>
    protected abstract ValueTask<object?> HandleAsync(object message, CancellationToken ct);

    /// <summary>
    /// 定时器到点的钩子。**在邮箱单 reader 上执行**，所以与业务消息严格串行——
    /// 不需要在自己的实现里加锁，也不会与 <see cref="HandleAsync"/> 并发读同一份 State。
    ///
    /// <para>
    /// 默认实现直接返回：宿主给 actor 排了定时器、而类型忘了 override，症状是
    /// 「时间到了但什么都没发生」，所以 <see cref="ScheduleTimerAsync"/> 的文档里
    /// 写明必须先实现这个钩子。
    /// </para>
    ///
    /// <para>
    /// <b>投递是 at-least-once</b>：框架不在这里删定时器，删除由业务在结算成功后
    /// 调 <see cref="CancelTimerAsync"/> 完成。因此实现必须幂等——重启后同一条事件会再来一次。
    /// </para>
    /// </summary>
    protected virtual ValueTask OnTimerAsync(TimerFired fired, CancellationToken ct) => ValueTask.CompletedTask;

    /// <summary>
    /// 排一条定时器，同名覆盖。**返回即已持久化**，所以成功返回后可以回包给客户端。
    ///
    /// 只能在 <see cref="HandleAsync"/> / <see cref="OnTimerAsync"/> 里调用：
    /// 它要读当前状态来决定 payload。
    /// </summary>
    protected ValueTask ScheduleTimerAsync(
        string timerId, DateTimeOffset dueAt, string payload, CancellationToken ct)
    {
        EnsureTimers();
        return _timers!.ScheduleAsync(Id, timerId, dueAt, payload, ct);
    }

    /// <summary>取消一条定时器。不存在也算成功。**必须在结算成功之后调**，顺序反了会丢事件。</summary>
    protected ValueTask CancelTimerAsync(string timerId, CancellationToken ct)
    {
        EnsureTimers();
        return _timers!.CancelAsync(Id, timerId, ct);
    }

    /// <summary>
    /// 宿主要么全配、要么全不配。半个配置的症状是「排了定时器但从来不触发」——
    /// 那种要等到玩家投诉才被发现，所以这里当场报。
    /// </summary>
    private void EnsureTimers()
    {
        if (_timers is null)
            throw new InvalidOperationException(
                $"Actor {Id} 没有定时器服务：宿主构造 ActorBase 时必须传入 ITimerScheduler");
    }

    /// <summary>整份状态脏了（不分区的状态只用这个）。</summary>
    protected void MarkDirty()
    {
        _dirty = true;
        _dirtyAll = true;
    }

    /// <summary>
    /// 只把某个分区标脏。状态实现 <see cref="IPartitionedState"/> 且仓储支持增量写时，
    /// 下一轮落库只写这几个分区。
    ///
    /// <para>
    /// 忘了标分区的后果只是「多写了一点」，不是「丢数据」：
    /// 只要调用过无参 <see cref="MarkDirty()"/>，整份都会被写。
    /// 反过来则不成立：标了分区又调用无参版，增量写退化成整份写（安全方向）。
    /// </para>
    ///
    /// <para>
    /// 这条是性能契约，不是正确性契约——所以它可以被忘，而 <see cref="CommitAsync"/> 不能被忘。
    /// 两者的差别就是这条注释存在的理由。
    /// </para>
    /// </summary>
    protected void MarkDirty(StatePartition partition)
    {
        _dirty = true;
        if (_dirtyAll) return;   // 已经是整份脏，再记分区没有意义
        _dirtyPartitions.Add(partition.Name);
    }

    /// <summary>
    /// 把当前脏状态写下去：能增量就只写脏分区，否则整份写。
    /// 两条路径都在邮箱单 reader 上，所以 State 的读取不会与业务写入并发。
    /// </summary>
    private async ValueTask<long> WriteStateAsync(CancellationToken ct)
    {
        var key = StateKey.Of(Id);
        if (_partitioned is not null && !_dirtyAll && _dirtyPartitions.Count > 0
            && State is IPartitionedState partitioned)
        {
            // 按 Partitions 的声明顺序取，不按 HashSet 的枚举顺序：
            // 落库顺序会影响 bulkWrite 的批次划分，而 HashSet 的顺序不作保证。
            var dirty = new List<StatePartition>(_dirtyPartitions.Count);
            foreach (var partition in partitioned.Partitions)
                if (_dirtyPartitions.Contains(partition.Name)) dirty.Add(partition);

            if (dirty.Count > 0)
                return await _partitioned
                    .SavePartitionsAsync(key, State, _version, dirty, ct).ConfigureAwait(false);
        }

        return await _repository.SaveAsync(key, State, _version, ct).ConfigureAwait(false);
    }

    /// <summary>写成功之后清脏标记。两条落库路径共用，少一处就会永久重写同一批分区。</summary>
    private void MarkPersisted()
    {
        _dirty = false;
        _dirtyAll = false;
        _dirtyPartitions.Clear();
    }

    /// <summary>
    /// 立刻落库，不等下一次定时 flush。**经济类操作必须在回包之前调用它。**
    ///
    /// 为什么不能只 MarkDirty：默认定时落库是 5 秒一轮，客户端收到成功响应时数据还在内存里。
    /// 进程在这几秒内挂掉，这笔加币就静默丢了——客户端认为自己有钱，库里没有，
    /// 而且没有任何一层能发现（响应已经发过了）。
    ///
    /// 只能在 <see cref="HandleAsync"/> 内调用：State 的写入只允许发生在邮箱单 reader 上。
    ///
    /// 失败即把实例标记为「状态不确定」并向上抛：不猜「到底写没写进去」。
    /// 内存与库是否一致已经无从判断，所以之后的所有入口直接失败，
    /// 由容器换掉实例、下次从库里重载，而不是继续用可能多扣了一次的余额服务。
    /// </summary>
    protected async ValueTask CommitAsync(CancellationToken ct)
    {
        if (!_dirty) return;
        long startedAt = MonotonicTimer.GetTimestamp();
        var activity = NexTsTelemetry.StartPersist(typeof(TState).Name, Id.ToString());
        try
        {
            _version = await WriteStateAsync(ct).ConfigureAwait(false);
            MarkPersisted();
            _lastPersistError = null;
            RecordPersist(startedAt, "ok");
        }
        catch (Exception ex)
        {
            RecordPersist(startedAt, "error");
            _lastPersistError = ex;
            _commitError = ex;
            PersistError?.Invoke(Id, ex);
            throw;
        }
        finally
        {
            activity?.Dispose();
        }
    }

    private static void RecordPersist(long startedAt, string outcome)
        => NexTsTelemetry.PersistDuration.Record(
            MonotonicTimer.ElapsedMs(startedAt, MonotonicTimer.GetTimestamp()),
            new KeyValuePair<string, object?>("nexts.kind", typeof(TState).Name),
            new KeyValuePair<string, object?>("nexts.outcome", outcome));

    protected virtual ValueTask OnDeactivateAsync(CancellationToken ct) => ValueTask.CompletedTask;

    private async Task RunLoopAsync()
    {
        var ct = _stopCts.Token;
        try
        {
            try
            {
                await ActivateStateAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 激活失败（仓储连不上、状态损坏）必须立刻封死邮箱：
                // 否则 Tell 继续返回「成功」、Ask 一律等到超时，Actor 变成收不到也回不了的僵尸，
                // 而 ActorSystem 仍然把它当成活的实例留在字典里。
                _activationError = ex;
                OnHandlerError(ex);
                return;
            }

            using var timer = new PeriodicTimer(_persistInterval);
            var tick = TickAsync(timer, ct);

            await foreach (var item in _mailbox.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                // 只有真实消息算「活跃」。FlushItem 是这个类自己每 _persistInterval 投的维护工作，
                // 如果连它也算，LastActiveUtc 就永远比 _idleTimeout 新，空闲回收到不了那个判据上
                // （默认 persist 5s / idle 10min，回收 100% 不会触发）。soak 的 [29] 钉的就是这条。
                if (item is FlushItem)
                {
                    // 版本冲突一旦出现就会永远撞同一堵墙：定时器每轮重试一次，日志每分钟
                    // 刷十几次，而库里那份别人写的状态始终不会被推翻。停掉定时重试，
                    // 把「最终落库失败」留给 StopAsync 去暴露（它仍会真的试一次并抛出）。
                    if (_flushConflict is null) await FlushAsync(ct).ConfigureAwait(false);
                    continue;
                }
                LastActiveUtc = _clock.UtcNow.UtcDateTime;
                try
                {
                    // 定时器走独立钩子而不是塞进 HandleAsync：业务的 switch 分支里
                    // 混进一个框架类型，会让每个 actor 都要写一条自己不该关心的 case，
                    // 而漏写的 symptom 是运行期抛「未知 Actor 消息」。
                    if (item is TellItem { Message: TimerFired fired })
                    {
                        await OnTimerAsync(fired, ct).ConfigureAwait(false);
                        continue;
                    }

                    var result = await HandleAsync(GetMessage(item), ct).ConfigureAwait(false);
                    if (item is AskItem ask) ask.Tcs.TrySetResult(result ?? null!);
                }
                catch (Exception ex)
                {
                    if (item is AskItem ask) ask.Tcs.TrySetException(ex);
                    // Tell 的异常不吞掉业务问题，交给 Error 钩子由宿主记录
                    OnHandlerError(ex);
                }
            }

            _stopCts.Cancel(); // 让 tick 退出
            try { await tick.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        catch (OperationCanceledException) { }
        finally
        {
            // 任何出口都要封邮箱（含激活失败与主循环异常），否则 TryWrite 会一直「成功」
            _mailbox.Writer.TryComplete(_activationError);
            // 已经排进邮箱但还没人处理的 Ask 不能留到超时：当场全部失败掉
            while (_mailbox.Reader.TryRead(out var pending))
                if (pending is AskItem ask)
                    ask.Tcs.TrySetException(
                        _activationError ?? new ObjectDisposedException($"Actor {Id} 已停止"));

            // 最终落库由 StopAsync 执行：失败必须传播，并允许保留原实例重试。
        }
    }

    private async Task TickAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { await _mailbox.Writer.WriteAsync(new FlushItem(), ct).ConfigureAwait(false); }
                catch (ChannelClosedException) { break; }
            }
        }
        catch (OperationCanceledException) { }
    }

    private static object GetMessage(WorkItem item) => item switch
    {
        TellItem t => t.Message,
        AskItem a => a.Message,
        _ => throw new InvalidOperationException("未知的工作项"),
    };

    /// <summary>
    /// 落库失败不丢状态：保留 _dirty，下一轮重试。
    /// 版本冲突是例外——重试只会无限撞同一堵墙，交给 PersistError 让宿主机主决定
    /// （通常是停掉这个 Actor 从库里重载，而不是继续用一份已经过期的内存状态）。
    /// </summary>
    private async ValueTask FlushAsync(CancellationToken ct)
    {
        if (!_dirty) return;
        long startedAt = MonotonicTimer.GetTimestamp();
        var activity = NexTsTelemetry.StartPersist(typeof(TState).Name, Id.ToString());
        try
        {
            _version = await WriteStateAsync(ct).ConfigureAwait(false);
            MarkPersisted();
            _lastPersistError = null;
            RecordPersist(startedAt, "ok");
        }
        catch (StateConflictException ex)
        {
            RecordPersist(startedAt, "conflict");
            _lastPersistError = ex;
            _flushConflict = ex;
            PersistError?.Invoke(Id, ex);
        }
        catch (Exception ex)
        {
            RecordPersist(startedAt, "error");
            _lastPersistError = ex;
            PersistError?.Invoke(Id, ex);
        }
        finally
        {
            activity?.Dispose();
        }
    }

    protected virtual void OnHandlerError(Exception ex) { }

    private void ThrowIfUnavailable()
    {
        if (_activationError is not null)
            throw new InvalidOperationException($"Actor {Id} 激活失败，已停止", _activationError);
        if (_commitError is not null)
            throw new InvalidOperationException(
                $"Actor {Id} 提交失败，内存与库可能已不一致，已停止服务（等待从库重载）", _commitError);
    }

    public Exception? LastPersistError => _lastPersistError;

    /// <summary>激活失败的根因；非 null 说明这个 Actor 已废，所有入口立刻失败而不是挂到超时。</summary>
    public Exception? ActivationError => _activationError;

    /// <summary>提交失败的根因；非 null 说明内存状态不可信，禁止再 flush。</summary>
    public Exception? CommitError => _commitError;

    public async ValueTask TellAsync(object message, CancellationToken ct)
    {
        EnsureStarted();
        ThrowIfUnavailable();
        RecordMailboxDepth();
        try
        {
            await _mailbox.Writer.WriteAsync(new TellItem(message), ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException($"Actor {Id} 已停止");
        }
    }

    /// <summary>投递前记一次积压深度：排队的是「还没轮到」的活，不是吞吐。</summary>
    private void RecordMailboxDepth()
    {
        if (_mailbox.Reader.CanCount)
            NexTsTelemetry.MailboxDepth.Record(_mailbox.Reader.Count);
    }

    public async ValueTask<TResp> AskAsync<TResp>(
        object message, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        EnsureStarted();
        ThrowIfUnavailable();
        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordMailboxDepth();
        try
        {
            await _mailbox.Writer.WriteAsync(new AskItem(message, tcs), ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException($"Actor {Id} 已停止");
        }

        var result = await tcs.Task
            .WaitAsync(timeout ?? _askTimeout, ct)
            .ConfigureAwait(false);
        return result is TResp typed ? typed : default!;
    }

    private void EnsureStarted()
    {
        // 第一次公开操作发生在派生构造完成后；构造期间不调用虚激活方法。
        lock (_startGate) _runTask ??= RunLoopAsync();
    }

    public async Task StopAsync()
    {
        await _stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_deactivated) return;
            EnsureStarted();
            _mailbox.Writer.TryComplete();
            await _runTask!.ConfigureAwait(false);
            // 提交失败过的实例绝不能再 flush：内存里那份状态可能比库多走了一步，
            // 停机时把它写回去，正好把「不确定」变成「确定写错了」。
            if (_activationError is null && _commitError is null)
            {
                await FlushAsync(CancellationToken.None).ConfigureAwait(false);
                if (_dirty)
                    throw _lastPersistError ?? new IOException($"Actor {Id} 最终落库未完成");
                await OnDeactivateAsync(CancellationToken.None).ConfigureAwait(false);
            }
            _deactivated = true;
            _stopCts.Dispose();
        }
        finally { _stopGate.Release(); }
    }
}
