// 自测片段 —— 状态字节数上报（[103]）。
//
// 这个功能有三条「静默变 0」的路，每一条都不会报错：
// ① 装饰器不转发 EstimateBytes → 接口的默认实现接管，生产上恒为 -1（宿主总是包一层韧性装饰器）；
// ② 没有缓存 → 每刷一次诊断页就把所有 Actor 全量序列化一遍，排查本身成了负载；
// ③ 落库后不失效缓存 → 排查的人看到的是落库前的大小，而「状态涨了没」正是他要回答的问题。
// 所以这里的断言按这三条来，外加一条「数字真的会跟着状态变大」。

using Apex.Actors;
using Apex.Persistence;
using Apex.Time;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task StateBytesAsync()
    {
        var clock = new ManualClock();
        var repo = new ByteCountingRepository();
        await using var actors = new ActorSystem(
            (id, c) => new BytesProbeActor(id, repo, c), idleTimeout: TimeSpan.FromMinutes(10), clock: clock);

        var id = ActorId.Player(1);
        await actors.TellAsync(id, new GrowState(10), CancellationToken.None).ConfigureAwait(false);
        // TellAsync 只保证「进了邮箱」。字节数是落库时算的，所以要等一轮落库窗口
        // （persistInterval 20ms）：这是这个指标的语义——它报的是「库里那份有多大」，
        // 不是「此刻堆上那个对象有多大」。
        await SettleAsync().ConfigureAwait(false);

        var first = actors.Describe(limit: 10).Single(r => r.Id == id);
        Check("[103] 落库之后字节数是正的（不是 -1 也不是 0）", first.StateBytes > 0, $"({first.StateBytes})");

        // ① 装饰器转发：真库外总是这一层，不转发就是这个功能被静默关掉。
        var wrapped = new ResilientStateRepository<PlayerState>(repo);
        // 期望值必须由假件自己算出来：写死 4096 的时候，假件是 4096+Coins，
        // 断言失败报的是「装饰器坏了」，实际是断言写错了——这类假阳性比漏测更贵。
        var probe = new PlayerState { Coins = 5 };
        int expected = repo.EstimateBytes(StateKey.Of(id), probe);
        Check("[103] 韧性装饰器把 EstimateBytes 转发给内层，而不是落回接口默认的 -1",
            wrapped.EstimateBytes(StateKey.Of(id), probe) == expected,
            $"({wrapped.EstimateBytes(StateKey.Of(id), probe)} vs 内层 {expected})");

        // ② 缓存：连续读两次只该真算一次。排查时 F5 十下不能变成十次全量序列化。
        int before = repo.Estimates;
        _ = actors.Describe(limit: 10);
        _ = actors.Describe(limit: 10);
        Check("[103] 30s 内的重复诊断不重复序列化",
            repo.Estimates == before,
            $"(调用 {repo.Estimates} 次，进第二段前 {before} 次)");

        // ③ 落库让缓存失效：状态长大之后再写一次，数字必须跟着变。
        await actors.TellAsync(id, new GrowState(200), CancellationToken.None).ConfigureAwait(false);
        await SettleAsync().ConfigureAwait(false);
        var second = actors.Describe(limit: 10).Single(r => r.Id == id);
        Check("[103] 落库后缓存失效，字节数随状态增长",
            second.StateBytes > first.StateBytes,
            $"({first.StateBytes} → {second.StateBytes}，落库 {repo.Saves} 次)");
        Check("[103] 第二次落库确实发生（否则上面那条测的是缓存不是失效）", repo.Saves >= 2, $"({repo.Saves} 次)");

        // ④ 不认识的仓储保持 -1，并且端点把它标成 unknown，不跟「真的是 0」混为一谈。
        // 默认接口成员只能通过接口调用：写 opaque.EstimateBytes(...) 编译不过，
        // 这本身也是个提示——「默认实现」对类视图是不可见的，装饰器少写一行才那么难发现。
        IStateRepository<PlayerState> opaque = new OpaqueRepository();
        Check("[103] 没实现的仓储仍然报 -1（不猜 0）",
            opaque.EstimateBytes(StateKey.Of(id), new PlayerState()) == -1);
        string json = Apex.Hosting.HealthProbe.ActorsJson(new[]
        {
            new ActorSnapshot(id, 0, 0, -1, 0, null, null, null),
            new ActorSnapshot(ActorId.Player(2), 0, 0, 0, 0, null, null, null),
        });
        Check("[103] JSON 里 -1 被标成 stateUnknown=true，0 不标",
            json.Contains("\"stateBytes\":-1,\"stateUnknown\":true", StringComparison.Ordinal)
            && json.Contains("\"stateBytes\":0,\"stateUnknown\":false", StringComparison.Ordinal),
            $"({json})");
    }

    /// <summary>等一轮落库窗口：字节数与脏标记都在落库时更新，等不到就会读到落库前的值。</summary>
    private static Task SettleAsync() => Task.Delay(200);

    private sealed record GrowState(int Size);

    /// <summary>把状态撑到 Size 个金币：字节数应该随之增长。</summary>
    private sealed class BytesProbeActor(ActorId id, IStateRepository<PlayerState> repo, IClock clock)
        : ActorBase<PlayerState>(id, repo, clock, TimeSpan.FromMilliseconds(20))
    {
        protected override ValueTask<object?> HandleAsync(object message, CancellationToken ct)
        {
            if (message is GrowState grow)
            {
                State.Coins += grow.Size;
                // 改状态必须显式标脏，否则不会落库——这条契约不是可选的：
                // 第一次落库只是激活时的「新状态默认脏」，第二次起全靠这一行。
                // （第一版漏了它，测试报的是「字节数没变」，看起来像诊断功能坏了。）
                MarkDirty();
            }
            return ValueTask.FromResult<object?>(null);
        }
    }

    /// <summary>包一层内存仓储并数估算次数与返回值。</summary>
    private sealed class ByteCountingRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();
        public int Estimates { get; private set; }

        public int Saves { get; private set; }

        public int EstimateBytes(StateKey key, PlayerState state)
        {
            Estimates++;
            return 4096 + (int)state.Coins;   // 与状态相关，这样「数字会跟着变大」才测得出来
        }

        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, long? fence, CancellationToken ct)
        {
            Saves++;
            return _inner.SaveAsync(key, state, expectedVersion, ct);
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);

        public Task<StateEnvelope<PlayerState>?[]> LoadManyAsync(IReadOnlyList<StateKey> keys, CancellationToken ct)
            => ((IStateRepository<PlayerState>)_inner).LoadManyAsync(keys, ct);
    }

    /// <summary>不实现 EstimateBytes 的仓储：验证 -1 一路传到端点。</summary>
    private sealed class OpaqueRepository : IStateRepository<PlayerState>
    {
        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => Task.FromResult<StateEnvelope<PlayerState>?>(null);

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, long? fence, CancellationToken ct)
            => Task.FromResult(expectedVersion + 1);

        public Task DeleteAsync(StateKey key, CancellationToken ct) => Task.CompletedTask;

        public Task<StateEnvelope<PlayerState>?[]> LoadManyAsync(IReadOnlyList<StateKey> keys, CancellationToken ct)
            => Task.FromResult(new StateEnvelope<PlayerState>?[keys.Count]);
    }
}
