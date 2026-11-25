namespace NexTs.Protocol;

/// <summary>
/// 单个消息的按用途配额（令牌桶）。与连接级限速是两件事：连接级只能防「一条连接刷屏」，
/// 防不住「一个玩法被刷」——后者往往只用一个小号、每秒几十次，完全在连接额度之内。
/// <para>
/// <see cref="PerSecond"/> = 稳态速率，<see cref="Burst"/> = 允许的瞬时突发。
/// 值来自契约（<c>msg_id.json</c> 的 <c>quota</c>），不是业务代码里的魔法数字：
/// 改配额是一次契约变更，应该被评审，而不是被某个 handler 顺手调大。
/// </para>
/// </summary>
public readonly record struct MessageQuota(double PerSecond, int Burst)
{
    public bool IsValid => PerSecond > 0 && Burst > 0;
}
