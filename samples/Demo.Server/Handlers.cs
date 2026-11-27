using Apex.Actors;
using Apex.Protocol;
using Apex.Demo.Proto;
using Apex.Routing;
using Apex.Security;
using Apex.Server;
using Apex.Sessions;

namespace Apex.Demo;

// v3：attribute 只写 MsgId。ResponseMsgId 由生成器从号表的 resp 推导（MsgMeta.ResponseOf），
//     返回类型 G2C_LoginResponse 由 MessageHandlerBase<TReq,TResp> 在编译期绑死；
//     写错 MsgId / 泛型 / 响应配对，生成器直接报 APX006~APX008，编译不过。
[MessageHandler(MsgIds.C2G_LoginRequest)]
public sealed class LoginHandler : MessageHandlerBase<C2G_LoginRequest, G2C_LoginResponse>
{
    /// <summary>
    /// 账号密码校验器，由宿主注入：(账号, 密码) → 身份声明。
    /// 校验失败返回 <c>Uid == 0</c> 的声明，而不是抛异常 —— 密码错是登录业务能表达的状态。
    /// 会话 id 恒为 0：密码登录换来的是全新会话，续会话走 <see cref="VerifyTicket"/>。
    /// </summary>
    public static Func<string, string, TokenClaims>? VerifyPassword { get; set; }

    /// <summary>
    /// 重连票校验器，由宿主注入：(ticket) → 身份声明。返回 uid 与会话 id：
    /// 会话 id 为 0 表示「登录票」，非 0 表示「会话票」。
    /// 这里绝不拿 req.Account 直接当 uid：那样任何人发一个 account 就冒充了它 ——
    /// 同样地，走 ticket 路径时账号名只用来记日志，不参与身份判定。
    /// </summary>
    public static Func<string, TokenClaims>? VerifyTicket { get; set; }

    /// <summary>
    /// 会话票签发器，由宿主注入：(uid, 会话 id, 过期时刻)。
    /// 重连时客户端拿它静默重登，不必让用户再授权一次。
    /// 票据死会话 id —— 新一轮登录会换 id，旧票当场失效，这是「不需要撤销表」的那一半。
    /// </summary>
    public static Func<long, long, DateTimeOffset, string>? IssueSession { get; set; }

    /// <summary>
    /// 角色查询器，由宿主注入：(uid) → 权限名集合。
    ///
    /// 入参只给 uid，不给 account：account 是客户端自报的字符串，
    /// 拿它查角色就等于把「我是管理员」交给对端声明。
    /// 未配置 = 每个人都没有任何权限（连广播都发不了），而不是「都有」。
    /// </summary>
    public static Func<long, IReadOnlyCollection<string>>? PermissionsOfUid { get; set; }

    /// <summary>
    /// 恢复码签发器，由宿主注入：(uid) → 恢复码。未配置时回了空串，客户端据此不展示找回入口。
    /// </summary>
    public static Func<long, string>? IssueRecoveryCode { get; set; }

    private readonly ActorSystem _actors;
    private readonly PlayerSessionRegistry _players;
    private readonly ServerOptions _options;
    private readonly ISessionAuthenticator _authenticator;

    /// <summary>
    /// 依赖由生成器按构造参数的类型注入（<c>server.RegisterGenerated()</c>），
    /// handler 不再从 <c>session.Server</c> 摸服务器：构造参数就是它需要的全部，
    /// 少注册一个服务在**启动组装时**就炸，而不是等第一条登录消息进来才 NRE。
    /// </summary>
    public LoginHandler(
        ActorSystem actors, PlayerSessionRegistry players, ServerOptions options,
        ISessionAuthenticator authenticator)
    {
        _actors = actors;
        _players = players;
        _options = options;
        _authenticator = authenticator;
    }

