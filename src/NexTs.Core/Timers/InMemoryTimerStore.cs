using NexTs.Actors;

namespace NexTs.Timers;

/// <summary>
/// 内存定时器存储。语义与 <see cref="NexTs.Persistence.InMemoryStateRepository{TState}"/> 一致：
/// 只为自测、演示与基准提供一条不依赖外部组件的路径。
///
/// <para>
/// <b>它不提供持久性</b>——进程退出即全丢。用它跑「重启恢复」类用例没有意义，
/// 那种用例必须用 <c>MongoTimerStore</c>。
/// </para>
///
/// <para>
/// 但它的可用范围比内存状态仓储窄得多：状态仓储在开发环境可以凑合，
/// 而定时器一旦丢了就是「兵永远在外面不回来」——没有报错、没有日志、只有玩家投诉。
/// 所以默认宿主应该配持久实现，内存版只在显式选择时使用。
/// </para>
/// </summary>
public sealed class InMemoryTimerStore : ITimerStore
{
    private readonly record struct Key(ActorId Owner, string TimerId);

    private readonly object _gate = new();
    private readonly Dictionary<Key, ScheduledTimer> _timers = new();

    public Task<IReadOnlyList<ScheduledTimer>> LoadAsync(ActorId owner, CancellationToken ct)
    {
        lock (_gate)
        {
            var list = new List<ScheduledTimer>();
            foreach (var (key, timer) in _timers)
                if (key.Owner == owner) list.Add(Copy(timer));
            return Task.FromResult<IReadOnlyList<ScheduledTimer>>(list);
        }
    }

    public Task SaveAsync(ActorId owner, ScheduledTimer timer, CancellationToken ct)
    {
        lock (_gate) _timers[new Key(owner, timer.TimerId)] = Copy(timer);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(ActorId owner, string timerId, CancellationToken ct)
    {
        // 删不存在的必须成功：取消路径会被重试，第二次报错会让重试永远卡住。
        lock (_gate) _timers.Remove(new Key(owner, timerId));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TimerOwner>> ScanAsync(DateTimeOffset upToUtc, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            var list = new List<TimerOwner>();
            foreach (var (key, timer) in _timers)
            {
                if (timer.DueAtUtc <= upToUtc.UtcDateTime) list.Add(new TimerOwner(key.Owner, Copy(timer)));
                if (list.Count >= limit) break;
            }
            list.Sort((a, b) => a.Timer.DueAtUtc.CompareTo(b.Timer.DueAtUtc));
            return Task.FromResult<IReadOnlyList<TimerOwner>>(list);
        }
    }

    public Task<IReadOnlyList<TimerOwner>> LoadAllAsync(int limit, CancellationToken ct)
    {
        List<TimerOwner> list;
        lock (_gate)
        {
            list = new List<TimerOwner>(_timers.Count);
            foreach (var (key, timer) in _timers) list.Add(new TimerOwner(key.Owner, Copy(timer)));
        }

        // 超上限拒绝而不是截断：静默截断等于把超出部分永久丢掉，而调用方从返回值上看不出来。
        if (list.Count > limit)
            throw new InvalidOperationException(
                $"定时器总数 {list.Count} 超过上限 {limit}：拒绝启动而不是静默丢 {list.Count - limit} 条");

        list.Sort((a, b) => a.Timer.DueAtUtc.CompareTo(b.Timer.DueAtUtc));
        return Task.FromResult<IReadOnlyList<TimerOwner>>(list);
    }

    public Task<int> CountAsync(CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_timers.Count);
    }

    /// <summary>复制一份：调用方可能改返回值，直接给出内部对象等于把存储变成可被外部篡改的。</summary>
    private static ScheduledTimer Copy(ScheduledTimer t)
        => new() { TimerId = t.TimerId, DueAtUtc = t.DueAtUtc, Payload = t.Payload };
}
