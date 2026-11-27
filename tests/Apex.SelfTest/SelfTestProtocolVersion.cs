using System.Net;
using Apex.Demo.Proto;
using Apex.Protocol;
using Apex.Push;
using Apex.Routing;
using Apex.Sessions;
using Apex.Server;
using Apex.Transport.Tcp;

namespace Apex.Demo;

/// <summary>
/// 多版本协议灰度（体检 #14）。
///
/// <para>
/// 三件事必须逐条钉住，否则灰度就是一句口号：
/// ① 闸门是<b>区间</b>——1..N 同时服务；精确匹配等于每次发布强制全量升级。
/// ② 老客户端不发声明也能连（版本 0 = 未声明，框架不做版本判断），
///    否则「灰度」变成了「先升级完的那一半客户端能玩」。
/// ③ 新消息发给老连接要能拒（426），而不是让老客户端按旧形状解析出一条错数据。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task ProtocolVersionAsync()
    {
        // ── ① 区间本身 ──
        var oneTwo = new ProtocolRange(1, 2);
        Check("[109] 区间含两端", oneTwo.Contains(1) && oneTwo.Contains(2));
        Check("[109] 区间不含 0 与越上界的版本", !oneTwo.Contains(0) && !oneTwo.Contains(3));
        CheckEq("[109] 精确区间的描述", ProtocolRange.Exact(3).Describe(), "v3");
        Check("[109] 版本从 1 起（0 是「未声明」，不是可协商的版本）",
            Throws(() => _ = new ProtocolRange(0, 2)));
        Check("[109] 上限不能小于下限（区间里一个版本都放不进去）",
            Throws(() => _ = new ProtocolRange(3, 2)));

        // 生成器这条链：号表写 since: 2，MsgMeta 里就必须能查出来（写错会静默降级成 1，
        // 症状是老客户端照旧能调新消息，服务端一切正常）。
        CheckEq("[109] 号表的 since 传到了生成物",
            MsgMeta.MinProtocolOf(MsgIds.AdminKickDeviceReq), 2);
        Check("[109] 没有 since 的消息不带门槛",
            MsgMeta.MinProtocolOf(MsgIds.AddCoinsReq) == 0
            && !MsgMeta.MinProtocols.ContainsKey(MsgIds.AddCoinsReq));

        // ── ② 集群：登录声明版本 → 逐消息闸门 → 推送闸门 ──
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,   // 量的是版本闸，不是认证闸
            Protocol = new ProtocolRange(1, MsgIds.ContractVersion),
            // 框架闸门按「消息号 → 最小版本」判，这里直接把 AddCoinsReq 标成 since=2：
            // 号表里真实的 since 由下一段断言单独验（生成器 → MsgMeta.MinProtocols 这条链）。
            MessageMinProtocol = new Dictionary<int, int> { [MsgIds.AddCoinsReq] = 2 },
        });
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.C2G_LoginRequest, new VersionProbeHandler(), MsgIds.G2C_LoginResponse);
        host.Router.Register(MsgIds.AddCoinsReq, new CoinsProbeHandler(), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        int port = transport.BoundPort;
        var ct = CancellationToken.None;

        // 声明 v1 的老客户端：登录成功，但发 since=2 的消息被 426 拒
        using (var oldClient = new FrameClient(port))
        {
            var login = await DeclareAsync(oldClient, MsgIds.ContractVersion - 1, ct).ConfigureAwait(false);
            CheckEq("[109] v1 客户端在区间内，登录成功", (int)login.PlayerId, 1);

            int requestId = 7001;
            await oldClient.SendAsync(
                MakeProto(MsgIds.AddCoinsReq, requestId, new AddCoinsReq { Delta = 1 }), ct).ConfigureAwait(false);
            var refused = await oldClient.WaitForAsync(f => f.RequestId == requestId, "v1 收到 426", ct)
                .ConfigureAwait(false);
            Check("[109] since=2 的消息对 v1 客户端回 426",
                refused.IsError && ErrorPayload.Decode(refused.Payload.Span).Code == ErrorCodes.UpgradeRequired);
        }

        // 声明当前版本的新客户端：同一条消息照常执行
        using (var newClient = new FrameClient(port))
        {
            var login = await DeclareAsync(newClient, MsgIds.ContractVersion, ct).ConfigureAwait(false);
            CheckEq("[109] 当前版本客户端登录成功", (int)login.PlayerId, 1);

            int requestId = 7002;
            await newClient.SendAsync(
                MakeProto(MsgIds.AddCoinsReq, requestId, new AddCoinsReq { Delta = 1 }), ct).ConfigureAwait(false);
            var ok = await newClient.WaitForAsync(f => f.RequestId == requestId, "v2 收到金币", ct).ConfigureAwait(false);
            CheckEq("[109] 同一条消息对新客户端照常执行",
                AddCoinsRes.Parser.ParseFrom(ok.Payload.Span).Coins, 7);
        }

        // 比服务端更新的客户端：登录这一步就被挡（哨兵 PlayerId = -1）
        using (var future = new FrameClient(port))
        {
            var login = await DeclareAsync(future, MsgIds.ContractVersion + 1, ct).ConfigureAwait(false);
            CheckEq("[109] 比本端更新的客户端被拒", (int)login.PlayerId, -1);
        }

        // 完全不声明（老包根本不知道有这字段）：不闸，向后兼容的底线
        using (var silent = new FrameClient(port))
        {
            var login = await DeclareAsync(silent, 0, ct).ConfigureAwait(false);
            CheckEq("[109] 未声明的连接按基线放行", (int)login.PlayerId, 1);

            int requestId = 7003;
            await silent.SendAsync(
                MakeProto(MsgIds.AddCoinsReq, requestId, new AddCoinsReq { Delta = 1 }), ct).ConfigureAwait(false);
            var ok = await silent.WaitForAsync(f => f.RequestId == requestId, "未声明也能收", ct).ConfigureAwait(false);
            CheckEq("[109] 未声明的连接不受逐消息闸门影响",
                AddCoinsRes.Parser.ParseFrom(ok.Payload.Span).Coins, 7);
        }

        // 同一条连接改口：必须拒（否则前后两条消息按不同契约解释）
        using (var flip = new FrameClient(port))
        {
            var login = await DeclareAsync(flip, 1, ct).ConfigureAwait(false);
            CheckEq("[109] 第一次声明成功", (int)login.PlayerId, 1);

            int requestId = 7004;
            await flip.SendAsync(
                MakeProto(MsgIds.C2G_LoginRequest, requestId,
                    new C2G_LoginRequest { Account = "flip", ProtocolVersion = 2 }), ct).ConfigureAwait(false);
            var again = await flip.WaitForAsync(f => f.RequestId == requestId, "改口被拒", ct).ConfigureAwait(false);
            CheckEq("[109] 同一条连接改口被拒（哨兵 -2）",
                (int)G2C_LoginResponse.Parser.ParseFrom(again.Payload.Span).PlayerId, -2);
        }

        // ── ③ 推送：老连接收不到新推送 ──
        // 组里放一条 v1 连接与一条当前版本连接，用 minProtocol=2 推一次：
        // 老连接不该收到任何帧（收到就是「按旧形状解析新字段」，比丢一条推送糟得多）。
        using (var oldClient = new FrameClient(port))
        using (var newClient = new FrameClient(port))
        {
            await DeclareAsync(oldClient, 1, ct).ConfigureAwait(false);
            await DeclareAsync(newClient, MsgIds.ContractVersion, ct).ConfigureAwait(false);

            var groups = new PushGroups();
            var channel = new PushChannel(PushChannel.GuildNamespace, "139");
            foreach (var session in VersionProbeHandler.Sessions)
                groups.Join(channel, session);

            var broadcaster = new PushBroadcaster(groups, host.Serializers, 64 * 1024);
            // 用 BroadcastNotify 而不是 G2C_LoginPush：后者的形状由业务决定（ErrorCode），
            // 这里要断言的是「帧有没有送到」，挑一条字段最简单的推送即可。
            var result = broadcaster.Broadcast(channel, MsgIds.BroadcastNotify,
                new BroadcastNotify { Text = "v2-only" }, minProtocol: 2);

            Check("[109] 老连接被挡在推送之外（按版本丢，不是按队列丢）",
                result.Members == groups.Count(channel) && result.Accepted < result.Members,
                $"(总 {result.Members}，发出 {result.Accepted}，丢弃 {result.Dropped})");

            await Task.Delay(150, ct).ConfigureAwait(false);
            var newFrame = await newClient.WaitForAsync(f => f.MsgId == MsgIds.BroadcastNotify, "v2 收到推送", ct)
                .ConfigureAwait(false);
            CheckEq("[109] 当前版本连接收到了推送",
                BroadcastNotify.Parser.ParseFrom(newFrame.Payload.Span).Text, "v2-only");
        }
    }

    /// <summary>发一条登录声明版本，返回业务回包（哨兵：1 = 已声明，-1 = 区间外被拒，-2 = 改口被拒）。</summary>
    private static async Task<G2C_LoginResponse> DeclareAsync(FrameClient client, int version, CancellationToken ct)
    {
        int requestId = 6900 + version;
        await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, requestId,
            new C2G_LoginRequest { Account = "probe", ProtocolVersion = version }), ct).ConfigureAwait(false);
        var frame = await client.WaitForAsync(f => f.RequestId == requestId, "登录回包", ct).ConfigureAwait(false);
        return G2C_LoginResponse.Parser.ParseFrom(frame.Payload.Span);
    }

    /// <summary>把「声明版本」做成业务处理器：框架只提供 Session.SetProtocolVersion，调不调由业务决定。</summary>
    private sealed class VersionProbeHandler : MessageHandlerBase<C2G_LoginRequest, G2C_LoginResponse>
    {
        public static readonly List<Session> Sessions = [];

        public override ValueTask<G2C_LoginResponse> HandleAsync(
            Session session, C2G_LoginRequest request, CancellationToken ct)
        {
            lock (Sessions) Sessions.Add(session);

            // 0 = 老包根本不知道有这字段：业务不声明，框架也就没有版本可判（向后兼容的底线）。
            // 这里绝不能替它猜一个最小版本——猜了就是把「未声明」变成「声明成能用的最低版本」。
            if (request.ProtocolVersion == 0)
                return ValueTask.FromResult(new G2C_LoginResponse { PlayerId = 1 });

            try
            {
                session.SetProtocolVersion(request.ProtocolVersion);
                return ValueTask.FromResult(new G2C_LoginResponse { PlayerId = 1 });
            }
            catch (ProtocolVersionRejectedException)
            {
                return ValueTask.FromResult(new G2C_LoginResponse { PlayerId = -1 });
            }
            catch (InvalidOperationException)
            {
                return ValueTask.FromResult(new G2C_LoginResponse { PlayerId = -2 });
            }
        }
    }

    private sealed class CoinsProbeHandler : MessageHandlerBase<AddCoinsReq, AddCoinsRes>
    {
        public override ValueTask<AddCoinsRes> HandleAsync(Session session, AddCoinsReq request, CancellationToken ct)
            => ValueTask.FromResult(new AddCoinsRes { Coins = 7 });
    }
}
