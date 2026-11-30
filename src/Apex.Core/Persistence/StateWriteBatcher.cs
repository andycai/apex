
namespace Apex.Persistence;

/// <summary>
/// 跨 Actor 的落库合批：Actor 提交前领一张"批票"，攒够一批由一个人一起写。
///
/// <para>
/// <b>要解决的问题是连接池而不是带宽</b>。实测 2000 个 Actor 每 5 秒各发一次
/// <c>bulkWrite</c>，每次只带 2.2 个文档：Mongo 连接池（默认 100）被这种"一个文档的批次"
/// 占满，超出的写直接失败（<c>MongoWaitQueueFullException</c>，实测 12748 条），
/// 而失败是静默的——那一轮的状态没落库，写放大统计反而更漂亮。
/// 把 64 个 Actor 的写合成一次 <c>bulkWrite</c>，往返次数与并发占用同时降两个数量级。
/// </para>
///
/// <para>
/// <b>为什么语义定成"仍然写成功才算"</b>（而不是"进队列就算"）：outbox 的全部价值依赖
/// "状态写完 → 才投副作用"这个顺序可见性。若提交变成"进了共享队列就算完"，
/// Actor 会在状态还没落库时就投副作用，崩溃后重放判据（版本号）就失效了。
/// 所以这里只合并<b>发送</b>，不改变<b>完成</b>的语义：每个 Actor 仍然等到
/// 自己那条真的写成功（或明确失败）才继续。
/// </para>
///
/// <para>
/// <b>窗口必须小</b>：默认 2ms。合批窗口是纯人为延迟——它直接加在每次落库的延迟上，
/// 而落库又在 Actor 邮箱的串行执行路径里（回包前必须先落库）。2ms 换来 64 倍往返压缩，
/// 再大就变成拿玩家可感知的延迟换吞吐了。
/// </para>
/// </summary>
public sealed class StateWriteBatcher<TState>
    where TState : class, new()
{
    private readonly IPartitionedStateBatchWriter<TState> _writer;
    private readonly int _maxBatchSize;
    private readonly TimeSpan _window;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly List<Pending> _pending = new();

    private int _scheduledFlushes;

    /// <summary>当前那个「等窗口」的取消源，只为了让满批能把它催醒。</summary>
    private CancellationTokenSource? _delaySource;
    private long _batches;
    private long _writes;
    private long _maxBatch;
    private long _failedWrites;
    private volatile bool _disposed;

    public StateWriteBatcher(IPartitionedStateBatchWriter<TState> writer, StateWriteBatcherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writer = writer;
        var settings = options ?? new StateWriteBatcherOptions();
        if (settings.MaxBatchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options),
                $"合批上限必须大于 0，实际 {settings.MaxBatchSize}。为 0 会让每张批票都立刻触发，合批等于没做。");
        if (settings.Window < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), $"合批窗口不能为负，实际 {settings.Window}。");

        _maxBatchSize = settings.MaxBatchSize;
        _window = settings.Window;
    }

    /// <summary>已发出多少次批量写。合批是否生效看它而不是看猜。</summary>
    public long Batches => Interlocked.Read(ref _batches);

    /// <summary>经过合批写入的 Actor 次数。理想值是 <see cref="Batches"/> 的 <c>MaxBatchSize</c> 倍。</summary>
    public long Writes => Interlocked.Read(ref _writes);

    /// <summary>单批最大条数（实测值，不是配置值）。</summary>
    public long MaxBatch => Interlocked.Read(ref _maxBatch);

    /// <summary>失败条数（含版本冲突）。上升即「写放大变好看了」的同义词，必须盯着。</summary>
    public long FailedWrites => Interlocked.Read(ref _failedWrites);

    /// <summary>
    /// 提交一次写，等到它真的写成功（或明确失败）才返回。
    ///
    /// <para>
    /// <b>这条等待不接受取消</b>（<paramref name="ct"/> 保留只为调用点不用改签名）。
    /// 一开始我让它接受取消，理由是"放弃等待不影响这条会不会被写，而调用方拿到取消后会
    /// 换实例、下次从库重载，所以安全"。实测三轮基准把这个理由证伪了：
    /// 取消之后 Actor 的版本号停在旧值，它**并没有换实例**，而是用同一个旧版本号再提交一次，
    /// 于是同一份写同时在途两份——先到的那份成功把库推到版本 1，后到的那份
    /// 撞成 `版本冲突：期望 0，实际 1`，一个预载周期里 48 个 Actor 中招，
    /// 停机时 `StopAllAsync` 把 15 个收成 `AggregateException` 直接把进程打成 134。
    /// </para>
    ///
    /// <para>
    /// 也就是说"放弃等待"从来不是免费的：它把一次真实的写变成一个 Actor 眼里的失败，
    /// 而 Actor 对失败的反应是重试，不是放弃。既然这条写已经不可撤回地进了批，
    /// 那唯一安全的做法就是等它的真实结果——批次延迟由窗口上限兜着，等得起。
    /// </para>
    /// </summary>
    public Task<StateWriteOutcome> SubmitAsync(in StateWrite<TState> write, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = ct;   // 见方法注释：等待不可取消

        var pending = new Pending(write);
        bool full;
        lock (_gate)
        {
            _pending.Add(pending);
            full = _pending.Count >= _maxBatchSize;
        }

        // 满批立刻发；没满就等窗口。两者都只排一次，否则 2000 个 Actor 会排出 2000 个定时器。
        ScheduleFlush(full ? TimeSpan.Zero : _window);
        return pending.Outcome.Task;
    }

    /// <summary>
    /// 把积压的写全部发出去。停机与自测用；运行期不需要手工调。
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                Pending[] batch;
                lock (_gate)
                {
                    if (_pending.Count == 0) return;
                    batch = TakeAll(_maxBatchSize);
                }

                await WriteBatchAsync(batch, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// <summary>停机时调用：先排空，再拒绝新提交。</summary>
    public async Task DisposeAsync()
    {
        if (_disposed) return;
        await FlushAsync().ConfigureAwait(false);
        _disposed = true;
        _flushGate.Dispose();
    }

    private void ScheduleFlush(TimeSpan delay)
    {
        // 只允许一个待触发的 flush：它会拿走当时列表里的全部条目，
        // 所以再排一个只会多一次空跑。用 CAS 而不是锁，因为这条路径在每帧的落库里。
        if (Interlocked.CompareExchange(ref _scheduledFlushes, 1, 0) != 0)
        {
            // 已经有一个 flush 在等窗口，而这次要的是「立刻」——必须把它催醒。
            // 不催的话满批要等满一个窗口：实测窗口 500ms 时，凑满一批仍耗 502ms。
            // 而落库在 Actor 邮箱的串行路径上，那 500ms 是写死的回包延迟。
            if (delay <= TimeSpan.Zero) UrgeFlush();
            return;
        }

        var delaySource = new CancellationTokenSource();
        Volatile.Write(ref _delaySource, delaySource);
        _ = Task.Run(() => ScheduledFlushAsync(delay, delaySource));
    }

    /// <summary>把等窗口的那个 flush 立刻叫醒。已经醒了/正在写的时候调用是空操作。</summary>
    private void UrgeFlush()
    {
        var delaySource = Volatile.Read(ref _delaySource);
        if (delaySource is null) return;
        try { delaySource.Cancel(); }
        catch (ObjectDisposedException) { /* 那边已经醒来并收拾干净了 */ }
    }

    private async Task ScheduledFlushAsync(TimeSpan delay, CancellationTokenSource delaySource)
    {
        bool leftover = false;
        int leftoverCount = 0;
        try
        {
            if (delay > TimeSpan.Zero)
            {
                try { await Task.Delay(delay, delaySource.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { /* 被满批催醒：立刻写 */ }
            }

            await _flushGate.WaitAsync().ConfigureAwait(false);
            try
            {
                Pending[] batch;
                lock (_gate)
                {
                    if (_pending.Count == 0) return;
                    batch = TakeAll(_maxBatchSize);
                }

                // 后台 flush 不带调用方的 ct：它服务的是整批，不属于某一条请求。
                await WriteBatchAsync(batch, CancellationToken.None).ConfigureAwait(false);

                // 写的过程中又有人提交了：再排一次，否则这批新条目要等到下一次提交才被带走。
                // 写的过程中又有人提交了：这一轮的条目已经等过一次窗口，但新来的是刚到的。
                // 所以下一轮按窗口重新攒——只有积压本身已经满批时才立刻发。
                // 早期这里无条件用零延迟接力，结果是自旋：每轮只带走 1 条、永不回窗口，
                // 实测窗口放到 20ms 时平均批大小反而只有 1.8（比窗口 2ms 的 2.3 还小），
                // 合批变成了纯粹的额外往返。
                lock (_gate)
                {
                    leftoverCount = _pending.Count;
                    leftover = leftoverCount > 0;
                }
            }
            finally
            {
                _flushGate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // 停机竞态：Dispose 已经排空并关掉了信号量，这里什么都不用做。
        }
        finally
        {
            // 先摘掉取消源再放开标志：顺序反了，下一次提交可能催到一个已释放的源。
            if (ReferenceEquals(Volatile.Read(ref _delaySource), delaySource))
                Volatile.Write(ref _delaySource, null);
            delaySource.Dispose();
            Interlocked.Exchange(ref _scheduledFlushes, 0);
        }

        // 接力必须放在 finally 之后：ScheduleFlush 要重新抢 _scheduledFlushes，
        // 在 finally 之前抢会被自己占着的那一位挡住。
        if (leftover) ScheduleFlush(leftoverCount >= _maxBatchSize ? TimeSpan.Zero : _window);
    }

    /// <summary>
    /// 取走最多 <paramref name="limit"/> 条。
    ///
    /// <para>
    /// <b>必须切块，不能一把取走全部。</b>一开始这里是 <c>ToArray()</c> + <c>Clear()</c>，
    /// 平时积压小看不出问题；停机时 2064 个 Actor 同时交最后一次写，于是变成
    /// 一次 bulkWrite 装 4400 个文档、约 600MB，直接撞 5s 操作超时 →
    /// 每个 Actor 收到一条 <c>TaskCanceledException</c> → <c>StopAllAsync</c> 聚合成
    /// <c>AggregateException</c> → 进程 exit=134。同一批数据按 64 切块则每次约 140 个文档。
    /// </para>
    /// </summary>
    private Pending[] TakeAll(int limit)
    {
        int take = _pending.Count <= limit ? _pending.Count : limit;
        var batch = new Pending[take];
        _pending.CopyTo(0, batch, 0, take);
        _pending.RemoveRange(0, take);
        if (batch.Length > Interlocked.Read(ref _maxBatch))
            Interlocked.Exchange(ref _maxBatch, batch.Length);
        return batch;
    }

    private async Task WriteBatchAsync(Pending[] batch, CancellationToken ct)
    {
        if (batch.Length == 0) return;

        // 没有脏分区的写不发给存储：它必然回「什么都没写」，而版本号只能由真实写入推进。
        // 拦在这里既省一次往返，也让「空写不该推进版本」这条语义只有一个实现点。
        var active = new List<int>(batch.Length);
        for (int i = 0; i < batch.Length; i++)
        {
            var write = batch[i].Write;
            if (write.Dirty.Count == 0)
            {
                Interlocked.Increment(ref _writes);
                batch[i].Outcome.TrySetResult(StateWriteOutcome.Success(write.ExpectedVersion));
            }
            else active.Add(i);
        }
        if (active.Count == 0) return;

        Interlocked.Increment(ref _batches);

        var writes = new StateWrite<TState>[active.Count];
        for (int i = 0; i < active.Count; i++) writes[i] = batch[active[i]].Write;

        StateWriteOutcome[] outcomes;
        try
        {
            outcomes = await _writer.SaveBatchAsync(writes, ct).ConfigureAwait(false);
            // 只能和「真正发出去的」比：空写在上面已经剔掉了。以前拿整批长度比，
            // 一批里只要混进一条空写就必然不等，再按整批长度去索引只含真写的数组——越界，
            // 真写的等待永远没人完成，它的 Actor 卡在一个不可取消的提交上。
            if (outcomes.Length != writes.Length)
            {
                // 长度不匹配时不能猜对应关系：错配会把 A 的新版本号发给 B。
                throw new InvalidOperationException(
                    $"批量写返回了 {outcomes.Length} 条结果，而提交了 {writes.Length} 条——无法判断谁对应谁。");
            }
        }
        catch (Exception ex)
        {
            // 只有「整批连不上库」会走到这里；单条失败应当由实现方放进 outcome。
            outcomes = new StateWriteOutcome[writes.Length];
            for (int i = 0; i < writes.Length; i++)
                outcomes[i] = StateWriteOutcome.Failure(writes[i].ExpectedVersion, ex);
        }

        for (int i = 0; i < active.Count; i++)
        {
            Interlocked.Increment(ref _writes);
            if (!outcomes[i].Succeeded) Interlocked.Increment(ref _failedWrites);
            batch[active[i]].Outcome.TrySetResult(outcomes[i]);
        }
    }

    /// <summary>一条排队的写：请求 + 等结果的信箱。</summary>
    private sealed class Pending
    {
        public Pending(in StateWrite<TState> write)
        {
            Write = write;
            // RunContinuationsAsynchronously：唤醒的是一堆 Actor 邮箱循环，
            // 内联执行会让"写最后一个的人"替所有人跑后续业务，串行执行就直接退化了。
            Outcome = new TaskCompletionSource<StateWriteOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public StateWrite<TState> Write { get; }

        public TaskCompletionSource<StateWriteOutcome> Outcome { get; }
    }
}

/// <summary>合批参数。默认值就是推荐值，改之前先看 <see cref="StateWriteBatcher{TState}"/> 的类注释。</summary>
public sealed class StateWriteBatcherOptions
{
    /// <summary>
    /// 一批最多带走多少个 Actor 的写。默认 64：
    /// 它要大于 Mongo 连接池的并发能力才会真正压住排队，又要小到单批 <c>bulkWrite</c>
    /// 不会因为一个文档卡住而拖住太多人等它。
    /// </summary>
    public int MaxBatchSize { get; init; } = 64;

    /// <summary>
    /// 攒批窗口。默认 2ms：这段时间是纯人为延迟，直接加在每次落库上，
    /// 而落库在 Actor 邮箱的串行路径里（回包前必须先落库）。
    /// </summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromMilliseconds(2);
}
