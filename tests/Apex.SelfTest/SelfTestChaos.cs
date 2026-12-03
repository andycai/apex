using System.Diagnostics;
using Apex.Actors;
using Apex.Persistence;
using Apex.Time;

namespace Apex.Demo;

/// <summary>
/// 故障注入：慢盘。
///
/// <para>
/// <c>FlushAsync</c> 跑在邮箱循环内部（<c>Actor.RunLoopAsync</c> 的 <c>await foreach</c> 里），
/// 所以落库慢的时候，<b>这个 Actor 的整个邮箱都停着</b>——不是「落库慢一点」，
/// 而是「落库期间任何消息都进不来」。这不是 bug，是「回包之前必须先落库」的代价，
/// 但它必须被量化并钉住：一旦有人把 FlushAsync 挪到后台线程，落库与业务就不再串行，
/// <c>CommitAsync</c> 之后的 <c>MarkDirty</c> 与落库快照之间会出现窗口。
/// </para>
/// <para>
/// 四条判据分别回答四个问题：慢盘会让同一个 Actor 停多久（代价）、会不会把别的
/// Actor 一起拖住（隔离）、失败之后状态会不会丢（重试）、一次停摆期间排队的消息
/// 会不会按序全部处理完（不丢不重）。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    /// <summary>模拟「Mongo 200ms 延迟」这个计划里点名的场景。</summary>
    private const int SlowDiskDelayMs = 200;

    private static async Task ChaosAsync()
    {
        await SlowDiskStallsOwnActorAsync().ConfigureAwait(false);
        await SlowDiskKeepsOtherActorsAliveAsync().ConfigureAwait(false);
        await PersistFailureDiscardsUncommittedAsync().ConfigureAwait(false);
        await StalledMailboxLosesNoMessageAsync().ConfigureAwait(false);
    }

    /// <summary>同一个 Actor：落库 200ms 时，回包必然至少等 200ms——代价必须写下来。</summary>
    private static async Task SlowDiskStallsOwnActorAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var repository = new SlowRepository(TimeSpan.FromMilliseconds(SlowDiskDelayMs));
        var actors = new ActorSystem(
            (id, c) => new PlayerActor(id, repository, c, TimeSpan.FromMinutes(10)),
            idleTimeout: TimeSpan.FromMinutes(10),
            clock: clock);
        try
        {
            // 第一次 Ask 会先激活（LoadAsync 也慢），所以第一笔之后量第二笔，
            // 否则量到的是「激活 + 落库」而不是纯落库。
            await actors.AskAsync<CoinsDto>(ActorId.Player(7101), new AddCoins(1, "warm")).ConfigureAwait(false);

            // 注入自证：只量「这一次 Ask 花了多久」是不够的——慢盘注入要是没生效（比如
            // PlayerActor 走了内存快路径、或者 SlowRepository 被换回 InMemory），
            // 量到的 200ms 可能来自别的地方，而用例照样是绿的。所以量之前后都要看注入计数。
            int delayedBefore = Volatile.Read(ref repository.Delayed);
            long startedAt = Stopwatch.GetTimestamp();
            await actors.AskAsync<CoinsDto>(ActorId.Player(7101), new AddCoins(1, "slow")).ConfigureAwait(false);
            double elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            int delayedAfter = Volatile.Read(ref repository.Delayed);

            // 判据是「至少等了落库那么久」：如果某天有人把 CommitAsync 改成 fire-and-forget，
            // 这里会立刻掉到接近 0，而那正是「回包了但库里还没有」的事故形态。
            Check($"[77] 慢盘时回包等落库完成（{SlowDiskDelayMs}ms 延迟，实测 {elapsedMs:0}ms）",
                elapsedMs >= SlowDiskDelayMs * 0.8, $"({elapsedMs:0}ms)");
            // 这一条是上面那条的前提：这一次 Ask 真的进过注入的落库分支。
            Check("[77] 慢盘注入作用在这一笔上（量到的等待来自注入的落库，不是别的等待）",
                delayedAfter > delayedBefore, $"(注入延迟 {delayedBefore} → {delayedAfter} 次)");
        }
        finally
        {
            await actors.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>另一个 Actor 不该被拖住：邮箱、落库、信号量都是 per-actor 的。</summary>
    private static async Task SlowDiskKeepsOtherActorsAliveAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var slow = new SlowRepository(TimeSpan.FromMilliseconds(600));
        var fast = new InMemoryStateRepository<PlayerState>();
        var slowPlayer = ActorId.Player(7102);
        var fastPlayer = ActorId.Player(7103);
        var actors = new ActorSystem(
            (id, c) => new PlayerActor(id, id == slowPlayer ? slow : fast, c, TimeSpan.FromMinutes(10)),
            idleTimeout: TimeSpan.FromMinutes(10),
            clock: clock);
        try
        {
            // 先把两个 Actor 都激活，免得量到激活成本
            await actors.AskAsync<ProfileDto>(fastPlayer, new GetProfile()).ConfigureAwait(false);

            var slowTask = actors.AskAsync<CoinsDto>(slowPlayer, new AddCoins(1, "slow-7102"));
            // 给慢的那个一点时间真正进入落库
            await Task.Delay(80).ConfigureAwait(false);

            long startedAt = Stopwatch.GetTimestamp();
            await actors.AskAsync<ProfileDto>(fastPlayer, new GetProfile()).ConfigureAwait(false);
            double otherMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

            await slowTask.AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            Check($"[77] 一个 Actor 慢盘时另一个请求仍在 {SlowDiskDelayMs}ms 内完成（实测 {otherMs:0}ms）",
                otherMs < SlowDiskDelayMs, $"({otherMs:0}ms)");
            // 「另一个 Actor 没被拖住」只有在慢的那个真在落库时才有意义：
            // 注入没生效的话，这里量到的其实是「没人在落库时的延迟」，恒绿。
            Check("[77] 慢 Actor 的落库确实在注入里执行（隔离判据的前提）",
                Volatile.Read(ref slow.Delayed) > 0, $"(注入延迟 {slow.Delayed} 次)");
        }
        finally
        {
            await actors.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 提交失败之后：客户会收到错误，而<b>失败那笔的内存改动会被丢弃</b>——
    /// 实例被换掉、下次从库里重载。所以库里不会出现「半截生效」的数。
    ///
    /// <para>
    /// 这条比「攒着以后再落」更安全：失败时客户端已经知道错了，会把整笔操作重试；
    /// 如果框架偷偷把失败的 +5 攒在内存里等下一笔一起落，那么「客户端收到 500 然后重试」
    /// 就会变成 +10。代价是成功之前的状态丢失在内存里，而这正是「回包成功 = 已落库」的含义。
    /// </para>
    /// </summary>
    private static async Task PersistFailureDiscardsUncommittedAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var repository = new FlakyRepository(failures: 1);
        var actors = new ActorSystem(
            (id, c) => new PlayerActor(id, repository, c, TimeSpan.FromMinutes(10)),
            idleTimeout: TimeSpan.FromMinutes(10),
            clock: clock);
        try
        {
            var player = ActorId.Player(7104);
            bool firstFailed = false;
            try
            {
                await actors.AskAsync<CoinsDto>(player, new AddCoins(5, "flaky-1")).ConfigureAwait(false);
            }
            catch (TimeoutException ex) when (ex.GetType().Name == "ActorOutcomeUnknownException"
                                               && ex.InnerException is IOException)
            {
                // IO 失败发生在「请求已发出」之后，库里可能已经写入：报「结果未知」，原因留在 InnerException。
                firstFailed = true;
            }
            Check("[77] 第一次落库失败把异常交给了调用方（结果未知，原因是 IOException）", firstFailed);

            // 失败的那 5 分不能留在库里：重载后的实例从 0 开始，这笔新的 +5 才是 5。
            await actors.AskAsync<CoinsDto>(player, new AddCoins(5, "flaky-2")).ConfigureAwait(false);

            var key = StateKey.Of(player);
            var envelope = await repository.LoadAsync(key, CancellationToken.None).ConfigureAwait(false);
            CheckEq("[77] 失败那笔的内存改动被丢弃，库里就是最后一笔成功提交的数", envelope?.State.Coins, 5);

            // 而且失败的实例不能再被拿去服务：它可能拿着比库里新的余额。
            var again = await actors.AskAsync<CoinsDto>(player, new AddCoins(1, "flaky-3")).ConfigureAwait(false);
            CheckEq("[77] 换掉实例后新请求在重载的状态上继续累加", again.Coins, 6);
        }
        finally
        {
            await actors.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>停摆期间排队的消息：一条不能少，也不能乱序。</summary>
    private static async Task StalledMailboxLosesNoMessageAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var repository = new SlowRepository(TimeSpan.FromMilliseconds(SlowDiskDelayMs));
        var actors = new ActorSystem(
            (id, c) => new PlayerActor(id, repository, c, TimeSpan.FromMinutes(10)),
            idleTimeout: TimeSpan.FromMinutes(10),
            clock: clock);
        try
        {
            var player = ActorId.Player(7105);
            await actors.AskAsync<CoinsDto>(player, new AddCoins(1, "warm")).ConfigureAwait(false);

            // 10 笔并发进邮箱（每笔各自 CommitAsync），最终必须是 +10，且每笔都拿到自己的余额。
            var results = await Task.WhenAll(Enumerable.Range(0, 10)
                .Select(i => actors.AskAsync<CoinsDto>(player, new AddCoins(1, $"burst-{i}")).AsTask()))
                .WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            CheckEq("[77] 停摆期间排队的 10 笔全部处理（余额 +10）", results[^1].Coins, 11);
            Check("[77] 每笔回包拿到的是单调递增的余额（没有两笔看到同一个值）",
                results.Select(r => r.Coins).Distinct().Count() == 10,
                $"(得到 {string.Join(",", results.Select(r => r.Coins))})");
        }
        finally
        {
            await actors.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>每次落库都固定慢这么久，用来演示「慢盘」。</summary>
    private sealed class SlowRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();
        private readonly TimeSpan _delay;

        public SlowRepository(TimeSpan delay) => _delay = delay;

        /// <summary>
        /// 真的被注入过延迟的次数。判据必须能看出「注入生效了」：
        /// 只看「等了 200ms 以上」的话，注入失效时量到的等待可能来自别处，用例照样绿。
        /// </summary>
        public int Delayed;

        public async Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
        {
            Interlocked.Increment(ref Delayed);
            await Task.Delay(_delay, ct).ConfigureAwait(false);
            return await _inner.LoadAsync(key, ct).ConfigureAwait(false);
        }

        public async Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, long? fence, CancellationToken ct)
        {
            Interlocked.Increment(ref Delayed);
            await Task.Delay(_delay, ct).ConfigureAwait(false);
            return await _inner.SaveAsync(key, state, expectedVersion, ct).ConfigureAwait(false);
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);
    }

    /// <summary>前 N 次落库抛 IOException，之后正常工作。</summary>
    private sealed class FlakyRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();
        private int _remainingFailures;

        public FlakyRepository(int failures) => _remainingFailures = failures;

        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, long? fence, CancellationToken ct)
        {
            if (Interlocked.Decrement(ref _remainingFailures) >= 0)
                throw new IOException("injected slow-disk failure");
            return _inner.SaveAsync(key, state, expectedVersion, ct);
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);
    }
}
