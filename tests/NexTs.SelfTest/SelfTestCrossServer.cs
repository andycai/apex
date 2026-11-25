using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NexTs.CrossServer;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Distribution;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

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
        NodeRequiresSecret();
        await UnauthenticatedCallIsDroppedAsync().ConfigureAwait(false);
        await CallRoundTripAsync().ConfigureAwait(false);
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
    /// 判据 4：跨服服死了，本地逻辑服照常工作，且跨服调用是「立刻失败」而不是等到超时。
    /// </summary>
    private static async Task RemoteDeathAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var repo = new NexTs.Persistence.InMemoryStateRepository<PlayerState>();
        var game = new NexTs.Server.ServerHost(transport, new NexTs.Server.ServerOptions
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
        await using var client = new CrossServerClient(
            new CrossServerOptions
            {
                NodeId = "logic-a",
                Secret = CrossSecret,
                CallTimeout = TimeSpan.FromSeconds(2),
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
            Check("[80] 失败在 2s 内返回（不是等满超时）", sw.ElapsedMilliseconds < 2000,
                $"实际 {sw.ElapsedMilliseconds}ms");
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

    /// <summary>测试用地址表。</summary>
    private sealed class MapResolver : IEndpointResolver
    {
        private readonly Dictionary<string, EndpointAddress> _map = new(StringComparer.Ordinal);

        public void Set(string node, EndpointAddress address) => _map[node] = address;

        public bool TryResolve(string node, out EndpointAddress address) => _map.TryGetValue(node, out address);
    }
}
