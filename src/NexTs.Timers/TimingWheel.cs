using NexTs.Actors;
using NexTs.Time;

namespace NexTs.Timers;

/// <summary>
/// 分层时间轮：ms / s / min 三层。
///
/// <para>
/// 为什么不只是一层：单层要么粒度太粗（秒层，ms 级延迟做不了），要么 tick 太密
/// （ms 层，15 万定时器时空转成本全用在「这一毫秒没有事」上）。
/// 三层各自装自己的量程：ms 层装 &lt;1024ms 的，s 层装 &lt;64s 的，min 层装 &lt;64min 的，更远的进 overflow。
/// </para>
///
/// <para>
/// <b>这不是持久化结构。</b> 落库由 <see cref="ITimerStore"/> 负责，时间轮只是「到点叫我」的加速结构。
/// 进程重启后从库里扫一遍重建，所以时间轮丢了不丢事件——那才是持久定时器的意义。
/// </para>
///
/// <para>
/// <see cref="Add"/> / <see cref="Remove"/> 可从任意线程调（内部加锁）；
/// <see cref="Advance"/> 只允许一个调度线程调。投递在锁外做，避免慢 Actor 的背压堵住业务排定时器。
/// </para>
/// </summary>
public sealed class TimingWheel
{
    /// <summary>ms 层槽数。1024 槽 × 1ms ≈ 1s 量程：1s 内的定时器全部落在本层，精度 = tick 粒度。</summary>
    public const int MillisecondSlots = 1024;

    /// <summary>s 层槽数。64 槽 × 1s = 64s。</summary>
    public const int SecondSlots = 64;

    /// <summary>min 层槽数。64 槽 × 1min = 64min。</summary>
    public const int MinuteSlots = 64;

    private readonly record struct Entry(ActorId Owner, string TimerId, string Payload);

    private readonly object _gate = new();
    private readonly List<Entry>?[] _milliseconds = new List<Entry>?[MillisecondSlots];
    private readonly List<Entry>?[] _seconds = new List<Entry>?[SecondSlots];
    private readonly List<Entry>?[] _minutes = new List<Entry>?[MinuteSlots];

    /// <summary>超过 64 分钟的挂这里，每轮 min 层转一圈重扫一遍。</summary>
    private readonly List<(Entry Entry, DateTime DueAtUtc)> _overflow = new();

    /// <summary>当前排定的定时器 → (到期时刻, payload)。同 id 重排时用它判定 bucket 里的旧条目是否作废。</summary>
    private readonly Dictionary<(ActorId Owner, string TimerId), (DateTime DueAtUtc, string Payload)> _scheduled = new();

    private readonly IClock _clock;
    private DateTime _cursorUtc;

    private long _fired;
    private long _skippedStale;

    public TimingWheel(IClock clock)
    {
        _clock = clock;
        _cursorUtc = _clock.UtcNow.UtcDateTime;
    }

    /// <summary>已投递条数（累计）。</summary>
    public long FiredCount => Interlocked.Read(ref _fired);

    /// <summary>因同 id 重排或显式取消而作废的旧条目数（累计）。长期偏高 = 业务在反复重排同一 id。</summary>
    public long SkippedStaleCount => Interlocked.Read(ref _skippedStale);

    /// <summary>时间轮里当前排定的条数。</summary>
    public int Count
    {
        get { lock (_gate) return _scheduled.Count; }
    }

    /// <summary>排一条。同名覆盖：旧 bucket 条目不删除，靠 <see cref="_scheduled"/> 判定作废。</summary>
    public void Add(ActorId owner, string timerId, DateTime dueAtUtc, string payload = "")
    {
        if (string.IsNullOrEmpty(timerId))
            throw new ArgumentException("timerId 不能为空", nameof(timerId));

        lock (_gate)
        {
            var key = (owner, timerId);
            _scheduled[key] = (dueAtUtc, payload ?? "");

            var now = _clock.UtcNow.UtcDateTime;
            var delay = dueAtUtc - now;
            var entry = new Entry(owner, timerId, payload ?? "");

            // 已过期的塞进「紧邻当前游标的下一个槽」，下一次 Advance 就取到。
            // 塞 0 号槽是错的——那要等整圈，最长多 128ms 延迟，而重启恢复时可能有几万条
            // 已过期定时器，延迟会叠加成肉眼可见的「重启后一段时间内事件滚滚而来」。
            if (delay <= TimeSpan.Zero)
            {
                BucketAt(_milliseconds, CursorMilliseconds + 1).Add(entry);
                return;
            }

            // 向上取整：`(long)` 会截断，20.1ms 的定时器被塞进第 20ms 槽，
            // 到点那一刻它还没到期，复核判无效 → 永久丢弃（只体现在 SkippedStale 上）。
            // 定时器时刻来自业务算出的到期时间，很少正好落整毫秒，这条路径会命中大量条目。
            var ms = (long)Math.Ceiling(delay.TotalMilliseconds);
            if (ms < MillisecondSlots)
            {
                BucketAt(_milliseconds, CursorMilliseconds + ms).Add(entry);
            }
            else if (ms < SecondSlots * 1000L)
            {
                // 向下取整到「到期所在的那一秒」：在那一秒的边界收集后下沉到 ms 层精确定位。
                // 取整上界是错的——延迟 1.5s 会被放进 2 号槽、第 2 秒才下沉，白等 500ms。
                // 0 号槽不会出问题：ms 层量程已是 1024ms，进这一支的 ms 必然 >= 1024，
                // 除下来至少是 1，所以永远落不到「已经过去的 0 号槽」。
                long slot = CursorMilliseconds / 1000 + ms / 1000;
                BucketAt(_seconds, slot).Add(entry);
            }
            else if (delay < TimeSpan.FromMinutes(MinuteSlots))
            {
                long slot = CursorMilliseconds / 60_000 + ms / 60_000;
                BucketAt(_minutes, slot).Add(entry);
            }
            else
            {
                _overflow.Add((entry, dueAtUtc));
            }
        }
    }

