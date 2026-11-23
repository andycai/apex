// 自测片段 —— 过载与限速（[19] 令牌桶、[22] 连接上限、[24] 心跳不绕限速）。
// 从 Program.Main 里搬出来的理由：Main 原本 1000+ 行，读一遍要上下滚十几屏；
// 这些块各自建服务器、各自断连，本来就不依赖 Main 里的局部变量。

using System.Net;
using Google.Protobuf;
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
    /// <summary>单连接刷消息被限速，而不是把 Actor/数据库打满。</summary>
    private static async Task SpamIsRateLimitedAsync()
    {
        var rateTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        var rateServer = new ServerHost(rateTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            MessagesPerSecondPerConnection = 2,
            MessageBurst = 2,
            ActorFactory = (id2, clock) => new PlayerActor(id2, new InMemoryStateRepository<PlayerState>(), clock),
        });
        rateServer.Serializers.RegisterAll();
        rateServer.Router.RegisterGenerated();
        await rateServer.StartAsync().ConfigureAwait(false);

        using (var spam = new FrameClient(rateTransport.BoundPort))
        {
            // 登录本身也吃一个令牌（桶容量 2）
            await spam.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 50, Cred("spam"))).ConfigureAwait(false);
            await spam.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 50, "rate login").ConfigureAwait(false);

            int throttled = 0, answered = 0;
            for (int i = 0; i < 8; i++)
            {
                int reqId = 51 + i;
                await spam.SendAsync(MakeProto(MsgIds.GetProfileReq, reqId, new GetProfileReq()))
                    .ConfigureAwait(false);
                var resp = await TryWaitForAsync(spam, f => f.RequestId == reqId).ConfigureAwait(false);
                if (resp is null) continue;
                answered++;
                if ((resp.Value.Flags & FrameFlags.Error) != 0 &&
                    ErrorPayload.Decode(resp.Value.Payload.Span).Code == ErrorCodes.RateLimited)
                    throttled++;
            }

            Check("[19] 突发消息被限速（回 429）", throttled > 0, $"(throttled={throttled}, answered={answered})");
            Check("[19] 每个请求都有回应，不是直接吞掉", answered == 8, $"(answered={answered}/8)");

            // 限速是令牌桶不是封号：等额度恢复后必须能正常用，否则就是把正常玩家也打死
            await Task.Delay(1200).ConfigureAwait(false);
            await spam.SendAsync(MakeProto(MsgIds.GetProfileReq, 60, new GetProfileReq()))
                .ConfigureAwait(false);
            var recovered = await TryWaitForAsync(spam, f => f.RequestId == 60).ConfigureAwait(false);
            Check("[19] 额度恢复后连接可正常使用",
                recovered is not null && (recovered.Value.Flags & FrameFlags.Error) == 0,
                recovered is null ? "(没回应)" : $"(flags={recovered.Value.Flags})");
        }
        await rateServer.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>慢消费者被踢不能凭空多出连接名额——上限是唯一的内存闸门。</summary>
    private static async Task ConnectionCapSurvivesEvictionAsync()
    {
        var cap2Transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var cap2Errors = new List<Exception>();
        var cap2Notices = new List<string>();
        var cap2Server = new ServerHost(cap2Transport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            RequireAuthentication = false,   // 这里只测连接计数，不掺认证
            MaxConnections = 1,
            InboundQueueCapacity = 2,
            MessagesPerSecondPerConnection = 0, // 也别让限速抢先把它断掉
            ActorFactory = (id5, clock) => new PlayerActor(id5, new InMemoryStateRepository<PlayerState>(), clock),
        });
        cap2Server.Error += ex => { lock (cap2Errors) cap2Errors.Add(ex); };
        cap2Server.Notice += text => { lock (cap2Notices) cap2Notices.Add(text); };
        // 每个请求都慢：入站队列只有 2 格，客户端刷 8 帧必然写满
        cap2Server.Middlewares.Add(new SlowMiddleware(MsgIds.GetProfileReq, TimeSpan.FromMilliseconds(200)));
        cap2Server.RebuildPipeline();
        cap2Server.Serializers.RegisterAll();
        cap2Server.Router.RegisterGenerated();
        await cap2Server.StartAsync().ConfigureAwait(false);

        // 真能连上并拿到回应，才算「这条连接被接受」。调用方负责持有 FrameClient，
        // 名额只有在这一条还开着的时候才有意义。
        async Task<bool> SurvivesAsync(FrameClient probe, int reqId)
        {
            try
            {
                await probe.SendAsync(MakeProto(MsgIds.GetProfileReq, reqId, new GetProfileReq()))
                    .ConfigureAwait(false);
                var r = await TryWaitForAsync(probe, f => f.RequestId == reqId, TimeSpan.FromMilliseconds(600))
                    .ConfigureAwait(false);
                return r is not null;
            }
            catch (Exception) { return false; }
        }

        // 踢自己 3 次：每次都是「连上 -> 刷满队列 -> 被判定慢消费者断开」
        for (int round = 0; round < 3; round++)
        {
            try
            {
                using var flood = new FrameClient(cap2Transport.BoundPort);
                for (int i = 0; i < 8; i++)
                    await flood.SendAsync(MakeProto(MsgIds.GetProfileReq, 910 + i, new GetProfileReq()))
                        .ConfigureAwait(false);
                await Task.Delay(400).ConfigureAwait(false);
            }
            catch (Exception) { /* 被踢是预期结果 */ }
            await Task.Delay(150).ConfigureAwait(false);
        }

        // 名额必须回到 0：一条连接能进（说明踢掉的那 3 条都归还了名额），
        // 而它开着的时候第二条必须被拒（说明上限仍然是 1，没被踢成负数）
        using var hold = new FrameClient(cap2Transport.BoundPort);
        bool firstOk = await SurvivesAsync(hold, 900).ConfigureAwait(false);
        bool secondOk;
        try
        {
            using var other = new FrameClient(cap2Transport.BoundPort);
            secondOk = await SurvivesAsync(other, 901).ConfigureAwait(false);
        }
        catch (Exception) { secondOk = false; } // 连上就被关 = 被拒
        Check("[22] 踢掉慢消费者后名额已归还", firstOk);
        Check("[22] 连续踢 3 次后连接上限仍然有效", firstOk && !secondOk,
            $"(第一条={firstOk}, 第二条={secondOk})");

        // 断开之后仍在排队的回包不该把错误通道刷爆
        bool disposedStorm;
        lock (cap2Errors)
            disposedStorm = cap2Errors.Any(e => e is ObjectDisposedException ||
                e.ToString().Contains("ObjectDisposedException", StringComparison.Ordinal) ||
                e.Message.Contains("disposed object", StringComparison.Ordinal));
        Check("[22] 断开后回包失败不进错误通道", !disposedStorm,
            $"({cap2Errors.Count} 条错误)");

        // 限流/拒连是预期内事件：运维要看得见，但不该和内部异常混成一个通道
        bool limitInError;
        lock (cap2Errors)
            limitInError = cap2Errors.Any(e => e.Message.Contains("慢消费者", StringComparison.Ordinal) ||
                                               e.Message.Contains("连接数已达上限", StringComparison.Ordinal));
        int noticeCount;
        lock (cap2Notices) noticeCount = cap2Notices.Count;
        Check("[22] 限流事件走 Notice 而不是 Error", !limitInError && noticeCount > 0,
            $"(notice={noticeCount}, 混进 error={limitInError})");

        await cap2Server.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>心跳不能绕开限速；组合帧不能吞掉请求。</summary>
    private static async Task HeartbeatDoesNotBypassRateLimitAsync()
    {
        var hbTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        var hbServer = new ServerHost(hbTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            RequireAuthentication = false,
            MessagesPerSecondPerConnection = 2,
            MessageBurst = 2,
            ActorFactory = (id6, clock) => new PlayerActor(id6, new InMemoryStateRepository<PlayerState>(), clock),
        });
        hbServer.Serializers.RegisterAll();
        hbServer.Router.RegisterGenerated();
        await hbServer.StartAsync().ConfigureAwait(false);

        using (var hb = new FrameClient(hbTransport.BoundPort))
        {
            // 先把 2 个额度用掉
            for (int i = 0; i < 2; i++)
                await hb.SendAsync(MakeProto(MsgIds.GetProfileReq, 950 + i, new GetProfileReq()))
                    .ConfigureAwait(false);
            await Task.Delay(250).ConfigureAwait(false);

            // 额度已耗尽：连发 10 条心跳，能出去的 pong 只能来自这段时间里补回的额度
            // （2/s × 0.3s ≈ 0.6 个），不可能 10 条全回。全回就说明心跳在限速之外。
            for (int i = 0; i < 10; i++)
                await hb.SendAsync(FrameCodec.ToArray(
                    new Frame(FrameFlags.Heartbeat, 0, 0, ReadOnlyMemory<byte>.Empty))).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);

            int pongs = 0;
            while (await TryWaitForAsync(hb, f => (f.Flags & FrameFlags.Heartbeat) != 0,
                       TimeSpan.FromMilliseconds(150)).ConfigureAwait(false) is not null)
            {
                if (++pongs > 10) break;
            }
            Check("[24] 额度耗尽后心跳也被限速", pongs <= 2, $"(pong={pongs}/10)");

            // 组合帧：既回 pong，也必须真的处理那个请求
            await Task.Delay(1200).ConfigureAwait(false);
            var combo = new Frame(FrameFlags.Heartbeat | FrameFlags.RpcRequest,
                MsgIds.GetProfileReq, 960,
                new GetProfileReq { }.ToByteArray());
            await hb.SendAsync(FrameCodec.ToArray(combo)).ConfigureAwait(false);
            var comboReply = await TryWaitForAsync(hb, f => f.RequestId == 960).ConfigureAwait(false);
            Check("[24] Heartbeat|RpcRequest 组合帧的请求不被吞掉", comboReply is not null,
                comboReply is null ? "(请求消失了)" : "(有回包)");
        }
        await hbServer.DisposeAsync().ConfigureAwait(false);
    }
}
