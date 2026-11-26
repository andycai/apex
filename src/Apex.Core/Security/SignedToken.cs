using System.Security.Cryptography;
using System.Text;
using Apex.Time;

namespace Apex.Security;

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
/// 一把签名密钥 + 它的编号。
///
/// <para>
/// 编号（<c>kid</c>）本身不保密，它就是这把钥匙的名字。名字进令牌的作用不是加密，
/// 而是让验签方**不必猜是哪把钥匙签的**：
/// </para>
/// <list type="bullet">
/// <item>没有 <c>kid</c> 时，验签只能对每把钥匙逐个试 HMAC——每次验票 n 次哈希，n 是钥匙数。</item>
/// <item>更要命的是**旧钥匙永远删不掉**：不知道还有没有票是它签的，删了就可能踢掉一批在线玩家。
/// 于是一边加钥匙一边不敢删，钥匙环只增不减，直到哪天泄漏了才发现自己有一堆说不清来历的钥匙。</item>
/// </list>
/// <para>
/// 有 <c>kid</c> 之后，轮换是一个可观测、可收尾的动作：加新钥匙（新编号）→ 观察各编号的验签次数 →
/// 某个编号归零 → 把它删掉。
/// </para>
/// </summary>
public sealed class TokenKey
{
    /// <summary>编号长度上限：它会进令牌、进日志、进监控标签，太长只是噪音。</summary>
    public const int MaxKidLength = 32;

    /// <param name="kid">编号，只允许 <c>[A-Za-z0-9_-]</c>（它会进令牌与日志，不能带分隔符）。</param>
    /// <param name="material">密钥，至少 32 字节。</param>
    public TokenKey(string kid, byte[] material)
    {
        if (string.IsNullOrEmpty(kid))
            throw new ArgumentException("密钥编号不能为空", nameof(kid));
        if (kid.Length > MaxKidLength)
            throw new ArgumentException($"密钥编号最长 {MaxKidLength} 个字符", nameof(kid));
        for (var i = 0; i < kid.Length; i++)
        {
            var c = kid[i];
            var ok = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_';
            if (!ok)
                throw new ArgumentException($"密钥编号只能包含字母、数字、'-' 和 '_'（'{c}' 不行）", nameof(kid));
        }

        if (material is null || material.Length < 32)
            throw new ArgumentException("签名密钥至少 32 字节", nameof(material));

        Kid = kid;
        Material = (byte[])material.Clone();
    }

    public string Kid { get; }

    /// <summary>密钥材料。内部保留，不对外暴露——泄露它的唯一方式是配置，不是 API。</summary>
    internal byte[] Material { get; }
}

/// <summary>
/// 一组签名密钥，其中恰好一把负责签发。
///
/// <para>
/// 轮换的完整动作只有三步，而且每一步都可以停下来观察：
/// </para>
/// <list type="number">
/// <item>加一把新钥匙（新编号），把 <c>issuingKid</c> 指过去。旧票仍然验得过——因为它们的
/// <c>kid</c> 还在这组里。</item>
/// <item>观察每个编号的验签次数（<see cref="Apex.Diagnostics.ApexTelemetry.TokenKidUsed"/>）。
/// 旧编号还在被打，说明还有存量票。</item>
/// <item>旧编号归零（或等到最长票寿命过去）→ 从这组里删掉它。**这一步才是真正关闭窗口**，
/// 只加新钥匙不删旧的，等于从来没有轮换过。</item>
/// </list>
/// </summary>
public sealed class TokenKeyRing
{
    private readonly Dictionary<string, byte[]> _keys;

    /// <param name="issuingKid">用哪把钥匙签发；必须在这组里。</param>
    /// <param name="keys">全部可接受验签的钥匙（含签发那把）。</param>
    public TokenKeyRing(string issuingKid, params TokenKey[] keys)
    {
        if (keys is null || keys.Length == 0)
            throw new ArgumentException("密钥环至少要有一把钥匙", nameof(keys));

        _keys = new Dictionary<string, byte[]>(keys.Length, StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (key is null) throw new ArgumentException("密钥环里不能有 null", nameof(keys));
            // 重复编号不能"后者覆盖前者"：那等于悄悄丢掉一把钥匙，而丢掉的可能是唯一能验旧票的那把。
            if (!_keys.TryAdd(key.Kid, key.Material))
                throw new ArgumentException($"密钥编号「{key.Kid}」重复", nameof(keys));
        }

        if (!_keys.ContainsKey(issuingKid))
            throw new ArgumentException($"签发编号「{issuingKid}」不在密钥环里", nameof(issuingKid));

        IssuingKid = issuingKid;
    }

