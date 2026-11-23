// 自测片段 —— TLS 通道（[45]）。
//
// 之前这条通道是明文的：登录票、会话票、聊天内容在公网上一抓就是明文（KCP 更是无从加密）。
// 这里只做 TCP 传输的 TLS，因为 TCP 上 TLS 就是标准库的事；UDP/KCP 不能套 TLS，
// 那条通道的加密仍缺，见 .mozi/handoff/production-gaps.md。
//
// 判据全部是「端到端能跑」与「明文过不去」，不是「属性被赋上了」。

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
    private static async Task TlsTransportAsync()
    {
        using var certificate = FrameClient.CreateSelfSigned("nexts-selftest");
        using var otherCertificate = FrameClient.CreateSelfSigned("not-ours");

        (TcpServerTransport transport, ServerHost server) StartTlsServer(
            int maxConnections, TimeSpan handshakeTimeout, List<string> handshakes)
        {
            var tls = new TlsServerOptions
            {
                Certificate = certificate,
                HandshakeTimeout = handshakeTimeout,
            };
            var t = new TcpServerTransport(IPAddress.Loopback, 0, tls);
            t.HandshakeError += ex =>
            {
                lock (handshakes) handshakes.Add($"{ex.GetType().Name}: {ex.Message}");
            };
            var host = new ServerHost(t, new ServerOptions
            {
                MaxConnections = maxConnections,
                UnauthenticatedTimeout = TimeSpan.FromSeconds(10),
                AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
                MessagePermissions = new Dictionary<int, string> { [MsgIds.BroadcastNotify] = AdminPermission },
                ActorFactory = (id, clock) => new PlayerActor(
                    id, new InMemoryStateRepository<PlayerState>(), clock),
            });
            host.Error += _ => { };
            if (host.Actors is not null) host.Actors.ActorError += (_, _) => { };
            host.Serializers.RegisterAll();
            host.Router.RegisterGenerated();
            return (t, host);
        }

        // ── ① 端到端：登录与加币都在 TLS 里跑通 ──
        {
            var handshakes = new List<string>();
            var (transport, server) = StartTlsServer(16, TimeSpan.FromSeconds(5), handshakes);
            await server.StartAsync().ConfigureAwait(false);
            try
            {
                int port = transport.BoundPort;
                FrameClient client;
                try
                {
                    client = new FrameClient(port, certificate);
                }
                catch (Exception ex)
                {
                    // 握手失败是「通道没加密」的直接证据，不能让它以未处理异常终止自测。
                    Check("[45] TLS 上能登录", false, $"({ex.GetType().Name}: {ex.Message})");
                    return;
                }
                using var _ = client;
                string account = $"tls-{Guid.NewGuid():N}";
                await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred(account))).ConfigureAwait(false);
                var login = await client.WaitForAsync(
                    f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "tls login").ConfigureAwait(false);
                var res = G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray());
                Check("[45] TLS 上能登录", res.PlayerId != 0, $"(error={res.Error})");

                await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq
                {
                    Delta = 7,
                    IdemKey = $"tls-{account}",
                })).ConfigureAwait(false);
                var coins = await client.WaitForAsync(
                    f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 2, "tls addcoins").ConfigureAwait(false);
                CheckEq("[45] 加密连接上的业务往返正常",
                    AddCoinsRes.Parser.ParseFrom(coins.Payload.ToArray()).Coins, 7L);
                Check("[45] 握手没有报错", handshakes.Count == 0, $"({string.Join(" | ", handshakes)})");
            }
            finally
            {
                await server.StopAsync().ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
            }
        }

        // ── ② 明文客户端过不去：连上之后一个字节的业务帧都读不到 ──
        {
            var handshakes = new List<string>();
            var (transport, server) = StartTlsServer(16, TimeSpan.FromSeconds(2), handshakes);
            await server.StartAsync().ConfigureAwait(false);
            try
            {
                int port = transport.BoundPort;
                using var plain = new TcpClient();
                await plain.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                await plain.GetStream().WriteAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("plain-on-tls")))
                    .ConfigureAwait(false);

                bool shutOut = false;
                try
                {
                    int n = await plain.GetStream().ReadAsync(new byte[64])
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                    shutOut = n == 0;
                }
                catch (IOException) { shutOut = true; }
                catch (SocketException) { shutOut = true; }
                catch (TimeoutException) { }
                Check("[45] 明文客户端连 TLS 端口拿不到任何东西", shutOut, "(读到字节 = 明文隧道存在)");
                if (!shutOut) return;

                bool logged = false;
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < deadline && !logged)
                {
                    lock (handshakes) logged = handshakes.Count > 0;
                    if (!logged) await Task.Delay(20).ConfigureAwait(false);
                }
                Check("[45] 握手失败留下可观测信号", logged, $"({string.Join(" | ", handshakes)})");
            }
            finally
            {
                await server.StopAsync().ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
            }
        }

        // ── ③ 客户端真的在验证书：换一张证书就握不上手 ──
        {
            var handshakes = new List<string>();
            var (transport, server) = StartTlsServer(16, TimeSpan.FromSeconds(2), handshakes);
            await server.StartAsync().ConfigureAwait(false);
            try
            {
                bool rejected = false;
                try
                {
                    using var wrong = new FrameClient(transport.BoundPort, otherCertificate);
                }
                catch (System.Security.Authentication.AuthenticationException) { rejected = true; }
                catch (IOException) { rejected = true; }
                Check("[45] 证书不匹配时客户端拒绝连接", rejected, "(握上了 = 客户端没在验证书)");
            }
            finally
            {
                await server.StopAsync().ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
            }
        }

        // ── ④ 连上但不握手：在握手截止时间内被关，且不占业务层名额 ──
        {
            var handshakes = new List<string>();
            var (transport, server) = StartTlsServer(
                maxConnections: 1, handshakeTimeout: TimeSpan.FromMilliseconds(300), handshakes);
            await server.StartAsync().ConfigureAwait(false);
            try
            {
                int port = transport.BoundPort;
                // 连上，一个 TLS 字节都不发：服务端会一直等 ClientHello
                using var silent = new TcpClient();
                await silent.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                bool closed = false;
                try
                {
                    int n = await silent.GetStream().ReadAsync(new byte[16])
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                    closed = n == 0;
                }
                catch (IOException) { closed = true; }
                catch (SocketException) { closed = true; }
                catch (TimeoutException) { }
                Check("[45] 不握手的连接被握手指令截止时间断开", closed, "(仍可读 = 握手可以无限等)");
                if (!closed) return;

                // 名额：MaxConnections=1，握手期的连接不该占业务层的名额
                FrameClient real;
                try
                {
                    real = new FrameClient(port, certificate);
                }
                catch (Exception ex)
                {
                    Check("[45] 握手期的连接不占业务层名额", false, $"({ex.GetType().Name}: {ex.Message})");
                    return;
                }
                using var realScope = real;
                await real.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("after-silent"))).ConfigureAwait(false);
                var login = await real.WaitForAsync(
                    f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "after-silent login").ConfigureAwait(false);
                Check("[45] 握手期的连接不占业务层名额",
                    G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId != 0);
            }
            finally
            {
                await server.StopAsync().ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
