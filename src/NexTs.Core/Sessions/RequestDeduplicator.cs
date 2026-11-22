using NexTs.Time;

namespace NexTs.Sessions;

/// <summary>
/// RPC 请求去重：同一 (uid, MsgId, RequestId) 只执行一次，重放直接回第一次的响应帧。
///
/// 为什么需要它：客户端超时重发是最常见的重放来源——它并不恶意，只是没收到响应。
/// 没有这一层，`AddCoinsReq` 发两次就真的加两次币，而「网络重试」在移动端是常态。
///
/// 为什么用 RequestId 当键：它本来就在帧头里、由客户端分配并要求在重试时保持不变
/// （不保持的话连 RPC 匹配都做不到）。要求客户端额外带一个幂等键会把这件事变成
/// 每个 handler 的自觉——而这正是上一次「身份靠 handler 自己查」出问题的同一种形状。
///
/// 边界：只覆盖「同 uid + 同 MsgId + 同 RequestId」。客户端换一个 RequestId 重发，
/// 框架无从判断那是重试还是新请求——那是业务语义，属于 handler 的幂等键。
/// </summary>
public sealed class RequestDeduplicator
{
    /// <summary>
    /// 去重键。两个限定符都不能省：
    /// uid —— 不加会把两个玩家的同号请求并成一个；
    /// ConnectionId —— RequestId 是**按连接**分配的，玩家重连后从 1 重新编号，
    /// 只按 uid 记会让新连接的第 1 号请求命中旧连接的缓存，回放一份毫不相干的响应。
    /// </summary>
    public readonly record struct Key(long Uid, long ConnectionId, int MsgId, int RequestId);

    private readonly int _capacity;
    private readonly TimeSpan _window;
    private readonly IClock _clock;
    private readonly Dictionary<Key, Entry> _entries = new();
    private readonly Queue<Key> _order = new();
    private readonly object _gate = new();

    private sealed class Entry
    {
        public byte[]? Frame;   // null = 还在执行
        public long ExpiresAtTicks;
    }

    /// <param name="capacity">最多记多少条，是硬上限；超出后淘汰最旧的（重放窗口有限，不追求全历史）。
    /// 表里全是执行中的条目时不再腾位，而是让新请求放弃登记——执行中的条目不删。</param>
    /// <param name="window">同一条请求多久内算重放。</param>
    /// <param name="clock">时间源；不传用进程时钟。窗口到期与「过了多久」都从这里读。</param>
    public RequestDeduplicator(int capacity = 8192, TimeSpan? window = null, IClock? clock = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity), "容量必须为正数");
        _capacity = capacity;
        _window = window ?? TimeSpan.FromMinutes(2);
        _clock = clock ?? SystemClock.Instance;
        if (_window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window), "窗口必须为正数");
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>
    /// 登记一次请求。
    /// 返回 true：第一次见到，调用方去执行并最终 <see cref="Complete"/>。
    /// 返回 false + <paramref name="cachedFrame"/> 非空：重放，直接把这一帧发回去。
    /// 返回 false + <paramref name="cachedFrame"/> 为空：同一请求正在执行（另一条连接），
    /// 静默丢弃——第一次的响应会带回同一个 RequestId。
    /// </summary>
    public bool TryBegin(in Key key, out byte[]? cachedFrame)
    {
        lock (_gate)
        {
            Sweep();
            if (_entries.TryGetValue(key, out var entry))
            {
                cachedFrame = entry.Frame;
                return false;
            }

            // 先淘汰再登记：这样「表里全在执行中」时被放弃的是新来的这一次，
            // 而不是某个正在跑的请求。
            // 超限时淘汰最旧的一条。执行中的条目跳过而不是停下——停一次，
            // 后面每条新请求都会再停一次，容量限制等于不存在。
            var attempts = _order.Count;
            while (_entries.Count >= _capacity && attempts-- > 0 && _order.Count > 0)
            {
                var oldest = _order.Dequeue();
                if (!_entries.TryGetValue(oldest, out var e)) continue;
                if (e.Frame is null) { _order.Enqueue(oldest); continue; } // 执行中，留到 Complete 之后
                _entries.Remove(oldest);
            }

            // 一轮扫下来表还是满的：里头的全是执行中的条目。
            // 不能删它们——删了之后同号重试会真的再执行一次（双扣币比少一次重放保护严重得多）；
            // 也不能就这样登记下去——那样「容量上限」在有慢请求时形同虚设。
            // 所以放弃登记这一次：请求照常执行，只是不进表。
            if (_entries.Count >= _capacity)
            {
                cachedFrame = null;
                return true;
            }

            _entries[key] = new Entry { ExpiresAtTicks = _clock.TimestampMs + (long)_window.TotalMilliseconds };
            _order.Enqueue(key);
            cachedFrame = null;
            return true;
        }
    }

    /// <summary>执行结束，记下响应帧（成功或失败都记：重放应该拿到同一个结果）。</summary>
    public void Complete(in Key key, byte[] frame)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry)) return;
            entry.Frame = frame;
            entry.ExpiresAtTicks = _clock.TimestampMs + (long)_window.TotalMilliseconds;
        }
    }

    /// <summary>连接断开时清掉它留下的条目——RequestId 的作用域就是这条连接，留着只会污染下一次重连。</summary>
    public int ForgetConnection(long connectionId)
    {
        lock (_gate)
        {
            var doomed = _entries.Keys.Where(k => k.ConnectionId == connectionId).ToArray();
            foreach (var key in doomed) _entries.Remove(key);
            return doomed.Length;
        }
    }

    /// <summary>执行没能产出响应（比如连接断了），允许对端重试时重新执行。</summary>
    public void Forget(in Key key)
    {
        lock (_gate) _entries.Remove(key);
    }

    private void Sweep()
    {
        var now = _clock.TimestampMs;
        while (_order.Count > 0)
        {
            var oldest = _order.Peek();
            if (!_entries.TryGetValue(oldest, out var entry)) { _order.Dequeue(); continue; }
            if (entry.ExpiresAtTicks > now) return;
            // 执行中但已过期：说明那次执行烂掉了（连接断了、handler 永久挂住），
            // 留着它只会让 Sweep 永久停在这一条上，后面的过期条目再也清不掉。
            _order.Dequeue();
            _entries.Remove(oldest);
        }
    }
}
