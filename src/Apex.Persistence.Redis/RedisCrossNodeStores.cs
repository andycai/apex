using Apex.Protocol;
using Apex.Sessions;
using StackExchange.Redis;

namespace Apex.Persistence.Redis;

/// <summary>
/// 三个共享表的装配入口：一个连接、一份前缀，三个存储。
/// 分开建连接会让「三个表」退化成一个连接池按表分裂，运维上没有任何好处。
/// </summary>
public sealed class RedisCrossNodeStores : IDisposable
{
    private readonly RedisOptions _options;

    public RedisCrossNodeStores(RedisOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;

        var configuration = ConfigurationOptions.Parse(options.ConnectionString);
        configuration.ConnectTimeout = (int)options.OperationTimeout.TotalMilliseconds;
        configuration.AsyncTimeout = (int)options.OperationTimeout.TotalMilliseconds;
        configuration.SyncTimeout = (int)options.OperationTimeout.TotalMilliseconds;
        // 连不上也先返回：进程起不来的代价比「去重表暂时不可用」大。
        // 每个请求按 fail-closed 处理（去重失败拒绝执行、配额失败放行），Redis 恢复后自动接上。
        configuration.AbortOnConnectFail = false;

        Connection = ConnectionMultiplexer.Connect(configuration);
        Dedupe = new RedisPlayerDedupeStore(Connection, options);
        Bindings = new RedisPlayerBindingStore(Connection, options);
        Quotas = new RedisQuotaStore(Connection, options);
    }

    public IConnectionMultiplexer Connection { get; }
    public IPlayerDedupeStore Dedupe { get; }
    public IPlayerBindingStore Bindings { get; }
    public IQuotaStore Quotas { get; }

    public void Dispose() => Connection.Dispose();
}

/// <summary>
/// 玩家级去重表的 Redis 实现（<c>SET NX</c> 语义 + 完成时写回响应帧）。
///
/// <para>
/// 条目是一个 hash：<c>lease</c>（持有者凭据）、<c>state</c>（inflight/done）、<c>frame</c>（响应帧）。
/// 为什么不用单纯的 <c>SET NX</c>：重放要求「已经完成的那次」能取回响应帧，
/// 而「还在执行」要和「完成了但没响应」分开——前者什么都不发，后者发空。
/// </para>
/// <para>
/// <c>lease</c> 是必需的：原持有者若在 TTL 过后才完成，此时键可能已被另一个节点抢占，
/// 无条件写回会把新持有者的条目改写成旧结果。这与 Mongo 仓储的围栏杆是同一个问题。
/// </para>
/// <para>
/// D1（窗口外重复 = 拒绝）：条目在 <c>DedupeTtl</c> 内是「活条目」，之后进入墓碑期
/// （再保留 <see cref="RedisOptions.DedupeExpiryRetention"/>），墓碑期间同键重发一律返回
/// <see cref="DedupeSlot.Expired"/>——既不重放旧帧（结果可能已被后续请求改变），也不重新执行
/// （那正是双扣）。只有墓碑也过期（键被 TTL 丢掉）才允许重新登记。
/// 纯 TTL 方案做不到这一点：键一消失，同一个令牌就变回「第一次见」，于是被再执行一次。
/// </para>
/// </summary>
internal sealed class RedisPlayerDedupeStore : IPlayerDedupeStore
{
    private const string BeginScript = """
        local nowParts = redis.call('TIME')
        local now = tonumber(nowParts[1]) * 1000 + math.floor(tonumber(nowParts[2]) / 1000)
        local lease = ARGV[1]
        local ttl = tonumber(ARGV[2])
        local retain = tonumber(ARGV[3])
        if redis.call('HSETNX', KEYS[1], 'lease', lease) == 1 then
          redis.call('HSET', KEYS[1], 'expires', now + ttl)
          redis.call('PEXPIRE', KEYS[1], ttl + retain)
          return {1, ''}
        end
        local expires = tonumber(redis.call('HGET', KEYS[1], 'expires'))
        if expires and now >= expires then
          redis.call('HDEL', KEYS[1], 'frame')
          return {3, ''}
        end
        if redis.call('HGET', KEYS[1], 'state') == 'done' then
          return {2, redis.call('HGET', KEYS[1], 'frame')}
        end
        return {0, ''}
        """;

