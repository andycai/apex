// 自测片段 —— 按消息收发的传输上「一条消息 = 一帧」（[RFrame]）。
//
// 推送的出站队列会把排队的多帧拼进一次发送：TCP 是字节流，对端组帧器切得开；
// KCP 与 WebSocket 是消息，Unity 的 KCP 客户端与 WebGL 的 WebSocket 客户端把整条消息当一帧解，
// 拼进去的第二帧起整条被当成长度不符丢掉。自测客户端以前也用组帧器读这两种传输，所以从没看见过。
using System.Net;
using Apex.Demo.Proto;
using Apex.Push;
using Apex.Routing;
using Apex.Server;
using Apex.Sessions;
using Apex.Transport;
using Apex.Transport.Kcp;
using Apex.Transport.WebSocket;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private const long BoundaryGuild = 9101;
    private const int BoundaryBurst = 20;

    private static async Task MessageBoundaryAsync()
    {
        foreach (var kind in new[] { FrameTransport.Kcp, FrameTransport.Ws })
        {
            ITransport transport;
            Func<int> port;
            if (kind == FrameTransport.Kcp)
            {
                var kcp = new KcpServerTransport(IPAddress.Loopback, 0);
                transport = kcp;
                port = () => kcp.BoundPort;
            }
            else
            {
                var ws = new WebSocketServerTransport(IPAddress.Loopback, 0);
                transport = ws;
                port = () => ws.BoundPort;
            }

            ServerHost? host = null;
            host = new ServerHost(transport, new ServerOptions
            {
                RequireAuthentication = false,
                PushQueueCapacity = 256,
            });
            host.Serializers.RegisterAll();
            host.Router.Register(MsgIds.AddCoinsReq, new BurstPushHandler(() => host!), MsgIds.AddCoinsRes);
            await host.StartAsync().ConfigureAwait(false);
            try
            {
                using var client = FrameClient.For(port(), kind);
                await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
                await client.WaitForAsync(f => f.RequestId == 1, $"{kind} join").ConfigureAwait(false);

                // 一次请求里连发 20 条广播：它们会在出站队列里排在一起，正是合批的时机
                await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = BoundaryBurst }))
                    .ConfigureAwait(false);
                int received = 0;
                for (int i = 0; i < BoundaryBurst; i++)
                {
                    if (await TryWaitForAsync(client, f => f.MsgId == MsgIds.BroadcastNotify).ConfigureAwait(false) is null) break;
                    received++;
                }
                CheckEq($"[RFrame] {kind} 连发 {BoundaryBurst} 条推送全部收到", received, BoundaryBurst);
                CheckEq($"[RFrame] {kind} 每条传输消息正好一帧（真客户端按一条消息一帧解）", client.BoundaryViolations, 0);
            }
            finally
            {
                await host.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class BurstPushHandler : MessageHandlerBase<AddCoinsReq>
    {
        private readonly Func<ServerHost> _host;

        public BurstPushHandler(Func<ServerHost> host) => _host = host;

        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
        {
            var server = _host();
            var channel = PushChannel.Guild(BoundaryGuild);
            if (message.Delta == 1)
            {
                server.Push.Join(channel, session);
                return new ValueTask<object?>(new AddCoinsRes { Coins = 1 });
            }
            int accepted = 0;
            for (int i = 0; i < message.Delta; i++)
                accepted += server.Broadcaster.Broadcast(channel, MsgIds.BroadcastNotify,
                    new BroadcastNotify { Text = "burst " + i }).Accepted;
            return new ValueTask<object?>(new AddCoinsRes { Coins = accepted });
        }
    }
}