    /// <summary>单钥匙的便捷构造：编号固定 <c>k1</c>。单机/测试够用，上线应该显式给编号。</summary>
    public static TokenKeyRing Single(byte[] material) => new("k1", new TokenKey("k1", material));

    public string IssuingKid { get; }

    public int Count => _keys.Count;

    public IReadOnlyCollection<string> Kids => _keys.Keys;

    internal bool TryGet(string kid, out byte[] material) => _keys.TryGetValue(kid, out material!);
}

/// <summary>
/// 自包含的防篡改令牌：<c>uid.expires.sid.iat.kid.HMAC-SHA256</c>。
///
/// 存在的理由是「客户端声称自己是谁」这件事不能作为身份：
/// 只凭 C2G_LoginRequest.account 映射出 uid，任何人发一个 account 就能冒充任何人。
/// 令牌必须由服务端签发，客户端只能转发。
/// </summary>
public sealed class SignedToken
{
    private readonly TokenKeyRing _ring;
    private readonly TimeSpan _clockSkew;
    private readonly TimeSpan _maxLifetime;
    private readonly IClock _clock;
    private readonly TokenRevocations _revocations;

    /// <summary>
    /// 单钥匙构造。编号是 <c>k1</c>；需要轮换请用 <see cref="SignedToken(TokenKeyRing, TimeSpan?, TimeSpan?, IClock?, TokenRevocations?)"/>。
    /// </summary>
    /// <param name="key">HMAC 密钥。要求 32 字节：16 字节虽然够 HMAC-SHA256 用，但「够用」不等于「够强」。</param>
    /// <param name="clockSkew">
    /// 容忍的对端时钟漂移，默认 10 秒。别开大：宽限期的每一秒都是「已经过期的令牌还能用」的时长，
    /// 一分钟的宽限等于每次过期都多给攻击者一分钟。
    /// </param>
    /// <param name="maxLifetime">签发时允许的最远有效期，默认 7 天。防「签一个 100 年的令牌」这种自伤。</param>
    /// <param name="clock">时间源；不传用进程时钟。签发与验期都从这里读，测试可以整段推进时间。</param>
    /// <param name="revocations">吊销表；不传则自建一个同寿的。</param>
    public SignedToken(
        byte[] key,
        TimeSpan? clockSkew = null,
        TimeSpan? maxLifetime = null,
        IClock? clock = null,
        TokenRevocations? revocations = null)
        : this(TokenKeyRing.Single(key), clockSkew, maxLifetime, clock, revocations)
    {
    }

    /// <param name="ring">密钥环。签发用 <see cref="TokenKeyRing.IssuingKid"/>，验签按票里的编号查。</param>
    /// <param name="clockSkew">容忍的对端时钟漂移，默认 10 秒。</param>
    /// <param name="maxLifetime">签发时允许的最远有效期，默认 7 天。</param>
    /// <param name="clock">时间源；不传用进程时钟。</param>
    /// <param name="revocations">吊销表；不传则自建一个同寿的。</param>
    public SignedToken(
        TokenKeyRing ring,
        TimeSpan? clockSkew = null,
        TimeSpan? maxLifetime = null,
        IClock? clock = null,
        TokenRevocations? revocations = null)
    {
        _ring = ring ?? throw new ArgumentNullException(nameof(ring));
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

    /// <summary>当前用于签发的编号。运维确认「新钥匙生效了吗」看的就是它。</summary>
    public string IssuingKid => _ring.IssuingKid;

    /// <summary>
    /// 从 base64 密钥构造：部署时密钥来自环境变量或挂载文件，不来自进程内随机。
    ///
    /// <para>
    /// 为什么必须能外部注入：<see cref="CreateRandom"/> 每次启动换一把钥匙，
    /// 于是「滚动发布」在客户端看来是全员被登出——重连要么失败，要么退化成重登，
    /// 而重登在灰度和运维窗口里是最容易被误判成「服务挂了」的现象。
    /// </para>
    /// <para>
    /// 为什么用 base64 而不是十六进制字符串：32 字节随机数写成十六进制是 64 个字符，
    /// 运维复制粘贴时少一个字符不会被发现，而 base64 的长度是自校验的（解码后长度必须 ≥ 32）。
    /// </para>
    /// </summary>
    /// <param name="keyBase64">base64 编码的密钥材料，解码后不少于 32 字节。</param>
    /// <exception cref="ArgumentException">不是合法 base64，或解码后不足 32 字节（消息里带实际长度）。</exception>
    public static SignedToken FromBase64(
        string keyBase64, TimeSpan? clockSkew = null, TimeSpan? maxLifetime = null, IClock? clock = null,
        TokenRevocations? revocations = null)
    {
        if (string.IsNullOrWhiteSpace(keyBase64))
            throw new ArgumentException("签名密钥为空：部署时必须从环境变量或挂载文件注入", nameof(keyBase64));

        byte[] material;
        try
        {
            material = Convert.FromBase64String(keyBase64.Trim());
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"签名密钥不是合法的 base64（{ex.Message}）", nameof(keyBase64), ex);
        }

        if (material.Length < 32)
            throw new ArgumentException($"签名密钥太短：解码后 {material.Length} 字节，至少要 32 字节", nameof(keyBase64));

        return new SignedToken(material, clockSkew, maxLifetime, clock, revocations);
    }

