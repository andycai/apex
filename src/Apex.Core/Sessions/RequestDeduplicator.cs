using Apex.Diagnostics;
using Apex.Time;

namespace Apex.Sessions;

/// <summary>
/// 一次登记的结果。调用方必须分得开这几种，它们该做的事完全不同：
/// <list type="bullet">
/// <item><see cref="First"/>：第一次见到，去执行，结束后 <c>Complete</c>。</item>
/// <item><see cref="Replay"/>：已完成过，把缓存的响应原样发回去。</item>
/// <item><see cref="InFlight"/>：同一条请求正在执行，什么都不发（那次的响应会带回同一个请求号）。</item>
/// <item><see cref="Expired"/>：**见过，但已经出了幂等窗口**。按 D1 的决定不做「照旧执行」，
/// 而是回一个可重试的错误——重新执行才是双扣，而客户端拿不到响应就会重试。</item>
/// <item><see cref="Unregistered"/>：表满（全是在执行中的条目），这一次没有重放保护，但照常执行。</item>
/// </list>
/// </summary>
public enum DedupeOutcome
{
    First,
    Replay,
    InFlight,
    Expired,
    Unregistered,
}

/// <summary>
/// RPC 请求去重：同一请求只执行一次，重放直接回第一次的响应帧。
///
/// 为什么需要它：客户端超时重发是最常见的重放来源——它并不恶意，只是没收到响应。
/// 没有这一层，`AddCoinsReq` 发两次就真的加两次币，而「网络重试」在移动端是常态。
///
/// 两种键，对应两种作用域：
/// <list type="bullet">
/// <item>没带 IdemToken：按 <c>(uid, ConnectionId, MsgId, RequestId)</c> 去重。覆盖「同一条连接上超时重发」。</item>
/// <item>带了 IdemToken：按 <c>(uid, MsgId, IdemToken)</c> 去重，**刻意不看连接**。覆盖
/// 「断线重连之后重发」——这才是真丢包的那一类，而 RequestId 按连接分配、重连后从 1 重编号，
/// 按它去重会把新连接的第一次请求当成重放，回一份毫不相干的旧响应。</item>
/// </list>
///
/// 边界：客户端换了 IdemToken 重发，框架无从判断那是重试还是新请求——那是业务语义，
/// 属于 handler 自己的幂等键。
///
/// <para>
/// <b>按分片存放。</b>整张表是一个全局字典时，一条连接（或一个刷单脚本）灌满的条目会把
/// 别人的条目挤出去——被挤掉的恰好是「还没过窗口的重放保护」，而它被挤掉时没有任何痕迹。
/// 所以按键分到 <see cref="ShardCount"/> 个分片里，每个分片各自有容量、各自计数：
/// 一个分片满只伤到映射到它的那些连接，<see cref="FullShardCount"/> 与
/// <see cref="ShardDropped"/> 让「某一片满了」变成可看见的数字（第一次满时还会打一行 stderr，
/// 每个分片只打一次，不会刷日志）。
/// </para>
///
/// <para>
/// 容量是硬上限，而这张表**本身就是幂等保护的唯一载体**：一旦它没能记住某条请求，
/// 那个请求就真的会再执行一次。所以它有三种「静默失效」必须能被数出来，否则运维
/// 只会看到「偶发双扣」而查不到原因：
/// <list type="bullet">
/// <item><see cref="Evicted"/>：分片满时挤掉了一条**已完成**的响应。请求照常执行、也能重放，
/// 但配置的窗口（默认 2 分钟）实际被压缩成「最近 <see cref="Capacity"/> 条」——
/// 高吞吐下这才是常态，它才真正决定「多久之内的重发还能被认出来」。</item>
/// <item><see cref="Dropped"/>：分片里全是在执行的请求，新请求放弃登记。这一条更严重：
/// 它意味着并发的在飞请求已经超过该分片的容量，那些请求完全没有重放保护。</item>
/// <item><see cref="Expired"/>：窗口外的同键重发（D1 之后它不再是「重新执行」，而是被拒）。</item>
/// </list>
/// 三个数都累积、不归零，对应 <see cref="ApexTelemetry.DedupeEvicted"/> /
/// <see cref="ApexTelemetry.DedupeDropped"/> / <see cref="ApexTelemetry.DedupeExpired"/>。
/// </para>
/// </summary>
public sealed class RequestDeduplicator
{
    /// <summary>分片数上限。再多也只是把锁分得更细，代价（字典数量、聚合读取）开始盖过收益。</summary>
    public const int MaxShards = 16;

