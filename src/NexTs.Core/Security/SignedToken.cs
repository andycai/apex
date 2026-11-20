using System;
using System.Security.Cryptography;
using System.Text;

namespace NexTs.Security;

/// <summary>
/// 自包含的防篡改令牌：<c>uid.expiresBase64url.HMAC-SHA256</c>。
///
/// 存在的理由是「客户端声称自己是谁」这件事不能作为身份：
/// 只凭 LoginReq.account 映射出 uid，任何人发一个 account 就能冒充任何人。
/// 令牌必须由服务端签发，客户端只能转发。
/// </summary>
public sealed class SignedToken
{
    private readonly byte[] _key;
    private readonly TimeSpan _clockSkew;

    public SignedToken(byte[] key, TimeSpan? clockSkew = null)
    {
        if (key is null || key.Length < 16)
            throw new ArgumentException("签名密钥至少 16 字节", nameof(key));
        _key = key;
        _clockSkew = clockSkew ?? TimeSpan.FromMinutes(1);
    }

    public static SignedToken CreateRandom(TimeSpan? clockSkew = null)
    {
        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        return new SignedToken(key, clockSkew);
    }

    public string Issue(long uid, DateTimeOffset expiresAt)
    {
        if (uid == 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 不能为 0");
        var payload = $"{uid}.{expiresAt.ToUnixTimeSeconds()}";
        return payload + "." + Sign(payload);
    }

    /// <summary>验签 + 验期。失败返回 0，不区分原因：对端不需要知道是签名错还是过期。</summary>
    public long Verify(string? token)
    {
        if (string.IsNullOrEmpty(token)) return 0;
        var parts = token.Split('.');
        if (parts.Length != 3) return 0;
        if (!long.TryParse(parts[0], out var uid) || uid <= 0) return 0;
        if (!long.TryParse(parts[1], out var expiresUnix)) return 0;

        var payload = parts[0] + "." + parts[1];
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Sign(payload)), Encoding.ASCII.GetBytes(parts[2])))
            return 0;

        if (DateTimeOffset.FromUnixTimeSeconds(expiresUnix) + _clockSkew < DateTimeOffset.UtcNow)
            return 0;

        return uid;
    }

    private string Sign(string payload)
    {
        var mac = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(payload));
        // 手写 base64url：net8.0 没有 System.Buffers.Text.Base64Url（.NET 9 才有），
        // 而令牌要放进 URL / 日志里，不能带 + / =
        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
