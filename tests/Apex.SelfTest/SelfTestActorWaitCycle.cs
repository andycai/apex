using System.Diagnostics;
using Apex.Actors;
using Apex.Persistence;
using Apex.Server;
using Apex.Time;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>
    /// 跨 Actor 等待成环：A 在 handler 里问 B，B 又在 handler 里问 A。
    ///
    /// 以前这种结构的唯一症状是「两边各等 5s 然后超时」，日志里两条 Ask 超时，
    /// 看不出它们其实是同一件事。skynet 里这种结构不存在（call 只是入队，
    /// 响应是另一条消息），Apex 用 await 表达调用，就必须自己把环判出来。
    /// </summary>
    private static async Task WaitCycleAsync()
    {
        var a = ActorId.Player(9931);
        var b = ActorId.Player(9932);

        await using var system = new ActorSystem(
            (id, c) => new CycleProbeActor(
                id,
                // 工厂拿不到容器本身，用闭包补：被测的正是「容器判环」这一层。
                id == a ? b : a,
                c),
            clock: SystemClock.Instance);
        CycleProbeActor.CycleProbeSystem = system;

        var clock = Stopwatch.StartNew();
        Exception? failure = null;
        try
        {
            await system.AskAsync<int>(a, "ping", TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { failure = ex; }
        clock.Stop();

        Check($"[91] 成环的调用立刻失败而不是各自等超时（实测 {clock.ElapsedMilliseconds}ms）",
            clock.ElapsedMilliseconds < 1500);
        Check("[91] 抛出的是成环异常，且消息里点名了两个 Actor",
            failure is InvalidOperationException { Message: var m } && m.Contains("等待成环")
            && m.Contains(a.ToString()) && m.Contains(b.ToString()));

        // 单向等待不受影响：A 问 B、B 直接回答，不该被判成环。
        int plain = await system.AskAsync<int>(a, "single", TimeSpan.FromSeconds(2), CancellationToken.None)
            .ConfigureAwait(false);
        CheckEq("[91] 单向调用不被误判成环", plain, 1);

        // 节点级在途闸门：超限拒绝而不是排队，退出后还能再进。
        var gate = new InFlightGate(2);
        Check("[92] 上限内放行（第 1 个）", gate.TryEnter());
        Check("[92] 上限内放行（第 2 个）", gate.TryEnter());
        Check("[92] 超限立即拒绝，不排队", !gate.TryEnter());
        CheckEq("[92] 被拒绝的那次没有占住名额", gate.Current, 2);
        gate.Exit();
        Check("[92] 有名额腾出后重新放行", gate.TryEnter());
        CheckEq("[92] 计数在进出之间守恒", gate.Current, 2);

        var unlimited = new InFlightGate(0);
        Check("[92] 上限 0 表示不限", Enumerable.Range(0, 100).All(_ => unlimited.TryEnter()));
    }

    /// <summary>"ping" 会去问对端；对端回什么不影响判环，所以不需要真的有一致的语义。</summary>
    private sealed class CycleProbeActor : ActorBase<PlayerState>
    {
        private readonly ActorId _peer;

        public CycleProbeActor(ActorId id, ActorId peer, IClock clock)
            : base(id, new InMemoryStateRepository<PlayerState>(), clock)
            => _peer = peer;

        protected override async ValueTask<object?> HandleAsync(object message, CancellationToken ct)
        {
            if (message is not string text) return 0;
            if (text == "single") return 1;
            // 对端是谁由容器告诉它——这里只认「A 与 B 互为对端」，靠 id 判不了，
            // 所以 ping 一律转给 _peer，环在第二次跳转时自然闭合。
            return await CycleProbeSystem!.AskAsync<int>(_peer, "ping", TimeSpan.FromSeconds(2), ct)
                .ConfigureAwait(false);
        }

        internal static ActorSystem? CycleProbeSystem { get; set; }
    }
}
