using System.Net;
using NexTs.Demo.Proto;
using NexTs.Protocol;
using NexTs.Routing;
using NexTs.Security;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Time;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

/// <summary>
/// 运营管理消息：带权限闸、走帧协议、全部进审计。
/// <para>
/// 为什么这事不能只留进程内 API：线上出事时运维手上只有一个游戏服进程，
/// 「停服改配置再起来」不是止血手段。但把这类消息放进客户端协议就等于把它们
/// 放进了攻击面，所以三条约束缺一不可 —— 显式权限、单独配额、全量审计。
/// </para>
/// <para>
/// 另一个必须钉住的语义：**踢人 ≠ 封号**。断掉之后客户端拿票或密码重新登录
/// 立刻就会回来。真正的封禁要在登录路径上判账号级状态。这里只保证
/// 「现在请下线 + 手里那张票作废」，不假装它是封号。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private const long AdminUid = 7700;
    private const long VictimUid = 7701;
    private const string VictimDevice = "victim-phone";

    private static async Task AdminMessagesAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var auditSink = new InMemoryAuditSink();
        ServerHost? host = null;
        host = new ServerHost(transport, new ServerOptions
        {
            // 登录动作由测试处理器直接调 CompleteLogin：这里要验的是权限闸与踢人，
            // 不是密码校验。权限同样由测试处理器按动作码写进会话。
            RequireAuthentication = false,
            AuditSink = auditSink,
            MessagePermissions = new Dictionary<int, string>
            {
                [MsgIds.AdminKickUserReq] = DemoAuth.AdminPermission,
                [MsgIds.AdminKickDeviceReq] = DemoAuth.AdminPermission,
            },
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        var ops = new AdminOps(host, DemoAuth.Tokens, SystemClock.Instance);
        // 不调 RegisterGenerated()：那会把全量生成表挂上，顺带要求
        // ActorSystem / BattleTicketStore 等一堆这个测试用不到的服务。
        // 这里手动挂三条处理器，被测的就是权限闸 + 踢人 + 审计，不多不少。
        host.Router.Register(MsgIds.AddCoinsReq, new AdminTestLoginHandler(() => host!), MsgIds.AddCoinsRes);
        host.Router.Register(MsgIds.AdminKickUserReq, new AdminKickUserHandler(ops), MsgIds.AdminKickUserRes);
        host.Router.Register(MsgIds.AdminKickDeviceReq, new AdminKickDeviceHandler(ops), MsgIds.AdminKickDeviceRes);
        await host.StartAsync().ConfigureAwait(false);

        try
        {
            var port = transport.BoundPort;

            using var admin = new FrameClient(port);
            using var victim = new FrameClient(port);

            // 受害者先登录（带设备标识），后面才有人可踢。
            await victim.SendAsync(MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 2 }))
                .ConfigureAwait(false);
            await WaitAddCoinsAsync(victim, 1).ConfigureAwait(false);
            Check("[83] 受害者已登录", true);

            // ① 没有 admin 权限的连接发管理消息 → 被权限闸拦下
            await admin.SendAsync(MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 }))
                .ConfigureAwait(false);
            await WaitAddCoinsAsync(admin, 1).ConfigureAwait(false);
            var forbidden = await KickUserAsync(admin, requestId: 2, VictimUid).ConfigureAwait(false);
            CheckEq("[83] 非管理员发踢人消息被权限闸拒掉（403，且 handler 根本没执行）",
                forbidden.Code, ErrorCodes.Forbidden);
            CheckEq("[83] 被拒时一条审计都不该产生（没执行就没有动作）", auditSink.Count, 0);

            // ② 取得 admin 权限后同一条消息能过
            await admin.SendAsync(MakeProto(MsgIds.AddCoinsReq, 3, new AddCoinsReq { Delta = 3 }))
                .ConfigureAwait(false);
            await WaitAddCoinsAsync(admin, 3).ConfigureAwait(false);

            var kicked = await KickUserAsync(admin, requestId: 4, VictimUid).ConfigureAwait(false);
            CheckEq("[83] 管理员踢人成功", kicked.Code, ErrorCodes.Ok);
            CheckEq("[83] 断开了一条连接", kicked.Kicked, 1);

            // ③ 审计记下了操作者与目标：审计若只记目标，等于没人负责
            var audits = auditSink.Snapshot();
            CheckEq("[83] 踢人写了一条审计", audits.Length, 1);
            CheckEq("[83] 审计记下操作者（取会话 uid，不信消息字段）", audits[0].OperatorUid, AdminUid);
            CheckEq("[83] 审计记下目标账号", audits[0].TargetUid, VictimUid);
            CheckEq("[83] 审计记下动作", audits[0].Action, "kick.user");

            // ④ 被踢的连接确实断了
            bool died = false;
            try
            {
                await victim.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 2 }))
                    .ConfigureAwait(false);
                await WaitAddCoinsAsync(victim, 2).ConfigureAwait(false);
            }
            catch (Exception)
            {
                died = true;
            }

            Check("[83] 被踢的连接随即断开", died);

            // ⑤ 票被作废：他拿旧票重连也回不来（只断不作废等于没踢）
            var revocations = DemoAuth.Tokens.Revocations;
            var issuedAt = SystemClock.Instance.UtcNow.AddSeconds(-5);
            Check("[83] 踢人同时作废了此前的票（否则一秒后就重连回来）",
                revocations.IsRevoked(VictimUid, issuedAt));

            // ⑥ 不在线的人再踢一次：0 条，但照样算一次处置并留审计
            var again = await KickUserAsync(admin, requestId: 5, VictimUid).ConfigureAwait(false);
            CheckEq("[83] 不在线的人踢了也不算错", again.Code, ErrorCodes.Ok);
            CheckEq("[83] 不在线时断开 0 条", again.Kicked, 0);
            CheckEq("[83] 没断到连接也照样记账", auditSink.Count, 2);

            // ⑦ 参数校验：uid 0 是坏请求而不是「踢了 0 个人」
            var bad = await KickUserAsync(admin, requestId: 6, targetUid: 0).ConfigureAwait(false);
            CheckEq("[83] target_uid 为 0 被当成参数错误", bad.Code, ErrorCodes.BadRequest);
            CheckEq("[83] 参数错误不产生审计", auditSink.Count, 2);

            // ⑧ 设备级：受害者换一条连接重登，然后按设备踢
            using var victim2 = new FrameClient(port);
            await victim2.SendAsync(MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 2 }))
                .ConfigureAwait(false);
            await WaitAddCoinsAsync(victim2, 1).ConfigureAwait(false);

            var beforeDevice = auditSink.Count;
            var deviceKick = await KickDeviceAsync(admin, requestId: 7, VictimUid, VictimDevice)
                .ConfigureAwait(false);
            CheckEq("[83] 按设备踢成功", deviceKick.Code, ErrorCodes.Ok);
            CheckEq("[83] 按设备踢断开一条", deviceKick.Kicked, 1);
            CheckEq("[83] 设备级动作也写一条审计", auditSink.Count, beforeDevice + 1);
            var lastAudit = auditSink.Snapshot()[^1];
            Check("[83] 设备级审计记的是设备动作",
                lastAudit.Action == "kick.device" && lastAudit.DeviceId == VictimDevice,
                $"({lastAudit.Action}/{lastAudit.DeviceId})");

            // 设备标识为空是坏请求：不能退化成「踢这个账号的全部连接」
            var emptyDevice = await KickDeviceAsync(admin, requestId: 8, VictimUid, "   ")
                .ConfigureAwait(false);
            CheckEq("[83] 设备标识为空白被当成参数错误", emptyDevice.Code, ErrorCodes.BadRequest);
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }

        // ⑨ 契约层：管理消息必须声明配额（否则一条消息就能刷满整个运维通道）
        Check("[83] 管理消息在契约里带了配额", MsgMeta.Quotas.ContainsKey(MsgIds.AdminKickUserReq));
        Check("[83] 设备管理消息也带配额", MsgMeta.Quotas.ContainsKey(MsgIds.AdminKickDeviceReq));

        static async Task<AdminKickDeviceRes> KickDeviceAsync(
            FrameClient client, int requestId, long targetUid, string deviceId)
        {
            await client.SendAsync(MakeProto(MsgIds.AdminKickDeviceReq, requestId,
                new AdminKickDeviceReq { TargetUid = targetUid, DeviceId = deviceId })).ConfigureAwait(false);
            var frame = await client.WaitForAsync(
                f => f.RequestId == requestId && (f.MsgId == MsgIds.AdminKickDeviceRes || f.IsError),
                $"admin kick device {requestId}").ConfigureAwait(false);
            if (frame.IsError)
                return new AdminKickDeviceRes { Code = ErrorPayload.Decode(frame.Payload.Span).Code };

            return AdminKickDeviceRes.Parser.ParseFrom(frame.Payload.ToArray());
        }

        static async Task<AdminKickUserRes> KickUserAsync(FrameClient client, int requestId, long targetUid)
        {
            await client.SendAsync(MakeProto(MsgIds.AdminKickUserReq, requestId,
                new AdminKickUserReq { TargetUid = targetUid, Reason = "自测" })).ConfigureAwait(false);
            var frame = await client.WaitForAsync(
                f => f.RequestId == requestId && (f.MsgId == MsgIds.AdminKickUserRes || f.IsError),
                $"admin kick {requestId}").ConfigureAwait(false);
            if (frame.IsError)
            {
                var code = ErrorPayload.Decode(frame.Payload.Span).Code;
                return new AdminKickUserRes { Code = code };
            }

            return AdminKickUserRes.Parser.ParseFrom(frame.Payload.ToArray());
        }

        static async Task WaitAddCoinsAsync(FrameClient client, int requestId)
        {
            await client.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == requestId, $"login {requestId}")
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 用一个已有消息承载「登录 + 发权限」两件事，不为测试新增协议。
    /// Delta 是动作码：1 = 以普通玩家登录，2 = 以受害者身份登录（带设备标识），
    /// 3 = 给当前会话补上 admin 权限。
    /// </summary>
    private sealed class AdminTestLoginHandler : MessageHandlerBase<AddCoinsReq>
    {
        private readonly Func<ServerHost> _host;

        public AdminTestLoginHandler(Func<ServerHost> host) => _host = host;

        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
        {
            var server = _host();
            switch (message.Delta)
            {
                case 1:
                    server.CompleteLogin(session, AdminUid);
                    break;
                case 2:
                    server.CompleteLogin(session, VictimUid, VictimDevice);
                    break;
                case 3:
                    session.GrantPermission(DemoAuth.AdminPermission);
                    break;
            }

            return new ValueTask<object?>(new AddCoinsRes { Code = 0, Coins = message.Delta });
        }
    }
}
