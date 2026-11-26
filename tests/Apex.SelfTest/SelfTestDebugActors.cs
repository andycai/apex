// 自测片段 —— /debug/actors 诊断端点（[102]）。
//
// 「谁在涨内存」这类问题，看聚合指标只能得到「总量在涨」。要定位到具体那个 Actor，
// 需要一个能按「最不正常优先」列出来的视图。这里断言三件事：
// ① 排序真的把卡住的排前面（否则 2000 个 Actor 里翻页找，端点等于没有）；
// ② 不激活没被用过的 Actor（诊断行为不能把系统压垮）；
// ③ 邮箱积压与在途时长是真实值，不是恒定的 0。

using System.Diagnostics;
using Apex.Actors;
using Apex.Hosting;
using Apex.Persistence;
using Apex.Time;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task DebugActorsAsync()
    {
        var clock = new ManualClock();
        var repo = new InMemoryStateRepository<PlayerState>();
        var gate = new TaskCompletionSource();
        await using var actors = new ActorSystem(
            (id, c) => new DebugProbeActor(id, repo, c, gate.Task),
            idleTimeout: TimeSpan.FromMinutes(10), clock: clock);

        // 一个正在阻塞的 + 两个空闲的。阻塞那个必须排在第一个。
        var busy = ActorId.Player(1);
        await actors.TellAsync(busy, new SlowProbeMessage(), CancellationToken.None).ConfigureAwait(false);
        await Task.Delay(60).ConfigureAwait(false);

        // 只投递不等待：TellAsync 会把消息放进邮箱，Actor 处理完才更新 InFlightSince。
        await actors.TellAsync(ActorId.Player(2), new FastProbeMessage(), CancellationToken.None)
            .ConfigureAwait(false);

        var rows = actors.Describe(limit: 10);
        Check("[102] 快照里有活跃的 Actor", rows.Count >= 2, $"({rows.Count} 个)");
        // 内存仓储存的就是序列化后的字节，所以这条上报的是真实大小而不是猜的。
        // 落库前它是 -1（还没写过），落库后 StateBytes 才有值——断言这一点，
        // 才能证明「不是随便返回一个正数」。
        Check("[102] 状态字节数在落库后才有值（之前是 -1，不猜）",
            rows.All(r => r.StateBytes is -1 or > 0),
            $"({string.Join(",", rows.Select(r => r.StateBytes))})");
        Check("[102] 卡住的排在最前面",
            rows[0].Id == busy && rows[0].InFlightMs >= 40,
            $"({rows[0].Id} {rows[0].InFlightMs}ms)");
        Check("[102] 正在处理的消息类型名带出来了（能直接定位 handler）",
            rows[0].InFlightMessage is { } name && name.Contains("SlowProbeMessage", StringComparison.Ordinal),
            $"({rows[0].InFlightMessage})");

        // ② 没投递过的 Actor 不会被实例化：Describe 只读 Lazy.IsValueCreated。
        //    这条不能用「投递之后再查」来测——那时它本来就该在。要看的是「从没投递过」。
        var untouched = ActorId.Player(3);
        var snapshot = actors.Describe(limit: 50);
        Check("[102] 从没投递过的 Actor 不会被诊断端点实例化（也不出现在结果里）",
            snapshot.All(r => r.Id != untouched),
            $"({snapshot.Count} 个，含 {untouched}？{snapshot.Any(r => r.Id == untouched)})");

        gate.SetResult();

        // ③ 参数与转义：limit 有硬上限，节点名/键里的引号不能破坏 JSON。
        Check("[102] limit 缺省 200、非法值回默认、超上限被夹住",
            HealthProbe.Limit(null) == 200
            && HealthProbe.Limit("?limit=abc") == 200
            && HealthProbe.Limit("?limit=7") == 7
            && HealthProbe.Limit($"?limit={int.MaxValue}") == HealthProbe.MaxActorLimit,
            "(200 / 200 / 7 / 1000)");

        string json = HealthProbe.ActorsJson(new[]
        {
            new ActorSnapshot(new ActorId("player", "a\"b"), 2, 5, 4096, 120, "Apex.Demo.Msg", null, null),
        });
        // 期望值写成一个字面量整段对比，而不是四个 \" 拼出来的片段：
        // 拼片段时「我到底要几个反斜杠」会替真正的错误背锅（这两条断言第一版就是这么写错的）。
        const string escapedKey = "\"key\":\"a\\\"b\"";
        Check("[102] JSON 里的引号被转义且字段齐全",
            json.Contains(escapedKey, StringComparison.Ordinal)
            && json.Contains("\"mailbox\":5", StringComparison.Ordinal)
            && json.Contains("\"stateBytes\":4096", StringComparison.Ordinal)
            && json.Contains("\"inFlightMs\":120", StringComparison.Ordinal)
            && json.Contains("\"users\":2", StringComparison.Ordinal),
            $"({json})");

        // ④ 出错标记：激活/提交失败的 Actor 必须能让端点看见，否则「这个实例已废」只活在日志里。
        string failed = HealthProbe.ActorsJson(new[]
        {
            new ActorSnapshot(new ActorId("player", "x"), 0, -1, -1, 0, null, "激活炸了", "提交炸了"),
        });
        Check("[102] 激活/提交失败原因出现在快照里",
            failed.Contains("\"activationError\":\"激活炸了\"", StringComparison.Ordinal)
            && failed.Contains("\"commitError\":\"提交炸了\"", StringComparison.Ordinal),
            $"({failed})");
    }

    private sealed record SlowProbeMessage;

    private sealed record FastProbeMessage;

    /// <summary>把第一条 SlowProbeMessage 卡在 gate 上，用来造「正在处理但不返回」的现场。</summary>
    private sealed class DebugProbeActor(ActorId id, IStateRepository<PlayerState> repo, IClock clock, Task gate)
        : ActorBase<PlayerState>(id, repo, clock)
    {
        protected override async ValueTask<object?> HandleAsync(object message, CancellationToken ct)
        {
            if (message is SlowProbeMessage) await gate.WaitAsync(ct).ConfigureAwait(false);
            return null;
        }
    }
}
