using System;
using System.Threading;
using System.Threading.Tasks;
using NexTs.Actors;
using NexTs.Demo.Proto;
using NexTs.Routing;
using NexTs.Sessions;

namespace NexTs.Demo;

internal static class ActorsOf
{
    public static ActorSystem Get(Session session) => session.Server.Actors
        ?? throw new InvalidOperationException("未配置 ActorFactory，无法处理状态类消息");

    public static long UidOf(Session session)
        => session.State.TryGetValue("uid", out var value) && value is long uid ? uid : 0;
}

// v3：attribute 只写 MsgId。ResponseMsgId 由生成器从 proto 注释 @resp 推导（MsgMeta.ResponseOf），
//     返回类型 LoginResp 由 MessageHandlerBase<TReq,TResp> 在编译期绑死；
//     写错 MsgId / 泛型 / 响应配对，生成器直接报 NXT006~NXT009，编译不过。
[MessageHandler(MsgIds.LoginReq)]
public sealed class LoginHandler : MessageHandlerBase<LoginReq, LoginResp>
{
    public override async ValueTask<LoginResp> HandleAsync(Session session, LoginReq req, CancellationToken ct)
    {
        long uid = DemoUids.Of(req.Account);
        // 登录也走 Actor：串行累加 LoginCount，避免同一账号并发登录计数错乱
        await ActorsOf.Get(session)
            .AskAsync<ProfileDto>(ActorId.Player(uid), new RegisterLogin(req.Account), ct: ct)
            .ConfigureAwait(false);

        // 重连时覆盖旧绑定；旧连接断开事件会比引用，不会误踢这个新连接
        session.Server.Players.Bind(uid, session);
        Console.WriteLine($"[handler] login account={req.Account} uid={uid}");
        return new LoginResp { Code = 0, Uid = uid };
    }
}

[MessageHandler(MsgIds.GetProfileReq)]
public sealed class GetProfileHandler : MessageHandlerBase<GetProfileReq, GetProfileResp>
{
    public override async ValueTask<GetProfileResp> HandleAsync(
        Session session, GetProfileReq req, CancellationToken ct)
    {
        var profile = await ActorsOf.Get(session)
            .AskAsync<ProfileDto>(ActorId.Player(req.Uid), new GetProfile(), ct: ct)
            .ConfigureAwait(false);
        return new GetProfileResp
        {
            Code = 0,
            Nickname = profile.Nickname,
            Level = profile.Level,
            Coins = profile.Coins,
        };
    }
}

[MessageHandler(MsgIds.AddCoinsReq)]
public sealed class AddCoinsHandler : MessageHandlerBase<AddCoinsReq, AddCoinsResp>
{
    public override async ValueTask<AddCoinsResp> HandleAsync(
        Session session, AddCoinsReq req, CancellationToken ct)
    {
        long uid = ActorsOf.UidOf(session);
        if (uid == 0) return new AddCoinsResp { Code = 401 }; // 未登录

        var result = await ActorsOf.Get(session)
            .AskAsync<CoinsDto>(ActorId.Player(uid), new AddCoins(req.Delta), ct: ct)
            .ConfigureAwait(false);
        return new AddCoinsResp { Code = 0, Coins = result.Coins };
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
