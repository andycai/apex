using NexTs.Actors;
using NexTs.Protocol;
using NexTs.Demo.Proto;
using NexTs.Routing;
using NexTs.Security;
using NexTs.Sessions;

namespace NexTs.Demo;

internal static class ActorsOf
{
    public static ActorSystem Get(Session session) => session.Server.Actors
        ?? throw new InvalidOperationException("未配置 ActorFactory，无法处理状态类消息");

    public static long UidOf(Session session) => session.UserId;
}

// v3：attribute 只写 MsgId。ResponseMsgId 由生成器从 proto 注释 @resp 推导（MsgMeta.ResponseOf），
//     返回类型 LoginRes 由 MessageHandlerBase<TReq,TResp> 在编译期绑死；
//     写错 MsgId / 泛型 / 响应配对，生成器直接报 NXT006~NXT008，编译不过。
[MessageHandler(MsgIds.LoginReq)]
public sealed class LoginHandler : MessageHandlerBase<LoginReq, LoginRes>
{
    /// <summary>
    /// 凭据由宿主注入（示例用 SignedToken）。这里绝不拿 req.Account 直接当 uid：
    /// 那样任何人发一个 account 就冒充了它。
    /// </summary>
    public static Func<string, long>? VerifyCredential { get; set; }

    public override async ValueTask<LoginRes> HandleAsync(Session session, LoginReq req, CancellationToken ct)
    {
        var verify = VerifyCredential
            ?? throw new InvalidOperationException("宿主未配置凭据校验器（LoginHandler.VerifyCredential）");

        long uid = verify(req.Token);
        // 失败走业务错误字段（ErrorCode.TokenExpired），不是框架 401：
        // 「令牌被拒」是登录业务能表达的状态，客户端据此提示重新授权；
        // 框架层 401 留给「没登录就发业务消息」那种闸门拒绝。
        if (uid == 0) return new LoginRes { Error = ErrorCode.TokenExpired };

        // 登录也走 Actor：串行累加 LoginCount，避免同一账号并发登录计数错乱
        await ActorsOf.Get(session)
            .AskAsync<ProfileDto>(ActorId.Player(uid), new RegisterLogin(req.Account), ct: ct)
            .ConfigureAwait(false);

        // 重连时覆盖旧绑定；旧连接断开事件会比引用，不会误踢这个新连接
        session.Server.CompleteLogin(session, uid);
        Console.WriteLine($"[handler] login account={req.Account} uid={uid}");
        // session 票与 protocol_version 校验属后续切片（契约字段已在，服务端暂不发）。
        return new LoginRes { PlayerId = uid };
    }
}

[MessageHandler(MsgIds.GetProfileReq)]
public sealed class GetProfileHandler : MessageHandlerBase<GetProfileReq, GetProfileRes>
{
    public override async ValueTask<GetProfileRes> HandleAsync(
        Session session, GetProfileReq req, CancellationToken ct)
    {
        var profile = await ActorsOf.Get(session)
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
    public override async ValueTask<AddCoinsRes> HandleAsync(
        Session session, AddCoinsReq req, CancellationToken ct)
    {
        long uid = ActorsOf.UidOf(session);
        if (uid == 0) return new AddCoinsRes { Code = 401 }; // 未登录

        var result = await ActorsOf.Get(session)
            .AskAsync<CoinsDto>(ActorId.Player(uid), new AddCoins(req.Delta), ct: ct)
            .ConfigureAwait(false);
        return new AddCoinsRes { Code = 0, Coins = result.Coins };
    }
}

/// <summary>@kind notify：生成器不给它 ResponseMsgId，也不生成 Call 方法。</summary>
[MessageHandler(MsgIds.BroadcastNotify)]
public sealed class BroadcastHandler : MessageHandlerBase<BroadcastNotify>
{
    public override async ValueTask<object?> HandleAsync(
        Session session, BroadcastNotify msg, CancellationToken ct)
    {
        foreach (var uid in session.Server.Players.Uids)
        {
            if (session.Server.Players.TryGet(uid, out var target) && target is not null)
                // 生成的 PushChatPushAsync：@kind push，自动带 MsgIds.ChatPush + Notify 标志
                await target.PushChatPushAsync(
                    new ChatPush { Text = msg.Text, FromUid = uid }, ct).ConfigureAwait(false);
        }
        return null;
    }
}
