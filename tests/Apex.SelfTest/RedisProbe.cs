using Apex.Persistence.Redis;
using Apex.Protocol;
using Apex.Sessions;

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
            // 短窗口：过期后重新开始这条判据不能真的等两分钟。
            DedupeTtl = TimeSpan.FromMilliseconds(600),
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
            await BindingsAsync(stores, ct).ConfigureAwait(false);
            await QuotasAsync(stores, ct).ConfigureAwait(false);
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

        // 窗口过期：键自己消失，重发变回 First（代价是这一段时间外的重试会再执行一次，
        // 所以 DedupeTtl 必须覆盖客户端重试的窗口，而不是随便设）。
        await Task.Delay(options.DedupeTtl + TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
        var expired = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("去重窗口过期后重新登记为 First", expired.IsFirst);
    }

    private static async Task BindingsAsync(RedisCrossNodeStores stores, CancellationToken ct)
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        await stores.Bindings.BindAsync(new PlayerBinding(9001, "node-1", 111, expires), ct)
            .ConfigureAwait(false);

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

    private static async Task QuotasAsync(RedisCrossNodeStores stores, CancellationToken ct)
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
    }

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
