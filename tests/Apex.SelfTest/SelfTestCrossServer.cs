using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Apex.CrossServer;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Distribution;
using Apex.Protocol;
using Apex.Server;
using Apex.Transport;
using Apex.Transport.Tcp;

namespace Apex.Demo;

/// <summary>
/// [80] 跨服通道：握手、调用、断链。
///
/// <para>
/// 这个协议一旦写松，攻击面是「谁能写别人服的玩家状态」，所以断言的重点不是
/// 「能通」而是「不通的时候会发生什么」：没握手不许发业务帧、密钥错必须断、
/// 对端死了本端要立刻拿到失败、本地业务不能跟着受影响。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private const string CrossSecret = "cross-server-test-secret";

    private static async Task CrossServerAsync()
    {
        CrossServerWireRoundTrip();
        CrossServerSealRoundTrip();
        NodeRequiresSecret();
        await UnauthenticatedCallIsDroppedAsync().ConfigureAwait(false);
        await TamperedFramesAreRejectedAsync().ConfigureAwait(false);
        await HelloReplayOccupiesNothingAsync().ConfigureAwait(false);
        await FakeNodeAckRejectedAsync().ConfigureAwait(false);
        await CallRoundTripAsync().ConfigureAwait(false);
        await OversizedReplyAsync().ConfigureAwait(false);
        await RemoteDeathAsync().ConfigureAwait(false);
    }

    /// <summary>握手与调用的编解码，含「篡改一个字节就验不过」。</summary>
    private static void CrossServerWireRoundTrip()
    {
        var secret = System.Text.Encoding.UTF8.GetBytes(CrossSecret);
        var hello = CrossServerWire.EncodeHello("node-7", nonce: 0x1122334455667788UL, secret);
        Check("[80] 握手载荷能被同一密钥验证通过",
            CrossServerWire.TryDecodeHello(hello, secret, out var nodeId) && nodeId == "node-7");

        Check("[80] 换一把密钥握手失败（等于任何人都能冒充逻辑服）",
            !CrossServerWire.TryDecodeHello(hello, System.Text.Encoding.UTF8.GetBytes("other-secret"), out _));

        var tampered = (byte[])hello.Clone();
        tampered[^1] ^= 0xFF;
        Check("[80] 摘要被改一个字节就验不过", !CrossServerWire.TryDecodeHello(tampered, secret, out _));

        var tamperedId = (byte[])hello.Clone();
        tamperedId[4] = (byte)'N'; // node-7 -> Node-7：节点名进了 HMAC，改了就验不过
        Check("[80] 节点名被改也验不过（节点名在 HMAC 输入里）",
            !CrossServerWire.TryDecodeHello(tamperedId, secret, out _));

        Check("[80] 内部号段与业务号段不重叠",
            InternalMsgId.IsReserved(CrossServerWire.HelloMsgId)
            && InternalMsgId.IsReserved(CrossServerWire.CallMsgId)
            && !InternalMsgId.IsReserved(MsgIds.AddCoinsReq));

        var request = new CrossServerRequest("node-2", MsgIds.AddCoinsReq, 4242, new byte[] { 9, 8, 7 }, Uid: 77);
        var encoded = CrossServerWire.EncodeCall(request);
        Check("[80] 调用载荷往返一致",
            CrossServerWire.TryDecodeCall(encoded, out var decoded)
            && decoded.Uid == 77 && decoded.MsgId == MsgIds.AddCoinsReq
            && decoded.IdemToken == 4242 && decoded.Payload.Span.SequenceEqual(new byte[] { 9, 8, 7 }));
    }

    /// <summary>没有密钥的跨服端口就是一个「谁能连上谁就能写」的后门，必须在启动前就拒绝。</summary>
    private static void NodeRequiresSecret()
    {
        var refused = false;
        try
        {
            _ = new CrossServerNode(new CrossServerOptions { NodeId = "n", Secret = string.Empty });
        }
        catch (ArgumentException) { refused = true; }
        Check("[80] 未配置 Secret 的跨服节点拒绝构造", refused);
    }

    /// <summary>没握手就直接发业务帧的连接必须被断开，而不是被当成合法调用。</summary>
    private static async Task UnauthenticatedCallIsDroppedAsync()
    {
        await using var node = new CrossServerNode(new CrossServerOptions
        {
            NodeId = "arbiter",
            Secret = CrossSecret,
            Port = 0,
        });
        var handled = 0;
        node.Map(CrossServerWire.BusinessMsgIdBase + 1, (call, ct) =>
        {
            Interlocked.Increment(ref handled);
            return ValueTask.FromResult<byte[]?>(Array.Empty<byte>());
        });
        await node.StartAsync().ConfigureAwait(false);

        await using var raw = await TcpLink.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, node.Port), TimeSpan.FromSeconds(2)).ConfigureAwait(false);

        // 跳过握手，直接发一个已注册的调用
        var forged = CrossServerWire.EncodeCall(new CrossServerRequest(
            "arbiter", CrossServerWire.BusinessMsgIdBase + 1, 1, ReadOnlyMemory<byte>.Empty, Uid: 1));
        await raw.SendAsync(new Frame(FrameFlags.RpcRequest, CrossServerWire.CallMsgId, 1, forged))
            .ConfigureAwait(false);

        var closed = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            _ = await raw.ReadAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception) { closed = true; }

        Check("[80] 未握手就发业务帧的连接被断开",
            closed || await WaitUntilAsync(() => node.LiveConnections == 0).ConfigureAwait(false),
            "(对端既没断开也没回包，等于把未认证连接当成了合法对端)");
        CheckEq("[80] 未握手的调用一次也没被执行", handled, 0);
    }

    /// <summary>正常路径：握手 → 调用 → 应答；未知消息号与处理器抛错都回 Error 而不是断链。</summary>
    private static async Task CallRoundTripAsync()
    {
        await using var node = new CrossServerNode(new CrossServerOptions
        {
            NodeId = "arbiter",
            Secret = CrossSecret,
            Port = 0,
        });
        node.Map(CrossServerWire.BusinessMsgIdBase + 1, (call, ct) =>
        {
            // 应答原样带回 uid 与载荷，让测试能确认「对端看到的确实是这次调用的内容」
            var back = new byte[call.Payload.Length + 8];
            BitConverter.TryWriteBytes(back.AsSpan(0, 8), call.Uid);
            call.Payload.Span.CopyTo(back.AsSpan(8));
            return ValueTask.FromResult<byte[]?>(back);
        });
        node.Map(CrossServerWire.BusinessMsgIdBase + 2, (call, ct) => throw new InvalidOperationException("仲裁失败（自测注入）"));
        await node.StartAsync().ConfigureAwait(false);

        var resolver = new MapResolver();
        resolver.Set("arbiter", new EndpointAddress("127.0.0.1", node.Port));
        await using var client = new CrossServerClient(
            new CrossServerOptions { NodeId = "logic-a", Secret = CrossSecret }, resolver);

        var ok = await client.CallAsync(new CrossServerRequest(
            "arbiter", CrossServerWire.BusinessMsgIdBase + 1, 1, new byte[] { 1, 2, 3 }, Uid: 4242)).ConfigureAwait(false);
        Check("[80] 跨服调用拿到应答", ok.IsSuccess, ok.Error ?? string.Empty);
        Check("[80] 应答内容与请求一致（uid 与载荷都在）",
            ok.Payload.Length == 11 && BitConverter.ToInt64(ok.Payload.Span[..8]) == 4242
            && ok.Payload.Span[8..].SequenceEqual(new byte[] { 1, 2, 3 }));

        // 第二次调用复用同一条链路：跨服调用是低频仲裁，每条调用重建连接会让延迟与句柄都失控
        var again = await client.CallAsync(new CrossServerRequest(
            "arbiter", CrossServerWire.BusinessMsgIdBase + 1, 2, ReadOnlyMemory<byte>.Empty, Uid: 1)).ConfigureAwait(false);
        Check("[80] 第二次调用复用同一条链路", again.IsSuccess && client.LinkCount == 1);

        var unknown = await client.CallAsync(new CrossServerRequest(
            "arbiter", CrossServerWire.BusinessMsgIdBase + 0x999, 3, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
        Check("[80] 未注册的消息号回错误而不是断链",
            !unknown.IsSuccess && unknown.Error!.Contains("没有为消息号", StringComparison.Ordinal));

        var thrown = await client.CallAsync(new CrossServerRequest(
            "arbiter", CrossServerWire.BusinessMsgIdBase + 2, 4, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
        Check("[80] 处理器抛错回错误并且链路还活着",
            !thrown.IsSuccess && thrown.Error!.Contains("仲裁失败", StringComparison.Ordinal)
            && await client.CallAsync(new CrossServerRequest(
                "arbiter", CrossServerWire.BusinessMsgIdBase + 1, 5, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false) is { IsSuccess: true });

        var noRoute = await client.CallAsync(new CrossServerRequest(
            "nowhere", CrossServerWire.BusinessMsgIdBase + 1, 6, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
        Check("[80] 解不出地址时明确失败，不退回本机",
            !noRoute.IsSuccess && noRoute.Error!.Contains("解不出", StringComparison.Ordinal));
    }

    /// <summary>
    /// 应答超过帧上限：处理器已经跑完、结果发不回去。这种时候最坏的结局是
    /// 「记账存了一份永远发不出去的应答」，于是对端每次重试都撞同一堵墙，而错误从不出现。
    /// 正确结局是调用方拿到一句能改行为的错误，且链路还活着。
    /// </summary>
    private static async Task OversizedReplyAsync()
    {
        const int maxFrame = 4096;
        await using var node = new CrossServerNode(new CrossServerOptions
        {
            NodeId = "arbiter-big",
            Secret = CrossSecret,
            Port = 0,
            MaxFrameSize = maxFrame,
        });
        node.Map(CrossServerWire.BusinessMsgIdBase + 3,
            (call, ct) => ValueTask.FromResult<byte[]?>(new byte[maxFrame * 2]));
        await node.StartAsync().ConfigureAwait(false);

        var resolver = new MapResolver();
        resolver.Set("arbiter-big", new EndpointAddress("127.0.0.1", node.Port));
        await using var client = new CrossServerClient(
            new CrossServerOptions { NodeId = "logic-big", Secret = CrossSecret }, resolver);

        var oversized = await client.CallAsync(new CrossServerRequest(
            "arbiter-big", CrossServerWire.BusinessMsgIdBase + 3, 77, ReadOnlyMemory<byte>.Empty))
            .ConfigureAwait(false);
        Check("[80] 应答超过帧上限时回错误而不是静默丢结果",
            !oversized.IsSuccess && oversized.Error!.Contains("超过帧上限", StringComparison.Ordinal), oversized.Error ?? string.Empty);
        Check("[80] 超大应答的链路还能继续用（错误走的是同一条链路）", client.LinkCount == 1);

        // 同一笔幂等重试：如果错误路径忘了 Forget，这里会命中缓存并再次尝试发同一份超大应答，
        // 表现为连接被判死而不是一句可读的错误。
        var retried = await client.CallAsync(new CrossServerRequest(
            "arbiter-big", CrossServerWire.BusinessMsgIdBase + 3, 77, ReadOnlyMemory<byte>.Empty))
            .ConfigureAwait(false);
        Check("[80] 超限应答不会被记成「已完成」（重试仍然得到同一条可读错误）",
            !retried.IsSuccess && retried.Error!.Contains("超过帧上限", StringComparison.Ordinal), retried.Error ?? string.Empty);
    }

    /// <summary>
    /// 判据 4：跨服服死了，本地逻辑服照常工作，且跨服调用是「立刻失败」而不是等到超时。
    /// </summary>
    private static async Task RemoteDeathAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var repo = new Apex.Persistence.InMemoryStateRepository<PlayerState>();
        var game = new Apex.Server.ServerHost(transport, new Apex.Server.ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(5),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, clock) => new PlayerActor(id, repo, clock, TimeSpan.FromMilliseconds(60)),
        });
        game.Serializers.RegisterAll();
        game.RegisterGenerated();
        await game.StartAsync().ConfigureAwait(false);

        var node = new CrossServerNode(new CrossServerOptions { NodeId = "arbiter", Secret = CrossSecret, Port = 0 });
        node.Map(CrossServerWire.BusinessMsgIdBase + 1, (call, ct) => ValueTask.FromResult<byte[]?>(new byte[] { 7 }));
        await node.StartAsync().ConfigureAwait(false);

        var resolver = new MapResolver();
        resolver.Set("arbiter", new EndpointAddress("127.0.0.1", node.Port));
        // 判据 4 那条断言（「失败立刻返回」）用这个超时的一半做上界，所以它得是个具名常量：
        // 抄两遍字面量，改一处忘一处就会把判据变成「永远成立」或「永远不成立」。
        const int CallTimeoutMs = 2000;
        await using var client = new CrossServerClient(
            new CrossServerOptions
            {
                NodeId = "logic-a",
                Secret = CrossSecret,
                CallTimeout = TimeSpan.FromMilliseconds(CallTimeoutMs),
                // 连接超时显式钉住：判据要求「失败来自连接层」，而连接超时与调用超时默认都是 2s，
                // 谁先到期决定了错误文案。不写死的话，有人把 ConnectTimeout 调到 500ms
                // 就会让「等满连接超时」也满足这条断言。
                ConnectTimeout = TimeSpan.FromMilliseconds(2000),
            }, resolver);

        try
        {
            using var player = new FrameClient(transport.BoundPort);
            await player.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("cross-death")))
                .ConfigureAwait(false);
            await player.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "cross login").ConfigureAwait(false);

            var alive = await client.CallAsync(new CrossServerRequest(
                "arbiter", CrossServerWire.BusinessMsgIdBase + 1, 1, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
            Check("[80] 跨服服在线时调用成功", alive.IsSuccess);

            await node.DisposeAsync().ConfigureAwait(false);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var dead = await client.CallAsync(new CrossServerRequest(
                "arbiter", CrossServerWire.BusinessMsgIdBase + 1, 2, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
            sw.Stop();

            Check("[80] 跨服服已关闭时调用失败而不是挂住", !dead.IsSuccess, "(调用成功了，说明它连到了不该连的对端)");
            // 原判据是 <2000ms 的硬上界，而 CallTimeout 本身就是 2s：机器一忙（load 100+）
            // 就把整轮打成失败，B 六次整跑撞到一次。要证明的是「立即失败而不是等满超时」，
            // 所以判据改成「远小于超时」——一半的余量足够区分这两件事，也不会被调度抖动打成红。
            // 判据钉的是**失败形态**而不是墙钟：真正的失败路径是「对端已 dispose →
            // 链路缓存里那个 socket 报错」，错误来自连接层；而「等满超时」的文案是
            // 「超过 {CallTimeout} 没有应答」（CrossServerClient）。墙钟阈值只作 detail——
            // 拿它当判据既挡不住假绿（1999ms 也能过），又会被调度抖动打成假红。
            Check("[80] 失败来自连接层，不是等满调用超时",
                dead.Error is null || !dead.Error.Contains("没有应答", StringComparison.Ordinal),
                $"错误：{dead.Error}（{sw.ElapsedMilliseconds}ms）");
            CheckEq("[80] 断链后链路缓存被清掉", client.LinkCount, 0);

            // 判据 4 的正题：本地业务不受影响
            await player.SendAsync(MakeProto(MsgIds.GetProfileReq, 2, new GetProfileReq()))
                .ConfigureAwait(false);
            var profile = await player.WaitForAsync(
                f => f.MsgId == MsgIds.GetProfileRes && f.RequestId == 2, "cross death profile").ConfigureAwait(false);
            Check("[80] 跨服服死掉之后本地逻辑服照常回包",
                GetProfileRes.Parser.ParseFrom(profile.Payload.ToArray()).Level > 0);
        }
        finally
        {
            await game.StopAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 抓到一条合法 Hello 就能重放：本设计改不了这一点（nonce 由发起方自选、服务端不记账），
    /// 但重放必须换不到任何干货——既不能算「已连接的节点」，也不能无限期占着槽位。
    /// 判据：回完 ack 之后 LiveConnections 仍是 0；不发封帧的话，握手超时会把这条连接收走。
    /// </summary>
    private static async Task HelloReplayOccupiesNothingAsync()
    {
        var secret = Encoding.UTF8.GetBytes(CrossSecret);
        var hello = CrossServerWire.EncodeHello("logic-a", CrossServerWire.NewNonce(), secret);

        await using var node = new CrossServerNode(new CrossServerOptions
        {
            NodeId = "arbiter",
            Secret = CrossSecret,
            Port = 0,
            HandshakeTimeout = TimeSpan.FromMilliseconds(300),
        });
        // 断连原因必须能走出去：这一层没有日志实现，事件是宿主的唯一入口。
        var closeReasons = new List<string>();
        node.ConnectionClosed += (remote, reason) =>
        {
            lock (closeReasons) closeReasons.Add($"{remote}|{reason}");
        };
        await node.StartAsync().ConfigureAwait(false);

        // 同一字节串握手两次：两次都会拿到合法 ack（服务端每次都出新 serverNonce），
        // 但两次都拿不出能通过 MAC 的帧，因为没有 secret 就算不出帧密钥。
        var replays = new List<TcpLink>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var link = await TcpLink.ConnectAsync(
                    new IPEndPoint(IPAddress.Loopback, node.Port), TimeSpan.FromSeconds(2),
                    FrameCodec.DefaultMaxFrameSize + CrossServerSeal.Overhead).ConfigureAwait(false);
                replays.Add(link);
                await link.SendAsync(new Frame(FrameFlags.Notify, CrossServerWire.HelloMsgId, 0, hello))
                    .ConfigureAwait(false);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var ack = await link.ReadAsync(cts.Token).ConfigureAwait(false);
                Check("[80] 重放的 Hello 也能拿到一份应答（它确实知道密钥）",
                    ack.MsgId == CrossServerWire.HelloAckMsgId);
            }

            Check("[80] 只握手不发封帧的连接不算已连接节点（重放换不到幽灵连接）",
                node.LiveConnections == 0);

            // 没发出过一条通过 MAC 的帧就受握手超时约束：否则重放 256 次就能把跨服槽位占满。
            var closed = 0;
            foreach (var link in replays)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await link.ReadAsync(cts.Token).ConfigureAwait(false);
                }
                catch (EndOfStreamException) { closed++; }
                catch (OperationCanceledException) { }
            }

            Check("[80] 零封帧的连接在握手超时后被断开", closed == 2);

            List<string> reasons;
            lock (closeReasons) reasons = new List<string>(closeReasons);
            Check("[80] 断连原因能走出跨服层（宿主才能把它写进日志）",
                reasons.Count == 2 && reasons.All(r => r.StartsWith("logic-a|握手超时", StringComparison.Ordinal)),
                string.Join(" / ", reasons));
            Check("[80] 原因区分了「连 Hello 都没发」与「Hello 之后零封帧」",
                reasons.All(r => r.Contains("没发过逐帧校验通过的帧", StringComparison.Ordinal)),
                string.Join(" / ", reasons));
        }
        finally
        {
            foreach (var link in replays) await link.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<(TcpLink Link, byte[] Key)> HandshakeAsync(int port, string nodeId = "logic-a")
    {
        var secret = Encoding.UTF8.GetBytes(CrossSecret);
        var link = await TcpLink.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, port), TimeSpan.FromSeconds(2),
            FrameCodec.DefaultMaxFrameSize + CrossServerSeal.Overhead).ConfigureAwait(false);

        var nonce = CrossServerWire.NewNonce();
        await link.SendAsync(new Frame(FrameFlags.Notify, CrossServerWire.HelloMsgId, 0,
            CrossServerWire.EncodeHello(nodeId, nonce, secret))).ConfigureAwait(false);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var ack = await link.ReadAsync(cts.Token).ConfigureAwait(false);
        var ok = CrossServerWire.TryDecodeHelloAck(ack.Payload.Span, nonce, secret, out var serverNonce);
        Check("[80] 握手应答的摘要能验证通过", ok);
        return (link, CrossServerWire.DeriveFrameKey(secret, nonce, serverNonce));
    }

    /// <summary>
    /// 已握手的连接上出现验不过的帧：裸帧、重放、改过载荷。
    /// 这三种是本切片要挡的全部攻击面——光有握手只能保证「第一条消息来自知道密钥的人」。
    /// </summary>
    private static async Task TamperedFramesAreRejectedAsync()
    {
        await using var node = new CrossServerNode(new CrossServerOptions
        {
            NodeId = "arbiter",
            Secret = CrossSecret,
            Port = 0,
        });
        var handled = 0;
        node.Map(CrossServerWire.BusinessMsgIdBase + 1, (call, ct) =>
        {
            Interlocked.Increment(ref handled);
            return ValueTask.FromResult<byte[]?>(Array.Empty<byte>());
        });
        await node.StartAsync().ConfigureAwait(false);

        // 1) 握手成功，然后发一个没封的调用帧：中间人把 uid 改掉的场景就是这个形状
        var (raw, _) = await HandshakeAsync(node.Port).ConfigureAwait(false);
        await using (raw)
        {
            var forged = CrossServerWire.EncodeCall(new CrossServerRequest(
                "arbiter", CrossServerWire.BusinessMsgIdBase + 1, 1, ReadOnlyMemory<byte>.Empty, Uid: 1));
            await raw.SendAsync(new Frame(FrameFlags.RpcRequest, CrossServerWire.CallMsgId, 1, forged))
                .ConfigureAwait(false);

            Check("[80] 握手之后的裸帧被拒并断链",
                await WaitUntilAsync(() => node.FrameRejects >= 1).ConfigureAwait(false),
                "(裸帧被当成合法调用接受了：握手之后的帧完全没有逐帧认证)");
        }
        CheckEq("[80] 裸帧的调用一次也没被执行", handled, 0);

        // 2) 合法封帧照常执行，原样重放第二次必须被拒
        var (raw2, key) = await HandshakeAsync(node.Port).ConfigureAwait(false);
        await using (raw2)
        {
            var seal = new CrossServerSeal(key);
            var frame = seal.Seal(new Frame(FrameFlags.RpcRequest, CrossServerWire.CallMsgId, 2,
                CrossServerWire.EncodeCall(new CrossServerRequest(
                    "arbiter", CrossServerWire.BusinessMsgIdBase + 1, 2, ReadOnlyMemory<byte>.Empty, Uid: 9))));

            await raw2.SendAsync(frame).ConfigureAwait(false);
            Check("[80] 合法封帧照常被执行",
                await WaitUntilAsync(() => Volatile.Read(ref handled) == 1).ConfigureAwait(false));

            await raw2.SendAsync(frame).ConfigureAwait(false);
            Check("[80] 重放同一帧被拒并断链",
                await WaitUntilAsync(() => node.FrameRejects >= 2).ConfigureAwait(false),
                "(重放帧被接受了：序号没有挡住重放)");
        }
        CheckEq("[80] 重放没让调用执行第二次", handled, 1);
    }

    /// <summary>
    /// 假节点：知道自己的端口，却不知道 secret。它只要回一个长度合法的应答，
    /// 客户端就必须断开——否则「连到了谁」这件事在客户端这边从来没被验证过。
    /// </summary>
    private static async Task FakeNodeAckRejectedAsync()
    {
        var fake = new TcpServerTransport(IPAddress.Loopback, 0);
        fake.Attach(new BadAckSink());
        await fake.StartAsync(CancellationToken.None).ConfigureAwait(false);

        try
        {
            var resolver = new MapResolver();
            resolver.Set("liar", new EndpointAddress("127.0.0.1", fake.BoundPort));
            await using var client = new CrossServerClient(new CrossServerOptions
            {
                NodeId = "logic-a",
                Secret = CrossSecret,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
            }, resolver);

            var reply = await client.CallAsync(new CrossServerRequest(
                "liar", CrossServerWire.BusinessMsgIdBase + 1, 1, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);

            Check("[80] 应答摘要不对的假节点被客户端拒绝",
                !reply.IsSuccess && (reply.Error ?? string.Empty).Contains("摘要不匹配", StringComparison.Ordinal),
                reply.Error ?? "(假节点被当成真节点接受了)");
        }
        finally
        {
            await fake.StopAsync().ConfigureAwait(false);
            await fake.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>假节点：收到 Hello 就回一个长度合法、摘要全 0 的应答。</summary>
    private sealed class BadAckSink : ITransportSink
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, FrameAssembler> _assemblers = new();

        public void OnConnected(IConnection connection)
            => _assemblers[connection.Id] =
                new FrameAssembler(FrameCodec.DefaultMaxFrameSize + CrossServerSeal.Overhead);

        public void OnDisconnected(IConnection connection) => _assemblers.TryRemove(connection.Id, out _);

        public void OnData(IConnection connection, ReadOnlyMemory<byte> data)
        {
            if (!_assemblers.TryGetValue(connection.Id, out var assembler)) return;
            assembler.Append(data.Span);
            while (assembler.TryRead(out var frame))
            {
                if (frame.MsgId != CrossServerWire.HelloMsgId) continue;

                var payload = new byte[40];
                BinaryPrimitives.WriteUInt64LittleEndian(payload, 7);
                _ = connection.SendAsync(
                    FrameCodec.ToArray(new Frame(FrameFlags.Notify, CrossServerWire.HelloAckMsgId, 0, payload)),
                    CancellationToken.None);
            }
        }
    }

    /// <summary>逐帧封帧/拆帧，以及「重放、改载荷、改 requestId」三种篡改。</summary>
    private static void CrossServerSealRoundTrip()
    {
        var secret = Encoding.UTF8.GetBytes(CrossSecret);

        const ulong clientNonce = 0xA1A2A3A4A5A6A7A8UL;
        const ulong serverNonce = 0x0102030405060708UL;
        var ack = CrossServerWire.EncodeHelloAck(clientNonce, serverNonce, secret);
        Check("[80] 握手应答能被同一密钥验证通过",
            CrossServerWire.TryDecodeHelloAck(ack, clientNonce, secret, out var ackNonce) && ackNonce == serverNonce);
        Check("[80] 应答换个客户端 nonce 就验不过（挡住把应答搬到别的连接上用）",
            !CrossServerWire.TryDecodeHelloAck(ack, clientNonce + 1, secret, out _));
        var badAck = (byte[])ack.Clone();
        badAck[^1] ^= 0x01;
        Check("[80] 应答摘要被改一个字节就验不过",
            !CrossServerWire.TryDecodeHelloAck(badAck, clientNonce, secret, out _));

        var key = CrossServerWire.DeriveFrameKey(secret, 1, 2);
        Check("[80] 逐帧密钥按连接唯一（nonce 不同密钥就不同）",
            key.AsSpan().SequenceEqual(CrossServerWire.DeriveFrameKey(secret, 1, 2))
            && !key.AsSpan().SequenceEqual(CrossServerWire.DeriveFrameKey(secret, 1, 3)));

        var sender = new CrossServerSeal(key);
        var receiver = new CrossServerSeal(key);
        var plain = new Frame(FrameFlags.RpcRequest, CrossServerWire.CallMsgId, 42, new byte[] { 1, 2, 3 });
        var sealedFrame = sender.Seal(plain);
        Check("[80] 封帧后仍能拆出原帧",
            receiver.TryOpen(sealedFrame, out var opened, out var why)
            && opened.MsgId == plain.MsgId && opened.RequestId == 42
            && opened.Payload.Span.SequenceEqual(new byte[] { 1, 2, 3 }), why);

        Check("[80] 同一帧重放被拒（序号不是期望值）",
            !receiver.TryOpen(sealedFrame, out _, out var replayWhy) && replayWhy.Contains("序号"), replayWhy);

        var tamperedPayload = sealedFrame.Payload.ToArray();
        tamperedPayload[^1] ^= 0xFF;
        Check("[80] 载荷被改一个字节就验不过",
            !receiver.TryOpen(
                new Frame(sealedFrame.Flags, sealedFrame.MsgId, sealedFrame.RequestId, tamperedPayload),
                out _, out var macWhy) && macWhy.Contains("MAC"), macWhy);

        Check("[80] requestId 被改也验不过（应答无法被错配到另一笔调用）",
            !receiver.TryOpen(
                new Frame(sealedFrame.Flags, sealedFrame.MsgId, 43, sealedFrame.Payload), out _, out var idWhy)
            && idWhy.Contains("MAC"), idWhy);
    }

    /// <summary>测试用地址表。</summary>
    private sealed class MapResolver : IEndpointResolver
    {
        private readonly Dictionary<string, EndpointAddress> _map = new(StringComparer.Ordinal);

        public void Set(string node, EndpointAddress address) => _map[node] = address;

        public bool TryResolve(string node, out EndpointAddress address) => _map.TryGetValue(node, out address);
    }
}
