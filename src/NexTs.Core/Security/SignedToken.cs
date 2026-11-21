using System.Security.Cryptography;
using System.Text;
using NexTs.Time;

namespace NexTs.Security;

/// <summary>
/// 令牌里的身份声明。<c>SessionId == 0</c> 表示「登录票」，非 0 表示「会话票」。
///
/// 两种票用同一个签名器，但语义不同：登录票换来一次登录，会话票用来在重连后
/// 认回同一个会话。会话票带着 <see cref="SessionId"/>，服务端据此判断「这张票
/// 还是不是这个账号当前的那张」——新一轮登录会换 id，旧票当场失效。
/// </summary>
public readonly record struct TokenClaims(long Uid, long SessionId)
{
    public bool IsResumable => SessionId != 0;
}

/// <summary>
/// 自包含的防篡改令牌：<c>uid.expires.sid.HMAC-SHA256</c>。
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

    /// <summary>签发登录票（<c>SessionId = 0</c>）：只能用一次性的换登录，不能用来续会话。</summary>
    public string Issue(long uid, DateTimeOffset expiresAt) => Issue(uid, expiresAt, 0);

    /// <summary>
    /// 签发会话票：票据死那个 <paramref name="sessionId"/>。
    ///
    /// 会话票能当登录票用（它比登录票活得久，重连时要靠它静默重登），
    /// 所以「泄露即永久后门」这个风险靠 <paramref name="sessionId"/> 收口：
    /// 服务端只承认「当前这个 uid 的那张」，重新登录或主动吊销后旧票立即失效。
    /// </summary>
    public string IssueSession(long uid, DateTimeOffset expiresAt, long sessionId)
    {
        if (sessionId == 0)
            throw new ArgumentOutOfRangeException(nameof(sessionId), "会话票必须带会话 id；不带就等于一张长效登录票");
        return Issue(uid, expiresAt, sessionId);
    }

    private string Issue(long uid, DateTimeOffset expiresAt, long sessionId)
    {
        if (uid == 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 不能为 0");
        // 有效期上限：没有它，一次配置写错就能签出一个永不过期的令牌，
        // 而令牌一旦泄露就是永久后门。
        if (expiresAt - _clock.UtcNow > _maxLifetime)
            throw new ArgumentOutOfRangeException(nameof(expiresAt),
                $"有效期超过上限（{_maxLifetime.TotalDays:0.#} 天），令牌不能比撤销机制活得久");
        var payload = $"{uid}.{expiresAt.ToUnixTimeSeconds()}.{sessionId}";
        return payload + "." + Sign(payload);
    }

    /// <summary>验签 + 验期。失败返回 <c>default</c>，不区分原因：对端不需要知道是签名错还是过期。</summary>
    public TokenClaims VerifyClaims(string? token)
    {
        if (string.IsNullOrEmpty(token)) return default;
        var parts = token.Split('.');
        // 四段是唯一合法形状。写成「三段的当作老票接受」就是在为一张没有会话 id 的
        // 长效票留后门 —— 一旦放开，补签名这件事就形同虚设。
        if (parts.Length != 4) return default;
        if (!long.TryParse(parts[0], out var uid) || uid <= 0) return default;
        if (!long.TryParse(parts[1], out var expiresUnix)) return default;
        if (!long.TryParse(parts[2], out var sessionId) || sessionId < 0) return default;

        var payload = parts[0] + "." + parts[1] + "." + parts[2];
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Sign(payload)), Encoding.ASCII.GetBytes(parts[3])))
            return default;

        if (DateTimeOffset.FromUnixTimeSeconds(expiresUnix) + _clockSkew < _clock.UtcNow)
            return default;

        return new TokenClaims(uid, sessionId);
    }

    /// <summary>只要 uid 的那条路：登录票与会话票都算数。
    /// 需要区分两种票的调用方（续会话要校验会话 id）请用 <see cref="VerifyClaims"/>。</summary>
    public long Verify(string? token) => VerifyClaims(token).Uid;

    private string Sign(string payload)
    {
        var mac = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(payload));
        // 手写 base64url：net8.0 没有 System.Buffers.Text.Base64Url（.NET 9 才有），
        // 而令牌要放进 URL / 日志里，不能带 + / =
        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
