using NexTs.Protocol;
using NexTs.Demo.Proto;
using NexTs.Routing;
using NexTs.Security;
using NexTs.Server;
using NexTs.Sessions;

namespace NexTs.Demo;

/// <summary>
/// 把「断连接」与「作废票」绑成一件事。
///
/// <para>
/// 只断连接是没用的：客户端手上那张票还没过期，一秒后就重连回来了。
/// 只作废票也没用：已经连着的那条不会被踢，玩家继续玩到下次重连为止。
/// 真正有效的处置必须是两步，而两步分开放很容易只做一半 ——
/// 所以这里只暴露「踢」这一个动作，内部保证两步都做到。
/// </para>
/// </summary>
public sealed class AdminOps
{
    private readonly ServerHost _host;
    private readonly SignedToken _tokens;
    private readonly NexTs.Time.IClock _clock;

    public AdminOps(ServerHost host, SignedToken tokens, NexTs.Time.IClock clock)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>踢掉某个账号的全部在线连接，并作废它此前签发的所有票。</summary>
    /// <returns>被断开的连接数；0 = 此人此刻不在线（仍然算一次处置成功）。</returns>
    public async Task<int> KickUserAsync(long uid, long operatorUid, CancellationToken ct)
    {
        // 先作废票再断连接：反过来的话，那条连接被断开之后、票被作废之前
        // 有一个极短的重连窗口，而重连走的正是票路径。
        _tokens.Revocations.RevokeIssuedBefore(uid, _clock.UtcNow);
        return await _host.KickUserAsync(uid, operatorUid, "被运营强制下线", ct).ConfigureAwait(false);
    }

    /// <summary>踢掉某账号在指定设备上的连接，并只作废这一台设备的票。</summary>
    public async Task<int> KickDeviceAsync(long uid, string deviceId, long operatorUid, CancellationToken ct)
    {
        _tokens.Revocations.RevokeDevice(uid, deviceId, _clock.UtcNow);
        return await _host.KickDeviceAsync(uid, deviceId, operatorUid, ct).ConfigureAwait(false);
    }
}

// 权限守卫不写在这里：这两条消息在宿主里被 MessagePermissions 钉上了 admin，
// 闸门在 ServerHost 里统一判。handler 自己再判一次只会让「哪条消息要什么权限」
// 出现两份声明，改一处忘一处就是漏权的开始。

/// <summary>强制某账号下线。封号不在这条消息的语义里 —— 见 <see cref="AdminOps.KickUserAsync"/>。</summary>
[MessageHandler(MsgIds.AdminKickUserReq)]
public sealed class AdminKickUserHandler : MessageHandlerBase<AdminKickUserReq, AdminKickUserRes>
{
    // 可选依赖：不关心运维的宿主（大量自测）不必登记它。
    // 但真发这条消息时缺它必须明确失败 —— 静默当成功会让运维以为人已经踢了。
    private readonly AdminOps? _admin;

    public AdminKickUserHandler(AdminOps? admin) => _admin = admin;

    public override async ValueTask<AdminKickUserRes> HandleAsync(
        Session session, AdminKickUserReq msg, CancellationToken ct)
    {
        if (msg.TargetUid <= 0)
            return new AdminKickUserRes { Code = ErrorCodes.BadRequest };
        if (_admin is null) return new AdminKickUserRes { Code = ErrorCodes.Unavailable };

        // 操作者取会话里的 uid，不取消息里的字段：让客户端自报「我是谁」
        // 等于把审计记录交给被审计的人填写。
        var kicked = await _admin!.KickUserAsync(msg.TargetUid, session.UserId, ct).ConfigureAwait(false);
        return new AdminKickUserRes { Code = ErrorCodes.Ok, Kicked = kicked };
    }
}

/// <summary>踢掉某账号的某一台设备。设备标识由客户端自报，所以只能保证「字符串相同」。</summary>
[MessageHandler(MsgIds.AdminKickDeviceReq)]
public sealed class AdminKickDeviceHandler : MessageHandlerBase<AdminKickDeviceReq, AdminKickDeviceRes>
{
    private readonly AdminOps? _admin;

    public AdminKickDeviceHandler(AdminOps? admin) => _admin = admin;

    public override async ValueTask<AdminKickDeviceRes> HandleAsync(
        Session session, AdminKickDeviceReq msg, CancellationToken ct)
    {
        if (msg.TargetUid <= 0 || string.IsNullOrWhiteSpace(msg.DeviceId))
            return new AdminKickDeviceRes { Code = ErrorCodes.BadRequest };
        if (_admin is null) return new AdminKickDeviceRes { Code = ErrorCodes.Unavailable };

        var kicked = await _admin!
            .KickDeviceAsync(msg.TargetUid, msg.DeviceId.Trim(), session.UserId, ct)
            .ConfigureAwait(false);
        return new AdminKickDeviceRes { Code = ErrorCodes.Ok, Kicked = kicked };
    }
}