    // 迟到完成的边界：handler 跑过了整个窗口才回来。此时键已经是墓碑，客户端也已经被
    // 503 告知「换新幂等键」。若这里照旧写 state/frame 并续期，墓碑就被「复活」成可重放——
    // 新客户端在下一个窗口里会拿到一个属于旧请求的帧。所以过期的条目只许读，不许写。
    private const string CompleteScript = """
        local nowParts = redis.call('TIME')
        local now = tonumber(nowParts[1]) * 1000 + math.floor(tonumber(nowParts[2]) / 1000)
        local ttl = tonumber(ARGV[3])
        local retain = tonumber(ARGV[4])
        if redis.call('HGET', KEYS[1], 'lease') ~= ARGV[1] then return 0 end
        local expires = tonumber(redis.call('HGET', KEYS[1], 'expires'))
        if expires and now >= expires then return 0 end
        redis.call('HSET', KEYS[1], 'state', 'done', 'frame', ARGV[2], 'expires', now + ttl)
        redis.call('PEXPIRE', KEYS[1], ttl + retain)
        return 1
        """;

    // 同理，释放（handler 迟到失败 / 在途上限 shed / 抛异常）也只允许发生在窗口内。
    // 窗口外删键等于把墓碑抹掉：同一个令牌立刻变回「第一次见」，下一次重发就会再执行一次——
    // 那正是 D1 要堵的双扣通道。
    private const string ForgetScript = """
        local nowParts = redis.call('TIME')
        local now = tonumber(nowParts[1]) * 1000 + math.floor(tonumber(nowParts[2]) / 1000)
        if redis.call('HGET', KEYS[1], 'lease') ~= ARGV[1] then return 0 end
        local expires = tonumber(redis.call('HGET', KEYS[1], 'expires'))
        if expires and now >= expires then return 0 end
        redis.call('DEL', KEYS[1])
        return 1
        """;

    private readonly IDatabase _db;
    private readonly string _prefix;
    private readonly long _ttlMs;
    private readonly long _retainMs;

    public RedisPlayerDedupeStore(IConnectionMultiplexer connection, RedisOptions options)
    {
        _db = connection.GetDatabase();
        _prefix = options.KeyPrefix;
        _ttlMs = (long)options.DedupeTtl.TotalMilliseconds;
        _retainMs = (long)options.DedupeExpiryRetention.TotalMilliseconds;
    }

    public async ValueTask<DedupeSlot> TryBeginAsync(PlayerDedupeKey key, CancellationToken ct)
    {
        var lease = Guid.NewGuid().ToString("N");
        var result = await _db.ScriptEvaluateAsync(
            BeginScript, [Key(key)], [lease, _ttlMs, _retainMs]).ConfigureAwait(false);

        int status = (int)result[0];
        return status switch
        {
            1 => DedupeSlot.First(lease),
            2 => DedupeSlot.Replay((byte[]?)result[1] ?? Array.Empty<byte>()),
            // 计数不在这里：DedupeSlot 的记账统一在消费方（进程内表记在 RequestDeduplicator，
            // 共享表记在 ServerHost 的 Expired 分支），这里再记一遍就双计了。
            3 => DedupeSlot.Expired,
            _ => DedupeSlot.InFlight,
        };
    }

    public async ValueTask CompleteAsync(
        PlayerDedupeKey key, string lease, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        await _db.ScriptEvaluateAsync(
                CompleteScript, [Key(key)], [lease, frame.ToArray(), _ttlMs, _retainMs])
            .ConfigureAwait(false);
    }

    public async ValueTask ForgetAsync(PlayerDedupeKey key, string lease, CancellationToken ct)
    {
        await _db.ScriptEvaluateAsync(ForgetScript, [Key(key)], [lease]).ConfigureAwait(false);
    }

    private RedisKey Key(in PlayerDedupeKey key) =>
        $"{_prefix}:dedupe:{key.Uid}:{key.MsgId}:{key.IdemToken}";
}

/// <summary>
/// uid→连接分布表。语义上是「观测」：写入失败不改变登录结果，查询失败按「不知道」处理。
/// 解绑要带上连接 Id——顶号时旧连接的断开事件可能晚到，按 uid 直接删会擦掉新连接。
/// </summary>
internal sealed class RedisPlayerBindingStore : IPlayerBindingStore
{
    private const string BindScript = """
        redis.call('HSET', KEYS[1],
          'node', ARGV[1], 'connection', ARGV[2], 'expires', ARGV[3])
        redis.call('PEXPIREAT', KEYS[1], ARGV[4])
        return 1
        """;

    private const string UnbindScript = """
        if redis.call('HGET', KEYS[1], 'connection') == ARGV[1] then
          redis.call('DEL', KEYS[1])
          return 1
        end
        return 0
        """;

