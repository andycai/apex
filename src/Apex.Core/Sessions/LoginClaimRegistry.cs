using Apex.Persistence;
using Apex.Time;

namespace Apex.Sessions;

/// <summary>
/// 一个账号「当前在哪个节点上登录着」。存在共享库里的那一份才是跨节点的事实，
/// 进程内的 <see cref="PlayerSessionRegistry"/> 只回答「本进程里这个 uid 连着哪条连接」。
/// </summary>
public sealed class LoginClaim
{
    public long Uid { get; set; }

    /// <summary>持有登录权的节点名（跨节点唯一）。</summary>
    public string Node { get; set; } = string.Empty;

    /// <summary>持有者身份：节点内的连接级标识。同节点换连接也要能分辨。</summary>
    public string Holder { get; set; } = string.Empty;

    /// <summary>第几次登录。只增不减，越大越新——「顶号 = 拿一个更大的号」。</summary>
    public long Term { get; set; }

    /// <summary>到期时间。节点崩溃后靠它自动让位，不需要任何清理任务。</summary>
    public DateTimeOffset ExpiresAtUtc { get; set; }
}

/// <summary>某一代登录占位在本地这一侧的记录。</summary>
public readonly record struct LoginClaimEntry(long Uid, string Holder, long Term);

/// <summary>
/// 跨节点登录互斥（顶号）。
///
/// <para>
/// 解决的是一个进程内注册表结构上答不了的问题：同一个账号在 node-1 和 node-2 各登一次，
/// 两台机器各自的 <see cref="PlayerSessionRegistry"/> 都认为「只有我这一条连接」，
/// 于是两条连接都活着、各自写同一份玩家状态。归属闸挡的是「请求发错节点」，
/// 挡不住「两个节点都以为自己该服务这个人」——顶号必须有一个两边都看得见的地方。
/// </para>
/// <para>
/// 语义选的是<b>后登赢</b>，与进程内 <c>KickDuplicateLogins</c> 一致：新登录无条件拿走占位
/// （<see cref="LoginClaim.Term"/> 加一），先登的那一台在下一次校验里发现库里的号比自己新，
/// 就把本地会话踢掉。反过来做（先登赢、新登录被拒）会让「换一台设备重连」变成需要客服介入的事故。
/// 发现窗口 = 校验周期，不是零——这一点写在 README 里，不假装是实时的。
/// </para>
/// <para>
/// 与 <c>ClusterLeaseKeeper</c> 的关键差别是失败姿态：租约失去就<b>必须</b>停服（继续服务就是双写），
/// 而登录占位的存储抖动<b>不</b>踢人——抖动期间踢掉一个正常玩家，比多存在几秒的两条连接更糟。
/// 所以这里写失败只计数、校验失败只算本轮失败，两者的代价都是「顶号慢一个周期」。
/// </para>
/// </summary>
public sealed class LoginClaimRegistry
{
    private const int StealRetries = 3;

    private readonly IStateRepository<LoginClaim> _store;
    private readonly string _node;
    private readonly IClock _clock;
    private readonly TimeSpan _ttl;
    private readonly Action<string>? _log;

    private long _claimFailures;
    private long _steals;
    private long _verifyFailures;
    private long _stolenKicks;

    public LoginClaimRegistry(
        IStateRepository<LoginClaim> store,
        string node,
        IClock? clock = null,
        TimeSpan? ttl = null,
        Action<string>? log = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (string.IsNullOrWhiteSpace(node))
            throw new ArgumentException("节点名不能为空：登录占位要靠它区分是谁", nameof(node));
        _node = node;
        _clock = clock ?? SystemClock.Instance;
        _ttl = ttl ?? TimeSpan.FromSeconds(30);
        if (_ttl < TimeSpan.FromSeconds(1))
            throw new ArgumentOutOfRangeException(nameof(ttl), "登录占位 TTL 至少 1 秒，否则一次 GC 就够让占位过期");
        _log = log;
    }

    /// <summary>这个节点名（写进每条占位，跨节点可读）。</summary>
    public string Node => _node;

    /// <summary>占位写失败次数。玩家照常登录，代价只是「顶号可能慢一个周期」。</summary>
    public long ClaimFailures => Interlocked.Read(ref _claimFailures);

    /// <summary>校验失败次数（存储侧问题，不导致踢人）。</summary>
    public long VerifyFailures => Interlocked.Read(ref _verifyFailures);

    /// <summary>真的从别的节点手里抢过来的次数——含「上一代已经从别处登过」的情况。</summary>
    public long Steals => Interlocked.Read(ref _steals);

    /// <summary>因为占位被抢而踢掉的本地会话数。</summary>
    public long StolenKicks => Interlocked.Read(ref _stolenKicks);

