using Apex.Diagnostics;
using Apex.Protocol;
using Apex.Routing;
using Apex.Sessions;

namespace Apex.Server;

public sealed partial class ServerHost
{
    /// <summary>
    /// 踢掉某账号在某台设备上的会话（只踢这一台，不动同账号的其他设备）。
    /// <para>
    /// 与「顶号」分开：顶号是同一账号又登了一次（新连接接管，旧连接收到通知后走）；
    /// 这里是运维动作——丢手机、设备落入二手市场、客服收到「我另一台设备被盗」。
    /// 两者都不能靠关连接就完事：活连接关掉了，客户端拿着还没过期的票重连又回来了，
    /// 所以配套要用 <see cref="TokenRevocations.RevokeDevice"/> 把该设备的存量票作废。
    /// </para>
    /// </summary>
    /// <returns>被断开的连接数（该账号此刻在这台设备上是 0 或 1 条；重连风暴中可能更多）。</returns>
    /// <param name="operatorUid">发起这次踢人的操作者（客服/GM）；0 = 系统自动。它会进审计记录。</param>
    public async Task<int> KickDeviceAsync(long uid, string deviceId, long operatorUid = 0,
        CancellationToken ct = default)
    {
        if (uid <= 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 必须为正数");
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("设备标识不能为空白", nameof(deviceId));
        if (operatorUid < 0) throw new ArgumentOutOfRangeException(nameof(operatorUid), "操作者 uid 不能为负");

        var kicked = 0;
        foreach (var session in _sessions.Values)
        {
            if (session.UserId != uid) continue;
            // Ordinal：设备标识是客户端自己起的名字，与区域文化无关。
            if (!string.Equals(session.DeviceId, deviceId, StringComparison.Ordinal)) continue;
            await KickSessionAsync(session, uid, $"设备 {deviceId} 被踢下线").ConfigureAwait(false);
            kicked++;
        }

        // 记录写的是「做了什么」而不是「成功了几条」：断了 0 条也是一次真实的运维动作
        // （例如设备已经自己下线了），审计要能回答「他确实按过这个键」。
        await Audit.WriteAsync("kick.device", operatorUid, uid, deviceId, $"断开 {kicked} 条连接", ct)
            .ConfigureAwait(false);
        return kicked;
    }

    /// <summary>
    /// 把某个账号在线的那条连接断掉（强制下线）。
    /// </summary>
    /// <remarks>
    /// 注意它**不是封号**：断掉之后客户端拿票或密码重新登录就会立刻回来。
    /// 真正的封禁需要在登录路径上判一个账号级状态（且要落库），这里只负责「现在请他下线」。
    /// 与 <see cref="KickDeviceAsync"/> 一样，配套要用
    /// <see cref="Security.TokenRevocations.RevokeIssuedBefore"/> 把存量票作废，否则票没过期就白断。
    /// </remarks>
    /// <returns>被断开的连接数（0 表示这人此刻不在线）。</returns>
    public async Task<int> KickUserAsync(long uid, long operatorUid = 0, string reason = "被运维强制下线",
        CancellationToken ct = default)
    {
        if (uid <= 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 必须为正数");
        if (operatorUid < 0) throw new ArgumentOutOfRangeException(nameof(operatorUid), "操作者 uid 不能为负");
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("原因不能为空白", nameof(reason));

        var kicked = 0;
        foreach (var session in _sessions.Values)
        {
            if (session.UserId != uid) continue;
            await KickSessionAsync(session, uid, reason).ConfigureAwait(false);
            kicked++;
        }

        await Audit.WriteAsync("kick.user", operatorUid, uid, null, $"{reason}；断开 {kicked} 条连接", ct)
            .ConfigureAwait(false);
        return kicked;
    }

    /// <summary>
    /// 关掉一条会话并记账。先摘字典再关连接：只关连接不摘的话，
    /// 在下一次 Detach 之前它仍然能通过鉴权、仍然在 Players 里被找到。
    /// </summary>
    private Task KickSessionAsync(Session session, long uid, string reason)
    {
        Notify($"uid={uid} {reason}，连接 {session.Id} 已断开");
        ApexTelemetry.Kicked.Add(1);
        Detach(session);
        session.Connection.Close();
        return Task.CompletedTask;
    }

    /// <summary>
    /// 节点名 → 重定向目标。没配解析钩子时只带节点名，文本与改动前一致。
    /// <para>
    /// 解析本身也包在 try 里：钩子是宿主的业务（查配置、查服务发现），它抛异常不能把
    /// 「拒绝」换成别的码——否则一条配置错误会让本该收到 421 的客户端收到 500，
    /// 而 421 是它唯一能据此重连的信号。
    /// </para>
    /// </summary>
    private RedirectTarget Target(string? node)
    {
        var name = node ?? string.Empty;
        try
        {
            if (_options.ResolveRedirect?.Invoke(name) is not { } resolved)
                return new RedirectTarget(name);

            // 节点名**只信路由**（owner 是 OwnerOf 算出来的权威归属），钩子只提供地址：
            // 漏填名字会让 421 文案里那条「稳定、逐字节可比」的通道断掉，填了别的名字更糟
            // ——会把客户端指向一个错误的节点。两种都靠这一行收口，不留分支。
            return new RedirectTarget(name, resolved.Host, resolved.Port);
        }
        catch (Exception ex)
        {
            // 不豁免 OperationCanceledException：解析钩子（查服务发现之类）在 token 已取消时
            // 抛的是 TaskCanceledException，那是 OCE 的子类，放过它就会让整条归属闸静默跳过，
            // 客户端连 421 都收不到。这两处都没有调用方的 ct 需要向上传播。
            // Notice 的订阅者（日志）自己抛也不能改写拒绝语义：这条 421 是客户端唯一能据此
            // 重连的信号，而日志失败只是日志失败。
            try { Notify($"解析节点「{name}」的地址失败：{ex.Message}（退回只报节点名）"); }
            catch { /* 观测失败不影响拒绝 */ }
            return new RedirectTarget(name);
        }
    }

    /// <summary>
    /// 推一帧「去这个节点」。发不出去只记一句，不拦 421——
    /// 客户端的兜底路径（回登录页重来）还在，为了一条通知把拒绝本身也吞掉才是更坏的结果。
    /// </summary>
    private async Task SendRedirectAsync(Session session, RedirectTarget target)
    {
        if (_options.RedirectNotice is not { } notice)
            return;
        try
        {
            // 推送本身要有上界：出站队列被慢客户端撑满时，没有上界的写入会把这条拒绝一起拖住，
            // 而拒绝才是客户端唯一的救援信号。超时按「没推出去」处理，421 照发。
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await session.SendFrameAsync(notice(target), deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 上界开火时这一帧可能已经写出了一半（socket 缓冲区恰好快满），而**调用方取消**
            // 是这条写路径上唯一不会自动关连接的取消源（框架自己的发送超时会 Close）。
            // 接着的 421 会写进同一条流，被客户端的 FrameAssembler 当成截断帧的剩余载荷，
            // 于是「421 照发」在服务端成立、在客户端读不出来。已取消的写不可续用：
            // 关掉这条连接，让客户端重连（收不到拒绝，好过收一条解析不了的拒绝）。
            try { Notify($"连接 {session.Id} 的重定向通知在 2 秒内没写完，已断开该连接（421 不再发）"); }
            catch { /* 观测失败不影响断开 */ }
            session.Connection.Close();
        }
        catch (Exception ex)
        {
            try { Notify($"连接 {session.Id} 的重定向通知没发出去：{ex.Message}（421 照发）"); }
            catch { /* 观测失败不影响拒绝 */ }
        }
    }

    private async Task KickDuplicateLoginAsync(Session existing, long uid, string? reason = null)
    {
        try
        {
            if (_options.DuplicateLoginNotice is { } notice)
                await existing.SendFrameAsync(notice(uid)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 推不出去也算踢掉：旧连接无论如何都要走，否则顶号就变成「两条都在」。
            Error?.Invoke(ex);
        }
        await KickSessionAsync(existing, uid, reason ?? "在另一条连接上重新登录（顶号）").ConfigureAwait(false);
    }
}
