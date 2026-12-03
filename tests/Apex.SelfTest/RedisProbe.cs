using Apex.Persistence.Redis;
using Apex.Protocol;
using Apex.Sessions;
using StackExchange.Redis;

namespace Apex.Demo;

/// <summary>
/// 跨实例状态表（去重 / 分布 / 配额）的契约实测。与主自测分开，因为要一个真 redis-server。
///
/// <para>
/// 为什么必须单独跑：三张表都是 Lua 脚本，「凭据不符时不覆盖」「在途与已完成要分得开」
/// 「旧连接的晚到解绑不能擦掉新连接」这几条只在真 Redis 上成立或不成立，
/// 进程内实现与它们无关——用假实现测出来的绿不能替它们背书。
/// </para>
/// <para>
/// 幂等：键前缀带进程号，跑前跑后各清一次，不碰别的进程/别的环境的键。
/// </para>
/// </summary>
public static class RedisProbe
{
    public static async Task RunAsync(string connectionString)
    {
        Console.WriteLine($"== Redis 跨节点状态表实测（{connectionString}）==");

        var options = new RedisOptions
        {
            ConnectionString = connectionString,
            // 进程号进前缀：同一个 Redis 上并发跑两次探针不许互相清键。
            KeyPrefix = $"apexprobe{Environment.ProcessId}",
            // 1s 超时：探针的意义之一是证明连不上会快速失败，而不是挂死。
            OperationTimeout = TimeSpan.FromSeconds(1),
            // 短窗口：过期后的 D1 拒绝判据不能真的等两分钟。
            DedupeTtl = TimeSpan.FromMilliseconds(600),
            // 墓碑也只留一小会儿：窗口外拒绝必须在「窗口 + 保留期」内成立，
            // 保留期之后的重新执行是「存储有界」的代价，这里把它也钉成可见的边界。
            DedupeExpiryRetention = TimeSpan.FromMilliseconds(1500),
        };
        using var stores = new RedisCrossNodeStores(options);
        var ct = CancellationToken.None;

        // 先 PING：不先探一下的话，连不上时第一个抛出的命令是后面的 SCAN，
        // 报错里会写「Timeout performing SCAN」，看上去像是在怪扫键。
        await stores.Connection.GetDatabase().PingAsync().ConfigureAwait(false);

        await ClearAsync(stores, options).ConfigureAwait(false);
        try
        {
            await DedupeAsync(stores, options, ct).ConfigureAwait(false);
            await DedupeLateCompletionAsync(stores, options, ct).ConfigureAwait(false);
            await BindingsAsync(stores, options, ct).ConfigureAwait(false);
            await QuotasAsync(stores, options, ct).ConfigureAwait(false);
        }
        finally
        {
            await ClearAsync(stores, options).ConfigureAwait(false);
        }
    }

