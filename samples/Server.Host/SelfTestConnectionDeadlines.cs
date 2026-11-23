// 自测片段 —— 未认证连接与半包的截止时间（[42]）。
//
// 名额是连接建立时就占的，认证发生在之后：没有截止时间，一批「连上就不说话」的半开连接
// 就能把 MaxConnections 吃满，把真玩家挡在门外，而唯一信号是一条 Notice 文本。
// 半包同理：字节上限拦「半包很大」，拦不住「半包很小但永远不补齐」。

using System.Net;
using System.Net.Sockets;
using System.Text;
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
    private static async Task ConnectionDeadlinesAsync()
    {
        // ── ① 只连不发：超时后断开，名额归还给下一个真玩家 ──
        {
            var transport = new TcpServerTransport(IPAddress.Loopback, 0);
            var notices = new List<string>();
            var server = new ServerHost(transport, new ServerOptions
            {
                MaxConnections = 1,
                UnauthenticatedTimeout = TimeSpan.FromMilliseconds(400),
                PartialFrameTimeout = TimeSpan.FromMilliseconds(400),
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

                // 半开连接：连上，一个字节都不发
                using var idle = new TcpClient();
                await idle.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                bool closedByServer = false;
                try
                {
                    var read = idle.GetStream().ReadAsync(new byte[16]).AsTask();
                    closedByServer = await read.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false) == 0;
                }
                catch (IOException) { closedByServer = true; }
                catch (SocketException) { closedByServer = true; }
                // 4 秒还没被关：判据就是「没断」，不要让它以超时异常终止自测。
                catch (TimeoutException) { }
                Check("[42] 只连不发的连接被服务端断开", closedByServer, "(客户端仍可读 = 半开连接一直占着名额)");
                // 没断开就没有「名额归还」可谈；再往下走只会撞连接上限并抛异常，判据已经给出了。
                if (!closedByServer) return;
                // 信号与 FIN 是两条路径：给一拍再判，否则判的是「谁先被调度」。
                bool noticeHit = false;
                var noticeDeadline = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < noticeDeadline && !noticeHit)
                {
                    lock (notices) noticeHit = notices.Any(n => n.Contains("没有完成认证"));
                    if (!noticeHit) await Task.Delay(20).ConfigureAwait(false);
                }
                Check("[42] 未认证超时留下可观测信号", noticeHit, $"({string.Join(" | ", notices)})");

                // 名额必须真的还回来了：上限 1 的服务器上还能再登录一次
                using var real = new FrameClient(port);
                await real.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("slot-back"))).ConfigureAwait(false);
                var login = await real.WaitForAsync(
                    f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "slot-back login").ConfigureAwait(false);
                Check("[42] 超时断开后名额归还", G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId != 0);

                // 已认证的连接不受未认证截止时间影响：等过 3 个超时周期照样能做业务
                await Task.Delay(1500).ConfigureAwait(false);
                await real.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2,
                    new AddCoinsReq { Delta = 3, IdemKey = "alive-1" })).ConfigureAwait(false);
                var coins = await real.WaitForAsync(
                    f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 2, "alive after timeout")
                    .ConfigureAwait(false);
                Check("[42] 已认证连接不会被未认证截止时间误杀",
                    AddCoinsRes.Parser.ParseFrom(coins.Payload.ToArray()).Coins == 3);
            }
            finally { await server.DisposeAsync().ConfigureAwait(false); }
        }

        // ── ② 半包停住：只发一个帧头的前半截，之后不再发 ──
        {
            var transport = new TcpServerTransport(IPAddress.Loopback, 0);
            var notices = new List<string>();
            var server = new ServerHost(transport, new ServerOptions
            {
                UnauthenticatedTimeout = TimeSpan.Zero,        // 只让半包这一条闸开火
                PartialFrameTimeout = TimeSpan.FromMilliseconds(400),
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
                using var client = new FrameClient(transport.BoundPort);
                // 先正常登录，证明这条连接本身是好的——否则「被断开」可能只是登录失败
                await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("half-frame"))).ConfigureAwait(false);
                await client.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "half login")
                    .ConfigureAwait(false);

                // 只发一帧的前 6 个字节（帧头都没凑齐），然后停住
                var wire = FrameCodec.ToArray(new Frame(FrameFlags.RpcRequest, MsgIds.AddCoinsReq, 2,
                    new byte[64]));
                await client.SendAsync(wire.AsSpan(0, 6).ToArray()).ConfigureAwait(false);

                bool closedByServer = false;
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                {
                    try { await client.ReadAsync(cts.Token).ConfigureAwait(false); }
                    catch (EndOfStreamException) { closedByServer = true; }
                    catch (IOException) { closedByServer = true; }
                    catch (OperationCanceledException) { }
                }
                Check("[42] 半包停住超过截止时间后连接被断开", closedByServer, "(客户端仍可读 = 半包永久占着缓冲区)");
                bool noticeHit;
                lock (notices) noticeHit = notices.Any(n => n.Contains("半包停留超过"));
                Check("[42] 半包超时留下可观测信号", noticeHit, $"({string.Join(" | ", notices)})");
            }
            finally { await server.DisposeAsync().ConfigureAwait(false); }
        }

        // ── ③ 慢但一直在推进的发送方不能被误杀 ──
        {
            var transport = new TcpServerTransport(IPAddress.Loopback, 0);
            var notices = new List<string>();
            var server = new ServerHost(transport, new ServerOptions
            {
                UnauthenticatedTimeout = TimeSpan.Zero,
                PartialFrameTimeout = TimeSpan.FromMilliseconds(400),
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
                using var client = new FrameClient(transport.BoundPort);
                await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("slow-sender"))).ConfigureAwait(false);
                await client.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "slow login")
                    .ConfigureAwait(false);

                // 一帧切成 10 片、每片间隔 100ms：总耗时 1s，远大于 400ms 的半包超时，
                // 但每一片都让「最近一次收到字节」往前走，所以不该被判停住。
                var wire = MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 4, IdemKey = "slow-1" });
                int chunk = Math.Max(1, wire.Length / 10);
                for (int offset = 0; offset < wire.Length; offset += chunk)
                {
                    await client.SendAsync(wire.AsSpan(offset, Math.Min(chunk, wire.Length - offset)).ToArray())
                        .ConfigureAwait(false);
                    if (offset + chunk < wire.Length) await Task.Delay(100).ConfigureAwait(false);
                }
                var reply = await client.WaitForAsync(
                    f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 2, "slow sender reply")
                    .ConfigureAwait(false);
                CheckEq("[42] 每片都推进的慢发送方不被判为半包",
                    AddCoinsRes.Parser.ParseFrom(reply.Payload.ToArray()).Coins, 4L);
                bool falsePositive;
                lock (notices) falsePositive = notices.Any(n => n.Contains("半包停留超过"));
                Check("[42] 慢发送方没有触发半包告警", !falsePositive, $"({string.Join(" | ", notices)})");
            }
            finally { await server.DisposeAsync().ConfigureAwait(false); }
        }
    }

    /// <summary>
    /// [56] 重连风暴：一批客户端在同一瞬间发起登录，全部要能登进来。
    /// 未认证名额按百分比算、下限为 1 时，这台服务的名额就是 1：第二条连接的登录直接被拒。
    /// 而断网恢复、停服重启之后，几十个真客户端就是这么同时回来的——
    /// 拒绝看起来和「入口坏了」一模一样，客户端只会反复重试、越堵越死。
    /// </summary>
    private static async Task LoginStormAsync()
    {
        const int clients = 8;
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var notices = new List<string>();
        var server = new ServerHost(transport, new ServerOptions
        {
            // 总数足够：要看的是「未认证」那一档，不是 MaxConnections 本身
            MaxConnections = clients + 8,
            UnauthenticatedTimeout = TimeSpan.FromSeconds(30),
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
            var connections = new List<FrameClient>();
            try
            {
                // 先全部连上（此刻全部是未认证），再同时登录：这才是风暴的形状。
                // 一条一条连、一条一条登是测不出来的——那时前一条已经认证完了。
                for (int i = 0; i < clients; i++) connections.Add(new FrameClient(port));

                var logins = new Task<bool>[connections.Count];
                for (int i = 0; i < connections.Count; i++)
                {
                    var conn = connections[i];
                    int n = i;
                    logins[i] = Task.Run(async () =>
                    {
                        try
                        {
                            await conn.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred($"storm-{n}"))).ConfigureAwait(false);
                            var res = await conn.WaitForAsync(
                                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "G2C_LoginResponse").ConfigureAwait(false);
                            return G2C_LoginResponse.Parser.ParseFrom(res.Payload.ToArray()).PlayerId != 0;
                        }
                        catch (Exception) { return false; }
                    });
                }
                var ok = await Task.WhenAll(logins).ConfigureAwait(false);
                Check($"[56] {clients} 条连接同时登录全部成功", ok.All(x => x),
                    $"({ok.Count(x => x)}/{clients})");
                bool rejected;
                lock (notices) rejected = notices.Any(n => n.Contains("未认证连接已达"));
                Check("[56] 没有连接因未认证名额被拒", !rejected, $"({string.Join(" | ", notices)})");
            }
            finally
            {
                foreach (var conn in connections) conn.Dispose();
            }
        }
        finally { await server.DisposeAsync().ConfigureAwait(false); }
    }
}