    /// <summary>取消。只从索引里摘掉，bucket 里的条目在 Advance 时判作废。</summary>
    public void Remove(ActorId owner, string timerId)
    {
        lock (_gate) _scheduled.Remove((owner, timerId));
    }

    /// <summary>
    /// 推进到 <paramref name="nowUtc"/>，把到点的定时器交给 <paramref name="deliver"/>，返回投递条数。
    ///
    /// <para>
    /// <paramref name="maxDeliver"/> 是削峰阀：同秒到期 50 万条（赛季结算）时，
    /// 一次全投会把所有 Actor 邮箱同时打满，于是人人都因为「别人也到了」而超时。
    /// 超过阀值的部分按原到期时刻重新排进下一格，在后续 tick 里自然摊平——
    /// 代价是尾部事件的延迟从 &lt;100ms 变成「排队长度 / 每秒投递能力」。
    /// </para>
    /// </summary>
    public int Advance(
        DateTimeOffset nowUtc, Action<ActorId, string, string> deliver, int maxDeliver = int.MaxValue)
    {
        List<Entry>? batch = null;

        lock (_gate)
        {
            var now = nowUtc.UtcDateTime;

            // 时钟后退（手工钟回拨、NTP 校时）时不能重扫——那会把未来的定时器当到期。
            // 只把游标拉回当前时刻，已有 bucket 不动。
            if (now < _cursorUtc)
            {
                _cursorUtc = now;
                return 0;
            }

            long fromMs = _cursorUtc.Ticks / TimeSpan.TicksPerMillisecond;
            long toMs = now.Ticks / TimeSpan.TicksPerMillisecond;

            // ms 层只有 128 格，绕圈之后槽位会被复用，所以单次推进最多走一圈。
            // 超出一圈就不再靠槽位定位——见下面的 jumped 分支。
            long steps = toMs - fromMs;
            bool jumped = steps > MillisecondSlots;
            if (jumped) steps = MillisecondSlots;

            for (long i = 1; i <= steps; i++)
            {
                long ms = fromMs + i;
                Collect(_milliseconds[(int)(ms % MillisecondSlots)], ref batch);

                if (ms % 1000 == 0)
                {
                    // 秒层不能直接投递：粗层只知道「这一秒内到期」，直接投出去精度就是 1s。
                    // 下放到 ms 层再精确定位，精度才等于 tick 粒度（20ms）。
                    Downshift(_seconds[(int)((ms / 1000) % SecondSlots)], now, ms, ref batch);
                    if ((ms / 1000) % 60 == 0)
                        Downshift(_minutes[(int)((ms / 60_000) % MinuteSlots)], now, ms, ref batch);
                }
            }

            _cursorUtc = now;

            // 跳变补偿：tick 间隔被拖长（GC 大暂停、机器休眠、调试断点）超过一圈时，
            // 光靠「走 128 格」已经覆盖不到中间那段，而游标又要直接跳到 now，
            // 于是那一窗口里到期的秒级/分钟级定时器会**永远不投递**——没有报错、没有日志，
            // 业务侧只表现为「兵出去了不回来」。这里退回按到期时刻扫一遍索引表。
            // 正常 20ms tick 不会走到这里，所以热路径零成本。
            if (jumped) SweepAllDue(now, ref batch);

            if (_overflow.Count > 0) RescanOverflow(now, ref batch);
        }

        if (batch is null) return 0;

        // 超阀部分按原到期时刻重排：它们已经过期，所以会被塞进「下一个 ms 槽」，
        // 下一个 tick 继续投。不丢、不重复（重排前已从 _scheduled 摘除的才不重排）。
        if (batch.Count > maxDeliver)
        {
            lock (_gate)
            {
                for (int i = maxDeliver; i < batch.Count; i++)
                {
                    var e = batch[i];
                    if (_scheduled.TryGetValue((e.Owner, e.TimerId), out var due))
                        BucketAt(_milliseconds, CursorMilliseconds + 1).Add(e);
                }
            }
            batch.RemoveRange(maxDeliver, batch.Count - maxDeliver);
        }

        int delivered = 0;
        foreach (var entry in batch)
        {
            bool stillValid;
            string payload = "";
            lock (_gate)
            {
                // 取出后复核：同 id 重排 / 显式取消都会让旧条目失效。
                // 不复核的后果是同一事件投递两次，对「扣资源」类业务就是双扣。
                stillValid = _scheduled.TryGetValue((entry.Owner, entry.TimerId), out var slot)
                             && slot.DueAtUtc <= nowUtc.UtcDateTime;
                if (stillValid)
                {
                    _scheduled.Remove((entry.Owner, entry.TimerId));
                    payload = slot.Payload;
                }
            }

            if (!stillValid)
            {
                // 复核不过有两种截然不同的原因，必须分开处理：
                //   a) 索引里已没有这个 key —— 被取消或被重排覆盖，丢弃是正确的；
                //   b) 索引里有、但到期时刻还没到 —— 说明槽位取早了（时钟精度/取整误差）。
                //     对它计数当"作废"就是永久丢失：条目已从 bucket 里取出，再没人会投它。
                //     这种情况重新按剩余时间入轮，下一个 tick 自然到期。
                var key = (entry.Owner, entry.TimerId);
                bool requeued = false;
                lock (_gate)
                {
                    if (_scheduled.TryGetValue(key, out var pending))
                    {
                        long remaining = (long)Math.Ceiling((pending.DueAtUtc - nowUtc.UtcDateTime).TotalMilliseconds);
                        if (remaining > 0)
                        {
                            BucketAt(_milliseconds, CursorMilliseconds + remaining)
                                .Add(new Entry(entry.Owner, entry.TimerId, pending.Payload));
                            requeued = true;
                        }
                    }
                }
                if (!requeued) Interlocked.Increment(ref _skippedStale);
                continue;
            }

            deliver(entry.Owner, entry.TimerId, payload);
            delivered++;
        }

        Interlocked.Add(ref _fired, delivered);
        return delivered;
    }