    private static async Task DedupeAsync(RedisCrossNodeStores stores, RedisOptions options, CancellationToken ct)
    {
        var key = new PlayerDedupeKey(9001, 1001, 123456789);

        var first = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("首次登记是 First", first.IsFirst);
        SelfTestSuite.Check("First 带持有凭据（完成时要靠它认领）", !string.IsNullOrEmpty(first.Lease));

        var inFlight = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("执行中重发既不是 First 也没有帧（什么都不回，等第一次的应答）",
            !inFlight.IsFirst && inFlight.Frame is null);

        var frame = new byte[] { 0, 1, 2, 255, 254, 0 };
        await stores.Dedupe.CompleteAsync(key, first.Lease!, frame, ct).ConfigureAwait(false);

        var replay = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("完成后重发 = Replay", !replay.IsFirst);
        SelfTestSuite.CheckEq("重放的帧逐字节一致（含 0x00 / 0xFF）",
            Convert.ToHexString(replay.Frame!), Convert.ToHexString(frame));

        // 原持有者在 TTL 过后才完成：此时键可能已被别人重新登记，无条件写回会改掉别人的结果。
        await stores.Dedupe.CompleteAsync(key, "别人的凭据", new byte[] { 9, 9, 9 }, ct).ConfigureAwait(false);
        var still = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("陌生凭据的完成不覆盖已有结果",
            Convert.ToHexString(still.Frame!), Convert.ToHexString(frame));

        await stores.Dedupe.ForgetAsync(key, "别人的凭据", ct).ConfigureAwait(false);
        var guarded = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("陌生凭据的 Forget 删不掉别人的条目", !guarded.IsFirst);

        await stores.Dedupe.ForgetAsync(key, first.Lease!, ct).ConfigureAwait(false);
        var fresh = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("持有凭据的 Forget 之后可以重新开始", fresh.IsFirst);

        // 空帧 = Notify 那次已完成、无事可回；它必须和「还在执行」分得开。
        var notifyKey = new PlayerDedupeKey(9001, 1002, 42);
        var notify = await stores.Dedupe.TryBeginAsync(notifyKey, ct).ConfigureAwait(false);
        await stores.Dedupe.CompleteAsync(notifyKey, notify.Lease!, ReadOnlyMemory<byte>.Empty, ct)
            .ConfigureAwait(false);
        var notifyReplay = await stores.Dedupe.TryBeginAsync(notifyKey, ct).ConfigureAwait(false);
        SelfTestSuite.Check("空帧重放是「已完成但无事可回」，不是执行中",
            !notifyReplay.IsFirst && notifyReplay.Frame is { Length: 0 });

        // 重放不续期：续期会让「重试快于 ttl 的客户端」永远不过期，等于没有窗口。
        // 这条只能看 PTTL——重放本身每次都成功，续不续期它都一样绿。
        var db = stores.Connection.GetDatabase();
        // 留 200ms 的间隔再重放：不续期的话剩余寿命必须跟着减少，
        // 续期则会跳回满窗口。比「前后各读一次直接比较」稳得多——那只有 1ms 的余量。
        var ttlBefore = await db.KeyTimeToLiveAsync(DedupeKey(options, notifyKey)).ConfigureAwait(false);
        await Task.Delay(200, ct).ConfigureAwait(false);
        await stores.Dedupe.TryBeginAsync(notifyKey, ct).ConfigureAwait(false);
        var ttlAfter = await db.KeyTimeToLiveAsync(DedupeKey(options, notifyKey)).ConfigureAwait(false);
        SelfTestSuite.Check("重放不延长去重窗口（否则持续重试的幂等键永不过期）",
            ttlBefore is not null && ttlAfter is not null && ttlAfter <= ttlBefore - TimeSpan.FromMilliseconds(150),
            $"(before={ttlBefore?.TotalMilliseconds:F0}ms, after={ttlAfter?.TotalMilliseconds:F0}ms)");

        // ── D1：窗口外同键重发 = 拒绝，不是重新执行 ──
        // 这一段的旧断言是「过期后重新登记为 First」。那是 D1 之前的语义，也正是双扣通道：
        // 客户端拿旧幂等键重试，服务端又执行一次。现在窗口过后键变成墓碑（仍在、但已过期）。
        await Task.Delay(options.DedupeTtl + TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
        var tombstoneTtl = await db.KeyTimeToLiveAsync(DedupeKey(options, key)).ConfigureAwait(false);
        SelfTestSuite.Check("窗口过后条目还在（墓碑），不是被 TTL 直接丢掉",
            tombstoneTtl is not null && tombstoneTtl > TimeSpan.Zero, $"(ttl={tombstoneTtl?.TotalMilliseconds:F0}ms)");

        var expired = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("窗口外的同键重发是 Expired（既不重放、也不重新执行）",
            !expired.IsFirst && expired.ExpiredOutcome && expired.Frame is null,
            $"(first={expired.IsFirst}, expired={expired.ExpiredOutcome}, frame={expired.Frame?.Length})");

        var again = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("墓碑期间反复重发一直被拒（不会退化成重新执行）",
            again.ExpiredOutcome && !again.IsFirst);

        var rotated = new PlayerDedupeKey(key.Uid, key.MsgId, key.IdemToken + 1);
        var rotatedSlot = await stores.Dedupe.TryBeginAsync(rotated, ct).ConfigureAwait(false);
        SelfTestSuite.Check("换个新幂等键就照常执行（拒绝是可重试的，不是把玩家挡住）", rotatedSlot.IsFirst);
        await stores.Dedupe.CompleteAsync(rotated, rotatedSlot.Lease!, Array.Empty<byte>(), ct).ConfigureAwait(false);

        // 墓碑过期后旧键才会重新被当成第一次。这是有界存储的边界，不是「窗口外会执行」：
        // 窗口外拒绝的硬保证是 DedupeTtl + DedupeExpiryRetention。
        await Task.Delay(options.DedupeExpiryRetention + TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
        var gone = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("墓碑也过期后才允许重新登记（边界=窗口+保留期）", gone.IsFirst,
            $"(retention={options.DedupeExpiryRetention.TotalMilliseconds:F0}ms)");
    }

    private static async Task DedupeLateCompletionAsync(
        RedisCrossNodeStores stores, RedisOptions options, CancellationToken ct)
    {
        // 迟到的完成：handler 跑过了整个窗口才回来。旧脚本只验 lease，于是会把墓碑
        // 改写成 done + 新帧并续期——客户端刚被告知「换键」，旧令牌又变成可重放的。
        // 标记串是 ASCII 的 4 个字符：如果它被写回去，下面的断言能把它找出来。
        var marker = new byte[] { 0x47, 0x31, 0x2D, 0x53, 0x54, 0x41, 0x4C, 0x45 }; // "G1-STALE"
        var key = new PlayerDedupeKey(9001, 1003, 777001);

        var beginA = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("迟到完成：窗口内 Begin A 是 First", beginA.IsFirst);

        // 窗口内完成一次（带旧帧），让条目进入「已完成」形态，跟真实的重放路径一致。
        await stores.Dedupe.CompleteAsync(key, beginA.Lease!, marker, ct).ConfigureAwait(false);
        await Task.Delay(options.DedupeTtl + TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);

        var beginB = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("迟到完成：过窗口后 Begin B 是 Expired", beginB.ExpiredOutcome && !beginB.IsFirst,
            $"(first={beginB.IsFirst}, expired={beginB.ExpiredOutcome})");

        // 原持有者的 lease 依然对得上——这正是旧脚本会写回去的场景。
        await stores.Dedupe.CompleteAsync(key, beginA.Lease!, marker, ct).ConfigureAwait(false);

        var beginC = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("迟到完成不复活墓碑：再 Begin 仍是 Expired，不是 Replay",
            beginC.ExpiredOutcome && !beginC.IsFirst,
            $"(first={beginC.IsFirst}, expired={beginC.ExpiredOutcome})");
        SelfTestSuite.Check("迟到完成没有把旧帧写回去（读不到旧帧的标记串）",
            beginC.Frame is null || !beginC.Frame.AsSpan().SequenceEqual(marker),
            $"(frame={(beginC.Frame is null ? "null" : Convert.ToHexString(beginC.Frame))})");

        // 迟到的失败（Forget）：ServerHost 有三处会 ForgeDedupeAsync——在途满了 shed、
        // handler 回了错误帧、handler 抛非 ActorOutcomeUnknown 异常。它们都带着原 lease，
        // 所以 lease 守卫拦不住；只有 expires 守卫能拦住「窗口外删墓碑」。
        var forgetKey = new PlayerDedupeKey(9001, 1004, 777002);
        var forgetA = await stores.Dedupe.TryBeginAsync(forgetKey, ct).ConfigureAwait(false);
        SelfTestSuite.Check("迟到释放：窗口内 Begin A 是 First", forgetA.IsFirst);
        await Task.Delay(options.DedupeTtl + TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);

        var forgetB = await stores.Dedupe.TryBeginAsync(forgetKey, ct).ConfigureAwait(false);
        SelfTestSuite.Check("迟到释放：过窗口后 Begin B 是 Expired", forgetB.ExpiredOutcome && !forgetB.IsFirst);

        await stores.Dedupe.ForgetAsync(forgetKey, forgetA.Lease!, ct).ConfigureAwait(false);

        var forgetC = await stores.Dedupe.TryBeginAsync(forgetKey, ct).ConfigureAwait(false);
        SelfTestSuite.Check("迟到的 Forget 不删墓碑：再 Begin 仍是 Expired，不是 First",
            forgetC.ExpiredOutcome && !forgetC.IsFirst,
            $"(first={forgetC.IsFirst}, expired={forgetC.ExpiredOutcome})");
    }

    private static async Task BindingsAsync(RedisCrossNodeStores stores, RedisOptions options, CancellationToken ct)
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        await stores.Bindings.BindAsync(new PlayerBinding(9001, "node-1", 111, expires), ct)
            .ConfigureAwait(false);

        // 写入得原子：HSET 与 PEXPIREAT 分开做的话，两步之间崩掉就留下一条永远不过期的
        // 死绑定。看 PTTL 才看得见——查回来的内容一模一样。
        var ttl = await stores.Connection.GetDatabase().KeyTimeToLiveAsync(BindKey(options, 9001))
            .ConfigureAwait(false);
        SelfTestSuite.Check("绑定写入同时带上 TTL（原子写，不会留下永不过期的死节点）",
            ttl is { } t && t > TimeSpan.FromMinutes(4) && t <= TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(2),
            $"(ttl={ttl?.TotalSeconds:F0}s)");

        var found = await stores.Bindings.LookupAsync(9001, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("绑定读回节点名", found?.NodeId, "node-1");
        SelfTestSuite.CheckEq("绑定读回连接号", found?.ConnectionId, 111);

        // 顶号后旧连接的断开事件可能晚到：按 uid 直接删会把新连接的记录擦掉。
        await stores.Bindings.BindAsync(new PlayerBinding(9001, "node-2", 222, expires), ct)
            .ConfigureAwait(false);
        await stores.Bindings.UnbindAsync(9001, 111, ct).ConfigureAwait(false);
        var afterStale = await stores.Bindings.LookupAsync(9001, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("旧连接的晚到解绑不影响新连接", afterStale?.ConnectionId, 222);

        await stores.Bindings.UnbindAsync(9001, 222, ct).ConfigureAwait(false);
        SelfTestSuite.Check("按当前连接解绑后查不到",
            await stores.Bindings.LookupAsync(9001, ct).ConfigureAwait(false) is null);
    }

    private static async Task QuotasAsync(RedisCrossNodeStores stores, RedisOptions options, CancellationToken ct)
    {
        var quota = new MessageQuota(PerSecond: 1, Burst: 3);
        int allowed = 0;
        for (int i = 0; i < 5; i++)
            if (await stores.Quotas.TryConsumeAsync(9002, 1001, quota, ct).ConfigureAwait(false)) allowed++;
        SelfTestSuite.CheckEq("三次突发额度用满后拒绝（跨调用共享同一个桶）", allowed, 3);

        await Task.Delay(TimeSpan.FromMilliseconds(1100), ct).ConfigureAwait(false);
        SelfTestSuite.Check("过一秒补回一个令牌",
            await stores.Quotas.TryConsumeAsync(9002, 1001, quota, ct).ConfigureAwait(false));

        SelfTestSuite.Check("非法配额直接放行（配错不许变成全站 429）",
            await stores.Quotas.TryConsumeAsync(9002, 1001, default, ct).ConfigureAwait(false));

        SelfTestSuite.Check("不同 MsgId 各自一个桶",
            await stores.Quotas.TryConsumeAsync(9002, 1002, quota, ct).ConfigureAwait(false));

        // 时钟回拨（NTP step / 虚机迁移）：桶里的 ts 在未来时，差额为负会把桶扣成负数，
        // 之后要拒到时钟追平为止。往 ts 里预置一个未来时间就是在模拟这件事。
        var db = stores.Connection.GetDatabase();
        var rollbackKey = QuotaKey(options, 9003, 1001);
        await db.HashSetAsync(rollbackKey, [
            new HashEntry("tokens", 2),
            new HashEntry("ts", DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds()),
        ]).ConfigureAwait(false);
        var allowedAfterRollback = await stores.Quotas.TryConsumeAsync(9003, 1001, quota, ct).ConfigureAwait(false);
        var tokensAfter = double.Parse(
            (await db.HashGetAsync(rollbackKey, "tokens").ConfigureAwait(false)).ToString(),
            System.Globalization.CultureInfo.InvariantCulture);
        SelfTestSuite.Check("服务端时钟回拨时不把桶扣成负数（照常放行一次）",
            allowedAfterRollback && tokensAfter >= 1, $"(tokens={tokensAfter:F2})");
    }

    private static RedisKey DedupeKey(RedisOptions options, PlayerDedupeKey key) =>
        $"{options.KeyPrefix}:dedupe:{key.Uid}:{key.MsgId}:{key.IdemToken}";

    private static RedisKey BindKey(RedisOptions options, long uid) => $"{options.KeyPrefix}:bind:{uid}";

    private static RedisKey QuotaKey(RedisOptions options, long uid, int msgId) =>
        $"{options.KeyPrefix}:quota:{uid}:{msgId}";

    private static async Task ClearAsync(RedisCrossNodeStores stores, RedisOptions options)
    {
        var endpoints = stores.Connection.GetEndPoints();
        if (endpoints.Length == 0) return;

        var server = stores.Connection.GetServer(endpoints[0]);
        var keys = server.Keys(pattern: $"{options.KeyPrefix}:*", pageSize: 500).ToArray();
        if (keys.Length == 0) return;

        var db = stores.Connection.GetDatabase();
        await db.KeyDeleteAsync(keys).ConfigureAwait(false);
    }
}