    /// <summary>占位键：`login:{uid}`，与 actor 状态、租约的键空间分开。</summary>
    public static StateKey KeyOf(long uid) => StateKey.Of(new Actors.ActorId("login", uid.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>
    /// 拿走这个账号的登录权并返回新的号（term）。后登赢：库里已有的号一定比返回的小。
    /// <para>
    /// 不抛异常给调用方：登录路径上的存储故障不该让玩家登不上。失败返回 0，含义是
    /// 「本进程不知道自己这一代的号」，于是它也不会在后续校验里被别人顶掉——
    /// 宁可少踢一次，也不要在信息不全时踢人。
    /// </para>
    /// </summary>
    public async Task<long> ClaimAsync(long uid, string holder, CancellationToken ct = default)
    {
        if (uid <= 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 必须为正数");
        if (string.IsNullOrWhiteSpace(holder))
            throw new ArgumentException("持有者标识不能为空", nameof(holder));

        var key = KeyOf(uid);
        for (var attempt = 0; attempt < StealRetries; attempt++)
        {
            try
            {
                var current = await _store.LoadAsync(key, ct).ConfigureAwait(false);
                var term = (current?.State.Term ?? 0) + 1;
                var claim = new LoginClaim
                {
                    Uid = uid,
                    Node = _node,
                    Holder = holder,
                    Term = term,
                    ExpiresAtUtc = _clock.UtcNow + _ttl,
                };
                await _store.SaveAsync(key, claim, current?.Version ?? 0, ct).ConfigureAwait(false);
                if (current is not null && !string.Equals(current.Value.State.Holder, holder, StringComparison.Ordinal))
                    Interlocked.Increment(ref _steals);
                return term;
            }
            catch (StateConflictException)
            {
                // 有人同一瞬间也在登：读回重抢一次。重抢本身就是「后登赢」，
                // 所以这里不退让，只是把号取更大的一代。
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref _claimFailures);
                SafeLog($"[login-claim] 写入失败（uid={uid}，第 {ClaimFailures} 次）：{ex.Message}——本次登录照常，顶号可能慢一个周期");
                return 0;
            }
        }

        Interlocked.Increment(ref _claimFailures);
        SafeLog($"[login-claim] 连续 {StealRetries} 次版本冲突后放弃（uid={uid}）：本次登录照常，顶号可能慢一个周期");
        return 0;
    }

    /// <summary>
    /// 校验一批本地会话的占位还在不在自己手上。返回「已经被别人抢走」的 uid。
    /// <para>
    /// 批量读，不是每个会话一次往返：这一步每 <c>LoginClaimInterval</c> 跑一次，
    /// 单条查询会让「在线人数」变成存储侧的 QPS 倍数。
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<long>> StolenAsync(IReadOnlyList<LoginClaimEntry> live, CancellationToken ct = default)
    {
        if (live.Count == 0) return Array.Empty<long>();

        var keys = new StateKey[live.Count];
        for (var i = 0; i < live.Count; i++) keys[i] = KeyOf(live[i].Uid);

        IReadOnlyList<StateEnvelope<LoginClaim>?> found;
        try
        {
            found = await _store.LoadManyAsync(keys, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 抖动不踢人：一次读超时把在线玩家踢下线，比多存在一个周期更糟。
            Interlocked.Increment(ref _verifyFailures);
            SafeLog($"[login-claim] 校验失败（第 {VerifyFailures} 次）：{ex.Message}——本轮不踢人");
            return Array.Empty<long>();
        }

        List<long>? stolen = null;
        for (var i = 0; i < live.Count; i++)
        {
            var mine = live[i];
            var stored = found[i];
            // 读不到 = 占位被别人删了或过期被清：不当作被抢。真正的新登录会留下更大的号。
            if (stored is null) continue;
            if (!string.Equals(stored.Value.State.Holder, mine.Holder, StringComparison.Ordinal))
            {
                (stolen ??= new List<long>()).Add(mine.Uid);
                continue;
            }
            // 同一个 holder 但号更小（本地落后）：也是被抢过又抢回来了，同样算丢。
            if (stored.Value.State.Term != mine.Term) (stolen ??= new List<long>()).Add(mine.Uid);
        }

        if (stolen is not null) Interlocked.Add(ref _stolenKicks, stolen.Count);
        return stolen ?? (IReadOnlyList<long>)Array.Empty<long>();
    }

    /// <summary>
    /// 会话断开时让位：把到期时间推到过去，别人下一次登录立刻能接手，不用等 TTL。
    /// 写失败只记日志——断开路径上不该有会让连接关不掉的异常。
    /// </summary>
    public async Task ReleaseAsync(LoginClaimEntry entry, CancellationToken ct = default)
    {
        try
        {
            var key = KeyOf(entry.Uid);
            var current = await _store.LoadAsync(key, ct).ConfigureAwait(false);
            if (current is null) return;
            if (!string.Equals(current.Value.State.Holder, entry.Holder, StringComparison.Ordinal)) return;
            var claim = current.Value.State;
            claim.ExpiresAtUtc = _clock.UtcNow - TimeSpan.FromSeconds(1);
            await _store.SaveAsync(key, claim, current.Value.Version, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SafeLog($"[login-claim] 释放失败（uid={entry.Uid}）：{ex.Message}——占位会等到 TTL 自然过期");
        }
    }

    /// <summary>日志 sink 抛异常时不能把调用方（登录/断开路径）带下水。</summary>
    private void SafeLog(string message)
    {
        try { _log?.Invoke(message); }
        catch (Exception) { /* 观测管道坏掉不是业务失败 */ }
    }
}
