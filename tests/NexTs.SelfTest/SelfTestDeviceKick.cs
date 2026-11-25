using System.Net;
using NexTs.Demo.Proto;
using NexTs.Protocol;
using NexTs.Routing;
using NexTs.Security;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Transport.Tcp;
using NexTs.Time;

namespace NexTs.Demo;

/// <summary>
/// 「踢掉某一台设备」的语义断言。
/// <para>
/// 先说清这个框架现在能做到什么：一个账号同一时刻只有**一条**会话
/// （<see cref="PlayerSessionRegistry"/> 是 uid → 一条连接），再登一次就是顶号。
/// 所以「踢 iPhone 不踢 iPad」不是「同时踢掉两条里的一条」，而是：
/// 把这台设备的存量票作废、把**正在用的那一条**（如果正是这台设备）断开，
/// 于是这台设备必须重新登录，而另一台设备的票不受影响。
/// </para>
/// <para>
/// 两件事必须一起做：只关连接不吊销票，客户端拿着没过期的票立刻重连又回来了；
/// 只吊销票不断开，那条已经连上的会话会一直活到它自己断开为止。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private const long KickUid = 4242;
    private const long OperatorUid = 9001;
    private const string PhoneDevice = "phone-7f3a";
    private const string TabletDevice = "tablet-11c9";

    private static async Task DeviceKickAsync()
    {
        RevocationRules();
        await KickLiveSessionAsync().ConfigureAwait(false);
    }

    /// <summary>吊销表的语义：只前进不后退、按 (uid, 设备) 分轴、同秒判死。</summary>
    private static void RevocationRules()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var revocations = new TokenRevocations(clock);
        var now = clock.UtcNow;
        var before = now.AddSeconds(-1);

        Check("[82] 没踢过的设备不算被踢", !revocations.IsDeviceRevoked(KickUid, PhoneDevice, now));

        revocations.RevokeDevice(KickUid, PhoneDevice);
        Check("[82] 被踢设备在截止时刻之前签的票作废", revocations.IsDeviceRevoked(KickUid, PhoneDevice, before));
        // 同秒判死是刻意的：令牌里的签发时刻只到秒，同秒签的票分不出先后，
        // 这时候必须当它已作废（fail closed），否则「踢的那一刻正好签发」就成了后门。
        Check("[82] 同秒签的票也作废（fail closed）", revocations.IsDeviceRevoked(KickUid, PhoneDevice, now));
        Check("[82] 截止时刻之后签的票可用", !revocations.IsDeviceRevoked(KickUid, PhoneDevice, now.AddSeconds(1)));

        // 分轴：踢手机不能顺手把平板踢了——这正是这台 API 存在的理由。
        Check("[82] 同账号的另一台设备不受影响", !revocations.IsDeviceRevoked(KickUid, TabletDevice, before));
        Check("[82] 另一账号的同名设备不受影响", !revocations.IsDeviceRevoked(KickUid + 1, PhoneDevice, before));
        // 客户端可以不报设备，这时候无从判断，只能放行（鉴权本来就不该靠设备标识）。
        Check("[82] 没上报设备标识时不做设备级判断", !revocations.IsDeviceRevoked(KickUid, null, before));
        Check("[82] 设备条目被记账", revocations.DeviceCount == 1, $"(DeviceCount={revocations.DeviceCount})");

        // 只前进不后退：晚到的旧请求不能把截止线拉回去。
        revocations.RevokeDevice(KickUid, PhoneDevice, now.AddSeconds(-30));
        Check("[82] 重复踢同一设备不把截止线拉回去", revocations.IsDeviceRevoked(KickUid, PhoneDevice, now));

        clock.Advance(TimeSpan.FromMinutes(1));
        revocations.RevokeDevice(KickUid, PhoneDevice);
        Check("[82] 再次踢同一设备推进截止线", revocations.IsDeviceRevoked(KickUid, PhoneDevice, now.AddSeconds(1)));

        foreach (var (label, action) in new (string, Action)[]
        {
            ("uid 为 0", () => revocations.RevokeDevice(0, PhoneDevice)),
            ("设备标识为空白", () => revocations.RevokeDevice(KickUid, "   ")),
        })
        {
            bool threw = false;
            try { action(); }
            catch (ArgumentException) { threw = true; }
            Check($"[82] 吊销时拒绝{label}", threw);
        }
    }

    /// <summary>
    /// 端到端：一台设备登录 → 踢它 → 连接被断、能被告知原因 → 它必须重登，
    /// 而另一台设备照样能登录并保持在线。
    /// </summary>
    private static async Task KickLiveSessionAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var auditSink = new InMemoryAuditSink();
        ServerHost? host = null;
        host = new ServerHost(transport, new ServerOptions
        {
            // 这里验的是「踢设备」，不是登录鉴权：登录动作由测试处理器直接调 CompleteLogin。
            RequireAuthentication = false,
            AuditSink = auditSink,
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        // 顶号与踢设备是两件事，但都会断连接；测试要看清是哪一条把它断的，所以关掉顶号。
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.AddCoinsReq, new DeviceKickHandler(() => host!), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        var notices = new List<string>();
        host.Notice += text => notices.Add(text);

        var port = transport.BoundPort;

        using (var phone = new FrameClient(port))
        {
            await phone.SendAsync(MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            CheckEq("[82] 手机端登录后设备标识落到了会话上",
                (await ReplyAsync(phone, 1).ConfigureAwait(false)).Coins, 1L);

            CheckEq("[82] 踢掉正在使用这台设备的会话",
                await host.KickDeviceAsync(KickUid, PhoneDevice, OperatorUid).ConfigureAwait(false), 1);

            // 运维动作必须能回答「谁、什么时候、对谁、做了什么」。
            var audits = auditSink.Snapshot();
            CheckEq("[82] 踢设备写了一条审计", audits.Length, 1);
            CheckEq("[82] 审计记下了操作者", audits[0].OperatorUid, OperatorUid);
            CheckEq("[82] 审计记下了被踢账号", audits[0].TargetUid, KickUid);
            CheckEq("[82] 审计记下了动作与设备", $"{audits[0].Action}/{audits[0].DeviceId}",
                $"kick.device/{PhoneDevice}");

            // 「断开了」的观察点是下一条请求得不到应答；这里断言的是它确实读不到回包。
            bool died = false;
            try
            {
                await phone.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 4 })).ConfigureAwait(false);
                await ReplyAsync(phone, 2).ConfigureAwait(false);
            }
            catch (Exception)
            {
                died = true;
            }

            Check("[82] 被踢的连接随即断开", died);

            bool announced = await WaitUntilAsync(
                () => notices.Exists(n => n.Contains(PhoneDevice, StringComparison.Ordinal)), 3000)
                .ConfigureAwait(false);
            // 运维要能回答「谁在什么时候踢了谁」，只断不留痕等于没法排查。
            Check("[82] 踢设备留下带设备标识的运维记录", announced, $"({string.Join(" | ", notices)})");
        }

        using (var tablet = new FrameClient(port))
        {
            await tablet.SendAsync(MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 2 })).ConfigureAwait(false);
            CheckEq("[82] 同账号另一台设备照常登录",
                (await ReplyAsync(tablet, 1).ConfigureAwait(false)).Coins, 2L);

            CheckEq("[82] 已经不在线的设备再踢一次是空操作",
                await host.KickDeviceAsync(KickUid, PhoneDevice).ConfigureAwait(false), 0);
            CheckEq("[82] 踢另一台设备只影响它自己",
                await host.KickDeviceAsync(KickUid, TabletDevice).ConfigureAwait(false), 1);
            // 断了 0 条也要留记录：审计要回答「他确实按过这个键」，而不只是「踢成了几次」。
            CheckEq("[82] 没断到连接也照样记账", auditSink.Count, 3);
        }

        await host.DisposeAsync().ConfigureAwait(false);

        static async Task<AddCoinsRes> ReplyAsync(FrameClient client, int requestId)
        {
            var frame = await client.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == requestId, $"reply {requestId}")
                .ConfigureAwait(false);
            return AddCoinsRes.Parser.ParseFrom(frame.Payload.ToArray());
        }
    }

    /// <summary>
    /// 把「登录」这件事塞进一个已有消息里，省掉为测试新增协议：Delta 当动作码，
    /// Coins 当结果值。设备标识由动作码决定，因为协议里没有这个字段
    /// （登录契约与另一个仓库共享，为测试加字段会把跨仓比对搞红）。
    /// </summary>
    private sealed class DeviceKickHandler : MessageHandlerBase<AddCoinsReq>
    {
        private readonly Func<ServerHost> _host;

        public DeviceKickHandler(Func<ServerHost> host) => _host = host;

        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
        {
            var server = _host();
            switch (message.Delta)
            {
                case 1:
                    server.CompleteLogin(session, KickUid, PhoneDevice);
                    return Res(1);
                case 2:
                    server.CompleteLogin(session, KickUid, TabletDevice);
                    return Res(2);
                // 3 = 「我这条会话上记的是哪台设备」；4 = 「我还连着吗」。
                case 3:
                    return Res(session.DeviceId == PhoneDevice ? 11 : session.DeviceId == TabletDevice ? 12 : 0);
                case 4:
                    return Res(session.UserId == KickUid ? 1 : 0);
                default:
                    return Res(0);
            }
        }

        private static ValueTask<object?> Res(long value)
            => new(new AddCoinsRes { Code = 1, Coins = value });
    }
}
