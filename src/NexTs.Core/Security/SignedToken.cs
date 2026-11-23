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
public readonly record struct TokenClaims(long Uid, long SessionId, long IssuedAtUnix)
{
    /// <summary>不带签发时刻的旧构造：只在不需要吊销判定的场合（例如断言「验不过」）使用。</summary>
    public TokenClaims(long uid, long sessionId) : this(uid, sessionId, 0) { }

    public bool IsResumable => SessionId != 0;

    /// <summary>签发时刻；0 = 未知（由 <see cref="TokenRevocations"/> 决定是否放行）。</summary>
    public DateTimeOffset IssuedAt => DateTimeOffset.FromUnixTimeSeconds(IssuedAtUnix);
}

/// <summary>
/// 自包含的防篡改令牌：<c>uid.expires.sid.iat.HMAC-SHA256</c>。
///
/// 存在的理由是「客户端声称自己是谁」这件事不能作为身份：
/// 只凭 C2G_LoginRequest.account 映射出 uid，任何人发一个 account 就能冒充任何人。
/// 令牌必须由服务端签发，客户端只能转发。
/// </summary>
public sealed class SignedToken
{
    private readonly byte[] _key;
    private readonly byte[][] _retiredKeys;
    private readonly TimeSpan _clockSkew;
    private readonly TimeSpan _maxLifetime;
    private readonly IClock _clock;
    private readonly TokenRevocations _revocations;

