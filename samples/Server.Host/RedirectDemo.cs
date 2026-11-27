using System.Net;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Demo.Generated;
using Apex.Protocol;
using Apex.Routing;
using Apex.Server;
using Apex.Transport.Tcp;
using Google.Protobuf;

namespace Apex.Demo;

/// <summary>
/// 把「这个玩家归别的节点」时客户端到底看到什么，跑成一条可以照着抄的命令。
///
/// <para>
/// 为什么要有 demo 而不是只在文档里画时序：客户端接线的坑几乎全在「帧的先后顺序」和
/// 「重连之后要不要重发」上，而这两件事只有真的跑一遍才看得见。这里起两台真宿主
/// （真 TCP、真路由闸门、真 protobuf），用一个真客户端走完「登录 → 被拒 → 按推送重连 → 成功」，
/// 全程打印**客户端视角的帧**。
/// </para>
/// <para>
/// 玩法：<c>./scripts/demo-redirect.sh</c>，或
/// <c>dotnet run --project samples/Server.Host -- --redirect-demo</c>。
/// </para>
/// </summary>
public static class RedirectDemo
{
    private const string NodeA = "node-a";
    private const string NodeB = "node-b";

    public static async Task<int> RunAsync()
    {
        string[] nodes = [NodeA, NodeB];
        var routerA = new PlayerRouter(nodes, NodeA);
        var routerB = new PlayerRouter(nodes, NodeB);

        // node-a 先起：node-b 的地址表要它的真实端口。
        var transportA = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var serverA = Start(NodeA, transportA, null);
        Console.WriteLine($"[demo] {NodeA} 在 127.0.0.1:{transportA.BoundPort}");

        // node-b 的地址表里只有 node-a：于是「被拒之后该去哪」这件事在客户端看得见。
        var table = new Dictionary<string, (string Host, int Port)>
        {
            [NodeA] = ("127.0.0.1", transportA.BoundPort),
        };
        var transportB = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var serverB = Start(NodeB, transportB, table);
        Console.WriteLine($"[demo] {NodeB} 在 127.0.0.1:{transportB.BoundPort}");

        // ── ① 连到 node-b，找一个「按路由归 node-a」的账号 ──
        // 真实客户端不知道 uid 会落到哪台机器上，所以这里也照实「登录之后才发现走错了」。
        // 每次试一个账号都要新开连接：一条已认证的连接不能换号，这是服务端刻意的限制，
        // 也正因为如此「登录之后才发现走错了」这件事没法在同一条连接上重试。
        DemoClient? picked = null;
        long uid = 0;
        string account = "";
        for (int i = 0; i < 64; i++)
        {
            account = $"redirect-demo-{i}";
            var attempt = await DemoClient.ConnectAsync(transportB.BoundPort).ConfigureAwait(false);
            var candidate = await LoginAsync(attempt, account, 1000 + i).ConfigureAwait(false);
            if (!routerB.IsOwnedHere(candidate))
            {
                picked = attempt;
                uid = candidate;
                break;
            }

            await attempt.DisposeAsync().ConfigureAwait(false);
        }

        if (picked is null)
        {
            Console.WriteLine("[demo] 64 个账号都归 node-b，换一台机器再试（哈希环与预期不同）");
            await StopAsync(serverB, serverA).ConfigureAwait(false);
            return 1;
        }

        await using var toB = picked;

        Console.WriteLine($"[demo] 用账号「{account}」登录到 {NodeB}，uid={uid}；按路由它归 {routerB.OwnerOf(uid) ?? "（没有节点）"}");

        // ── ② 发一条需要归属的请求：客户端会先收到一帧推送，再收到 421 ──
        Console.WriteLine("[demo] ---- 客户端看到的帧（顺序就是协议契约） ----");
        await toB.SendAsync(Proto(MsgIds.GetProfileReq, 2000, new GetProfileReq()))
            .ConfigureAwait(false);

        G2C_RedirectPush? target = null;
        ErrorPayload? rejected = null;
        for (int i = 0; i < 4 && (target is null || rejected is null); i++)
        {
            var frame = await toB.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            PrintFrame(frame);
            if (frame.MsgId == MsgIds.G2C_RedirectPush)
                target = G2C_RedirectPush.Parser.ParseFrom(frame.Payload.ToArray());
            else if (frame.IsError)
                rejected = ErrorPayload.Decode(frame.Payload.Span);
        }

        if (target is null || rejected is null)
        {
            Console.WriteLine("[demo] 没有同时收到推送与拒绝：客户端不能把「一定有推送」写死，见下面第 1 条。");
            await StopAsync(serverB, serverA).ConfigureAwait(false);
            return 1;
        }

        Console.WriteLine($"[demo] 推送说：去 {target.Node}（{(target.Host.Length == 0 ? "（宿主没配地址）" : $"{target.Host}:{target.Port}")}）");
        Console.WriteLine($"[demo] 拒绝说：{rejected.Value.Message}（code={rejected.Value.Code}）");

        // ── ③ 按推送重连到 node-a，同一个账号再登录一次，请求成功 ──
        Console.WriteLine("[demo] ---- 客户端按推送重连 ----");
        await using var toA = await DemoClient.ConnectAsync((int)target.Port).ConfigureAwait(false);
        var uidAgain = await LoginAsync(toA, account, 3000).ConfigureAwait(false);
        Console.WriteLine($"[demo] 在 {target.Node} 登录得到 uid={uidAgain}（同一个账号必须是同一个 uid）");
        await toA.SendAsync(Proto(MsgIds.GetProfileReq, 3001, new GetProfileReq()))
            .ConfigureAwait(false);
        var profile = await toA.WaitForAsync(
            f => f.RequestId == 3001 && f.MsgId == MsgIds.GetProfileRes)
            .ConfigureAwait(false);
        var result = GetProfileRes.Parser.ParseFrom(profile.Payload.ToArray());
        Console.WriteLine($"[demo] 在正确的节点上拿到资料（coins={result.Coins}）");

        Console.WriteLine("[demo] ---- 客户端接线的四条契约 ----");
        Console.WriteLine("[demo] 1. `G2C_RedirectPush`（msg=18023，kind=notify）先于 421，但客户端**不能假设它一定到**：");
        Console.WriteLine("[demo]    旧服务端不发、宿主没配 --node-address、推送在 2 秒内写不完（那时服务端会断开连接）都可能没有它。");
        Console.WriteLine("[demo] 2. 421 的文案里**一定**带节点名；推送里的地址是有则更好（host/port 可能是空）。");
        Console.WriteLine("[demo]    地址缺省时客户端用自己那份节点表连，别把空 host 当成「连本机」。");
        Console.WriteLine("[demo] 3. 重连之后要**重新登录**，不要原样重发旧连接上的请求体：");
        Console.WriteLine("[demo]    离线期间该不该重放由服务端的幂等键（idemToken / IdemKey）判断，客户端只负责带上同一个键。");
        Console.WriteLine("[demo] 4. 503 是「这台不能用了」（失去归属租约），文案里没有地址也不该有：它让你换个节点，不是让你去某个节点。");

        await StopAsync(serverB, serverA).ConfigureAwait(false);
        return 0;
    }

