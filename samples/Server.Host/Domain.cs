using System;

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
}

// ── Actor 内部消息（不进网络契约，也不需要 protobuf 生成）──
public sealed record GetProfile;
public sealed record AddCoins(long Delta);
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
