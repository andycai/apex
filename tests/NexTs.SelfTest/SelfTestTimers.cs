using NexTs.Actors;
using NexTs.Persistence;
using NexTs.Time;
using NexTs.Timers;

namespace NexTs.Demo;

/// <summary>
/// 定时器的语义断言。全部用 <see cref="ManualClock"/> 驱动，不睡真实时间——
/// 定时器测试如果靠 sleep，判据就变成了「机器有多快」，CI 上抖一次就红。
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task TimersAsync()
    {
        await TimingWheelAsync().ConfigureAwait(false);
        await TimerStoreAsync().ConfigureAwait(false);
        await ActorTimerRoutingAsync().ConfigureAwait(false);
        await TimerRecoveryAsync().ConfigureAwait(false);
    }

    private static Task TimingWheelAsync()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var wheel = new TimingWheel(clock);
        var owner = ActorId.Player(9901);
        var fired = new List<string>();
        void Deliver(ActorId _, string timerId, string payload) => fired.Add(timerId + ":" + payload);

        wheel.Add(owner, "march", clock.UtcNow.AddSeconds(1).UtcDateTime, "troop=1");
        clock.Advance(TimeSpan.FromMilliseconds(500));
        wheel.Advance(clock.UtcNow, Deliver);
        Check("[69] 未到期不触发", fired.Count == 0);

        clock.Advance(TimeSpan.FromMilliseconds(600));
        wheel.Advance(clock.UtcNow, Deliver);
        CheckEq("[69] 到期触发一次且载荷完整", string.Join("|", fired), "march:troop=1");

        // 同 id 重排必须覆盖：真实业务里「改行军目标」就是重排同一条定时器，
        // 若变成两条，到达时会结算两次。
        fired.Clear();
        wheel.Add(owner, "march2", clock.UtcNow.AddSeconds(1).UtcDateTime, "v1");
        wheel.Add(owner, "march2", clock.UtcNow.AddSeconds(2).UtcDateTime, "v2");
        clock.Advance(TimeSpan.FromMilliseconds(1100));
        wheel.Advance(clock.UtcNow, Deliver);
        Check("[69] 重排后旧时刻不触发", fired.Count == 0);
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        wheel.Advance(clock.UtcNow, Deliver);
        CheckEq("[69] 重排后只按新时刻触发一次", string.Join("|", fired), "march2:v2");

        // 取消：库里删掉之后时间轮里的副本也必须失效，否则取消只是「暂时看不见」。
        fired.Clear();
        wheel.Add(owner, "cancel-me", clock.UtcNow.AddSeconds(1).UtcDateTime, "");
        wheel.Remove(owner, "cancel-me");
        clock.Advance(TimeSpan.FromSeconds(2));
        wheel.Advance(clock.UtcNow, Deliver);
        Check("[69] 取消后不投递", fired.Count == 0);

        // 已过期的定时器不能等一整圈，否则重启恢复时几万条一起挤在那一圈里。
        fired.Clear();
        wheel.Add(owner, "overdue", clock.UtcNow.AddSeconds(-30).UtcDateTime, "");
        clock.Advance(TimeSpan.FromMilliseconds(5));
        wheel.Advance(clock.UtcNow, Deliver);
        CheckEq("[69] 已过期的在下一 tick 就投递", string.Join("|", fired), "overdue:");

        // 回归：非整毫秒的到期时刻曾被永久丢弃。`(long)delay.TotalMilliseconds` 截断后，
        // 20.1ms 的定时器被放进第 20ms 槽，到点复核发现「还没到期」→ 计数当作废 → 从此无人投递。
        // 这类时刻是常态（业务按 tick 反推到期时间），所以当时丢了 4497/100000 条。
        fired.Clear();
        wheel.Add(owner, "frac", clock.UtcNow.AddMilliseconds(20.1).UtcDateTime, "");
        clock.Advance(TimeSpan.FromMilliseconds(21));
        wheel.Advance(clock.UtcNow, Deliver);
        CheckEq("[69] 非整毫秒到期时刻不被丢弃", string.Join("|", fired), "frac:");

        // 回归：秒层曾被直接投递而不下沉，精度就退化成 1s。
        // 这里断言 1.5s 的定时器在第 1.5s 附近触发，而不是拖到第 2s。
        fired.Clear();
        var before = clock.UtcNow;
        wheel.Add(owner, "sec", before.AddMilliseconds(1500).UtcDateTime, "");
        for (int i = 0; i < 80; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            wheel.Advance(clock.UtcNow, Deliver);
        }
        CheckEq("[69] 秒层下沉到毫秒层后按到期时刻触发", string.Join("|", fired), "sec:");

        // 回归：整段跳变（进程被挂起）里的定时器不能凭空消失。
        fired.Clear();
        wheel.Add(owner, "jump", clock.UtcNow.AddSeconds(2).UtcDateTime, "");
        clock.Advance(TimeSpan.FromSeconds(30));
        wheel.Advance(clock.UtcNow, Deliver);
        CheckEq("[69] tick 跳变越过整圈后仍投递（不是静默丢失）", string.Join("|", fired), "jump:");

        return Task.CompletedTask;
    }

    private static async Task TimerStoreAsync()
    {
        var store = new InMemoryTimerStore();
        var owner = ActorId.Player(9902);
        var due = DateTime.UtcNow.AddMinutes(1);

        await store.SaveAsync(owner, new ScheduledTimer { TimerId = "t", DueAtUtc = due, Payload = "p1" }, CancellationToken.None).ConfigureAwait(false);
        await store.SaveAsync(owner, new ScheduledTimer { TimerId = "t", DueAtUtc = due, Payload = "p2" }, CancellationToken.None).ConfigureAwait(false);
        var loaded = await store.LoadAsync(owner, CancellationToken.None).ConfigureAwait(false);
        CheckEq("[69] 同 id 保存是覆盖而不是追加", loaded.Count, 1);
        CheckEq("[69] 覆盖后载荷取最新", loaded[0].Payload, "p2");

        await store.DeleteAsync(owner, "t", CancellationToken.None).ConfigureAwait(false);
        await store.DeleteAsync(owner, "t", CancellationToken.None).ConfigureAwait(false);
        CheckEq("[69] 删两次都成功（幂等）", (await store.LoadAsync(owner, CancellationToken.None).ConfigureAwait(false)).Count, 0);

        // 超限必须拒绝而不是截断：静默截断等于永久丢掉超出部分，而调用方从返回值上看不出来。
        for (int i = 0; i < 3; i++)
            await store.SaveAsync(owner, new ScheduledTimer { TimerId = "x" + i, DueAtUtc = due, Payload = "" }, CancellationToken.None).ConfigureAwait(false);
        bool threw = false;
        try
        {
            await store.LoadAllAsync(2, CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        Check("[69] 恢复超限时拒绝启动而不是静默丢弃", threw);
    }

    private static async Task ActorTimerRoutingAsync()
    {
        var clock = new ManualClock();
        await using var system = new ActorSystem(
            (id, c) => new TimerProbeActor(id, new InMemoryStateRepository<PlayerState>(), c),
            clock: clock);

        var owner = ActorId.Player(9903);
        await system.TellAsync(owner, new TimerFired("march", "troop=7"), CancellationToken.None).ConfigureAwait(false);
        await system.TellAsync(owner, new TimerFired("build", ""), CancellationToken.None).ConfigureAwait(false);

        // 用一次 Ask 当邮箱屏障：它排在前两条之后，返回时前两条必然已处理完。
        // 不用 Task.Delay 是因为那会把「处理慢」变成间歇性失败。
        string seen = await system.AskAsync<string>(owner, new TimerProbeQuery(), TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
        CheckEq("[69] 定时器走 OnTimerAsync 而不是业务的未知消息分支", seen, "march:troop=7|build:");
    }

    private static async Task TimerRecoveryAsync()
    {
        var clock = new ManualClock();
        var store = new InMemoryTimerStore();
        var owner = ActorId.Player(9904);
        var due = clock.UtcNow.AddMinutes(2);

        // 第一个实例排下去（此时库里与时间轮各有一份）
        var first = new TimerService((_, _, _) => Task.CompletedTask, store, clock);
        await first.ScheduleAsync(owner, "march", due, "troop=3", CancellationToken.None).ConfigureAwait(false);
        await first.CancelAsync(owner, "keep", CancellationToken.None).ConfigureAwait(false);
        await first.DisposeAsync().ConfigureAwait(false);

        // 模拟重启：内存里的时间轮全丢，只剩库。恢复后必须补回来。
        var second = new TimerService((_, _, _) => Task.CompletedTask, store, clock);
        await second.RecoverAsync().ConfigureAwait(false);
        CheckEq("[69] 重启后从存储恢复定时器", second.RecoveredCount, 1);
        CheckEq("[69] 恢复进时间轮后可调度", second.ScheduledCount, 1);
        await second.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class TimerProbeActor : ActorBase<PlayerState>
    {
        private readonly List<string> _fired = new();

        public TimerProbeActor(ActorId id, IStateRepository<PlayerState> repository, IClock clock)
            : base(id, repository, clock)
        {
        }

        protected override ValueTask OnTimerAsync(TimerFired fired, CancellationToken ct)
        {
            _fired.Add(fired.TimerId + ":" + fired.Payload);
            return ValueTask.CompletedTask;
        }

        protected override ValueTask<object?> HandleAsync(object message, CancellationToken ct)
            => ValueTask.FromResult<object?>(message is TimerProbeQuery ? string.Join("|", _fired) : null);
    }

    private sealed record TimerProbeQuery;
}
