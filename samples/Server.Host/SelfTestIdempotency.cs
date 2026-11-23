// 自测片段 —— 重发与重连（[20] 去重、[21] 重连重置 RequestId、[23] 异常后可重发）。
// 从 Program.Main 里搬出来的理由：Main 原本 1000+ 行，读一遍要上下滚十几屏；
// 这些块各自建服务器、各自断连，本来就不依赖 Main 里的局部变量。

using System.Net;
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
    /// <summary>客户端超时重发同一条请求，业务只能生效一次。</summary>
    private static async Task ResentRequestRunsOnceAsync()
    {
        // 同一个 (uid, MsgId, RequestId) 发两遍：第二次必须拿到第一次的响应字节，
        // 而不是再执行一次。移动端「没收到响应就重发」是常态，缺这一层就是加两次币。
        async Task<long> ReplayCoins(TimeSpan window, bool sameRequestId)
        {
            var dupTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            var dupRepo = new InMemoryStateRepository<PlayerState>();
            var dupServer = new ServerHost(dupTransport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(2),
                AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
                RequestDeduplicationWindow = window,
                ActorFactory = (id3, clock) => new PlayerActor(id3, dupRepo, clock, TimeSpan.FromMilliseconds(60)),
            });
            dupServer.Serializers.RegisterAll();
            dupServer.Router.RegisterGenerated();
            await dupServer.StartAsync().ConfigureAwait(false);

            long replayUid;
            using (var dup = new FrameClient(dupTransport.BoundPort))
            {
                await dup.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 70, Cred("replay"))).ConfigureAwait(false);
                var login = await dup.WaitForAsync(
                    f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 70, "replay login").ConfigureAwait(false);
                replayUid = G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId;

                var payload = new AddCoinsReq { Delta = 1 };
                await dup.SendAsync(MakeProto(MsgIds.AddCoinsReq, 71, payload)).ConfigureAwait(false);
                var first = await dup.WaitForAsync(f => f.RequestId == 71, "first add").ConfigureAwait(false);

                // 重发：RequestId 相同 = 同一次请求；换一个号才是另一次请求
                int secondReqId = sameRequestId ? 71 : 72;
                await dup.SendAsync(MakeProto(MsgIds.AddCoinsReq, secondReqId, payload)).ConfigureAwait(false);
                var second = await dup.WaitForAsync(
                    f => f.RequestId == secondReqId && f.MsgId == MsgIds.AddCoinsRes, "second add").ConfigureAwait(false);

                // 只有去重开着时「两次响应相同」才成立；关掉去重那条是负向对照
                if (sameRequestId && window > TimeSpan.Zero)
                    Check("[20] 重发拿到的是第一次的响应字节",
                        first.Payload.Span.SequenceEqual(second.Payload.Span),
                        $"(first={AddCoinsRes.Parser.ParseFrom(first.Payload.ToArray()).Coins}, " +
                        $"second={AddCoinsRes.Parser.ParseFrom(second.Payload.ToArray()).Coins})");
            }
            await dupServer.DisposeAsync().ConfigureAwait(false);
            await Task.Delay(150).ConfigureAwait(false); // 等最后一次落库
            var final = await dupRepo.LoadAsync(StateKey.Of(ActorId.Player(replayUid)), CancellationToken.None).ConfigureAwait(false);
            return final?.State.Coins ?? -1;
        }

        // 去重开着：两次重发只加一次
        CheckEq("[20] 重发同一条请求只执行一次", await ReplayCoins(TimeSpan.FromMinutes(2), true).ConfigureAwait(false), 1L);
        // 换个 RequestId：是新请求，必须真的执行——去重不能把正常重复操作也吞掉
        CheckEq("[20] 换 RequestId 是另一次请求", await ReplayCoins(TimeSpan.FromMinutes(2), false).ConfigureAwait(false), 2L);
        // 关掉去重：同一请求会执行两遍（证明这条检查本身是有牙的）
        CheckEq("[20] 关掉去重后重发会执行两次", await ReplayCoins(TimeSpan.Zero, true).ConfigureAwait(false), 2L);
    }

    /// <summary>重连后 RequestId 从 1 重新编号，不能命中上一条连接的缓存。</summary>
    private static async Task ReconnectResetsRequestIdsAsync()
    {
        // RequestId 是客户端按连接分配的。玩家断线重连后从 1 重新数，
        // 如果去重表只按 uid 记，新连接的第 1 号请求会回放旧连接的一份毫不相干的响应。
        var rcTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        var rcRepo = new InMemoryStateRepository<PlayerState>();
        var rcServer = new ServerHost(rcTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id4, clock) => new PlayerActor(id4, rcRepo, clock, TimeSpan.FromMilliseconds(60)),
        });
        rcServer.Serializers.RegisterAll();
        rcServer.Router.RegisterGenerated();
        await rcServer.StartAsync().ConfigureAwait(false);

        long rcUid = 0;
        for (int round = 0; round < 2; round++)
        {
            using var rc = new FrameClient(rcTransport.BoundPort);
            await rc.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("reconnect"))).ConfigureAwait(false);
            var login = await rc.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "rc login").ConfigureAwait(false);
            rcUid = G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId;

            // 两条连接都用 RequestId = 2 发同一条 +1：这是两次真实的加币
            await rc.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            await rc.WaitForAsync(f => f.RequestId == 2 && f.MsgId == MsgIds.AddCoinsRes, "rc add").ConfigureAwait(false);
        }

        await rcServer.DisposeAsync().ConfigureAwait(false);
        await Task.Delay(150).ConfigureAwait(false);
        var rcFinal = await rcRepo.LoadAsync(StateKey.Of(ActorId.Player(rcUid)), CancellationToken.None).ConfigureAwait(false);
        CheckEq("[21] 重连后同号 RequestId 照常执行", rcFinal?.State.Coins, 2L);
    }

    /// <summary>handler 抛异常之后，同一条请求还能重发，不能永久静默。</summary>
    private static async Task ThrowingHandlerCanBeRetriedAsync()
    {
        var exTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        var exServer = new ServerHost(exTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id7, clock) => new PlayerActor(id7, new InMemoryStateRepository<PlayerState>(), clock),
        });
        exServer.Error += _ => { };
        exServer.Serializers.RegisterAll();
        exServer.Router.RegisterGenerated();
        // 在生成注册之后覆盖：AddCoinsReq 必定炸
        exServer.Router.Register(MsgIds.AddCoinsReq, new ExplodingHandler(), MsgIds.AddCoinsRes);
        await exServer.StartAsync().ConfigureAwait(false);

        using (var exClient = new FrameClient(exTransport.BoundPort))
        {
            await exClient.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 80, Cred("explode"))).ConfigureAwait(false);
            await exClient.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 80, "ex login").ConfigureAwait(false);

            await exClient.SendAsync(MakeProto(MsgIds.AddCoinsReq, 81, new AddCoinsReq { Delta = 1 }))
                .ConfigureAwait(false);
            var first = await TryWaitForAsync(exClient, f => f.RequestId == 81).ConfigureAwait(false);

            // 原样重发：如果异常路径没把去重表里的条目放掉，这里一个字节都不会回来
            await exClient.SendAsync(MakeProto(MsgIds.AddCoinsReq, 81, new AddCoinsReq { Delta = 1 }))
                .ConfigureAwait(false);
            var second = await TryWaitForAsync(exClient, f => f.RequestId == 81).ConfigureAwait(false);

            Check("[23] 异常后重发仍然拿到响应", first is not null && second is not null,
                $"(first={(first is null ? "无" : "有")}, second={(second is null ? "无" : "有")})");
            CheckEq("[23] 重发拿到的仍是同一个错误码",
                second is null ? -1 : ErrorPayload.Decode(second.Value.Payload.Span).Code,
                (int)ErrorCodes.Internal);
        }
        await exServer.DisposeAsync().ConfigureAwait(false);
    }
}