    public override async ValueTask<G2C_LoginResponse> HandleAsync(Session session, C2G_LoginRequest req, CancellationToken ct)
    {
        // 帧头不带版本号，握手是唯一能对齐版本的地方：对不上就别让后面每条请求各自超时一次。
        //
        // 闸门是「区间」而不是「等于当前版本」：灰度期间新旧客户端同时在线，
        // 精确匹配等于每次发布都强制全量升级（旧包在更新完成前只能看到「版本不符」）。
        // 未填（0）按基线处理——老客户端的旧包根本不知道有这个字段。
        // 没填（0）就不声明：老包根本不会填，替它猜一个版本等于把它钉在「能用的最低版本」上，
        // 它本来可以一个新消息都收不到也照样玩。重复声明同版本是幂等的（重连、重登都走这里），
        // 声明成另一个版本才拒——那说明这条连接上两份契约混用。
        try
        {
            if (req.ProtocolVersion != 0 && req.ProtocolVersion != session.ProtocolVersion)
                session.SetProtocolVersion(req.ProtocolVersion);
        }
        catch (ProtocolVersionRejectedException ex)
        {
            // 业务回包只有一个通用错误位，装不下 426；框架层的 426 由逐消息闸门给出。
            Console.WriteLine($"[handler] 拒绝登录：{ex.Message}，account={req.Account}");
            return new G2C_LoginResponse { Error = ErrorCode.InvalidRequest };
        }
        catch (InvalidOperationException ex)
        {
            // 同一条连接改口：拒绝，但不能抛出去——抛出去这条请求就永远没有回包，
            // 客户端只能等到超时，而超时是所有登录问题的同一个症状。
            Console.WriteLine($"[handler] 拒绝改口：{ex.Message}，account={req.Account}");
            return new G2C_LoginResponse { Error = ErrorCode.InvalidRequest };
        }

        // 走的是哪条凭据路径，决定了「失败」该叫什么：密码不对要提示重输，
        // 票失效要提示重新登录。合成一个码的话客户端只能二选一，总有一半场景是错的提示。
        bool byTicket = !string.IsNullOrEmpty(req.Ticket);
        TokenClaims claims = Verify(req);
        // 失败走业务错误字段，不是框架 401：
        // 「密码不对 / 票失效」是登录业务能表达的状态，客户端据此提示重新输入；
        // 框架层 401 留给「没登录就发业务消息」那种闸门拒绝。
        if (claims.Uid == 0)
            return new G2C_LoginResponse { Error = byTicket ? ErrorCode.TokenExpired : ErrorCode.LoginWrongPassword };

        // 已认证的连接不能换成另一个 uid。框架也会拒，但必须在这里先拒：
        // 下面两步有副作用（推进会话代、累加 LoginCount），
        // 顺序反过来的话，一次越权尝试会先把目标账号的会话票挤下线，然后才被框架拒掉。
        if (session.UserId != 0 && session.UserId != claims.Uid)
        {
            Console.WriteLine(
                $"[handler] 拒绝换号登录：连接已认证为 uid={session.UserId}，令牌是 uid={claims.Uid}");
            // 抛而不是回 G2C_LoginResponse：换号是协议违规，不是「登录业务失败」，
            // 客户端需要的是框架层的 401（这条连接的既有身份不能被悄悄改写）。
            throw new UnauthenticatedException("已认证的连接不能换成另一个 uid");
        }

        DateTimeOffset now = _options.Clock.UtcNow;
        DateTimeOffset expiresAt = now + _options.SessionTicketLifetime;
        long sessionId;
        if (claims.IsResumable)
        {
            // 会话票只认「这个账号当前那一代」。重新登录、主动踢人之后旧票立即失效，
            // 所以一张泄露的会话票最多用到下一次登录为止，而不是活满 7 天。
            // 这里不换 id：换掉的话每次重连都要重签一张，而重连恰恰在票刚失效时最需要它。
            if (!_players.IsCurrentSession(claims.Uid, claims.SessionId, now))
            {
                Console.WriteLine(
                    $"[handler] 拒绝续会话：uid={claims.Uid} 的会话票已失效（session={claims.SessionId}）");
                return new G2C_LoginResponse { Error = ErrorCode.TokenExpired };
            }

            sessionId = claims.SessionId;
        }
        else
        {
            sessionId = _players.BeginSession(claims.Uid, expiresAt);
        }

        long uid = claims.Uid;

        // 登录也走 Actor：串行累加 LoginCount，避免同一账号并发登录计数错乱
        await _actors
            .AskAsync<ProfileDto>(ActorId.Player(uid), new RegisterLogin(req.Account), ct: ct)
            .ConfigureAwait(false);

        // 重连时覆盖旧绑定；旧连接断开事件会比引用，不会误踢这个新连接
        _authenticator.CompleteLogin(session, uid);

        // 权限只能在这里授：uid 来自令牌，是服务端验过的那一个
        if (PermissionsOfUid is not null)
        {
            foreach (var permission in PermissionsOfUid(uid))
                session.GrantPermission(permission);
        }

        var issue = IssueSession
            ?? throw new InvalidOperationException("宿主未配置会话票签发器（LoginHandler.IssueSession）");
        Console.WriteLine(
            $"[handler] login account={req.Account} uid={uid} session={sessionId} app_version={req.AppVersion} protocol_version={req.ProtocolVersion}");
        return new G2C_LoginResponse
        {
            PlayerId = uid,
            Session = issue(uid, sessionId, expiresAt),
            RecoveryCode = IssueRecoveryCode?.Invoke(uid) ?? string.Empty,
        };
    }