    private long CursorMilliseconds => _cursorUtc.Ticks / TimeSpan.TicksPerMillisecond;

    private void SweepAllDue(DateTime now, ref List<Entry>? batch)
    {
        // 重复收集是安全的：同一 key 第二次会被后面的「取出后复核」判成 stale，
        // 因为第一次已经把它从 _scheduled 里摘掉了。
        foreach (var pair in _scheduled)
        {
            if (pair.Value.DueAtUtc <= now)
                (batch ??= new List<Entry>()).Add(new Entry(pair.Key.Owner, pair.Key.TimerId, pair.Value.Payload));
        }
    }

    private void RescanOverflow(DateTime now, ref List<Entry>? batch)
    {
        // 就地压缩，不建新表：轮转那一刻 overflow 可能很大（赛季结算），
        // 新建 List 会在这条热路径上多一次与存量等大的分配。
        int kept = 0;
        for (int i = 0; i < _overflow.Count; i++)
        {
            var (entry, dueAt) = _overflow[i];
            if (dueAt <= now)
            {
                (batch ??= new List<Entry>()).Add(entry);
            }
            else _overflow[kept++] = _overflow[i];
        }
        if (kept < _overflow.Count) _overflow.RemoveRange(kept, _overflow.Count - kept);
    }

    /// <summary>
    /// 粗层桶到点时逐条下沉：1s 内到期的进 ms 层精确定位，更远的回下一格粗层。
    /// 不下沉的后果是粗层精度 = 该层粒度（秒层 1s、分钟层 1min），
    /// 做建造完成/行军到达这类「必须在 ±100ms 内结算」的业务会在时间上漂。
    /// </summary>
    private void Downshift(List<Entry>? bucket, DateTime now, long nowMs, ref List<Entry>? batch)
    {
        if (bucket is null || bucket.Count == 0) return;

        foreach (var e in bucket)
        {
            var key = (e.Owner, e.TimerId);
            if (!_scheduled.TryGetValue(key, out var slot))
            {
                Interlocked.Increment(ref _skippedStale);
                continue;
            }

            var entry = new Entry(e.Owner, e.TimerId, slot.Payload);
            long remaining = (long)Math.Ceiling((slot.DueAtUtc - now).TotalMilliseconds);

            if (remaining <= 0) (batch ??= new List<Entry>()).Add(entry);
            else if (remaining < MillisecondSlots) BucketAt(_milliseconds, nowMs + remaining).Add(entry);
            else if (remaining < SecondSlots * 1000L) BucketAt(_seconds, nowMs / 1000 + remaining / 1000).Add(entry);
            else BucketAt(_minutes, nowMs / 60_000 + remaining / 60_000).Add(entry);
        }

        bucket.Clear();
    }

    private static void Collect(List<Entry>? bucket, ref List<Entry>? batch)
    {
        if (bucket is null || bucket.Count == 0) return;
        (batch ??= new List<Entry>()).AddRange(bucket);
        bucket.Clear();
    }

    private List<Entry> BucketAt(List<Entry>?[] slots, long index)
    {
        int i = (int)(((index % slots.Length) + slots.Length) % slots.Length);
        return slots[i] ??= new List<Entry>();
    }
}