    /// <summary>
    /// 过期条目作为墓碑留在表里的时长。与 <c>RedisOptions.DedupeExpiryRetention</c> **同一个默认值**
    /// （后者直接引用这里），两处不许各写一份改成不同的数：单机与跨节点必须是同一条时间界。
    /// </summary>
    public static readonly TimeSpan DefaultExpiryRetention = TimeSpan.FromMinutes(10);

    /// <summary>每个分片至少按这么多条算，否则容量小的表（测试里的 2、8）会被切成无数个一条装的分片。</summary>
    private const int MinCapacityPerShard = 64;

    /// <summary>
    /// 去重键。两套字段用零值区分，不要混用：
    /// <see cref="ConnectionId"/> 非零 = 连接内去重（<see cref="OfRequest"/>）；
    /// <see cref="IdemToken"/> 非零 = 玩家级去重（<see cref="OfIdemToken"/>）。
    /// </summary>
    public readonly record struct Key(long Uid, long ConnectionId, int MsgId, int RequestId, long IdemToken)
    {
        /// <summary>
        /// 连接内去重。<see cref="ConnectionId"/> 不能省：RequestId 是**按连接**分配的，
        /// 玩家重连后从 1 重新编号，只按 uid 记会让新连接的第 1 号请求命中旧连接的缓存。
        /// </summary>
        public static Key OfRequest(long uid, long connectionId, int msgId, int requestId)
            => new(uid, connectionId, msgId, requestId, 0);

        /// <summary>
        /// 玩家级去重。<see cref="MsgId"/> 也进键，不是保守而是必须：
        /// 如果只按 <c>(uid, token)</c>，一个把 token 复用给另一条消息的客户端 bug
        /// 会收到上一条消息的缓存响应——那比多执行一次糟糕得多（多执行一次至少账目是真的）。
        /// </summary>
        public static Key OfIdemToken(long uid, int msgId, long idemToken)
            => new(uid, 0, msgId, 0, idemToken);

        /// <summary>是否跨连接（由 IdemToken 去重）。</summary>
        public bool IsPlayerScoped => IdemToken != 0;
    }

    private readonly int _capacity;
    private readonly int _shardCapacity;
    private readonly TimeSpan _window;
    private readonly long _retentionMs;
    private readonly IClock _clock;
    private readonly Shard[] _shards;

    private sealed class Entry
    {
        public byte[]? Frame;   // null = 还在执行
        public long ExpiresAtTicks;
        public string Lease = string.Empty; // 登记代号：只有本次执行能写回这个条目
    }

    /// <summary>
    /// 淘汰队列里的一个位置：键 + 登记代号。
    ///
    /// <para>
    /// 为什么位置要带代号：同一个键过期后允许重新登记，队列里就会**留下两个位置指向同一个键**——
    /// 旧位置属于已经作废的那次登记。只看键的话，旧位置会指到新登记的条目上（它离过期还很远），
    /// <see cref="Sweep"/> 一旦在这里停住，排在它后面的真墓碑就再也扫不到。
    /// </para>
    /// </summary>
    private readonly record struct Position(Key Key, string Lease);

    /// <summary>一个分片：自己的表、自己的淘汰队列、自己的锁与计数。分片之间不共享任何可变状态。</summary>
    private sealed class Shard
    {
        public readonly Dictionary<Key, Entry> Entries = new();
        public readonly Queue<Position> Order = new();
        public readonly object Gate = new();
        public long Evicted;
        public long Dropped;
        public long Expired;
        public bool ReportedFull;
    }