    /// <param name="key">HMAC 密钥。要求 32 字节：16 字节虽然够 HMAC-SHA256 用，但「够用」不等于「够强」。</param>
    /// <param name="clockSkew">
    /// 容忍的对端时钟漂移，默认 10 秒。别开大：宽限期的每一秒都是「已经过期的令牌还能用」的时长，
    /// 一分钟的宽限等于每次过期都多给攻击者一分钟。
    /// </param>
    /// <param name="maxLifetime">签发时允许的最远有效期，默认 7 天。防「签一个 100 年的令牌」这种自伤。</param>
    /// <param name="clock">时间源；不传用进程时钟。签发与验期都从这里读，测试可以整段推进时间。</param>
    /// <param name="retiredKeys">
    /// 轮换期间仍接受验签的旧密钥（只验签，绝不用来签发）。
    /// 没有它，换密钥的那一刻所有在线玩家同时掉线 —— 于是轮换这件事就会一直往后拖，
    /// 拖到密钥泄露那天才被迫做。有了它，步骤是：新密钥上线 + 旧密钥留在 retired →
    /// 等令牌寿命过去 → 把 retired 清空。清空那一步才是真正关闭窗口。
    /// </param>
    public SignedToken(
        byte[] key,
        TimeSpan? clockSkew = null,
        TimeSpan? maxLifetime = null,
        IClock? clock = null,
        IReadOnlyCollection<byte[]>? retiredKeys = null,
        TokenRevocations? revocations = null)
    {
        if (key is null || key.Length < 32)
            throw new ArgumentException("签名密钥至少 32 字节", nameof(key));
        _key = key;
        var retired = Array.Empty<byte[]>();
        if (retiredKeys is not null && retiredKeys.Count != 0)
        {
            retired = new byte[retiredKeys.Count][];
            var index = 0;
            foreach (var oldKey in retiredKeys)
            {
                if (oldKey is null || oldKey.Length < 32)
                    throw new ArgumentException("旧密钥同样至少 32 字节", nameof(retiredKeys));
                // 旧密钥等于新密钥没有意义，还多一次验签开销；直接当配置错误
                if (oldKey.AsSpan().SequenceEqual(key))
                    throw new ArgumentException("旧密钥不能与当前密钥相同", nameof(retiredKeys));
                retired[index++] = oldKey;
            }
        }
        _retiredKeys = retired;

        _clock = clock ?? SystemClock.Instance;
        _clockSkew = clockSkew ?? TimeSpan.FromSeconds(10);
        if (_clockSkew < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(clockSkew), "宽限期不能为负");
        _maxLifetime = maxLifetime ?? TimeSpan.FromDays(7);
        if (_maxLifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxLifetime), "最长有效期必须为正数");
        // 吊销表与验签器同寿：条目只在「它可能作废的票全部过期」之后才会被清掉。
        _revocations = revocations ?? new TokenRevocations(_clock, _maxLifetime);
    }

    /// <summary>
    /// 吊销表。放在验签器里而不是交给每个 handler 自己记，是因为「哪些验票入口要查吊销」
    /// 一旦由调用方决定，就一定会漏一处（登录票与会话票是两条路）。
    /// </summary>
    public TokenRevocations Revocations => _revocations;

    public static SignedToken CreateRandom(
        TimeSpan? clockSkew = null, TimeSpan? maxLifetime = null, IClock? clock = null,
        IReadOnlyCollection<byte[]>? retiredKeys = null, TokenRevocations? revocations = null)
    {
        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        return new SignedToken(key, clockSkew, maxLifetime, clock, retiredKeys, revocations);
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
        var payload = $"{uid}.{expiresAt.ToUnixTimeSeconds()}.{sessionId}.{_clock.UtcNow.ToUnixTimeSeconds()}";
        return payload + "." + Sign(payload);
    }

    /// <summary>验签 + 验期。失败返回 <c>default</c>，不区分原因：对端不需要知道是签名错还是过期。</summary>
    public TokenClaims VerifyClaims(string? token)
    {
        if (string.IsNullOrEmpty(token)) return default;
        var parts = token.Split('.');
        // 五段是唯一合法形状。写成「四段的当作老票接受」就是在为一张没有签发时刻的
        // 票留后门 —— 没有签发时刻就无法判定「这张票是不是封号之前签的」。
        if (parts.Length != 5) return default;
        if (!long.TryParse(parts[0], out var uid) || uid <= 0) return default;
        if (!long.TryParse(parts[1], out var expiresUnix)) return default;
        if (!long.TryParse(parts[2], out var sessionId) || sessionId < 0) return default;
        if (!long.TryParse(parts[3], out var issuedUnix) || issuedUnix <= 0) return default;

        var payload = parts[0] + "." + parts[1] + "." + parts[2] + "." + parts[3];
        // 轮换窗口内旧密钥仍然认，但只用它验签：所有新签发的票一律用当前密钥
        // 签名是最后一段：段数改变后这里必须跟着改，否则会拿 iat 当 mac 比（这正是本轮踩到的）
        if (!SignatureMatches(_key, payload, parts[4]) && !AnyRetiredKeyMatches(payload, parts[4]))
            return default;

        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expiresUnix);
        if (expiresAt + _clockSkew < _clock.UtcNow)
            return default;
        // 签发端的有效期上限，验签端必须独立再判一次：上限是「别签一张活过撤销机制的票」，
        // 而轮换期间旧密钥仍在验签——只靠签发端守，等于把这条约束交给「签发代码没被改过」。
        if (expiresAt - _clock.UtcNow > _maxLifetime + _clockSkew)
            return default;

        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(issuedUnix);
        // 声称自己被签在未来：只可能来自时钟被拨过或伪造，一律不认。
        if (issuedAt - _clock.UtcNow > _clockSkew)
            return default;
        // 吊销闸放在验签、验期之后：顺序反了就会让一张签名无效的票先探到「这个 uid 被封了没」。
        if (_revocations.IsRevoked(uid, issuedAt))
            return default;

        return new TokenClaims(uid, sessionId, issuedUnix);
    }

    /// <summary>只要 uid 的那条路：登录票与会话票都算数。
    /// 需要区分两种票的调用方（续会话要校验会话 id）请用 <see cref="VerifyClaims"/>。</summary>
    public long Verify(string? token) => VerifyClaims(token).Uid;

    private string Sign(string payload) => SignWith(_key, payload);

    private bool AnyRetiredKeyMatches(string payload, string mac)
    {
        foreach (var retiredKey in _retiredKeys)
            if (SignatureMatches(retiredKey, payload, mac)) return true;
        return false;
    }

    private static bool SignatureMatches(byte[] key, string payload, string mac)
    {
        // 定长比较：凭长度先泄漏「前几位对了」也是信息
        var expected = Encoding.ASCII.GetBytes(SignWith(key, payload));
        var actual = Encoding.ASCII.GetBytes(mac);
        return expected.Length == actual.Length &&
               CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static string SignWith(byte[] key, string payload)
    {
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload));
        // 手写 base64url：net8.0 没有 System.Buffers.Text.Base64Url（.NET 9 才有），
        // 而令牌要放进 URL / 日志里，不能带 + / =
        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
