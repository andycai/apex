// 自测片段 —— 停机的摘流阶段（[65]）。
//
// 灰度发布靠的是「先摘流、再停传输、最后排空」这个顺序，而这里能出错的地方恰好都看不见：
// 摘流只置一个标志，如果探针不跟着回 503，负载均衡就还在往一个即将退出的进程送新连接；
// 反过来，如果摘流顺手把已有会话砍了，正在玩的人就被踢下线——那已经不是停机，是事故。
// 所以这里断言三件事：标志必须让探针的状态码变、新连接必须被拒、已有会话必须还能收发。

using System.Net;
using Apex.Actors;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Hosting;
using Apex.Persistence;
using Apex.Server;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task DrainAsync()
    {
        // ① 探针的状态码：这是负载均衡唯一会看的东西，只加字段不算通知。
        var zero = ServerCounters.Empty;
        string drainingJson = HealthProbe.Json(zero, 1234, draining: true);
        string servingJson = HealthProbe.Json(zero, 1234, draining: false);
        Check("[65] 摘流时 /healthz 回 503 且 ok=false",
            HealthProbe.StatusFor(draining: true) == 503
            && drainingJson.Contains("\"ok\":false", StringComparison.Ordinal)
            && drainingJson.Contains("\"draining\":true", StringComparison.Ordinal),
            $"({drainingJson})");
        Check("[65] 摘流时 /metrics 与 /debug/* 仍回 200（排障入口不跟着失明）",
            HealthProbe.ResponseStatus(found: true, healthPath: false, unready: true) == 200
            && HealthProbe.ResponseStatus(found: true, healthPath: false, unready: false) == 200,
            "摘流期间抓不到指标，等于发版时监控和排障一起黑");
        Check("[65] 未摘流时 /healthz 仍是 200",
            HealthProbe.StatusFor(draining: false) == 200
            && servingJson.Contains("\"ok\":true", StringComparison.Ordinal)
            && servingJson.Contains("\"draining\":false", StringComparison.Ordinal),
            $"({servingJson})");

        // ② 摘流不动在途业务，但确实不再收新连接：标志置上之后，已连上的会话照常收发，
        //    新连接当场关——这是「先摘流、再等负载均衡、最后停传输」能成立的前提。
        var dTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        var dRepo = new InMemoryStateRepository<PlayerState>();
        await using (var dServer = new ServerHost(dTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(5),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, clock) => new PlayerActor(id, dRepo, clock, TimeSpan.FromMilliseconds(100)),
        }))
        {
            dServer.Serializers.RegisterAll();
            dServer.RegisterGenerated();
            await dServer.StartAsync().ConfigureAwait(false);

            using var first = new FrameClient(dTransport.BoundPort);
            await first.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 930, Cred("drained"))).ConfigureAwait(false);
            await first.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 930, "G2C_LoginResponse")
                .ConfigureAwait(false);

            dServer.BeginDraining();
            Check("[65] 摘流后 IsDraining 立刻为真", dServer.IsDraining);

            // 已连上的会话必须还能用：排空期间业务没停，只是不再接新人
            await first.SendAsync(MakeProto(MsgIds.AddCoinsReq, 931, new AddCoinsReq { Delta = 3 }))
                .ConfigureAwait(false);
            var duringDrain = await first.WaitForAsync(f => f.RequestId == 931, "AddCoinsRes")
                .ConfigureAwait(false);
            CheckEq("[65] 摘流期间已连上的会话照常收发", duringDrain.MsgId, MsgIds.AddCoinsRes);
            Check("[65] 摘流不把已有连接从在线表里抹掉", dServer.Snapshot().Connections == 1,
                $"({dServer.Snapshot()})");

            // 新连接：服务端在 OnConnected 就当场关，所以判据是「拿不到应答」而不是「连不上」——
            // TCP 层建连会成功，关发生在应用层。
            Check("[65] 摘流期间新连接被拒（拿不到登录应答）",
                !await TryLoginAsync(dTransport.BoundPort, 932, "late").ConfigureAwait(false));

            dServer.BeginDraining(); // 幂等：重复摘流不该抛，也不该改变状态
            Check("[65] 重复摘流无副作用", dServer.IsDraining && dServer.Snapshot().Connections == 1);

            await dServer.StopAsync().ConfigureAwait(false);
        }

        // ③ 摘流不能改变排空语义：在途写入在摘流之后照样必须落库。
        var drainRepo = new InMemoryStateRepository<PlayerState>();
        var drainTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        var drainServer = new ServerHost(drainTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(5),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, clock) => new PlayerActor(id, drainRepo, clock, TimeSpan.FromMilliseconds(100)),
        });
        drainServer.Serializers.RegisterAll();
        drainServer.RegisterGenerated();
        var slow = new SlowMiddleware(MsgIds.AddCoinsReq, TimeSpan.FromMilliseconds(300));
        drainServer.Middlewares.Add(slow);
        await drainServer.StartAsync().ConfigureAwait(false);

        long drainUid = DemoUids.Of("drain2");
        using (var client = new FrameClient(drainTransport.BoundPort))
        {
            await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 932, Cred("drain2"))).ConfigureAwait(false);
            await client.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 932, "G2C_LoginResponse")
                .ConfigureAwait(false);
            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 933, new AddCoinsReq { Delta = 7 }))
                .ConfigureAwait(false);
            await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            drainServer.BeginDraining();
            await drainServer.StopAsync().ConfigureAwait(false);
        }
        var persisted = await drainRepo.LoadAsync(StateKey.Of(ActorId.Player(drainUid)), CancellationToken.None)
            .ConfigureAwait(false);
        CheckEq("[65] 先摘流再停服，在途写入仍然落库", persisted?.State.Coins, 7L);
        await drainServer.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>新连接能不能完成一次登录：服务端摘流时在应用层关连接，TCP 建连本身仍会成功。</summary>
    private static async Task<bool> TryLoginAsync(int port, int reqId, string account)
    {
        try
        {
            using var probe = new FrameClient(port);
            await probe.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, reqId, Cred(account))).ConfigureAwait(false);
            await probe.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == reqId, "G2C_LoginResponse")
                .WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            // 超时、被对端关闭、写入失败都算「没被受理」——这三者在摘流场景里是同一件事。
            return false;
        }
    }
}