    /// <param name="capacity">最多记多少条，是硬上限；超出后淘汰最旧的（重放窗口有限，不追求全历史）。
    /// 表里全是执行中的条目时不再腾位，而是让新请求放弃登记——执行中的条目不删。</param>
    /// <param name="window">同一条请求多久内算重放。过了窗口的同键重发按 D1 拒绝，不重新执行。</param>
    /// <param name="clock">时间源；不传用进程时钟。窗口到期与「过了多久」都从这里读。</param>
    /// <param name="expiryRetention">过期条目作为墓碑再留多久；不传用 <see cref="DefaultExpiryRetention"/>，
    /// 与 Redis 侧的 <c>DedupeExpiryRetention</c> 同源。</param>
    public RequestDeduplicator(int capacity = 8192, TimeSpan? window = null, IClock? clock = null,
        TimeSpan? expiryRetention = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity), "容量必须为正数");
        _capacity = capacity;
        _window = window ?? TimeSpan.FromMinutes(2);
        _clock = clock ?? SystemClock.Instance;
        if (_window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window), "窗口必须为正数");
        var retention = expiryRetention ?? DefaultExpiryRetention;
        if (retention <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(expiryRetention), "墓碑期必须为正数");
        _retentionMs = (long)retention.TotalMilliseconds;

        // 容量小到切开就没意义时退化成单分片：测试里的 capacity=2 不该被切成两片各一条。
        var shards = Math.Clamp(capacity / MinCapacityPerShard, 1, MaxShards);
        _shards = new Shard[shards];
        for (int i = 0; i < shards; i++) _shards[i] = new Shard();
        // 上取整：配置 1000、16 片时每片 63 条，总量 1008 ≥ 1000，不会比配置更小。
        _shardCapacity = (capacity + shards - 1) / shards;
    }

    /// <summary>实际用到的分片数。1 = 容量太小、没有分片。</summary>
    public int ShardCount => _shards.Length;

    /// <summary>配置的总容量。<see cref="Evicted"/> / <see cref="Dropped"/> 是否异常，要对着它看。</summary>
    public int Capacity => _capacity;

    /// <summary>当前条目总数（含已过期、留着当「窗口外重复」证据的那些）。</summary>
    public int Count
    {
        get
        {
            int total = 0;
            foreach (var shard in _shards) { lock (shard.Gate) total += shard.Entries.Count; }
            return total;
        }
    }

    /// <summary>因分片满而被挤掉的**已完成**条目数。非 0 不代表出错，而是代表
    /// 「重放窗口已从配置的时长退化为最近 <see cref="Capacity"/> 条」。</summary>
    public long Evicted
    {
        get { long total = 0; foreach (var shard in _shards) total += Interlocked.Read(ref shard.Evicted); return total; }
    }

    /// <summary>因分片里全是在执行的条目而放弃登记的请求数。**非 0 就是缺陷信号**：
    /// 这些请求没有任何重放保护，客户端重发会真的再执行一次（经济操作即双扣）。</summary>
    public long Dropped
    {
        get { long total = 0; foreach (var shard in _shards) total += Interlocked.Read(ref shard.Dropped); return total; }
    }

    /// <summary>窗口外同键重发的次数（被拒绝的那些）。非 0 说明有客户端在拿旧幂等键重试。</summary>
    public long Expired
    {
        get { long total = 0; foreach (var shard in _shards) total += Interlocked.Read(ref shard.Expired); return total; }
    }

    /// <summary>已经满过（放弃过至少一条登记）的分片数。&gt; 0 时该去看 <see cref="ShardDropped"/> 是哪一片。</summary>
    public int FullShardCount
    {
        get { int total = 0; foreach (var shard in _shards) if (Volatile.Read(ref shard.ReportedFull)) total++; return total; }
    }

    /// <summary>某条连接落到哪个分片。测试用它挑「同一片」与「另一片」的连接。</summary>
    public int ShardOfConnection(long connectionId) => IndexOf(Key.OfRequest(0, connectionId, 0, 0));

    /// <summary>某个分片放弃登记的条数。</summary>
    public long ShardDropped(int shard) => Interlocked.Read(ref _shards[shard].Dropped);

    /// <summary>
    /// 登记一次请求，并给出 <see cref="DedupeOutcome"/> 与本次执行的代号。
    /// 返回 true：第一次见到，调用方去执行并最终 <see cref="Complete"/>（<see cref="DedupeOutcome.Unregistered"/> 也返回 true：照常执行，但代号为空）。
    /// 返回 false：不要执行——看 <paramref name="outcome"/> 决定是重放、静等还是回可重试错误。
    /// </summary>
    /// <param name="lease">本次登记产出的代号；之后 <see cref="Complete"/> / <see cref="CompleteWithoutReply"/> /
    /// <see cref="Forget"/> 必须带回来。重放/在飞/过期/放弃登记时为空。调用方不要自己拼。</param>
    public bool TryBegin(in Key key, out byte[]? cachedFrame, out DedupeOutcome outcome, out string? lease)
    {
        var shard = _shards[IndexOf(key)];
        var now = _clock.TimestampMs;
        int evicted = 0;
        bool dropped = false;
        bool expired = false;
        bool firstTime = false;
        int live;
        lease = null;
        cachedFrame = null;
        lock (shard.Gate)
        {
            Sweep(shard, now);
            bool reRegister = true;
            if (shard.Entries.TryGetValue(key, out var entry))
            {
                live = shard.Entries.Count;
                if (now >= entry.ExpiresAtTicks + _retentionMs)
                {
                    // 墓碑期也过了：允许重新登记（与 Redis 的键 TTL 到点同一条界）。
                    // 队列里可能留着同一个键的旧位置，后面按「字典里查不到/指向新条目」跳过。
                    shard.Entries.Remove(key);
                }
                else if (entry.ExpiresAtTicks <= now)
                {
                    // D1：窗口外的同键重发既不能重放（结果可能已被后续请求改变），
                    // 也不能重新执行（那正是双扣）。拒绝，让客户端拿新幂等键重来。
                    // 执行中（Frame is null）过窗口也一样：条目变成墓碑，不删。
                    Interlocked.Increment(ref shard.Expired);
                    expired = true;
                    cachedFrame = null;
                    reRegister = false;
                }
                else
                {
                    cachedFrame = entry.Frame;
                    reRegister = false;
                }
            }
            else
            {
                live = 0;
                cachedFrame = null;
            }

            if (reRegister)
            {
                // 容量淘汰只挑**真过期**（now >= expires + retain）的条目；
                // 执行中/未过 retain 的墓碑与活条目一律不挤掉——挤掉等于给双扣开门。
                // 一轮扫下来一个都挑不出来，就放弃登记这一次（可观测的保护降级）。
                var attempts = shard.Order.Count;
                while (shard.Entries.Count >= _shardCapacity && attempts-- > 0 && shard.Order.Count > 0)
                {
                    var position = shard.Order.Dequeue();
                    if (!shard.Entries.TryGetValue(position.Key, out var e)) continue;
                    // 代号不符 = 这个位置属于更早的那次登记，作废。这里只丢这个位置；
                    // 条目本身的去留由下面的过期判定决定（只有真过期才会 Remove）。
                    // 不带这一行也不会删错条目，它只是让陈旧位在淘汰循环里顺手收敛。
                    if (!string.Equals(e.Lease, position.Lease, StringComparison.Ordinal)) continue;
                    if (now < e.ExpiresAtTicks + _retentionMs) { shard.Order.Enqueue(position); continue; }
                    shard.Entries.Remove(position.Key);
                    evicted++;
                }
                if (evicted > 0) Interlocked.Add(ref shard.Evicted, evicted);

                if (shard.Entries.Count >= _shardCapacity)
                {
                    Interlocked.Increment(ref shard.Dropped);
                    dropped = true;
                    cachedFrame = null;
                    live = shard.Entries.Count;
                    if (!shard.ReportedFull)
                    {
                        // 每个分片只报一次：满不是一次性事件，但日志要能定位「哪一片」就够，
                        // 之后的次数看 ShardDropped。走 stderr 与 TransportEvents 的兜底同一个口径。
                        shard.ReportedFull = true;
                        Console.Error.WriteLine(
                            $"[dedupe] 分片 {IndexOf(key)}/{_shards.Length} 已满（在飞 {live} 条 ≥ {_shardCapacity}），"
                            + "新请求放弃登记：这些请求没有重放保护，重发会再执行一次");
                    }
                }
                else
                {
                    var fresh = new Entry
                    {
                        ExpiresAtTicks = now + (long)_window.TotalMilliseconds,
                        Lease = Guid.NewGuid().ToString("N"),
                    };
                    shard.Entries[key] = fresh;
                    // 旧位置（上一次登记留下的）刻意不摘：Sweep 按代号认出它已作废并继续往下扫。
                    shard.Order.Enqueue(new Position(key, fresh.Lease));
                    cachedFrame = null;
                    firstTime = true;
                    lease = fresh.Lease;
                    live = shard.Entries.Count;
                }
            }
        }

        outcome = expired ? DedupeOutcome.Expired
            : firstTime ? DedupeOutcome.First
            : dropped ? DedupeOutcome.Unregistered
            : cachedFrame is not null ? DedupeOutcome.Replay
            : DedupeOutcome.InFlight;

        // 重放命中不采样：条目数由「登记」这个动作代表，抓重放只会让同一个数字重复 1000 次。
        if (firstTime || dropped || expired) Emit(evicted, dropped, expired, live);
        return firstTime || dropped;
    }

    /// <summary>执行结束，记下响应帧（成功或失败都记：重放应该拿到同一个结果）。
    /// 代号不符或条目已过期 = no-op：迟到的旧执行不许复活墓碑、也不许冲掉新执行的帧。</summary>
    public void Complete(in Key key, string? lease, byte[] frame)
    {
        var shard = _shards[IndexOf(key)];
        var now = _clock.TimestampMs;
        lock (shard.Gate)
        {
            if (!shard.Entries.TryGetValue(key, out var entry)) return;
            if (now >= entry.ExpiresAtTicks) return;
            if (!string.Equals(entry.Lease, lease, StringComparison.Ordinal)) return;
            entry.Frame = frame;
            entry.ExpiresAtTicks = now + (long)_window.TotalMilliseconds;
        }
    }

    /// <summary>
    /// 执行结束但**没有响应帧**（Notify 也带 IdemToken 的情形）。
    ///
    /// <para>
    /// 标成「已完成、无事可回」而不是直接丢掉条目：丢掉的话重发会被当成第一次请求
    /// 再执行一遍——而 Notify 恰恰是「扣了钱再告诉你」那类消息最常用的形式，
    /// 重复执行等于双扣。记一个空帧，重放时既不发任何东西、也不会再执行。
    /// </para>
    /// </summary>
    public void CompleteWithoutReply(in Key key, string? lease)
    {
        var shard = _shards[IndexOf(key)];
        var now = _clock.TimestampMs;
        lock (shard.Gate)
        {
            if (!shard.Entries.TryGetValue(key, out var entry)) return;
            if (now >= entry.ExpiresAtTicks) return;
            if (!string.Equals(entry.Lease, lease, StringComparison.Ordinal)) return;
            entry.Frame = Array.Empty<byte>();
            entry.ExpiresAtTicks = now + (long)_window.TotalMilliseconds;
        }
    }

    /// <summary>
    /// 连接断开时清掉它留下的连接内条目——RequestId 的作用域就是这条连接，留着只会污染下一次重连。
    ///
    /// <para>
    /// **跨连接条目（带 IdemToken 的那些）必须留下**：它们的存在就是为了让重连后的重发
    /// 撞上缓存，清掉等于把整条功能关掉，而且症状很隐蔽——只在「重连 + 重发」这个
    /// 组合下双扣币。判据靠 <c>Key.ConnectionId == 0</c>，不是靠「是不是这条连接建的」。
    /// 连接内条目按 <c>ConnectionId</c> 分片，所以只碰一个分片。
    /// </para>
    /// </summary>
    public int ForgetConnection(long connectionId)
    {
        var shard = _shards[IndexOf(Key.OfRequest(0, connectionId, 0, 0))];
        lock (shard.Gate)
        {
            var doomed = shard.Entries.Keys
                .Where(k => k.ConnectionId == connectionId && !k.IsPlayerScoped)
                .ToArray();
            foreach (var key in doomed) shard.Entries.Remove(key);
            return doomed.Length;
        }
    }

    /// <summary>执行没能产出响应（比如连接断了），允许对端重试时重新执行。</summary>
    public void Forget(in Key key, string? lease)
    {
        var shard = _shards[IndexOf(key)];
        long now = _clock.TimestampMs;
        lock (shard.Gate)
        {
            if (!shard.Entries.TryGetValue(key, out var entry)) return;
            // 窗口外不许释放：条目已经变成「过期证据」（无论 Frame 是否为 null，
            // 执行中过窗口同样是墓碑），客户端的同键重发正靠它被判成 Expired。
            // 迟到的失败（handler 回了错误帧 / 抛异常 / 在途满了 shed）若在这里删掉，
            // 同一个令牌立刻变回「第一次见」——下一次重发就会再执行一次，那正是双扣。
            // 与 Redis 侧 ForgetScript 的 expires 守卫同构。
            if (now >= entry.ExpiresAtTicks) return;
            // 旧执行的迟到释放也不许删掉新执行的条目。
            if (!string.Equals(entry.Lease, lease, StringComparison.Ordinal)) return;
            shard.Entries.Remove(key);
        }
    }

    /// <summary>
    /// 键落哪个分片：连接内条目按 ConnectionId，玩家级条目按 (uid, token)。
    /// 同一连接的所有请求必然落在同一片——这正是「一片满只伤一片」的前提。
    /// </summary>
    private int IndexOf(in Key key)
    {
        if (_shards.Length == 1) return 0;
        var hash = key.IsPlayerScoped
            ? Mix((ulong)key.Uid ^ ((ulong)key.IdemToken * 0x9E3779B97F4A7C15UL))
            : Mix((ulong)key.ConnectionId);
        return (int)(hash % (ulong)_shards.Length);
    }

    /// <summary>splitmix64 的收尾混合：连接号通常连号，直接取模会让相邻连接全挤进同一片。</summary>
    private static ulong Mix(ulong x)
    {
        x ^= x >> 33;
        x *= 0xFF51AFD7ED558CCDUL;
        x ^= x >> 33;
        x *= 0xC4CEB9FE1A85EC53UL;
        x ^= x >> 33;
        return x;
    }

    /// <summary>三种失效只在真的发生时发指标；正常路径（不挤、不丢、不过期）只记一次条目数采样。</summary>
    private static void Emit(int evicted, bool dropped, bool expired, int count)
    {
        if (evicted > 0) ApexTelemetry.DedupeEvicted.Add(evicted);
        if (dropped) ApexTelemetry.DedupeDropped.Add(1);
        if (expired) ApexTelemetry.DedupeExpired.Add(1);
        ApexTelemetry.DedupeEntries.Record(count);
    }

    private void Sweep(Shard shard, long now)
    {
        while (shard.Order.Count > 0)
        {
            var position = shard.Order.Peek();
            if (!shard.Entries.TryGetValue(position.Key, out var entry)) { shard.Order.Dequeue(); continue; }
            // 代号不符 = 这个位置属于那个键更早的那次登记（过期后重新登记又入队了一次）。
            // 作废的是**这个位置**，不是那个键：条目是新登记的、离过期还远，直接 return
            // 会让排在后面的真墓碑永远轮不到。只丢位置，继续往下扫。
            if (!string.Equals(entry.Lease, position.Lease, StringComparison.Ordinal))
            {
                shard.Order.Dequeue();
                continue;
            }
            if (now < entry.ExpiresAtTicks + _retentionMs) return;
            // 过了墓碑期才允许删：窗口刚过就删会把「同键重发」重新变成 First（双扣通道）。
            // 执行中（Frame is null）也走同一条界——执行中过窗口 = 墓碑，不是垃圾。
            shard.Order.Dequeue();
            shard.Entries.Remove(position.Key);
        }
    }
}
