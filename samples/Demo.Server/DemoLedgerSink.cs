using System.Collections.Concurrent;
using System.Text;
using NexTs.Persistence;

namespace NexTs.Demo;

/// <summary>
/// 演示用的副作用投递端：把流水记在内存里，并给出「每笔副作用被应用了几次」。
///
/// <para>
/// 那个计数不是调试便利，而是 outbox 唯一重要的判据：崩溃恢复的语义是
/// 「至少投一次」，正确性靠消费端按 <see cref="OpId"/> 去重。计数 &gt; 1 就说明
/// 去重没生效——线上表现是玩家多收一封邮件。
/// </para>
///
/// <para>
/// 真实项目里这里应该是一次幂等的 upsert（<c>_id = OpId</c>），而不是 AddOrUpdate。
/// 用 <see cref="ConcurrentDictionary{TKey,TValue}"/> 只是为了让自测既能看到「投了几次」，
/// 又能证明「同一笔重复投递不会产生两份效果」。
/// </para>
/// </summary>
public sealed class DemoLedgerSink : IOutboxSink
{
    private readonly ConcurrentDictionary<string, int> _applications = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _effects = new(StringComparer.Ordinal);

    /// <summary>被调用了几次（含重复投递）。</summary>
    public int TotalApplied { get; private set; }

    /// <summary>去重之后真正生效的笔数。</summary>
    public int DistinctEffects => _effects.Count;

    /// <summary>某一笔被应用了几次。1 = 正确；2 说明去重失效。</summary>
    public int TimesApplied(OpId id) => _applications.TryGetValue(id.ToString(), out var n) ? n : 0;

    /// <summary>某一笔的载荷文本，没投过返回 null。</summary>
    public string? EffectOf(OpId id) => _effects.TryGetValue(id.ToString(), out var text) ? text : null;

    /// <summary>最近一笔生效的载荷（自测里省去自己记 OpId）。</summary>
    public string? LastEffect => _effects.IsEmpty ? null : _effects.Values.Last();

    public Task ApplyAsync(OutboxOp op, CancellationToken ct)
    {
        TotalApplied++;
        var key = op.Id.ToString();
        _applications.AddOrUpdate(key, 1, (_, n) => n + 1);
        _effects[key] = Encoding.UTF8.GetString(op.Payload);
        return Task.CompletedTask;
    }
}

/// <summary>永远失败的投递端：模拟下游不可用，用来制造「状态落库了、副作用没投出去」的现场。</summary>
public sealed class FailingLedgerSink : IOutboxSink
{
    private int _attempts;

    public int Attempts => Volatile.Read(ref _attempts);

    /// <summary>从第几次开始放行（0 = 一直失败）。</summary>
    public int FailUntilAttempt { get; init; } = int.MaxValue;

    public Task ApplyAsync(OutboxOp op, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _attempts) < FailUntilAttempt)
            throw new IOException("下游流水服务不可用（模拟）");
        return Task.CompletedTask;
    }
}
