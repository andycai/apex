using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using Apex.Diagnostics;
using Apex.Persistence;
using Apex.Time;
using Apex.Timers;

namespace Apex.Actors;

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

    /// <summary>
    /// 非阻塞投递：能立刻放进邮箱返回 true，放不进（邮箱满）返回 false，<b>永不等待</b>。
    /// <para>
    /// 存在的理由是「等待会传染」：定时器、广播、其他 Actor 的消息循环一旦走
    /// <see cref="TellAsync"/>，一个卡住的 Actor 就能让上游全部排队。这里的返回值把
    /// 「现在送不进去」交回给调用方，由它决定重试间隔——at-least-once 由调用方保证。
    /// </para>
    /// <para>
    /// 默认实现返回 false：只实现 <see cref="IActor"/> 的最小替身（测试里的假 Actor）
    /// 不必为此多写一行；但它一旦被定时器投递到，就会表现为「永远重试」。
    /// </para>
    /// </summary>
    bool TryTell(object message) => false;

    /// <summary>
    /// 当前正在处理的那条消息的开始时刻（<see cref="MonotonicTimer"/> 时间戳），0 = 空闲。
    /// 看门狗靠它判断「这个 Actor 是不是卡住了」，不看它就只能看日志里有没有心跳。
    /// </summary>
    long InFlightSince => 0;

    /// <summary>正在处理的消息类型名，没有则为 null。看门狗报告里带它，才能直接定位到 handler。</summary>
    string? InFlightMessage => null;

    /// <summary>
    /// 这份状态在存储侧占多少字节；-1 = 不知道（或该实现不报）。
    /// <para>
    /// 只在诊断端点里读：真序列化的实现每次调用都会分配一份完整字节数组。
    /// </para>
    /// </summary>
    int StateBytes => -1;

    /// <summary>
    /// 邮箱里排着的消息条数（不含正在处理的那条）。
    /// <para>
    /// 默认返回 -1 表示「这个实现不报」——把「不知道」报成 0 会让诊断端点显示一片健康，
    /// 而积压恰恰是唯一能在出事前看出苗头的东西。
    /// </para>
    /// </summary>
    int MailboxDepth => -1;
    ValueTask<TResp> AskAsync<TResp>(object message, TimeSpan? timeout = null, CancellationToken ct = default);
    Task StopAsync();

    /// <summary>
    /// 落库时要声明的任期（租约的 <c>Term</c>）。默认 <c>null</c> = 不设围栏。
    /// <para>
    /// 放在 <see cref="IActor"/> 上而不是 <see cref="ActorBase{TState}"/> 上：<see cref="ActorSystem"/>
    /// 只看得见接口，而围栏必须由容器在授予所有权时统一挂上——让每个业务 Actor 自己去拿租约，
    /// 结果一定是有的 Actor 挂了、有的没挂，而「没挂」不会报错，只会静默不受保护。
    /// </para>
    /// </summary>
    Func<long?>? Fence { get => null; set { } }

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
    /// <summary>
    /// 一次 Ask 的等待器：既是邮箱里的工作项，又是结果通道。用后回池。
    /// <para>
    /// 以前每个请求要一份 <see cref="AskItem"/> + 一份 <see cref="TaskCompletionSource{T}"/> +
    /// <c>Task.WaitAsync</c> 的 promise，实测合计约 455B（`.mozi/reports/2026-12-08-perf-and-slim.md`）。
    /// 现在只剩「超时计时器」这一层：CTS 与它的回调都在构造时建一次，之后只做 <c>CancelAfter</c> 重排（实测 0B）
    /// 与撤销，每次请求不再新造 promise。
    /// </para>
    /// <para>
    /// 四态语义（Queued / Started / Abandoned / Rejected）原样保留：它决定超时能不能安全重试，与结果通道无关。
    /// </para>
    /// </summary>
    private sealed record AskItem : WorkItem, IValueTaskSource<object?>
    {
        private const int Queued = 0, Started = 1, Abandoned = 2, Rejected = 3;

        private int _state;
        private int _completed;
        private ManualResetValueTaskSourceCore<object?> _core = new() { RunContinuationsAsynchronously = true };
        private Clock? _clock;
        private CancellationTokenRegistration _callerReg;
        private ActorBase<TState>? _owner;
        // 这次武装的代号：只有「还是这一代」的超时/取消才有权结束请求。0 = 已经结束。
        // 计时器回调可能在 disarm 之后才真正跑起来（TimerQueueTimer 不保证反过来），
        // 而等待器是池化的——没有这个代号，一次迟到的超时就会打在下一个请求头上。
        private long _arm;
        private long _nextArm;
        // 这一代武装用的代号：Detach 靠它判断「现在挂着的 timer 还是我这一发吗」。
        private long _curGen;

        public object Message { get; private set; } = null!;

        /// <summary>主循环取到它时调用；等待方已经放弃（超时/取消）就返回 false，消息不执行。</summary>
        public bool TryStart() => Interlocked.CompareExchange(ref _state, Started, Queued) == Queued;

        /// <summary>等待方放弃时调用；返回 false 说明它已经开始执行（结果未知），或已被拒绝（结果确定）。</summary>
        public bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Queued) == Queued;

        /// <summary>
        /// 不执行，直接以 <paramref name="error"/> 结束（激活失败清空邮箱、实例已封死）。
        /// 单独一个状态而不是借用 Started：等待方恰好在这时超时，据此知道「消息没执行」，
        /// 而不是误报「结果未知」——后者会让宿主把一次可以安全重试的失败钉进去重表。
        /// </summary>
        public void Reject(Exception error)
        {
            // 异常先落地再改状态：等待方看到 <see cref="WasRejected"/> 时一定能读到它，而不是被迫报「结果未知」。
            // 实例可能被复用（Reject 赢了 SetException 就照常回池），下一轮 Prepare 会把状态与这条原因一起复位，
            // 所以这里不必担心被抹掉。
            _rejection = error;
            if (Interlocked.CompareExchange(ref _state, Rejected, Queued) == Queued) SetException(error);
        }

        public bool WasRejected => Volatile.Read(ref _state) == Rejected;

        /// <summary>拒绝原因；<see cref="WasRejected"/> 为真时才有意义。</summary>
        public Exception? Rejection => _rejection;

        /// <summary>
        /// 结果（或失败）是这个 Actor 给的，而不是我们自己超时/取消给的。
        /// 超时之后靠它区分「结果未知，可能做过」和「恰好做完，照常交出结果」。
        /// </summary>
        public bool DeliveredByActor => Volatile.Read(ref _delivered) != 0;

        private int _delivered;
        private Exception? _rejection;

        public void SetResult(object? result) => Complete(result, null, fromActor: true);

        /// <summary>第二个人来设结果时静默丢弃，语义等同于原来的 <c>TrySetResult</c>/<c>TrySetException</c>。</summary>
        public void SetException(Exception error) => Complete(null, error, fromActor: true);

        /// <summary>超时或调用方取消：结果不是 Actor 给的，但这次等待结束了。</summary>
        private void Abort(Exception error) => Complete(null, error, fromActor: false);

        private void Complete(object? result, Exception? error, bool fromActor)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            if (fromActor) Volatile.Write(ref _delivered, 1);
            Interlocked.Exchange(ref _arm, 0);
            if (error is null) _core.SetResult(result);
            else _core.SetException(error);
        }

        public ValueTask<object?> WaitAsync() => new(this, _core.Version);

        /// <summary>从池里取出后重新装配。</summary>
        public void Prepare(object message, TimeSpan timeout, CancellationToken ct, ActorBase<TState> owner)
        {
            // 上一个请求的取消订阅必须先撤：覆盖 _callerReg 而不 Dispose 会留下一条永不撤销的订阅。
            _callerReg.Dispose();
            _callerReg = default;
            Message = message;
            _owner = owner;
            _state = Queued;
            _completed = 0;
            _delivered = 0;
            _rejection = null;
            _core.Reset();
            var gen = Interlocked.Increment(ref _nextArm);
            Volatile.Write(ref _arm, gen);
            Volatile.Write(ref _curGen, gen);
            // 上一个 Clock 已经放过炮：它永久处于已取消态，只能换一个（异常路径，不是快路）。
            if (_clock is null || _clock.IsBroken) _clock = new Clock(this);
            try
            {
                _clock.Arm(gen, timeout);
            }
            catch
            {
                // 负数的 timeout 会让 CancelAfter 抛 ArgumentOutOfRangeException：
                // 这时订阅已经挂着、实例也已经从池里取走了，不清掉就每犯一次漏一条。
                _callerReg.Dispose();
                _callerReg = default;
                _owner = null;
                owner.ReturnAsk(this);
                throw;
            }
            if (ct.CanBeCanceled)
                _callerReg = ct.Register(static (s, token) =>
                {
                    var (item, armed) = ((AskItem, long))s!;
                    if (Interlocked.CompareExchange(ref item._arm, 0, armed) != armed) return;
                    item.Abort(new OperationCanceledException("调用方取消了这次 Ask", token));
                }, (this, gen));
        }

        /// <summary>超时回调。消息在这里现建：快路上一次都不跑，不能为它每次请求拼字符串。</summary>
        private void TimeOut(long gen, Clock clock)
        {
            // 已经换过时钟 / 早就结束了：这次超时属于上一个请求，丢掉
            if (!ReferenceEquals(Volatile.Read(ref _clock), clock)) return;
            if (Interlocked.CompareExchange(ref _arm, 0, gen) != gen) return;
            Abort(new TimeoutException(
                $"Actor {_owner?.Id} 在超时内没有处理这条 {Message?.GetType().Name ?? "消息"}"));
        }

        /// <summary>撤销计时器与调用方取消订阅。等待方放弃但消息还在邮箱里时只做这一步。</summary>
        public void Detach()
        {
            _callerReg.Dispose();
            _callerReg = default;
            _clock?.Disarm(Volatile.Read(ref _curGen));
        }

        /// <summary>
        /// 把实例还给池子——<b>只有确定它已经离开邮箱时才能做</b>。
        /// 「确定」的判据只有两个：结果由 Actor/拒绝逻辑交付（那时工作项已经被主循环取走），
        /// 或者它是被拒绝的（清空邮箱时取走的）。超时/取消不是判据：那两条路上它还躺在邮箱里，
        /// 回池会让主循环下一次弹出时看到一条被复用的旧工作项（`Message` 已被清空）。
        /// </summary>
        public void Release()
        {
            Detach();
            // 结果不是 Actor/拒绝逻辑给的：它还在邮箱里，回池会让主循环下一次弹出时看到一条被复用的
            // 旧工作项（Message 已被清空）。交给 GC。
            if (!DeliveredByActor) return;
            // 先摘 owner 再入池：入池之后另一个线程随时可能 Rent 走它并写自己的 _owner，
            // 这时候再把 _owner 置空，抹掉的就是别人的请求。
            var owner = _owner;
            Message = null!;
            _owner = null;
            owner?.ReturnAsk(this);
        }

        public object? GetResult(short token)
        {
            try { return _core.GetResult(token); }
            finally { Release(); }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        /// <summary>
        /// 一次武装的计时器。CTS 与它的回调只建一次，之后每次请求只 <c>CancelAfter</c> 重排（实测 0B）；
        /// 真的放过炮以后这个对象作废，下一次请求换一个新的。
        /// </summary>
        private sealed class Clock
        {
            // 24.8 天以上一律当「不会超时」：CancelAfter 只收 int 毫秒。
            private const long MaxTimeoutMs = int.MaxValue - 1;

            private CancellationTokenSource _cts = new();
            private readonly AskItem _item;
            private long _gen;
            // Arm 与 Disarm 都改同一个 CTS 的 timer，必须串行：一次迟到的 Disarm 会把
            // 后来的请求刚排上的 timer 一起拆掉，那个请求就永远等不到超时。
            // 每实例一把（不跨请求共享），成本只是两次无竞争的 Monitor 进出。
            private readonly object _timerSync = new();
            // 这一次武装的截止时刻（MonotonicTimer 时间戳）。
            // 计时器回调不会告诉我们是哪一代排的队，只能靠时刻判断：「现在还没到点」就说明这一炮属于上一代。
            private long _deadline;
            // 这一次武装是「不会超时」：补炮时不能再把 long.MaxValue 换成毫秒。
            private bool _infinite;

            public Clock(AskItem item)
            {
                _item = item;
                Hook();
            }

            private void Hook() => _cts.Token.Register(static s => ((Clock)s!).Fire(), this);

            public bool IsBroken => _cts.IsCancellationRequested;

            public void Arm(long gen, TimeSpan timeout)
            {
                var infinite = timeout == Timeout.InfiniteTimeSpan || timeout.TotalMilliseconds >= MaxTimeoutMs;
                // 先写截止时刻、再写代号：Fire 读到新代号时截止时刻一定已经是新的，
                // 于是迟到的一炮不会被当成这一代的判决。
                lock (_timerSync)
                {
                    Volatile.Write(ref _deadline, infinite ? long.MaxValue : MonotonicTimer.DeadlineAfter(timeout));
                    _infinite = infinite;
                    Volatile.Write(ref _gen, gen);
                    // 这个 CTS 只可能被它自己的计时器取消；已被取消说明上一代的炮放过了，
                    // 在已取消的 CTS 上 CancelAfter 是空操作——这一代就没有计时器了，只能换一个。
                    if (_cts.IsCancellationRequested)
                    {
                        _cts = new CancellationTokenSource();
                        Hook();
                    }
                    _cts.CancelAfter(infinite ? Timeout.InfiniteTimeSpan : timeout);
                }
            }

            /// <summary>撤掉计时器。<paramref name="gen"/> 不是当前武装者时什么都不做——那个 timer 已经属于后来的请求。</summary>
            public void Disarm(long gen)
            {
                lock (_timerSync)
                {
                    if (Volatile.Read(ref _gen) != gen) return;
                    if (!_cts.IsCancellationRequested) _cts.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            }

            private void Fire()
            {
                var due = false;
                long gen = 0;
                lock (_timerSync)
                {
                    var late = MonotonicTimer.ElapsedMs(Volatile.Read(ref _deadline), MonotonicTimer.GetTimestamp());
                    if (late >= 0)
                    {
                        due = true;
                        // 代号在这里取：一旦出锁，_gen 可能已经被下一代的 Arm 改写，
                        // 那时候拿新代号去 TimeOut 就会用上一代的炮判死下一代（CAS 拦不住）。
                        gen = Volatile.Read(ref _gen);
                    }
                    else if (_cts.IsCancellationRequested)
                    {
                        // 没到点 = 这一炮是上一代排的队。但它已经取消了这个 CTS —— 而 Cancel() 会先拆掉
                        // 本 CTS 上排着的 timer，也就是说这一代刚排上的那一发已经被它带走了。
                        // 只 return 就等于「这一代没有计时器」：等待器只有超时这一个出口，丢了就是挂死。
                        // 所以必须在这里补一发；新 CTS 的取消源只有它自己的计时器，补完就收敛。
                        _cts = new CancellationTokenSource();
                        Hook();
                        _cts.CancelAfter(_infinite ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(-late));
                    }
                }
                // 回调放在锁外：它会一路走到 SetException 与续体调度，不该被计时器锁罩住。
                if (due) _item.TimeOut(gen, this);
            }
        }
    }
    // 定时落库也排进邮箱：State 的读写全部收敛到单 reader，避免定时器与业务并发
    private sealed record FlushItem : WorkItem;

    private readonly IStateRepository<TState> _repository;
    private readonly IClock _clock;
    private readonly Channel<WorkItem> _mailbox;
    // Ask 等待器的池：一个 Actor 同时只有少数几条在飞，池子大小就跟着并发度走。
    // 用 lock 而不是无锁栈：这块只在请求头尾进一次，锁竞争比分配更便宜。
    // 池子有硬上限：没有上限时它会跟着「历史最高并发」长，之后永远占着那块内存，
    // 而「历史最高并发」往往是一次抖动造成的，不是常态。超过上限的就直接丢掉让 GC 收。
    private const int AskPoolCap = 128;
    private readonly Stack<AskItem> _askPool = new();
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

    /// <summary>
    /// 跨 Actor 合批器；null = 每个 Actor 各自发一次写（默认，也是最不容易出错的形态）。
    ///
    /// <para>
    /// 合批只合并**发送**，不改变**完成**语义：Actor 仍然等到自己那条真的写成功才继续。
    /// 见 <see cref="Persistence.StateWriteBatcher{TState}"/> 的类注释。
    /// </para>
    /// </summary>
    private readonly Persistence.StateWriteBatcher<TState>? _writeBatcher;

    /// <summary>定时器入口；null = 宿主没配定时器服务，业务调用会拿到明确报错而不是静默不排。</summary>
    private readonly ITimerScheduler? _timers;
    private Exception? _lastPersistError;
    private long _version;
    private Exception? _activationError;
    // 与 _activationError 分开：激活失败是「没读到状态」，提交失败是「写没写进去不确定」。
    // 两者都必须封死实例，但只有后者禁止 StopAsync 再 flush 一次。
    private Exception? _commitError;
    private StateConflictException? _flushConflict;

    /// <summary>
    /// 待投递的外部副作用。落库前写 outbox、落库后投递、投递成功后删记录。
    /// 列表本身不入库（持久化在 outbox 集合里），所以它只是「本轮还没投完的」。
    /// </summary>
    private readonly List<OutboxOp> _pendingOps = new();

    private readonly IOutboxStore? _outbox;
    private readonly IOutboxSink? _outboxSink;

    /// <summary>outbox 序号分配器。见 <see cref="NextOpSequence"/>。</summary>
    private long _opSequence;

    public ActorId Id { get; }
    public DateTime LastActiveUtc { get; private set; }

    /// <summary>只给子类读；写入必须在 HandleAsync 内完成，避免外部并发改状态。</summary>
    protected TState State { get; private set; } = new();

    /// <summary>宿主是否配置了 outbox。业务据此决定要不要登记副作用，避免在没配的宿主上抛错。</summary>
    protected bool HasOutbox => _outbox is not null && _outboxSink is not null;

    /// <summary>真 = 本次激活用的是 <see cref="OnCreateDefault"/> 的默认值（库里没有这份状态）。</summary>
    protected bool IsNewState => _isNewState;

    /// <summary>
    /// 本次写入要声明的任期（租约的 <c>Term</c>）。<c>null</c> = 不设围栏。
    /// <para>
    /// 由 <see cref="ActorSystem"/> 在授予所有权时挂上，Actor 自己不关心租约怎么来的——
    /// 它只需要在每次落库时问一句「我现在是第几任」。做成委托而不是值，是因为每次落库都要现取：
    /// 缓存一次就等于在租约易手之后继续用旧任期写，而那正是围栏要拦的事。
    /// </para>
    /// </summary>
    public Func<long?>? Fence { get; set; }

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
        ITimerScheduler? timers = null,
        IOutboxStore? outbox = null,
        IOutboxSink? outboxSink = null,
        Persistence.StateWriteBatcher<TState>? writeBatcher = null)
    {
        Id = id;
        _repository = repository;
        _timers = timers;
        // 只配一半比不配更糟：业务以为副作用会投出去，实际永远躺在内存列表里。
        if ((outbox is null) != (outboxSink is null))
            throw new ArgumentException(
                "outbox 的存储与投递端必须同时配置或同时省略", nameof(outbox));
        _outbox = outbox;
        _outboxSink = outboxSink;
        _opSequence = clock.UtcNow.UtcTicks;
        // 构造期就把「仓储支持增量写、但状态类型没实现分区」这种错配挡住。
        // 放运行期的话，症状是「配置了增量写却一直没有效果」，没有任何报错。
        _partitioned = repository as IPartitionedStateRepository<TState>;
        if (_partitioned is not null && !typeof(IPartitionedState).IsAssignableFrom(typeof(TState)))
            throw new ArgumentException(
                $"仓储 {repository.GetType().Name} 要求状态类型实现 {nameof(IPartitionedState)}，但 {typeof(TState).Name} 没实现",
                nameof(repository));
        // 传了合批器但仓储不支持批量写，说明装配错了：合批器无法凭空变出别的写通道。
        // 静默退回单条写的话，性能问题会以「合批好像没生效」的形式存在很久。
        if (writeBatcher is not null && repository is not IPartitionedStateBatchWriter<TState>)
            throw new ArgumentException(
                $"传了合批器，但仓储 {repository.GetType().Name} 没实现 {nameof(IPartitionedStateBatchWriter<TState>)}",
                nameof(writeBatcher));
        _writeBatcher = writeBatcher;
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
    /// <summary>
    /// 这个幂等键是否已经落库过（含重启之前的）。命中就该跳过业务副作用。
    /// <para>
    /// 幂等键不在消息里（Apex 的帧头带 idem token，handler 看不到），所以这里不做「自动挡」，
    /// 由 handler 显式问一次——想自动挡就必须把 token 塞进每条消息，那会让协议为框架服务。
    /// </para>
    /// </summary>
    protected bool AlreadyApplied(long key)
        => State is IIdempotentState tracked
           && tracked.Ledger.Contains(key, _clock.UtcNow.UtcDateTime);

    /// <summary>
    /// 记一笔「这个键已经生效」。它写在状态对象里，因此与状态同一次 <see cref="SaveAsync"/> 落库：
    /// 状态写成功则键一定在，写失败则两者都不在（重放会真的重放，语义正确）。
    /// </summary>
    protected void RecordApplied(long key)
    {
        if (State is not IIdempotentState tracked) return;
        tracked.Ledger.Record(key, _clock.UtcNow.UtcDateTime);
        MarkDirty();
    }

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
        // 围栏：本次写入声明的任期（租约的 Term）。null = 不设围栏（单节点，或这块状态不归租约管）。
        // 每次落库现取，不用构造时那一次：租约可能在两次落库之间易手，取到旧值就等于没保护。
        long? fence = Fence?.Invoke();
        if (_partitioned is not null && !_dirtyAll && _dirtyPartitions.Count > 0
            && State is IPartitionedState partitioned)
        {
            // 按 Partitions 的声明顺序取，不按 HashSet 的枚举顺序：
            // 落库顺序会影响 bulkWrite 的批次划分，而 HashSet 的顺序不作保证。
            var dirty = new List<StatePartition>(_dirtyPartitions.Count);
            foreach (var partition in partitioned.Partitions)
                if (_dirtyPartitions.Contains(partition.Name)) dirty.Add(partition);

            if (dirty.Count > 0)
            {
                if (_writeBatcher is null)
                    return await _partitioned
                        .SavePartitionsAsync(key, State, _version, dirty, fence, ct).ConfigureAwait(false);

                // 合批路径还不支持围栏（每批里混着不同租约的状态，围栏要跟版本号一样进批量条件）。
                // 这里明确拒绝而不是把任期丢掉：丢掉任期等于「配了租约但写入不受保护」，
                // 而那正是围栏存在要防的事，且它在单机上跑得好好的，只有真出现双主时才暴露。
                if (fence is not null)
                    throw new NotSupportedException(
                        $"合批写入不支持围栏（Actor {Id}，任期 {fence}）：" +
                        "多节点部署请关掉写合批（StateWriteBatcher）或改用单文档状态仓储。");

                var outcome = await _writeBatcher
                    .SubmitAsync(new StateWrite<TState>(key, State, _version, dirty), ct).ConfigureAwait(false);
                // 合批把异常变成了结果值，但上层（CommitAsync / StopAsync）靠异常识别冲突，
                // 所以这里原样抛出并保留原始堆栈——换成 new 异常会让最关键的
                // 「期望 0 实际 1」这类信息只剩一句包装文本。
                if (outcome.Error is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(outcome.Error);
                return outcome.Version;
            }
        }

        return await _repository.SaveAsync(key, State, _version, fence, ct).ConfigureAwait(false);
    }

    /// <summary>写成功之后清脏标记。两条落库路径共用，少一处就会永久重写同一批分区。</summary>
    private void MarkPersisted()
    {
        _dirty = false;
        _dirtyAll = false;
        _dirtyPartitions.Clear();
        // 大小缓存也在这失效：两条落库路径共用同一个收口，漏掉它就会一直报落库前的那个数字。
        InvalidateStateBytes();
    }

    /// <summary>
    /// 把待投递的副作用写进 outbox，然后写状态。
    ///
    /// <para>
    /// 顺序不可颠倒：先写 outbox 再写状态，崩溃的两种结果都安全——
    /// 「outbox 写了、状态没写」时恢复会因版本没到而丢弃这笔（操作从未发生）；
    /// 「状态写了、记录没删」时恢复会重放一笔（消费端按 OpId 去重）。
    /// 反过来先写状态，则「状态写了、outbox 没写」会永久丢掉一笔副作用，且无从发现。
    /// </para>
    /// </summary>
    private async ValueTask<long> PersistAsync(CancellationToken ct)
    {
        if (_pendingOps.Count > 0 && _outbox is not null)
            await _outbox.SaveAsync(Id, _pendingOps, ct).ConfigureAwait(false);

        return await WriteStateAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 状态已经落库，把副作用投出去。**失败不上抛**：状态是好的，把 Actor 因为
    /// 「邮件服务暂时不通」判死，等于用一次下游抖动换一次数据不确定。
    /// 失败的那笔留在列表里，下一轮落库时重投；进程挂了则由启动恢复接手。
    /// </summary>
    private async ValueTask ApplyOutboxAsync(CancellationToken ct)
    {
        if (_outbox is null || _outboxSink is null) return;

        // 倒序删除：RemoveAt 会让后面的元素前移，正序会跳过下一个。
        for (int i = _pendingOps.Count - 1; i >= 0; i--)
        {
            var op = _pendingOps[i];
            if (!await TryApplyAsync(op, ct).ConfigureAwait(false)) continue;
            _pendingOps.RemoveAt(i);
        }
    }

    /// <summary>投一笔并删记录。返回 true 表示可以把它从待投递列表里去掉。</summary>
    private async ValueTask<bool> TryApplyAsync(OutboxOp op, CancellationToken ct)
    {
        try
        {
            await _outboxSink!.ApplyAsync(op, ct).ConfigureAwait(false);
            ApexTelemetry.OutboxApplied.Add(1);
        }
        catch (Exception ex)
        {
            op.Attempts++;
            op.LastError = ex.Message;
            ApexTelemetry.OutboxFailed.Add(1);
            OnOutboxError(op, ex);
            return false;
        }

        try
        {
            await _outbox!.DeleteAsync(Id, op.Id, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 删不掉就留着：重启后重放一次，消费端按 OpId 去重。
            // 这里**不能**把它从列表里去掉——去掉等于「投过但永远标记不了」，而恢复扫描会看到它。
            op.LastError = ex.Message;
            OnOutboxError(op, ex);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 登记一笔外部副作用，返回它的身份。下一次落库会先写 outbox 再写状态，
    /// 落库成功后立刻投递。
    /// </summary>
    /// <exception cref="InvalidOperationException">宿主没配置 outbox。</exception>
    protected OutboxOp EnqueueOutbox(string kind, byte[] payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        if (_outbox is null || _outboxSink is null)
            throw new InvalidOperationException(
                $"Actor {Id} 没有配置 outbox：宿主构造 ActorBase 时必须同时传入 IOutboxStore 与 IOutboxSink");

        var op = new OutboxOp
        {
            Id = new OpId(Id.ToString(), NextOpSequence()),
            Kind = kind,
            Payload = payload ?? Array.Empty<byte>(),
            // 「这次操作属于哪一版状态」：本次落库之后的版本号。见 OutboxOp.ExpectedVersion。
            ExpectedVersion = _version + 1,
            CreatedUtc = _clock.UtcNow.UtcDateTime,
        };
        _pendingOps.Add(op);
        return op;
    }

    /// <summary>
    /// 分配 outbox 序号：起点是时钟 tick，且严格单调。
    ///
    /// <para>
    /// 用 tick 而不是「从 1 开始数」：序号不落库，重启后从 1 重新数就会与库里残留的
    /// pending 记录撞号，消费端把新操作当成重复丢掉——静默少发一封邮件。
    /// 用 CAS 循环而不是单纯 <c>Interlocked.Increment</c>：<see cref="ManualClock"/> 下
    /// tick 不动（测试里时间只在 <c>Advance</c> 时前进），同时钟内连开两笔也要拿到不同号。
    /// </para>
    /// </summary>
    private long NextOpSequence()
    {
        long ticks = _clock.UtcNow.UtcTicks;
        while (true)
        {
            long current = Volatile.Read(ref _opSequence);
            long next = Math.Max(ticks, current + 1);
            if (Interlocked.CompareExchange(ref _opSequence, next, current) == current) return next;
        }
    }

    /// <summary>把序号推高，避免与刚恢复的记录撞号。</summary>
    private void BumpOpSequence(long sequence)
    {
        while (true)
        {
            long current = Volatile.Read(ref _opSequence);
            if (sequence <= current) return;
            if (Interlocked.CompareExchange(ref _opSequence, sequence + 1, current) == current) return;
        }
    }

    /// <summary>
    /// 投递失败（下游不可用）。默认什么也不做：副作用仍会重试，日志噪音留给宿主决定。
    /// </summary>
    protected virtual void OnOutboxError(OutboxOp op, Exception ex) { }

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
        var activity = ApexTelemetry.StartPersist(typeof(TState).Name, Id.ToString());
        try
        {
            _version = await PersistAsync(ct).ConfigureAwait(false);
            MarkPersisted();
            _lastPersistError = null;
            RecordPersist(startedAt, "ok");
            await ApplyOutboxAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RecordPersist(startedAt, "error");
            _lastPersistError = ex;
            _commitError = ex;
            PersistError?.Invoke(Id, ex);
            // 不确定的失败要报成「结果未知」而不是普通失败：库里可能已经写进去了，
            // 宿主把普通失败当成「没发生」放掉去重键，同一个 RequestId 的重发就会再做一遍。
            throw IsAmbiguousFailure(ex, ct)
                ? new ActorOutcomeUnknownException(Id, nameof(CommitAsync), ex)
                : ex;
        }
        finally
        {
            activity?.Dispose();
        }
    }

    /// <summary>
    /// 这次落库失败是不是「不确定写没写进去」。
    ///
    /// <para>
    /// 只有能从异常类型上断定「写没发生」的才算确定：版本冲突/围栏拒绝是库明确拒绝，
    /// 熔断器根本没发起往返，参数与反射类错误在写之前就抛了。其余（超时、IO、
    /// 认不出的驱动异常）都可能发生在「请求发出、响应没回来」之后——库那边可能已经落库。
    /// </para>
    /// <para>
    /// 调用方自己取消不算：handler 正在被放弃，响应不会回到客户端，客户端重连后重试
    /// 与「不确定」处置相同，而报成结果未知只会让宿主在停机路径上多缓存一帧。
    /// </para>
    /// </summary>
    private static bool IsAmbiguousFailure(Exception ex, CancellationToken ct)
    {
        if (ex is StateConflictException or StateFencedException) return false;
        if (ct.IsCancellationRequested && ex is OperationCanceledException) return false;
        return ex switch
        {
            Persistence.RepositoryUnavailableException => false,
            ArgumentException => false,
            // 包含 ObjectDisposedException：它们都在「发起写之前」就抛了。
            InvalidOperationException => false,
            NotSupportedException => false,
            _ => true,
        };
    }

    /// <summary>看门狗读的两个字段：只在主循环里写，读方无锁。</summary>
    private long _inFlightSince;
    private string? _inFlightMessage;

    public long InFlightSince => Volatile.Read(ref _inFlightSince);

    public string? InFlightMessage => Volatile.Read(ref _inFlightMessage);

    private static string Describe(WorkItem item) => item switch
    {
        TellItem tell => tell.Message.GetType().Name,
        AskItem ask => ask.Message.GetType().Name,
        _ => item.GetType().Name,
    };

    private static void RecordPersist(long startedAt, string outcome)
        => ApexTelemetry.PersistDuration.Record(
            MonotonicTimer.ElapsedMs(startedAt, MonotonicTimer.GetTimestamp()),
            new KeyValuePair<string, object?>("apex.kind", typeof(TState).Name),
            new KeyValuePair<string, object?>("apex.outcome", outcome));

    protected virtual ValueTask OnDeactivateAsync(CancellationToken ct) => ValueTask.CompletedTask;

    private async Task RunLoopAsync()
    {
        var ct = _stopCts.Token;
        // 这条 AsyncLocal 流进 handler 的每一次 await：handler 里调 ActorSystem.AskAsync
        // 因此知道「是我在等」，容器才判得出 A↔B 这种互相等待。
        var previousContext = ActorCallContext.Current;
        ActorCallContext.Current = Id;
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

            var tick = TickAsync(ct);

            await foreach (var item in _mailbox.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                // 封死的实例不再执行任何消息：它的改动落不了库，执行了只会让客户端以为成了，
                // 重启后一切回到原样。排队的 Ask 当场以封死原因失败——这是确定的失败，
                // 和「还在排队就被撤回」一样可以安全重试；Tell 本来就不回话，直接丢弃。
                if (_commitError is not null)
                {
                    if (item is AskItem sealedAsk) sealedAsk.Reject(CommitSealedException());
                    continue;
                }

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
                // 等待方已经放弃（超时/取消）的 Ask 不再执行：它的调用方已经拿到失败，
                // 再执行一遍就是「客户端以为没成、服务端其实做了」，重发会再做一次。
                if (item is AskItem pending && !pending.TryStart()) continue;
                LastActiveUtc = _clock.UtcNow.UtcDateTime;
                Volatile.Write(ref _inFlightSince, MonotonicTimer.GetTimestamp());
                Volatile.Write(ref _inFlightMessage, Describe(item));
                await RunItemAsync(item, ct).ConfigureAwait(false);
                // 收尾必须清掉：留着不清的后果是「已经处理完的 Actor」被看门狗当成卡死，
                // 于是一个真卡死的实例会淹没在一堆假警报里。
                Volatile.Write(ref _inFlightSince, 0);
            }

            _stopCts.Cancel(); // 让 tick 退出
            try { await tick.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        catch (OperationCanceledException) { }
        finally
        {
            ActorCallContext.Current = previousContext;
            // 任何出口都要封邮箱（含激活失败与主循环异常），否则 TryWrite 会一直「成功」
            _mailbox.Writer.TryComplete(_activationError);
            // 已经排进邮箱但还没人处理的 Ask 不能留到超时：当场全部失败掉。
            // 走独立的「已拒绝」状态而不是借用「已开始」：等待方恰好在这时放弃时，
            // 据它知道消息没有执行、可以安全重试，而不是收到「结果未知」、
            // 让宿主把一次根本没做的请求钉进去重表。
            var drainError = _activationError
                ?? (_commitError is not null ? CommitSealedException() : null)
                ?? new ObjectDisposedException($"Actor {Id} 已停止");
            while (_mailbox.Reader.TryRead(out var pending))
                if (pending is AskItem ask) ask.Reject(drainError);

            // 最终落库由 StopAsync 执行：失败必须传播，并允许保留原实例重试。
        }
    }

    /// <summary>
    /// 执行一条已取出的消息，异常只影响这一条。
    ///
    /// <para>
    /// 每条消息各自接住异常，而不是让一帧的失败逃到循环外：逃生意味着这一帧和之后
    /// 排队的所有 Ask 都不会被任何人设结果——等待方耗到超时，还会被误判成「结果未知」，
    /// 把一次根本没执行的请求钉进去重表。
    /// </para>
    /// </summary>
    private async ValueTask RunItemAsync(WorkItem item, CancellationToken ct)
    {
        try
        {
            // 定时器走独立钩子而不是塞进 HandleAsync：业务的 switch 分支里
            // 混进一个框架类型，会让每个 actor 都要写一条自己不该关心的 case，
            // 而漏写的 symptom 是运行期抛「未知 Actor 消息」。
            switch (item)
            {
                case TellItem { Message: OutboxReplay replay }:
                    await ApplyReplayedAsync(replay, ct).ConfigureAwait(false);
                    return;
                case TellItem { Message: TimerFired fired }:
                    await OnTimerAsync(fired, ct).ConfigureAwait(false);
                    return;
                default:
                    object? result = await HandleAsync(GetMessage(item), ct).ConfigureAwait(false);
                    if (item is AskItem ask) ask.SetResult(result ?? null!);
                    return;
            }
        }
        catch (Exception ex)
        {
            if (item is AskItem failed)
            {
                // 结果通道不再是一份 Task：异常存在 ManualResetValueTaskSourceCore 里，
                // 没读者就没人读，不会冒成进程级 UnobservedTaskException。
                // （以前这里必须 `_ = tcs.Task.Exception;` 手动标已观察，因为 WaitAsync 超时后会把续体摘掉。）
                failed.SetException(ex);
            }
            // Tell 的异常不吞掉业务问题，交给 Error 钩子由宿主记录
            OnHandlerError(ex);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        try
        {
            // 首轮错开一点：一次重启会让成百上千个 actor 在同一刻一起落库
            //（症状是「重启后头 5 秒 Mongo 被打满，然后自己恢复」）。
            // 错开量取 [0, 周期)，之后恢复固定周期——落库间隔的平均值不变。
            //
            // 计时器必须在推迟之后再建：PeriodicTimer 的相位在构造那一刻就钉死了，
            // 先建后等只会把「等待」塞进第一个周期里，所有 actor 仍然会在 1×周期 处撞在一起。
            var jitter = Random.Shared.NextDouble() * _persistInterval.TotalMilliseconds;
            if (jitter >= 1) await Task.Delay(TimeSpan.FromMilliseconds(jitter), ct).ConfigureAwait(false);

            using var timer = new PeriodicTimer(_persistInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { await _mailbox.Writer.WriteAsync(new FlushItem(), ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is ChannelClosedException or ObjectDisposedException) { break; }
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
        var activity = ApexTelemetry.StartPersist(typeof(TState).Name, Id.ToString());
        try
        {
            _version = await PersistAsync(ct).ConfigureAwait(false);
            MarkPersisted();
            _lastPersistError = null;
            RecordPersist(startedAt, "ok");
            await ApplyOutboxAsync(ct).ConfigureAwait(false);
        }
        catch (StateConflictException ex)
        {
            RecordPersist(startedAt, "conflict");
            _lastPersistError = ex;
            _flushConflict = ex;
            // 别人已经写下了更新的版本：这份内存状态从此不可信，再写也永远写不进去。
            // 和行内提交失败同一个处置——封死实例，让容器换掉它、下一次请求从库重载。
            // 只停掉周期重试而照常服务，等于继续回成功、改动全部在回收时丢掉。
            _commitError ??= ex;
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

    /// <summary>
    /// 启动恢复：库里残留的待投递记录，由属主决定生死。
    /// 判据是 <see cref="OutboxOp.ExpectedVersion"/> 与当前状态版本——
    /// 状态没落库说明那笔操作从未发生，直接删掉，绝不可补发。
    /// </summary>
    private async ValueTask ApplyReplayedAsync(OutboxReplay replay, CancellationToken ct)
    {
        if (_outbox is null || _outboxSink is null) return;

        foreach (var op in replay.Ops)
        {
            BumpOpSequence(op.Id.Sequence);

            if (_version < op.ExpectedVersion)
            {
                ApexTelemetry.OutboxDiscarded.Add(1);
                await _outbox.DeleteAsync(Id, op.Id, ct).ConfigureAwait(false);
                continue;
            }

            if (await TryApplyAsync(op, ct).ConfigureAwait(false))
                _pendingOps.Remove(op);
        }
    }

    protected virtual void OnHandlerError(Exception ex) { }

    private void ThrowIfUnavailable()
    {
        if (_activationError is not null)
            throw new InvalidOperationException($"Actor {Id} 激活失败，已停止", _activationError);
        if (_commitError is not null) throw CommitSealedException();
    }

    /// <summary>
    /// 「这个实例已废」的统一说法。等待方据此知道消息没有执行——不是「结果未知」，
    /// 可以安全重试（重试会由容器换上的新实例从库重载后处理）。
    /// </summary>
    private InvalidOperationException CommitSealedException()
        => new($"Actor {Id} 提交失败，内存与库可能已不一致，已停止服务（等待从库重载）", _commitError);

    public Exception? LastPersistError => _lastPersistError;

    /// <summary>激活失败的根因；非 null 说明这个 Actor 已废，所有入口立刻失败而不是挂到超时。</summary>
    /// <summary>
    /// 邮箱积压条数。有界 Channel 支持 Count，所以这里是直接读，不用自己记账
    /// （自己记账的版本在 TryWrite 失败、通道关闭、消费异常三条路径上都会漂）。
    /// </summary>
    public int MailboxDepth => _mailbox.Reader.Count;

    /// <summary>
    /// 状态在存储侧的字节数。激活失败或尚未加载时返回 -1：
    /// 那时 <see cref="State"/> 还是空的，报 0 会让「谁在占内存」的答案偏向错误的 Actor。
    /// </summary>
    /// <summary>
    /// 状态字节数的缓存有效期。30s：比一次人工排查的点击间隔长，
    /// 比「状态已经长了一倍」的演化时间短——诊断要的是量级，不是逐帧精度。
    /// </summary>
    private static readonly long StateBytesTtlMs = 30_000;

    /// <summary>上次算出来的字节数与它的时刻戳（<see cref="MonotonicTimer"/>，0 = 还没算过）。</summary>
    private int _stateBytesCache;
    private long _stateBytesStamp;

    public int StateBytes
    {
        get
        {
            if (ActivationError is not null || CommitError is not null) return -1;

            long now = MonotonicTimer.GetTimestamp();
            long stamp = Volatile.Read(ref _stateBytesStamp);
            if (stamp != 0 && MonotonicTimer.ElapsedMs(stamp, now) < StateBytesTtlMs)
                return Volatile.Read(ref _stateBytesCache);

            // 缓存的意义在于「刷新一次诊断页不会自己把自己拖慢」：
            // Mongo/MySQL 的实现每次都要完整序列化一份状态，2000 个 Actor × 100KB 就是 200MB 分配。
            int bytes;
            try { bytes = _repository.EstimateBytes(StateKey.Of(Id), State); }
            catch (Exception) { bytes = -1; }   // 诊断不许把服务弄挂

            Volatile.Write(ref _stateBytesCache, bytes);
            Volatile.Write(ref _stateBytesStamp, now);
            return bytes;
        }
    }

    /// <summary>落库成功后让缓存失效：刚写出去的状态大小变了，别拿旧数字骗排查的人。</summary>
    private void InvalidateStateBytes() => Volatile.Write(ref _stateBytesStamp, 0);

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

    /// <summary>
    /// 非阻塞投递。与 <see cref="TellAsync"/> 的唯一差别是「邮箱满怎么办」：这里直接返回 false，
    /// 不排队等。激活失败 / 提交失败的实例一律返回 false——它们的内存状态已被判为不可信，
    /// 再往里塞消息只会让一个废掉的实例看起来还在干活。
    /// </summary>
    public bool TryTell(object message)
    {
        if (ActivationError is not null || CommitError is not null) return false;
        RecordMailboxDepth();
        try
        {
            return _mailbox.Writer.TryWrite(new TellItem(message));
        }
        catch (ChannelClosedException)
        {
            return false;
        }
    }

    /// <summary>投递前记一次积压深度：排队的是「还没轮到」的活，不是吞吐。</summary>
    private void RecordMailboxDepth()
    {
        if (_mailbox.Reader.CanCount)
            ApexTelemetry.MailboxDepth.Record(_mailbox.Reader.Count);
    }

    private AskItem RentAsk(object message, TimeSpan timeout, CancellationToken ct)
    {
        AskItem item;
        lock (_askPool) item = _askPool.Count > 0 ? _askPool.Pop() : new AskItem();
        item.Prepare(message, timeout, ct, this);
        return item;
    }

    private void ReturnAsk(AskItem item)
    {
        lock (_askPool)
        {
            if (_askPool.Count < AskPoolCap) _askPool.Push(item);
        }
    }

    public async ValueTask<TResp> AskAsync<TResp>(
        object message, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        EnsureStarted();
        ThrowIfUnavailable();
        var item = RentAsk(message, timeout ?? _askTimeout, ct);
        RecordMailboxDepth();
        try
        {
            await _mailbox.Writer.WriteAsync(item, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            // 没投进邮箱：它在队列里根本不存在，还池安全
            item.Release();
            throw new ObjectDisposedException($"Actor {Id} 已停止");
        }
        catch
        {
            item.Release();
            throw;
        }

        object? result;
        try
        {
            // 超时/取消由等待器自己的计时器与 <paramref name="ct"/> 订阅完成，不再包一层 Task.WaitAsync：
            // 那一层每个请求要多一份 promise + 定时器节点（实测 ~231B），而且超时之后要额外操心
            // 「源任务的异常还有没有人观察」。这里的异常直接进 ManualResetValueTaskSourceCore，
            // 没人读也不会变成进程级 UnobservedTaskException。
            result = await item.WaitAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // 还在排队：撤回它，消息永远不会执行，调用方可以放心重试。
            // 不还池：它还在邮箱里，回池会让「旧队列项」和「新请求」共用一个实例。
            // 这一条就交给 GC（超时是异常路径，不值得为它引入所有权协议）。
            if (item.TryAbandon())
            {
                item.Detach();   // 还躺在邮箱里：撤订阅即可，回池要等主循环真的取走它（它已经不会执行了）
                throw;
            }
            // 被拒绝（激活失败清空邮箱、实例已封死）：它没有执行，失败是确定的，原样抛出那里存下的异常。
            // 必须判在「结果未知」之前：拒绝与超时相撞时 _delivered 仍是 0，先判未知就会把确定
            // 没执行的消息报成「可能做过」，让宿主把它钉进去重表。
            if (item.WasRejected) ExceptionDispatchInfo.Capture(item.Rejection ?? ex).Throw();
            // 撤回失败 = 主循环已经取走它。还没做完：可能成功也可能失败，
            // 当成「没发生」去重试就是扣两次款——必须让调用方知道「结果未知」。
            if (!item.DeliveredByActor)
                throw new ActorOutcomeUnknownException(Id, message, ex);
            // 恰好做完，或 handler 自己抛了超时/取消：这条异常就是这家 Actor 给的答复，原样交出去。
            // 不能在这里再 Consume 一次——等待器的 GetResult 已经 Release 过它，再取一次会把同一个
            // 实例往池里塞两次。
            throw;
        }
        return result switch
        {
            TResp typed => typed,
            null when default(TResp) is null => default!,
            _ => throw new InvalidCastException(
                $"Actor {Id} 对 {message.GetType().Name} 的应答是 {result?.GetType().Name ?? "null"}，调用方期望 {typeof(TResp).Name}"),
        };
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
            else if (_flushConflict is { } conflict && _dirty)
            {
                // 因版本冲突被封死、手上还有没写下去的改动：它们永远写不进去了（库里是别人更新的版本）。
                // 封死只是不再服务，不等于这些改动不存在——停机不能报成功（[18]）。
                throw conflict;
            }
            _deactivated = true;
            _stopCts.Dispose();
        }
        finally { _stopGate.Release(); }
    }
}
