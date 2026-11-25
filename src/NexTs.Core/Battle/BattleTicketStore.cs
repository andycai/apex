using System;
using System.Collections.Concurrent;
using System.Threading;
using NexTs.Time;

namespace NexTs.Battle;

/// <summary>
/// 服务端签发的战斗票：种子 + 规则版本 + 一次性兑换。
///
/// <para>
/// 为什么需要这张表：战斗是「前端算完、后端重算校验」。如果客户端能自己选种子，
/// 它就能把种子刷到开局暴击、把结果算成必胜，然后附上一份真实的重算过程——
/// 服务端重算得出一模一样的结论，校验形同虚设。所以种子必须由服务端签发，
/// 且**兑换一次就作废**：同一个种子不能用来提交第二份（挑过的）结果。
/// </para>
/// <para>
/// 这里只管票，不管战斗规则——规则属于业务，框架不该认识血量与攻击。
/// </para>
/// </summary>
public readonly record struct BattleTicket(
    long BattleId,
    long Uid,
    ulong Seed,
    int RuleVersion,
    DateTimeOffset ExpiresAt);

/// <summary>
/// 战斗票的签发与兑换。内存级、有界、单次兑换。
///
/// <para>
/// 不落库：票的有效期以分钟计，进程重启后旧票全部失效本来就是可接受的
/// （客户端会重新开始一场），而落库会让「每场战斗一次写」变成常态开销。
/// 真要跨进程（gate/game 分离后校验发生在别的节点）时，这里换实现即可，
/// 调用方只看这两个方法。
/// </para>
/// </summary>
public sealed class BattleTicketStore
{
    /// <summary>默认容量。5000 在线、每人每秒 1 场、5 分钟有效期 → 峰值约 25 万，按需调。</summary>
    public const int DefaultCapacity = 8192;

    /// <summary>默认有效期。太短会让弱网玩家在加载战斗时票就过期。</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<long, BattleTicket> _tickets = new();
    private readonly IClock _clock;
    private readonly int _capacity;
    private readonly TimeSpan _ttl;
    private long _nextBattleId;
    private long _issued;
    private long _redeemed;
    private long _rejected;

    public BattleTicketStore(IClock clock, int capacity = DefaultCapacity, TimeSpan? ttl = null)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity), "容量必须为正");
        _capacity = capacity;
        _ttl = ttl ?? DefaultTtl;
        if (_ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl), "有效期必须为正");
    }

    /// <summary>已签发的票数（累计）。</summary>
    public long Issued => Interlocked.Read(ref _issued);

    /// <summary>兑换成功的次数（累计）。</summary>
    public long Redeemed => Interlocked.Read(ref _redeemed);

    /// <summary>兑换被拒的次数（过期 / 归属不符 / 重复兑换 / 不存在）。</summary>
    public long Rejected => Interlocked.Read(ref _rejected);

    /// <summary>当前在册的票数。</summary>
    public int Count => _tickets.Count;

    /// <summary>
    /// 签发一张票。<paramref name="battleId"/> 单调递增且不复用——
    /// 复用会让「上一场挑过的票」在下一次开局时又活过来。
    /// </summary>
    public BattleTicket Issue(long uid, ulong seed, int ruleVersion)
    {
        if (uid == 0) throw new ArgumentOutOfRangeException(nameof(uid), "未登录的会话不应该拿到战斗票");
        if (seed == 0) throw new ArgumentOutOfRangeException(nameof(seed), "种子必须非零（全零是 xorshift 的不动点）");
        if (ruleVersion <= 0) throw new ArgumentOutOfRangeException(nameof(ruleVersion), "规则版本必须为正");

        SweepIfCrowded();

        var now = _clock.UtcNow;
        var ticket = new BattleTicket(
            Interlocked.Increment(ref _nextBattleId), uid, seed, ruleVersion, now + _ttl);

        if (!_tickets.TryAdd(ticket.BattleId, ticket))
            // 单调递增的 id 撞车说明计数器被重置过，继续下去会覆盖一张还没兑换的票
            throw new InvalidOperationException($"战斗票 {ticket.BattleId} 已存在，计数器状态不一致");

        Interlocked.Increment(ref _issued);
        return ticket;
    }

    /// <summary>
    /// 兑换一张票：成功即从表里删掉，同一个 <paramref name="battleId"/> 不能兑换第二次。
    /// </summary>
    /// <returns>false 表示不存在 / 已兑换 / 已过期 / 不属于这个 uid。</returns>
    public bool TryRedeem(long battleId, long uid, out BattleTicket ticket)
    {
        ticket = default;
        if (!_tickets.TryRemove(battleId, out var found))
        {
            Interlocked.Increment(ref _rejected);
            return false;
        }

        // 归属不符时票已经删掉了：这不是「别人的票还留着」，而是「有人拿别人的 id 来试」，
        // 那串 id 无论如何都不该再被兑换一次。
        if (found.Uid != uid || _clock.UtcNow >= found.ExpiresAt)
        {
            Interlocked.Increment(ref _rejected);
            return false;
        }

        Interlocked.Increment(ref _redeemed);
        ticket = found;
        return true;
    }

    /// <summary>
    /// 顺手清过期票。只在签发路径上做，且按「每 256 次一次」——过期票留着只占内存，
    /// 而兑换路径上扫全表会让每场战斗的延迟被表的规模带动。
    /// </summary>
    private void SweepIfCrowded()
    {
        if (_tickets.Count < _capacity && (_issued & 0xFF) != 0) return;

        var now = _clock.UtcNow;
        foreach (var pair in _tickets)
            if (now >= pair.Value.ExpiresAt)
                _tickets.TryRemove(pair.Key, out _);

        if (_tickets.Count >= _capacity)
            // 满了还清不出来：签发继续下去只会把内存撑爆，而票是"重开一场"就能绕过的东西。
            throw new InvalidOperationException(
                $"战斗票表已满（{_tickets.Count}/{_capacity}）：检查 TTL 与签发速率，不要靠调大容量掩盖泄漏");
    }
}
