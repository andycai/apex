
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
    /// 有界：只保留最近 <see cref="MaxAppliedOps"/> 条，超出后按写入时间淘汰最旧的。
    /// 幂等键是客户端为一次逻辑操作生成的，重发只发生在操作后几秒到几分钟内，
    /// 所以「只记最近 N 条」能覆盖重发窗口，同时不会让文档无限长。
    /// </summary>
    public Dictionary<string, AppliedOp> AppliedOps { get; set; } = new();

    public const int MaxAppliedOps = 64;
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
