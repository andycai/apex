namespace Apex.Server;

/// <summary>
/// 节点级在途闸门：限的是「这一台机器上同时有多少个 handler 在跑」，与连接数、单连接 lane 数无关。
/// <para>
/// 公开的原因是它必须能被单独验证：一个「拒绝」的闸门写错，症状是「限流从没生效」
/// 或者「全服 503」，两者都只能靠断言钉住，不能靠读代码确认。
/// <para>
/// 拒绝（<see cref="TryEnter"/> 返回 false）而不是排队：排队的请求最后一样会超时，
/// 期间还占着连接、会话缓冲和线程池——把「慢」变成「雪崩」的正是这个排队。
/// </para>
/// </summary>
public sealed class InFlightGate
{
    private readonly int _limit;
    private int _current;

    /// <param name="limit">0 或负数表示不限。</param>
    public InFlightGate(int limit) => _limit = limit;

    public int Limit => _limit;

    public int Current => Volatile.Read(ref _current);

    public bool TryEnter()
    {
        int now = Interlocked.Increment(ref _current);
        if (_limit <= 0 || now <= _limit) return true;
        Interlocked.Decrement(ref _current);
        return false;
    }

    public void Exit() => Interlocked.Decrement(ref _current);
}
