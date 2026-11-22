using System.Collections.Concurrent;
using NexTs.Time;

namespace NexTs.Security;

/// <summary>
/// 令牌吊销表：<b>按账号记一个签发时刻截止线</b>，而不是逐票记 id。
///
/// 为什么不是 jti 列表：
/// <list type="bullet">
/// <item>要吊销的场景只有两类 —— 封号/改密（这个账号的全部票作废）和主动登出
///   （会话票已经由 <c>SessionId</c> 轮换收口，一封新登录就让旧票失效）。
///   逐票吊销解决不了第一类：封号时服务端根本不知道自己历史上签过哪些票。</item>
/// <item>逐票表要为每张票存一条、按过期时间清，量级与在线票据数同阶；
///   按账号只需一条，与账号数同阶，且天然幂等（重复封号只更新时间）。</item>
/// </list>
///
/// 代价：这里只能表达「某时刻之前签发的全部作废」，吊销单张而不影响同账号其他票
/// 需要 jti，那是另一个需求（例如「踢掉某一台设备」），要单独加字段。
///
/// 语义边界：截止线是<b>绝对时刻</b>，且<b>含同一秒</b>，所以吊销之后重新签发的票照常可用 —— 这正是
/// 「解封」与「改密后重新登录」需要的行为；要持续封禁就保持 <c>RevokeNow</c> 的截止线
/// 并拒绝签发（封禁判断属于账号系统，不属于这里）。
/// </summary>
public sealed class TokenRevocations
{
    private readonly ConcurrentDictionary<long, Entry> _cuts = new();
    private readonly IClock _clock;
    private readonly TimeSpan _retention;

    private readonly record struct Entry(long IssuedBeforeUnix, long ExpiresUnix);

    /// <param name="retention">
    /// 一条截止线要留多久。必须 ≥ 令牌最长寿命：截止线之前签发的票最晚在
    /// <c>cut + 令牌寿命</c> 过期，之后这条记录不再能作废任何还活着的东西。
    /// </param>
    public TokenRevocations(IClock? clock = null, TimeSpan? retention = null)
    {
        _clock = clock ?? SystemClock.Instance;
        _retention = retention ?? TimeSpan.FromDays(7);
        if (_retention <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retention), "保留期必须为正数");
    }

    /// <summary>当前生效的截止线条目数（含尚未清理的过期条目）。</summary>
    public int Count => _cuts.Count;

    /// <summary>封号/改密：此刻（含同一秒）签发及更早的票全部作废。</summary>
    public void RevokeNow(long uid) => RevokeIssuedBefore(uid, _clock.UtcNow);

    /// <summary>
    /// 把 <paramref name="uid"/> 的截止线推到 <paramref name="instant"/>。
    /// 只前进不后退：乱序到达两次吊销（旧的管理指令后到）不能把窗口重新打开。
    /// </summary>
    public void RevokeIssuedBefore(long uid, DateTimeOffset instant)
    {
        if (uid <= 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 必须为正数");
        var cut = instant.ToUnixTimeSeconds();
        var expires = instant.Add(_retention).ToUnixTimeSeconds();
        _cuts.AddOrUpdate(
            uid,
            _ => new Entry(cut, expires),
            (_, old) => old.IssuedBeforeUnix >= cut ? old : new Entry(cut, expires));
        SweepIfCrowded();
    }

    /// <summary>这张票是不是落在吊销线之内（含同秒）。未知账号返回 false。</summary>
    public bool IsRevoked(long uid, DateTimeOffset issuedAt)
    {
        if (!_cuts.TryGetValue(uid, out var entry)) return false;
        // 用 <= 而不是 <：令牌里的签发时刻是秒级，与截止线同一秒签发时无法区分先后，
        // 这时必须当它已被吊销（fail closed）—— 反过来会给「封号当秒签一张票」留一个后门。
        return issuedAt.ToUnixTimeSeconds() <= entry.IssuedBeforeUnix;
    }

    /// <summary>
    /// 只清「已经不可能作废任何还活着的票」的条目。用容量水位触发而不是定时器：
    /// 吊销是低频运维动作，多一个后台循环只会多一处停机时要收尾的东西。
    /// </summary>
    private void SweepIfCrowded()
    {
        if (_cuts.Count <= SweepWatermark) return;
        var now = _clock.UtcNow.ToUnixTimeSeconds();
        foreach (var (uid, entry) in _cuts)
            if (entry.ExpiresUnix < now) _cuts.TryRemove(uid, out _);
    }

    private const int SweepWatermark = 4096;
}