    private readonly IDatabase _db;
    private readonly string _prefix;

    public RedisPlayerBindingStore(IConnectionMultiplexer connection, RedisOptions options)
    {
        _db = connection.GetDatabase();
        _prefix = options.KeyPrefix;
    }

    public async ValueTask BindAsync(PlayerBinding binding, CancellationToken ct)
    {
        var expireAt = binding.ExpiresAt.ToUnixTimeMilliseconds();
        // 一个脚本写完：HSET 与 PEXPIREAT 两步之间抛异常的话，这条 hash 就永远没有 TTL，
        // 之后 LookupAsync 会一直指着一个早已断开的节点。
        // 用 PEXPIREAT 而不是 PEXPIRE：过期时间由调用方给的绝对时间决定，
        // 这里再读一次「现在几点」只会引入第二个时钟。
        await _db.ScriptEvaluateAsync(
                BindScript, [Key(binding.Uid)],
                [
                    binding.NodeId,
                    binding.ConnectionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    binding.ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    expireAt,
                ])
            .ConfigureAwait(false);
    }

    public async ValueTask UnbindAsync(long uid, long connectionId, CancellationToken ct)
    {
        await _db.ScriptEvaluateAsync(
                UnbindScript, [Key(uid)],
                [connectionId.ToString(System.Globalization.CultureInfo.InvariantCulture)])
            .ConfigureAwait(false);
    }

    public async ValueTask<PlayerBinding?> LookupAsync(long uid, CancellationToken ct)
    {
        var values = await _db.HashGetAsync(Key(uid), ["node", "connection", "expires"]).ConfigureAwait(false);
        if (values[0].IsNullOrEmpty || values[1].IsNullOrEmpty) return null;
        if (!long.TryParse(values[1].ToString(), out var connectionId)) return null;
        if (!DateTimeOffset.TryParse(values[2].ToString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var expires))
            return null;
        return new PlayerBinding(uid, values[0].ToString(), connectionId, expires);
    }

    private RedisKey Key(long uid) => $"{_prefix}:bind:{uid}";
}

/// <summary>
/// 按用途配额的 Redis 实现：令牌桶，一次 Lua 调用里完成「补令牌 + 扣一个 + 回写」。
///
/// <para>
/// 时间取 Redis 自己的 <c>TIME</c>（在脚本里读），不取应用进程的钟：多节点配额必须共用一个时间源，
/// 否则每台机器各自的偏差会变成额度偏差，而 NTP 回拨会让额度倒流。
/// </para>
/// </summary>
internal sealed class RedisQuotaStore : IQuotaStore
{
    private const string ConsumeScript = """
        local rate = tonumber(ARGV[1])
        local burst = tonumber(ARGV[2])
        local nowParts = redis.call('TIME')
        local now = tonumber(nowParts[1]) * 1000 + math.floor(tonumber(nowParts[2]) / 1000)

        local data = redis.call('HMGET', KEYS[1], 'tokens', 'ts')
        local tokens = tonumber(data[1])
        local ts = tonumber(data[2])
        if tokens == nil or ts == nil then
          tokens = burst
          ts = now
        end

        -- 时钟回拨（NTP step / 虚机迁移）时 now < ts，差额变负会让桶变负、超额拒绝到追平为止。
        if now < ts then ts = now end
        tokens = math.min(burst, tokens + (now - ts) * rate / 1000.0)
        local allowed = 0
        if tokens >= 1 then
          tokens = tokens - 1
          allowed = 1
        end

        redis.call('HSET', KEYS[1], 'tokens', tostring(tokens), 'ts', tostring(now))
        redis.call('PEXPIRE', KEYS[1], math.ceil(burst / rate * 1000) + 1000)
        return allowed
        """;

    private readonly IDatabase _db;
    private readonly string _prefix;

    public RedisQuotaStore(IConnectionMultiplexer connection, RedisOptions options)
    {
        _db = connection.GetDatabase();
        _prefix = options.KeyPrefix;
    }

    public async ValueTask<bool> TryConsumeAsync(long uid, int msgId, MessageQuota quota, CancellationToken ct)
    {
        if (!quota.IsValid) return true;

        var allowed = await _db.ScriptEvaluateAsync(
                ConsumeScript, [$"{_prefix}:quota:{uid}:{msgId}"], [quota.PerSecond, quota.Burst])
            .ConfigureAwait(false);
        return (int)allowed == 1;
    }
}
