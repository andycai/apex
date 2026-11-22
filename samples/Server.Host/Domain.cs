
namespace NexTs.Demo;

/// <summary>
/// 领域状态是普通 POCO，不是 protobuf 生成类。
/// 网络 DTO（.proto）与存储模型分开：BSON 序列化、默认值语义、字段编号互不打架。
/// </summary>
public sealed class PlayerState
{
    public long Uid { get; set; }
    public string Nickname { get; set; } = "新玩家";
    public int Level { get; set; } = 1;
    public long Coins { get; set; }
    public int LoginCount { get; set; }

    /// <summary>
    /// 已落库的业务幂等账本：幂等键 → 那次操作的结果。
    ///
    /// 它和余额在同一个文档里，所以「加币 + 记账」是一次带版本号的条件写一次完成：
    /// 不存在「钱加了、账没记」或反过来的中间态，也就不需要跨文档事务。
    /// 表在内存里的去重做不到这一点——重连或重启之后它已经没了。
    ///
    /// 有界，但界是「时间窗」而不是「条数」：写入时淘汰早于 <see cref="AppliedOpsWindowMs"/> 的条目，
    /// 再按 <see cref="MaxAppliedOps"/> 兜底。只按条数淘汰时，一个忙碌的玩家几十秒就能写满 64 条，
    /// 重发窗口里最早的键被挤掉，同一次逻辑操作重发就被当成新操作再执行一遍——账本静默失效，
    /// 而它失效的方式是「多给一次钱」。按时间窗淘汰的语义是「覆盖重发窗口」，那才是幂等要保证的东西。
    /// </summary>
    public Dictionary<string, AppliedOp> AppliedOps { get; set; } = new();

    /// <summary>账本覆盖的重发窗口：早于这个窗口的条目允许被淘汰。要大于客户端的重试总时长。</summary>
    public const int AppliedOpsWindowMs = 120_000;

    /// <summary>硬上限兜底：窗口内也能写满的极端热点（120s 内 1024 笔经济操作）只保留最近的。</summary>
    public const int MaxAppliedOps = 1024;
}

/// <summary>一条已生效的业务操作：结果 + 生效时刻（用于淘汰最旧的那条）。</summary>
public sealed class AppliedOp
{
    public long Result { get; set; }
    public long AtUnixMs { get; set; }
}

// ── Actor 内部消息（不进网络契约，也不需要 protobuf 生成）──
public sealed record GetProfile;
public sealed record AddCoins(long Delta, string IdemKey = "");
public sealed record RegisterLogin(string Nickname);

public sealed record ProfileDto(long Uid, string Nickname, int Level, long Coins, int LoginCount);
public sealed record CoinsDto(long Coins);

// ── 热更模块用的非 proto 消息：演示同一信封层可以混用不同序列化器 ──
public sealed class HotPing { public int Value { get; set; } }
public sealed class HotPong { public int Value { get; set; } }

internal static class DemoUids
{
    /// <summary>示例用稳定哈希，保证断线重连拿到同一个 uid / 同一个 Actor。</summary>
    public static long Of(string account)
    {
        unchecked
        {
            long hash = 17;
            foreach (var c in account) hash = hash * 31 + c;
            return 1000 + Math.Abs(hash % 100_000);
        }
    }
}
