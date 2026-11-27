using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Apex.CrossServer;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Distribution;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Server;
using Apex.Transport.Tcp;
using Google.Protobuf;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>
    /// 转发（体检 #12 的最后一块）：本节点不负责的玩家请求，转给 owner 节点再原样回给客户端。
    ///
    /// <para>
    /// 为什么值得单独测：「客户端连到哪台」是负载均衡器决定的，「玩家归哪台」是路由表决定的，
    /// 两者在扩容/缩容/重连时必然对不上。旧行为是回 <c>WrongNode</c> 让客户端重连——但客户端
    /// 并不知道该连哪台，表现就是「扩容后一部分人登录不了」。转发把这件事收到服务端内部，
    /// 代价是一次内部往返，收益是任何节点都能接任何连接。
    /// </para>
    ///
    /// <para>
    /// 三条最容易写错的语义，各一条断言：幂等键必须原样过去（否则客户端重试=对端执行第二次）；
    /// 指向自己必须当场拒绝（否则集群里画圈，最后以全员超时炸掉）；失败必须回 503 且带原因
    /// （回 200 空包会让客户端以为「操作成功但没数据」）。
    /// </para>
    /// </summary>
    private static async Task ForwardingAsync()
    {
        await ForwarderTalksToRealNodeAsync().ConfigureAwait(false);
        await HostForwardsInsteadOfWrongNodeAsync().ConfigureAwait(false);
    }

    /// <summary>转发器 × 真节点：字节过去、字节回来，幂等键与 uid 不丢。</summary>
    private static async Task ForwarderTalksToRealNodeAsync()
    {
        const int msgId = CrossServerWire.BusinessMsgIdBase + 0x112;
        long seenIdem = -1;
        long seenUid = -1;

        await using var far = new CrossServerNode(new CrossServerOptions
        {
            NodeId = "far",
            Secret = ForwardSecret,
            Port = 0,
        });
        far.Map(msgId, (call, ct) =>
        {
            seenIdem = call.IdemToken;
            seenUid = call.Uid;
            return ValueTask.FromResult<byte[]?>(new AddCoinsRes { Coins = 7 }.ToByteArray());
        });
        await far.StartAsync().ConfigureAwait(false);

        var resolver = new FixedResolver(("far", new EndpointAddress("127.0.0.1", far.Port)));
        await using var client = new CrossServerClient(
            new CrossServerOptions { NodeId = "near", Secret = ForwardSecret }, resolver);
        var forwarder = new CrossServerForwarder(client, "near");

        var reply = await forwarder.ForwardAsync(
            "far", msgId, idemToken: 99, new AddCoinsReq { Delta = 5 }.ToByteArray(), uid: 4242,
            CancellationToken.None).ConfigureAwait(false);

        Check("[112] 转发拿到对端应答", reply.Ok, reply.Error ?? "");
        CheckEq("[112] 应答字节原样回给客户端（不再反序列化一次）",
            reply.Ok ? AddCoinsRes.Parser.ParseFrom(reply.Payload.ToArray()).Coins : -1, 7);
        CheckEq("[112] 幂等键原样到对端（否则重试=对端执行第二次）", seenIdem, 99);
        CheckEq("[112] uid 原样到对端（对端要再判一次归属）", seenUid, 4242);
        CheckEq("[112] 成功计数", forwarder.Forwarded, 1);

        // 指回自己：拓扑与路由表不一致的硬信号，必须当场拒，不能转。
        var toSelf = await forwarder.ForwardAsync(
            "near", msgId, 1, Array.Empty<byte>(), 1, CancellationToken.None).ConfigureAwait(false);
        Check("[112] 指回自己的转发被拒绝", !toSelf.Ok && toSelf.Error is not null && toSelf.Error.Contains("本节点"));
        Check("[112] 拒绝转给自己单独计数（配错时要一眼看见）",
            forwarder.RefusedToSelf == 1 && forwarder.Failed == 1);

        // 对端不存在：失败要带回原因，而不是抛给调用方。
        var missing = await forwarder.ForwardAsync(
            "ghost", msgId, 2, Array.Empty<byte>(), 1, CancellationToken.None).ConfigureAwait(false);
        Check("[112] 目标节点不存在时返回失败而不是抛异常",
            !missing.Ok && forwarder.Failed == 2 && forwarder.Forwarded == 1);
    }

    /// <summary>宿主 × 转发器：落在错误节点上的请求拿到正常应答，而不是 WrongNode。</summary>
    private static async Task HostForwardsInsteadOfWrongNodeAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var forwarder = new RecordingForwarder();
        var server = new ServerHost(transport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            NodeId = "b",
            ClusterNodes = new[] { "a", "b" },
            Forwarder = forwarder,
            ActorFactory = (id, clock) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), clock),
        });
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);

        FrameClient? client = null;
        try
        {
            var router = server.Ownership!;
            var account = Enumerable.Range(0, 500)
                .Select(i => $"fwd-away-{i}")
                .First(a => router.OwnerOf(DemoUids.Of(a)) == "a");

            client = new FrameClient(transport.BoundPort);
            await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred(account))).ConfigureAwait(false);
            var login = await client.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "forward login").ConfigureAwait(false);
            var session = G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray());
            Check("[112] 登录在非归属节点上仍然成功", session.Session.Length > 0);

            forwarder.Result = ForwardedReply.Success(new AddCoinsRes { Coins = 42 }.ToByteArray());
            await client.SendAsync(MakeProtoWithToken(MsgIds.AddCoinsReq, 2,
                new AddCoinsReq { Delta = 5, IdemKey = "fwd-1" }, idemToken: 0x5EED)).ConfigureAwait(false);
            var forwarded = await client.WaitForAsync(
                f => f.RequestId == 2, "forwarded reply").ConfigureAwait(false);

            Check("[112] 非归属请求被转发，客户端拿到 200", !forwarded.IsError);
            CheckEq("[112] 客户端拿到的就是对端的应答",
                forwarded.IsError ? -1 : AddCoinsRes.Parser.ParseFrom(forwarded.Payload.ToArray()).Coins, 42);
            CheckEq("[112] 转发目标是路由表给出的 owner（不是客户端说的）", forwarder.Target, "a");
            CheckEq("[112] 幂等键随请求一起过去（丢了它，客户端重试就是对端执行第二次）",
                forwarder.IdemToken, 0x5EEDL);
            CheckEq("[112] 快照里能看见转发成功数", server.Snapshot().Forwarded, 1);

            forwarder.Result = ForwardedReply.Failure("对端在超时内没有应答");
            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 3,
                new AddCoinsReq { Delta = 5, IdemKey = "fwd-2" })).ConfigureAwait(false);
            var failed = await client.WaitForAsync(f => f.RequestId == 3, "forward failed").ConfigureAwait(false);
            Check("[112] 转发失败回 503 而不是 200 空包", failed.IsError);
            CheckEq("[112] 失败码是 Unavailable",
                failed.IsError ? RemoteErrorCodeOf(failed.Payload) : -1, ErrorCodes.Unavailable);
            Check("[112] 失败文本带原因（运维要能一眼看出是哪一环断了）",
                failed.IsError && System.Text.Encoding.UTF8.GetString(failed.Payload.Span[4..]).Contains("超时"));
            CheckEq("[112] 快照里失败数同步", server.Snapshot().ForwardFailed, 1);
        }
        finally
        {
            client?.Dispose();
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    private const string ForwardSecret = "forward-secret-0123456789abc";

    private sealed class RecordingForwarder : ICrossServerForwarder
    {
        public ForwardedReply Result { get; set; } = ForwardedReply.Success(Array.Empty<byte>());
        public string? Target { get; private set; }
        public long IdemToken { get; private set; }

        public Task<ForwardedReply> ForwardAsync(
            string targetNode, int msgId, long idemToken, ReadOnlyMemory<byte> payload, long uid,
            CancellationToken ct)
        {
            Target = targetNode;
            IdemToken = idemToken;
            return Task.FromResult(Result);
        }
    }

    private sealed class FixedResolver : IEndpointResolver
    {
        private readonly Dictionary<string, EndpointAddress> _nodes = new(StringComparer.Ordinal);

        public FixedResolver(params (string Node, EndpointAddress Address)[] nodes)
        {
            foreach (var (node, address) in nodes) _nodes[node] = address;
        }

        public bool TryResolve(string node, out EndpointAddress address) => _nodes.TryGetValue(node, out address);
    }
}