    private static async Task StopAsync(ServerHost b, ServerHost a)
    {
        await b.StopAsync().ConfigureAwait(false);
        await a.StopAsync().ConfigureAwait(false);
    }

    private static ServerHost Start(
        string node, TcpServerTransport transport, Dictionary<string, (string Host, int Port)>? table)
    {
        // 每台宿主持有一份独立的库：真实部署共享同一个库，但那个差异与本 demo 要演示的东西无关。
        var repository = new InMemoryStateRepository<PlayerState>();
        var server = new ServerHost(transport, new ServerOptions
        {
            NodeId = node,
            ClusterNodes = [NodeA, NodeB],
            AnonymousMsgIds = [MsgIds.C2G_LoginRequest],
            ActorFactory = (id, clock) => new PlayerActor(id, repository, clock),
            ResolveRedirect = table is null ? null : target => RedirectWiring.Resolve(table, target),
            RedirectNotice = table is null ? null : RedirectWiring.Notice,
        });
        server.Error += error => Console.WriteLine($"[demo] 宿主异常：{error.Message}");
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        server.StartAsync().GetAwaiter().GetResult();
        return server;
    }

    private static async Task<long> LoginAsync(DemoClient client, string account, int requestId)
    {
        await client.SendAsync(Proto(MsgIds.C2G_LoginRequest, requestId, new C2G_LoginRequest
        {
            Account = account,
            Password = DemoAccounts.DemoPassword,
            ProtocolVersion = MsgIds.ContractVersion,
        })).ConfigureAwait(false);
        var frame = await client.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == requestId).ConfigureAwait(false);
        if (frame.IsError)
            throw new InvalidOperationException($"登录失败：{ErrorPayload.Decode(frame.Payload.Span).Message}");
        return G2C_LoginResponse.Parser.ParseFrom(frame.Payload.ToArray()).PlayerId;
    }

    /// <summary>造一条客户端帧：flags 由号表的 kind 推导，不手写。</summary>
    private static byte[] Proto<T>(int msgId, int requestId, T body) where T : IMessage
        => FrameCodec.ToArray(new Frame(MsgMeta.DefaultFlags(msgId), msgId, requestId, body.ToByteArray()));

    private static void PrintFrame(in Frame frame)
    {
        var what = frame.MsgId switch
        {
            MsgIds.G2C_RedirectPush => "G2C_RedirectPush（重定向推送）",
            MsgIds.GetProfileRes => "G2C_GetProfileRes",
            MsgIds.G2C_LoginResponse => "G2C_LoginResponse",
            _ => "错误应答",
        };
        if (frame.IsError)
        {
            var error = ErrorPayload.Decode(frame.Payload.Span);
            Console.WriteLine($"  msg=0x{frame.MsgId:X4} flags={frame.Flags} req={frame.RequestId} {what}「{error.Message}」code={error.Code}");
            return;
        }

        Console.WriteLine($"  msg=0x{frame.MsgId:X4} flags={frame.Flags} req={frame.RequestId} {what}");
    }

    /// <summary>
    /// 最小客户端：一条 TCP 连接 + 帧编解码。故意不依赖仓库里测试用的那个客户端——
    /// 这份代码是给客户端团队照着抄的，抄到的应该是协议，不是测试脚手架。
    /// </summary>
    private sealed class DemoClient : IAsyncDisposable
    {
        private readonly System.Net.Sockets.TcpClient _tcp;
        private readonly System.Net.Sockets.NetworkStream _stream;
        private byte[] _pending = [];

        private DemoClient(System.Net.Sockets.TcpClient tcp)
        {
            _tcp = tcp;
            _stream = tcp.GetStream();
        }

        public static async Task<DemoClient> ConnectAsync(int port)
        {
            var tcp = new System.Net.Sockets.TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
            return new DemoClient(tcp);
        }

        public async Task SendAsync(byte[] frame)
        {
            await _stream.WriteAsync(frame).ConfigureAwait(false);
            await _stream.FlushAsync().ConfigureAwait(false);
        }

        /// <summary>读一帧；半帧时继续读，绝不做「这次读到的就是这一帧」的假设（TCP 是字节流）。</summary>
        public async Task<Frame> ReadAsync()
        {
            var buffer = new byte[4096];
            while (true)
            {
                if (FrameCodec.TryRead(_pending, out var frame, out int consumed))
                {
                    _pending = _pending[consumed..];
                    return frame;
                }

                int read = await _stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("连接被对端关闭");
                var merged = new byte[_pending.Length + read];
                _pending.CopyTo(merged, 0);
                buffer.AsSpan(0, read).CopyTo(merged.AsSpan(_pending.Length));
                _pending = merged;
            }
        }

        public async Task<Frame> WaitForAsync(Func<Frame, bool> match)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!deadline.IsCancellationRequested)
            {
                var frame = await ReadAsync().ConfigureAwait(false);
                if (match(frame)) return frame;
            }

            throw new TimeoutException("等不到期望的帧");
        }

        public async ValueTask DisposeAsync()
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
            _tcp.Dispose();
        }
    }
}
