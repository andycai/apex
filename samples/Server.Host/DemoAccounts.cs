using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using NexTs.Security;

namespace NexTs.Demo;

/// <summary>
/// 演示用的账号表：内存里的「账号 → 盐 + 哈希」，PBKDF2-SHA256 21 万轮。
///
/// 为什么示例也要真算哈希：校验器的形状决定了业务怎么写。如果这里写成
/// 「密码 == "pw" 就通过」，搬过来的登录处理器会顺理成章地假设校验是同步且免费的，
/// 于是限速、版本闸、票据这些「先挡住再算」的顺序全部失去意义。
///
/// 生产环境把 <see cref="Verify"/> 换成数据库查询 + 同样的哈希参数即可，
/// 处理器那边一行都不用改。
/// </summary>
internal static class DemoAccounts
{
    /// <summary>轮数。OWASP 2023 对 PBKDF2-SHA256 的建议下限是 60 万；这里取 21 万是为
    /// 了自测跑得动（每次约 33ms）。真实部署按下限调，别照抄这个数。</summary>
    private const int Iterations = 210_000;

    private const int SaltSize = 16;
    private const int HashSize = 32;

    /// <summary>演示密码。生产环境当然没有这个常量。</summary>
    public const string DemoPassword = "pw";

    private static readonly ConcurrentDictionary<string, (byte[] Salt, byte[] Hash)> Store =
        new(StringComparer.Ordinal);

    /// <summary>判定并登记：第一次见到的账号按演示密码建档，之后必须对得上。</summary>
    public static TokenClaims Verify(string account, string password)
    {
        var normalized = Normalize(account);
        if (normalized.Length == 0) return default;

        var record = Store.GetOrAdd(normalized, _ => Derive(DemoPassword));
        // 定长时间比较：逐字节早退会让「前几位对了」在耗时上留下痕迹，
        // 而这类痕迹可以用足够多的样本反推出一位一位的答案。
        if (!CryptographicOperations.FixedTimeEquals(Derive(password, record.Salt), record.Hash))
            return default;

        return new TokenClaims(DemoUids.Of(normalized), 0);
    }

    /// <summary>账号规范化：去空白、转小写。不规范化的话「Tom」与「tom」会是两个账号。</summary>
    public static string Normalize(string? account) => (account ?? string.Empty).Trim().ToLowerInvariant();

    private static (byte[] Salt, byte[] Hash) Derive(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        return (salt, Derive(password, salt));
    }

    private static byte[] Derive(string password, byte[] salt)
        => Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password ?? string.Empty), salt, Iterations, HashAlgorithmName.SHA256, HashSize);
}