    public static SignedToken CreateRandom(
        TimeSpan? clockSkew = null, TimeSpan? maxLifetime = null, IClock? clock = null,
        TokenRevocations? revocations = null)
    {
        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        return new SignedToken(key, clockSkew, maxLifetime, clock, revocations);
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
        var kid = _ring.IssuingKid;
        var payload = $"{uid}.{expiresAt.ToUnixTimeSeconds()}.{sessionId}.{_clock.UtcNow.ToUnixTimeSeconds()}.{kid}";
        _ring.TryGet(kid, out var material);
        return payload + "." + SignWith(material, payload);
    }

    /// <summary>验签 + 验期。失败返回 <c>default</c>，不区分原因：对端不需要知道是签名错还是过期。</summary>
    public TokenClaims VerifyClaims(string? token)
    {
        if (string.IsNullOrEmpty(token)) return default;
        var parts = token.Split('.');
        // 六段是唯一合法形状：uid / expires / sid / iat / kid / mac。
        // 这里刻意不留「五段的当作老票接受」的兼容：五段票没有编号，验签方只能把所有钥匙都试一遍，
        // 那正是 kid 要消除的东西；而且一张没有编号的票永远删不掉对应的钥匙。
        if (parts.Length != 6) return default;
        if (!long.TryParse(parts[0], out var uid) || uid <= 0) return default;
        if (!long.TryParse(parts[1], out var expiresUnix)) return default;
        if (!long.TryParse(parts[2], out var sessionId) || sessionId < 0) return default;
        if (!long.TryParse(parts[3], out var issuedUnix) || issuedUnix <= 0) return default;

        var kid = parts[4];
        // 编号不认识：可能是这台机器还没加载到新钥匙（配置没下发），也可能是伪造。
        // 两种情况都只回报一个「无效」，但计数分开——前一种要立刻报警，否则表现为「刚轮换完就大面积掉线」。
        if (!_ring.TryGet(kid, out var material))
        {
            Apex.Diagnostics.ApexTelemetry.TokenUnknownKid.Add(1);
            return default;
        }

        var payload = parts[0] + "." + parts[1] + "." + parts[2] + "." + parts[3] + "." + kid;
        if (!SignatureMatches(material, payload, parts[5])) return default;

        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expiresUnix);
        if (expiresAt + _clockSkew < _clock.UtcNow) return default;
        // 签发端的有效期上限，验签端必须独立再判一次：上限是「别签一张活过撤销机制的票」，
        // 而轮换期间旧钥匙仍在验签——只靠签发端守，等于把这条约束交给「签发代码没被改过」。
        if (expiresAt - _clock.UtcNow > _maxLifetime + _clockSkew) return default;

        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(issuedUnix);
        // 声称自己被签在未来：只可能来自时钟被拨过或伪造，一律不认。
        if (issuedAt - _clock.UtcNow > _clockSkew) return default;
        // 吊销闸放在验签、验期之后：顺序反了就会让一张签名无效的票先探到「这个 uid 被封了没」。
        if (_revocations.IsRevoked(uid, issuedAt)) return default;

        // 计数在全部检查通过之后：一张伪造票也把旧编号的计数顶上去，会让轮换收尾判断错方向。
        Apex.Diagnostics.ApexTelemetry.TokenKidUsed.Add(1, new KeyValuePair<string, object?>("kid", kid));

        return new TokenClaims(uid, sessionId, issuedUnix);
    }

    /// <summary>只要 uid 的那条路：登录票与会话票都算数。
    /// 需要区分两种票的调用方（续会话要校验会话 id）请用 <see cref="VerifyClaims"/>。</summary>
    public long Verify(string? token) => VerifyClaims(token).Uid;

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
