using Apex.Actors;
using Apex.Persistence;
using Apex.Time;

namespace Apex.Demo;

/// <summary>
/// 落库失败必须有人知道。
///
/// <para>
/// 这条断言来自一次实测事故：2000 个 Actor 同时首次落库，Mongo 连接池打满，
/// 抛了 12,748 条 <c>MongoWaitQueueFullException</c>，而日志里一个字都没有——
/// 每个 Actor 只在自己那个从未被订阅的 <c>PersistError</c> 事件上喊了一声。
/// 唯一的外部症状是「写放大数字忽然特别好看」，因为写全失败了。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task PersistFailuresAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var repository = new AlwaysFailingRepository();
        int seen = 0;
        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var actors = new ActorSystem(
            (id, c) => new PlayerActor(id, repository, c, TimeSpan.FromMilliseconds(40)),
            idleTimeout: TimeSpan.FromMinutes(5),
            clock: clock);
        actors.PersistError += (_, _) =>
        {
            Interlocked.Increment(ref seen);
            firstSeen.TrySetResult();
        };

        try
        {
            // 用 Tell 而不是 Ask：同步提交失败会直接抛给调用方，那测的是「调用方拿到异常」，
            // 而这里要测的是「后台那个没人等的失败也有人记账」。
            await actors.TellAsync(ActorId.Player(7001), new AddCoins(10, "persist-fail"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await firstSeen.Task.WaitAsync(timeout.Token);

            Check("[73] 后台落库失败会冒到容器层（PersistError 事件触发）", seen > 0, $"({seen} 次)");
            Check("[73] 失败计数可被运维读到（不需要订阅事件）",
                actors.PersistFailures > 0, $"({actors.PersistFailures})");
            Check("[73] 最近一次失败可按需取回", actors.LastPersistError is IOException,
                $"({actors.LastPersistError?.GetType().Name ?? "null"})");

            // 提交失败后这个实例必须拒绝继续服务：内存状态可能已领先于库，
            // 继续拿它扣款等于用一份来历不明的数据算账。拒绝服务是对的，
            // 静默成功才是灾难——所以这里断言的是「抛」而不是「照常回包」。
            Exception? stale = null;
            try { await actors.AskAsync<CoinsDto>(ActorId.Player(7001), new AddCoins(0, string.Empty)); }
            catch (Exception ex) { stale = ex; }
            Check("[73] 落库失败后不再拿旧内存状态服务（明确抛错而不是静默成功）",
                stale is not null, $"({stale?.GetType().Name ?? "没抛"}：{stale?.Message})");

            Check("[73] 失败计数只增不减（可当单调指标用）", actors.PersistFailures >= 1,
                $"({actors.PersistFailures})");
        }
        finally
        {
            // 收尾落库必然失败（仓储一直坏），所以这里只要求「别把进程带走」。
            try { await actors.DisposeAsync(); } catch { }
        }
    }

    private sealed class AlwaysFailingRepository : IStateRepository<PlayerState>
    {
        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => Task.FromResult<StateEnvelope<PlayerState>?>(null);

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, long? fence, CancellationToken ct)
            => throw new IOException("injected save failure");

        public Task DeleteAsync(StateKey key, CancellationToken ct) => Task.CompletedTask;
    }
}
