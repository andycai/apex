// 自测片段 —— 已认证连接的空闲超时与未认证独立名额（[51][52]）。
//
// ① 空闲超时：拔网线、进程被杀这类断法不发 FIN。没有它，一条已认证的连接会一直
//    占着名额与内存，直到进程重启——而唯一信号是「在线人数只涨不跌」。
// ② 未认证名额：只连不登录的连接不该吃掉 MaxConnections 的全额。没有它，
//    「不认证 15s 就断」只是把攻击窗口压到 15s，攻击者靠并发照样能把表占满。

using System.Net;
using System.Net.Sockets;
using NexTs.Actors;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Persistence;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

internal static partial class Program
{
    private static async Task IdleAndBudgetAsync()
    {
        // ── ① 已认证连接空闲超过 IdleTimeout 被断开；一直在发的不被误杀 ──
        {
            var transport = new TcpServerTransport(IPAddress.Loopback, 0);
            var notices = new List<string>();
            var server = new ServerHost(transport, new ServerOptions
            {
                IdleTimeout = TimeSpan.FromMilliseconds(500),
                UnauthenticatedTimeout = TimeSpan.Zero,   // 只让空闲这一条闸开火
                PartialFrameTimeout = TimeSpan.Zero,
                ConnectionSweepInterval = TimeSpan.FromMilliseconds(50),
                AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
                ActorFactory = (id, clock) => new PlayerActor(
                    id, new InMemoryStateRepository<PlayerState>(), clock),
            });
            server.Error += _ => { };
            if (server.Actors is not null) server.Actors.ActorError += (_, _) => { };
            server.Notice += text => { lock (notices) notices.Add(text); };
            server.Serializers.RegisterAll();
            server.Router.RegisterGenerated();
            await server.StartAsync().ConfigureAwait(false);
            try
            {
                int port = transport.BoundPort;

                // 一条登录后就不说话的连接：应当被空闲超时清掉
                using (var silent = new FrameClient(port))
                {
                    await silent.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("idle-silent"))).ConfigureAwait(false);
                    var login = await silent.WaitForAsync(
                        f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "idle login").ConfigureAwait(false);
                    Check("[51] 登录成功（不受空闲超时影响）",
                        G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId != 0);

                    bool closedByServer = false;
                    using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                    {
                        try { await silent.ReadAsync(cts.Token).ConfigureAwait(false); }
                        catch (EndOfStreamException) { closedByServer = true; }
                        catch (IOException) { closedByServer = true; }
                        catch (OperationCanceledException) { }
                    }
                    Check("[51] 空闲超过 IdleTimeout 的已认证连接被断开", closedByServer,
                        "(客户端仍可读 = 死连接一直占着名额)");
                    bool noticeHit;
                    lock (notices) noticeHit = notices.Any(n => n.Contains("空闲超过"));
                    Check("[51] 空闲超时留下可观测信号", noticeHit, $"({string.Join(" | ", notices)})");
                }

                // 一条一直在发心跳的连接：同一段时间内不该被误杀
                using var alive = new FrameClient(port);
                await alive.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("idle-alive"))).ConfigureAwait(false);
                await alive.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "alive login")
                    .ConfigureAwait(false);
                var heartbeat = FrameCodec.ToArray(new Frame(FrameFlags.Heartbeat, 0, 0, ReadOnlyMemory<byte>.Empty));
                for (int i = 0; i < 8; i++)
                {
                    await alive.SendAsync(heartbeat).ConfigureAwait(false);
                    await Task.Delay(150).ConfigureAwait(false);
                }
                // 1.2s 内发了 8 次心跳（空闲超时 0.5s）：连接必须还活着，能继续做业务
                await alive.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2,
                    new AddCoinsReq { Delta = 5, IdemKey = "idle-alive-1" })).ConfigureAwait(false);
                var coins = await alive.WaitForAsync(
                    f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 2, "alive after idle").ConfigureAwait(false);
                CheckEq("[51] 一直在发心跳的连接不被空闲超时误杀",
                    AddCoinsRes.Parser.ParseFrom(coins.Payload.ToArray()).Coins, 5L);
            }
            finally { await server.DisposeAsync().ConfigureAwait(false); }
        }

        // ── ② 未认证名额：只连不登录的连接吃不到全额的 MaxConnections ──
        {
            var transport = new TcpServerTransport(IPAddress.Loopback, 0);
            var notices = new List<string>();
            var server = new ServerHost(transport, new ServerOptions
            {
                MaxConnections = 20,
                MaxUnauthenticatedConnections = 2,
                IdleTimeout = TimeSpan.Zero,
                UnauthenticatedTimeout = TimeSpan.Zero,   // 只让「名额」这一条闸开火
                PartialFrameTimeout = TimeSpan.Zero,
                ConnectionSweepInterval = TimeSpan.FromMilliseconds(50),
                AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
                ActorFactory = (id, clock) => new PlayerActor(
                    id, new InMemoryStateRepository<PlayerState>(), clock),
            });
            server.Error += _ => { };
            if (server.Actors is not null) server.Actors.ActorError += (_, _) => { };
            server.Notice += text => { lock (notices) notices.Add(text); };
            server.Serializers.RegisterAll();
            server.Router.RegisterGenerated();
            await server.StartAsync().ConfigureAwait(false);
            try
            {
                int port = transport.BoundPort;

                // 两条未认证连接占满名额（第一条用 FrameClient，一会儿要拿它登录）
                using var first = new FrameClient(port);
                using var second = new TcpClient();
                await second.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                await Task.Delay(200).ConfigureAwait(false);

                // 第三条只连不登录：必须被当场关掉
                using (var third = new TcpClient())
                {
                    await third.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                    Check("[52] 未认证名额满时新连接被关掉", await ClosedByServerAsync(third).ConfigureAwait(false),
                        "(仍可读 = 未认证连接能吃到全部 MaxConnections)");
                }
                bool noticeHit;
                lock (notices) noticeHit = notices.Any(n => n.Contains("未认证连接已达"));
                Check("[52] 拒绝未认证连接留下可观测信号", noticeHit, $"({string.Join(" | ", notices)})");

                // 第一条完成登录：名额从「未认证」换回普通，新的连接应该能进来
                await first.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("budget-login"))).ConfigureAwait(false);
                await first.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "budget login")
                    .ConfigureAwait(false);
                await Task.Delay(200).ConfigureAwait(false);
                using (var fourth = new TcpClient())
                {
                    await fourth.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                    Check("[52] 认证成功后未认证名额被释放", await StaysOpenAsync(fourth).ConfigureAwait(false),
                        "(被关掉 = 认证没有把名额换回普通)");
                }
            }
            finally { await server.DisposeAsync().ConfigureAwait(false); }
        }
    }

    /// <summary>连接还在吗？读到 EOF 说明服务端已经关了它；读超时说明它一直开着。</summary>
    private static async Task<bool> StaysOpenAsync(TcpClient client)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            int read = await client.GetStream().ReadAsync(new byte[1], cts.Token).ConfigureAwait(false);
            return read != 0;
        }
        catch (OperationCanceledException) { return true; }
        catch (IOException) { return false; }
        catch (SocketException) { return false; }
    }

    /// <summary>服务端把它关了吗？读到 EOF（或连接被重置）就是关了。</summary>
    private static async Task<bool> ClosedByServerAsync(TcpClient client)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            int read = await client.GetStream().ReadAsync(new byte[1], cts.Token).ConfigureAwait(false);
            return read == 0;
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return true; }
        catch (SocketException) { return true; }
    }
}
