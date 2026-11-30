using System.Diagnostics;
using Apex.Actors;
using Apex.Persistence;
using Apex.Time;

namespace Apex.Demo;

/// <summary>
/// 跨 Actor 落库合批（B 方案）的语义断言。
///
/// <para>
/// <b>为什么要专门测这个</b>：合批改的是「提交」这条路径的时序，而它的失败模式全是静默的——
/// 少写一批只会让状态晚一次落库、把窗口设成 0 会让合批退化成单条写、
/// 一条冲突被当成整批失败会让 64 个 Actor 一起白等。
/// 这些都不会让任何业务测试变红，只会让线上的写放大/延迟数字慢慢变差。
/// </para>
///
/// <para>
/// 这里用假批量写器而不是 Mongo：要断言的是「一批几条、错误怎么分配、版本号怎么变」，
/// 与数据库无关；带数据库的验证在 <c>scripts/verify.sh</c> 的仓储实测与基准里。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task WriteBatchAsync()
    {
        await BatchCoalescesWithinWindowAsync().ConfigureAwait(false);
        await BatchFiresImmediatelyWhenFullAsync().ConfigureAwait(false);
        await BatchIsolatesSingleFailureAsync().ConfigureAwait(false);
        await BatchPropagatesWholeFailureAsync().ConfigureAwait(false);
        await BatchSkipsCleanWritesAsync().ConfigureAwait(false);
        await BatchMixedCleanAndDirtyAsync().ConfigureAwait(false);
        await BatchFlushDrainsWithoutWaitingAsync().ConfigureAwait(false);
        await BatchWaitIsNotCancellableAsync().ConfigureAwait(false);
        await BatchChunksBacklogAsync().ConfigureAwait(false);
        await BatchAccumulatesAcrossWindowAsync().ConfigureAwait(false);
        BatchRejectsMismatchedRepository();
    }

    /// <summary>窗口内的多条提交必须合并成一次写。</summary>
    private static async Task BatchCoalescesWithinWindowAsync()
    {
        var writer = new FakeBatchWriter();
        await using var batcher = new StateWriteBatcher<BatchTestState>(writer,
            new StateWriteBatcherOptions { MaxBatchSize = 64, Window = TimeSpan.FromMilliseconds(50) });

        var tasks = new Task<StateWriteOutcome>[8];
        for (int i = 0; i < tasks.Length; i++)
            tasks[i] = batcher.SubmitAsync(MakeWrite(i));

        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        CheckEq("[85] 窗口内 8 条提交合并成 1 次写", writer.Calls, 1);
        CheckEq("[85] 这 1 次写带走了 8 条", writer.MaxBatch, 8);
        Check("[85] 每条都拿到成功结果", Array.TrueForAll(outcomes, o => o.Succeeded));
        CheckEq("[85] 返回值是期望版本 + 1", outcomes[0].Version, 8);   // MakeWrite(0) 的期望版本是 7
    }

    /// <summary>满批不等窗口：落库在 Actor 邮箱的串行路径上，多等一个窗口就是多等一次延迟。</summary>
    private static async Task BatchFiresImmediatelyWhenFullAsync()
    {
        var writer = new FakeBatchWriter();
        await using var batcher = new StateWriteBatcher<BatchTestState>(writer,
            // 窗口 500ms：若满批还要等窗口，这条断言会超时。
            new StateWriteBatcherOptions { MaxBatchSize = 4, Window = TimeSpan.FromMilliseconds(500) });

        var started = Stopwatch.GetTimestamp();
        var tasks = new Task<StateWriteOutcome>[4];
        for (int i = 0; i < tasks.Length; i++)
            tasks[i] = batcher.SubmitAsync(MakeWrite(i));
        await Task.WhenAll(tasks).ConfigureAwait(false);
        double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        CheckEq("[85] 凑满一批就发，不等窗口（1 次写 / 4 条）", writer.MaxBatch, 4);
        Check($"[85] 满批耗时 {elapsedMs:F0}ms 远小于窗口 500ms", elapsedMs < 300);
    }

    /// <summary>一条版本冲突不能让同批其余人白等——否则一次冲突会放大成 64 次超时。</summary>
    private static async Task BatchIsolatesSingleFailureAsync()
    {
        var writer = new FakeBatchWriter { ConflictAt = 1 };
        await using var batcher = new StateWriteBatcher<BatchTestState>(writer,
            new StateWriteBatcherOptions { MaxBatchSize = 16, Window = TimeSpan.FromMilliseconds(20) });

        var tasks = new Task<StateWriteOutcome>[3];
        for (int i = 0; i < tasks.Length; i++)
            tasks[i] = batcher.SubmitAsync(MakeWrite(i));
        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        CheckEq("[85] 冲突只影响那一条", outcomes[1].Error is StateConflictException, true);
        Check("[85] 同批其余两条成功", outcomes[0].Succeeded && outcomes[2].Succeeded);
        CheckEq("[85] 冲突那条的版本没有推进", outcomes[1].Version, 8);      // MakeWrite(1) 期望 8
        CheckEq("[85] 失败计数只加 1", batcher.FailedWrites, 1);
    }

    /// <summary>整批连不上库时，每条都要拿到错误——不能「没有单条错误就当成功」。</summary>
    private static async Task BatchPropagatesWholeFailureAsync()
    {
        var writer = new FakeBatchWriter { ThrowWhole = new IOException("库连不上（模拟）") };
        await using var batcher = new StateWriteBatcher<BatchTestState>(writer,
            new StateWriteBatcherOptions { MaxBatchSize = 16, Window = TimeSpan.FromMilliseconds(20) });

        var tasks = new Task<StateWriteOutcome>[3];
        for (int i = 0; i < tasks.Length; i++)
            tasks[i] = batcher.SubmitAsync(MakeWrite(i));
        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        Check("[85] 整批失败时每一条都拿到错误（不吞）", Array.TrueForAll(outcomes, o => !o.Succeeded));
        Check("[85] 错误是原样的那个异常", outcomes[0].Error is IOException);
    }

    /// <summary>没有脏分区的写不参与写入，但必须回「成功、版本不变」。</summary>
    private static async Task BatchSkipsCleanWritesAsync()
    {
        var writer = new FakeBatchWriter();
        await using var batcher = new StateWriteBatcher<BatchTestState>(writer,
            new StateWriteBatcherOptions { MaxBatchSize = 16, Window = TimeSpan.FromMilliseconds(20) });

        var outcome = await batcher.SubmitAsync(
            new StateWrite<BatchTestState>(StateKey.Of(ActorId.Player(1)), new BatchTestState(), expectedVersion: 5,
                Array.Empty<StatePartition>())).ConfigureAwait(false);

        Check("[85] 没有脏分区时也成功（否则 Actor 会把实例换掉）", outcome.Succeeded);
        CheckEq("[85] 没有脏分区时版本不推进", outcome.Version, 5);
        CheckEq("[85] 没有脏分区时没写任何分区", writer.DirtyTotal, 0);
    }

    /// <summary>
    /// 同一批里既有空写（没有脏分区）也有真写：真写必须照常拿到结果。
    /// 以前空写被先剔掉，存储回的条数（只含真写）却拿去和整批比——必不相等，于是整批按失败处理，
    /// 而失败分支又按整批条数去索引只含真写的数组，越界抛出：真写的等待永远没人完成，
    /// 它的 Actor 卡在一个不可取消的提交上。
    /// </summary>
    private static async Task BatchMixedCleanAndDirtyAsync()
    {
        var writer = new FakeBatchWriter();
        await using var batcher = new StateWriteBatcher<BatchTestState>(writer,
            new StateWriteBatcherOptions { MaxBatchSize = 16, Window = TimeSpan.FromMilliseconds(50) });

        var clean = batcher.SubmitAsync(new StateWrite<BatchTestState>(
            StateKey.Of(ActorId.Player(901)), new BatchTestState(), expectedVersion: 3, Array.Empty<StatePartition>()));
        var dirty = batcher.SubmitAsync(MakeWrite(40));   // 期望版本 47

        var both = Task.WhenAll(clean, dirty);
        bool done = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) == both;
        Check("[85] 一批里混着空写与真写时，每条都拿到结果（不挂住）", done);
        if (!done) return;
        Check("[85] 混批里的真写照常成功", dirty.Result.Succeeded, dirty.Result.Error?.Message ?? "");
        CheckEq("[85] 混批里的真写版本推进", dirty.Result.Version, 48L);
        CheckEq("[85] 混批里的空写版本不动", clean.Result.Version, 3L);
    }

    /// <summary>停止路径上的排空：不能等窗口，否则每次停机白等一个窗口。</summary>
    private static async Task BatchFlushDrainsWithoutWaitingAsync()
    {
        var writer = new FakeBatchWriter();
        var batcher = new StateWriteBatcher<BatchTestState>(writer,
            new StateWriteBatcherOptions { MaxBatchSize = 64, Window = TimeSpan.FromSeconds(30) });

        var task = batcher.SubmitAsync(MakeWrite(0));
        await batcher.FlushAsync().ConfigureAwait(false);

        Check("[85] Flush 立刻把积压写掉（不等 30s 窗口）", task.IsCompleted && task.Result.Succeeded);
        await batcher.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 等待写入结果不接受取消。
    ///
    /// 这条断言来自实测事故：早期版本用 <c>WaitAsync(ct)</c> 等结果，
    /// 调用方的 RPC 超时一取消，Actor 就以为这笔写失败了——而它其实已经进了批、照样会落库。
    /// Actor 对失败的反应是用**同一个旧版本号**重发，于是同一份写同时在途两份：
    /// 先到的把库推到版本 1，后到的撞成「期望 0，实际 1」。一个预载周期 48 个 Actor 中招。
    /// </summary>
    private static async Task BatchWaitIsNotCancellableAsync()
    {
        var writer = new FakeBatchWriter();
        await using var batcher = new StateWriteBatcher<BatchTestState>(writer,
            new StateWriteBatcherOptions { MaxBatchSize = 16, Window = TimeSpan.FromMilliseconds(20) });

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var outcome = await batcher.SubmitAsync(MakeWrite(0), cancelled.Token).ConfigureAwait(false);

        Check("[85] 传入已取消的 ct 也要等到真实结果（不返回取消）", outcome.Succeeded);
        Check("[85] 被取消的等待照样把状态推进到新版本", outcome.Version == 8);
    }

    /// <summary>
    /// 停机时积压要切块写。
    ///
    /// 事故：<c>TakeAll()</c> 一把取走全部，停机时 2064 个 Actor 的最后一次写合成
    /// 一次 bulkWrite（4400 个文档 / 约 600MB），撞 5s 操作超时 → 全员 TaskCanceled →
    /// StopAllAsync 抛 AggregateException → 进程 exit=134。
    /// </summary>
    private static async Task BatchChunksBacklogAsync()
    {
        var writer = new FakeBatchWriter();
        var batcher = new StateWriteBatcher<BatchTestState>(writer,
            // 窗口 30s：这 200 条只能靠 FlushAsync 一次性推出去，正是事故场景。
            new StateWriteBatcherOptions { MaxBatchSize = 8, Window = TimeSpan.FromSeconds(30) });

        var tasks = new Task<StateWriteOutcome>[200];
        for (int i = 0; i < tasks.Length; i++) tasks[i] = batcher.SubmitAsync(MakeWrite(i));
        await batcher.FlushAsync().ConfigureAwait(false);
        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        Check($"[85] 积压 200 条被切成多批（实测 {writer.Calls} 批，单批最大 {writer.MaxBatch}）", writer.Calls >= 25);
        Check($"[85] 单批从不超过上限 8（实测 {writer.MaxBatch}）", writer.MaxBatch <= 8);
        Check("[85] 切块之后 200 条全部成功", Array.TrueForAll(outcomes, o => o.Succeeded));
        await batcher.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 陆续到达的写要被窗口攒起来，而不是来一条发一条。
    ///
    /// 事故：写完一批后若还有剩余，下一轮用零延迟接力，于是形成自旋——
    /// 每轮只带走刚好到达的那一条，窗口形同不存在。实测窗口调到 20ms 时
    /// 平均批大小反而降到 1.8（窗口 2ms 时是 2.3），合批成了纯额外开销。
    /// </summary>
    private static async Task BatchAccumulatesAcrossWindowAsync()
    {
        var writer = new FakeBatchWriter();
        await using var batcher = new StateWriteBatcher<BatchTestState>(writer,
            new StateWriteBatcherOptions { MaxBatchSize = 64, Window = TimeSpan.FromMilliseconds(100) });

        var tasks = new Task<StateWriteOutcome>[20];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = batcher.SubmitAsync(MakeWrite(i));
            // 到达间隔（5ms）远小于窗口（100ms），所以它们应当被攒进同一两批。
            await Task.Delay(5).ConfigureAwait(false);
        }
        await batcher.FlushAsync().ConfigureAwait(false);
        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        Check($"[85] 20 条陆续到达的写被攒成少数几批（实测 {writer.Calls} 批）", writer.Calls <= 6);
        Check($"[85] 每批平均带走 3 条以上（实测 {(double)20 / Math.Max(1, writer.Calls):F1}）",
            (double)20 / Math.Max(1, writer.Calls) >= 3);
        Check("[85] 攒批之后每条都成功", Array.TrueForAll(outcomes, o => o.Succeeded));
        await batcher.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>装配错了要当场报：静默退回单条写会让性能问题长期隐形。</summary>
    private static void BatchRejectsMismatchedRepository()
    {
        bool threw = false;
        try
        {
            _ = new BatchTestActor(ActorId.Player(1), new PlainBatchTestRepository(),
                new StateWriteBatcher<BatchTestState>(new FakeBatchWriter()));
        }
        catch (ArgumentException) { threw = true; }

        Check("[85] 仓储不支持批量写时，传合批器在构造期被拒", threw);
    }

    private static StateWrite<BatchTestState> MakeWrite(int index)
    {
        var state = new BatchTestState();
        return new StateWrite<BatchTestState>(StateKey.Of(ActorId.Player(index + 1)), state,
            expectedVersion: 7 + index,
            new[] { BatchTestState.BasePartition });
    }

    /// <summary>只够测语义的状态：一个分区、一个字段。</summary>
    private sealed class BatchTestState : IPartitionedState
    {
        public static readonly StatePartition BasePartition = StatePartition.Named("base");

        public int Coins { get; set; }

        public IReadOnlyList<StatePartition> Partitions => new[] { BasePartition };

        public object BodyOf(StatePartition partition) => this;

        public void MergeBody(StatePartition partition, object body) => Coins = ((BatchTestState)body).Coins;

        public Type BodyTypeOf(StatePartition partition) => typeof(BatchTestState);
    }

    /// <summary>不实现 <see cref="IPartitionedStateBatchWriter{TState}"/> 的仓储，用来验装配错误。</summary>
    private sealed class PlainBatchTestRepository : IPartitionedStateRepository<BatchTestState>
    {
        public Task<StateEnvelope<BatchTestState>?> LoadAsync(StateKey key, CancellationToken ct)
            => Task.FromResult<StateEnvelope<BatchTestState>?>(null);

        public Task<long> SaveAsync(StateKey key, BatchTestState state, long expectedVersion, long? fence, CancellationToken ct)
            => Task.FromResult(expectedVersion + 1);

        public Task<long> SavePartitionsAsync(StateKey key, BatchTestState state, long expectedVersion,
            IReadOnlyList<StatePartition> dirty, CancellationToken ct) => Task.FromResult(expectedVersion + 1);

        public Task DeleteAsync(StateKey key, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class BatchTestActor : ActorBase<BatchTestState>
    {
        public BatchTestActor(ActorId id, IStateRepository<BatchTestState> repository,
            StateWriteBatcher<BatchTestState>? batcher)
            : base(id, repository, new ManualClock(), writeBatcher: batcher) { }

        protected override ValueTask<object?> HandleAsync(object message, CancellationToken ct)
            => new((object?)null);
    }

    private sealed class FakeBatchWriter : IPartitionedStateBatchWriter<BatchTestState>
    {
        private int _calls;
        private int _maxBatch;
        private int _dirtyTotal;

        /// <summary>让第 N 条返回版本冲突（-1 = 不注入）。</summary>
        public int ConflictAt { get; init; } = -1;

        /// <summary>非空时整批抛这个异常，模拟「库连不上」。</summary>
        public Exception? ThrowWhole { get; init; }

        public int Calls => Volatile.Read(ref _calls);
        public int MaxBatch => Volatile.Read(ref _maxBatch);
        public int DirtyTotal => Volatile.Read(ref _dirtyTotal);

        public async Task<StateWriteOutcome[]> SaveBatchAsync(
            IReadOnlyList<StateWrite<BatchTestState>> writes, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            int max = Volatile.Read(ref _maxBatch);
            if (writes.Count > max) Volatile.Write(ref _maxBatch, writes.Count);
            foreach (var write in writes) Interlocked.Add(ref _dirtyTotal, write.Dirty.Count);

            // 留一点异步间隙：合批的真实价值在发出之后，同步返回会让「并发」这件事测不出来。
            await Task.Yield();

            if (ThrowWhole is not null) throw ThrowWhole;

            var outcomes = new StateWriteOutcome[writes.Count];
            for (int i = 0; i < writes.Count; i++)
            {
                var write = writes[i];
                outcomes[i] = i == ConflictAt
                    ? StateWriteOutcome.Failure(write.ExpectedVersion,
                        new StateConflictException(write.Key, write.ExpectedVersion, write.ExpectedVersion + 1))
                    : StateWriteOutcome.Success(write.ExpectedVersion + 1);
            }
            return outcomes;
        }

        public Task<StateEnvelope<BatchTestState>?> LoadAsync(StateKey key, CancellationToken ct)
            => Task.FromResult<StateEnvelope<BatchTestState>?>(null);

        public Task<long> SaveAsync(StateKey key, BatchTestState state, long expectedVersion, long? fence, CancellationToken ct)
            => Task.FromResult(expectedVersion + 1);

        public Task<long> SavePartitionsAsync(StateKey key, BatchTestState state, long expectedVersion,
            IReadOnlyList<StatePartition> dirty, CancellationToken ct) => Task.FromResult(expectedVersion + 1);

        public Task DeleteAsync(StateKey key, CancellationToken ct) => Task.CompletedTask;
    }
}
