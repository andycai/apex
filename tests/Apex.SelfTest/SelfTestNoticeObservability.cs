// 自测片段 —— 没有订阅方的 Notice（[43]）。
//
// 断连、限流、慢消费者这些「预期内的拒绝」全靠 Notice 这一条通道告诉运维。过去没订阅方时
// 它是 `Notice?.Invoke(...)` 的空引用短路：什么都不发生、也没有计数，于是「订阅忘了接上」
// 与「一切正常」在监控上是同一幅图。这里锁两件事：投递条数（不管有没有人听）和
// 「无人接收」的独立计数 + stderr 兜底日志。
using System.Net;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Server;
using Apex.Time;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>
    /// 故意不订阅 Notice，然后制造一条真实的告警（半包停住 → 扫描器断开）。
    /// </summary>
    private static async Task UnsubscribedNoticeIsNotSilentAsync()
    {
        var clock = new ManualClock();
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var server = new ServerHost(transport, new ServerOptions
        {
            MaxConnections = 1,
            UnauthenticatedTimeout = TimeSpan.Zero, // 这一段只走半包那条告警
            PartialFrameTimeout = TimeSpan.FromMilliseconds(400),
            IdleTimeout = TimeSpan.Zero,
            ConnectionSweepInterval = TimeSpan.FromSeconds(10),
            Clock = clock,
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, actorClock) => new PlayerActor(
                id, new InMemoryStateRepository<PlayerState>(), actorClock),
        });
        server.Error += _ => { };
        if (server.Actors is not null) server.Actors.ActorError += (_, _) => { };
        // 这里刻意不订阅 server.Notice —— 这就是被测场景。
        server.Serializers.RegisterAll();
        server.RegisterGenerated();

        var stderr = new StringWriter();
        var originalError = Console.Error;
        Console.SetError(stderr);
        try
        {
            await server.StartAsync().ConfigureAwait(false);
            try
            {
                using var half = new FrameClient(transport.BoundPort);
                var wire = MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 });
                await half.SendAsync(wire.AsSpan(0, 6).ToArray()).ConfigureAwait(false);
                bool seated = await WaitUntilAsync(() => server.Snapshot().Connections == 1)
                    .ConfigureAwait(false);
                Check("[43] 告警场景先真的连上了（否则下面数的是空气）", seated,
                    $"({server.Snapshot()})");
                await CloseAfterAdvancingAsync(server, clock, TimeSpan.FromMilliseconds(200))
                    .ConfigureAwait(false);
            }
            finally
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            Console.SetError(originalError);
        }

        Check("[43] 没有订阅方时 Notice 也算一次投递（不再静默丢）", server.NoticesRaised > 0,
            $"(raised={server.NoticesRaised}, unsubscribed={server.NoticesUnsubscribed})");
        Check("[43] 「没有订阅方」有独立计数，不混进正常投递", server.NoticesUnsubscribed > 0,
            $"(unsubscribed={server.NoticesUnsubscribed}, raised={server.NoticesRaised})");
        Check("[43] 没有订阅方时告警落进 stderr（兜底日志）",
            stderr.ToString().Contains("[notice]", StringComparison.Ordinal),
            $"({Trim(stderr.ToString())})");
    }

    private static string Trim(string text)
    {
        var flat = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return flat.Length <= 200 ? flat : flat[..200] + "…";
    }
}