    /// <summary>
    /// 两条凭据路径选一条：带票走票，否则走密码。
    /// 票为空串时**不能**当成「票校验失败」—— 那会把所有首次登录都判死；
    /// 反过来票非空却不校验密码，是因为票本身就是为了省掉那次哈希。
    /// </summary>
    private static TokenClaims Verify(C2G_LoginRequest req)
    {
        if (!string.IsNullOrEmpty(req.Ticket))
        {
            var verifyTicket = VerifyTicket
                ?? throw new InvalidOperationException("宿主未配置重连票校验器（LoginHandler.VerifyTicket）");
            return verifyTicket(req.Ticket);
        }

        var verifyPassword = VerifyPassword
            ?? throw new InvalidOperationException("宿主未配置密码校验器（LoginHandler.VerifyPassword）");
        return verifyPassword(req.Account ?? string.Empty, req.Password ?? string.Empty);
    }
}

[MessageHandler(MsgIds.GetProfileReq)]
public sealed class GetProfileHandler : MessageHandlerBase<GetProfileReq, GetProfileRes>
{
    private readonly ActorSystem _actors;

    public GetProfileHandler(ActorSystem actors) => _actors = actors;

    public override async ValueTask<GetProfileRes> HandleAsync(
        Session session, GetProfileReq req, CancellationToken ct)
    {
        var profile = await _actors
            .AskAsync<ProfileDto>(ActorId.Player(req.Uid), new GetProfile(), ct: ct)
            .ConfigureAwait(false);
        return new GetProfileRes
        {
            Code = 0,
            Nickname = profile.Nickname,
            Level = profile.Level,
            Coins = profile.Coins,
        };
    }
}

[MessageHandler(MsgIds.AddCoinsReq)]
public sealed class AddCoinsHandler : MessageHandlerBase<AddCoinsReq, AddCoinsRes>
{
    private readonly ActorSystem _actors;

    public AddCoinsHandler(ActorSystem actors) => _actors = actors;

    public override async ValueTask<AddCoinsRes> HandleAsync(
        Session session, AddCoinsReq req, CancellationToken ct)
    {
        long uid = session.UserId;
        if (uid == 0) return new AddCoinsRes { Code = 401 }; // 未登录

        // 幂等键是客户端给的、要原样进文档当字段名的东西：形状不对就在这里拒掉，
        // 而不是让它带着 `.` / `$` / 几 KB 的随机串走进存储层。
        if (!PlayerActor.IsValidIdemKey(req.IdemKey))
            return new AddCoinsRes { Code = 400 };           // 幂等键非法

        var result = await _actors
            .AskAsync<CoinsDto>(ActorId.Player(uid), new AddCoins(req.Delta, req.IdemKey), ct: ct)
            .ConfigureAwait(false);
        return new AddCoinsRes { Code = 0, Coins = result.Coins };
    }
}

/// <summary>kind=notify：生成器不给它 ResponseMsgId，也不生成 Call 方法。</summary>
[MessageHandler(MsgIds.BroadcastNotify)]
public sealed class BroadcastHandler : MessageHandlerBase<BroadcastNotify>
{
    // 这条消息在宿主里被 MessagePermissions 钉上了「admin」：
    // 广播是一个影响所有在线玩家的操作，任何登录成功的人都能发就是越权。
    // 守卫在 ServerHost 的权限闸门里做，handler 本身不再重复判断，
    // 好处是「哪条消息需要什么权限」集中在一处声明，不靠 handler 自觉。
    private readonly PlayerSessionRegistry _players;

    public BroadcastHandler(PlayerSessionRegistry players) => _players = players;

    public override async ValueTask<object?> HandleAsync(
        Session session, BroadcastNotify msg, CancellationToken ct)
    {
        foreach (var uid in _players.Uids)
        {
            if (_players.TryGet(uid, out var target) && target is not null)
                // 生成的 PushChatAsync：kind=push，自动带 MsgIds.ChatPush + Notify 标志
                await target.PushChatAsync(
                    new ChatPush { Text = msg.Text, FromUid = uid }, ct).ConfigureAwait(false);
        }
        return null;
    }
}
