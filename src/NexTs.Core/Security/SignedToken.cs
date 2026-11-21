using System.Security.Cryptography;
using System.Text;
using NexTs.Time;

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
    private readonly TimeSpan _maxLifetime;
    private readonly IClock _clock;

    /// <param name="key">HMAC 密钥。要求 32 字节：16 字节虽然够 HMAC-SHA256 用，但「够用」不等于「够强」。</param>
    /// <param name="clockSkew">
    /// 容忍的对端时钟漂移，默认 10 秒。别开大：宽限期的每一秒都是「已经过期的令牌还能用」的时长，
    /// 一分钟的宽限等于每次过期都多给攻击者一分钟。
    /// </param>
    /// <param name="maxLifetime">签发时允许的最远有效期，默认 7 天。防「签一个 100 年的令牌」这种自伤。</param>
    /// <param name="clock">时间源；不传用进程时钟。签发与验期都从这里读，测试可以整段推进时间。</param>
    public SignedToken(byte[] key, TimeSpan? clockSkew = null, TimeSpan? maxLifetime = null, IClock? clock = null)
    {
        if (key is null || key.Length < 32)
            throw new ArgumentException("签名密钥至少 32 字节", nameof(key));
        _key = key;
        _clock = clock ?? SystemClock.Instance;
        _clockSkew = clockSkew ?? TimeSpan.FromSeconds(10);
        if (_clockSkew < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(clockSkew), "宽限期不能为负");
        _maxLifetime = maxLifetime ?? TimeSpan.FromDays(7);
        if (_maxLifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxLifetime), "最长有效期必须为正数");
    }

    public static SignedToken CreateRandom(
        TimeSpan? clockSkew = null, TimeSpan? maxLifetime = null, IClock? clock = null)
    {
        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        return new SignedToken(key, clockSkew, maxLifetime, clock);
    }

    public string Issue(long uid, DateTimeOffset expiresAt)
    {
        if (uid == 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 不能为 0");
        // 有效期上限：没有它，一次配置写错就能签出一个永不过期的令牌，
        // 而令牌一旦泄露就是永久后门。
        if (expiresAt - _clock.UtcNow > _maxLifetime)
            throw new ArgumentOutOfRangeException(nameof(expiresAt),
                $"有效期超过上限（{_maxLifetime.TotalDays:0.#} 天），令牌不能比撤销机制活得久");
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

        if (DateTimeOffset.FromUnixTimeSeconds(expiresUnix) + _clockSkew < _clock.UtcNow)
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
