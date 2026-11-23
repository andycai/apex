// 自测片段 —— 玩家归属路由（[46]）。
//
// 归属判定的意义：ActorSystem 是单进程容器。同一个 uid 在两台机器上各起一个 Actor，
// 就是两份可写的余额，靠 Mongo 版本号互撞来「发现」——那时损失已经发生了。
// 网关先按 uid 算一次归属，玩家就只在一个地方活跃。

using System.Net;
using System.Text;
using NexTs.Actors;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Persistence;
using NexTs.Protocol;
using NexTs.Routing;
using NexTs.Server;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

internal static partial class Program
{
    private static async Task PlayerRoutingAsync()
    {
        // ① 哈希算法本身是契约：换算法等于给全网玩家搬家一次，跨进程不稳定等于归属不成立。
        //    期望值不是「跑一遍看它输出什么」，而是按 FNV-1a 规格另写一份实现算出来的。
        CheckHex("[46] 环位置哈希的已知取值（跨进程稳定）", PlayerRouter.HashOf("a#0"), 0x87484091u);

        var ring = new PlayerRouter(new[] { "a", "b", "c" });
        CheckEq("[46] uid=42 的归属与独立实现一致", ring.OwnerOf(42), "a");
        CheckEq("[46] uid=7 的归属与独立实现一致", ring.OwnerOf(7), "c");
        CheckEq("[46] uid=1000 的归属与独立实现一致", ring.OwnerOf(1000), "a");

        // ② 同一 uid 永远同一个节点：这是归属唯一的功能性要求
        var stable = true;
        for (var i = 0; i < 1000 && stable; i++) stable = ring.OwnerOf(42) == "a";
        Check("[46] 同一 uid 反复判定得到同一节点", stable);

        // ③ 扩展集群：只该搬走新节点收回的那一段，不能全员重判
        var keys = Enumerable.Range(1, 2000).Select(i => (long)i).ToArray();
        var before = keys.Select(ring.OwnerOf).ToArray();
        var grown = new PlayerRouter(new[] { "a", "b", "c", "d" });
        var after = keys.Select(grown.OwnerOf).ToArray();
        var moved = keys.Where((_, i) => before[i] != after[i]).Count();
        var ratio = moved / (double)keys.Length;
        // 4 个节点下期望 1/4；160 个虚拟节点允许它在 0.2~0.32 之间摆动。
        Check($"[46] 加一台节点只搬走约 1/4 的键（实测 {ratio:P1}）", ratio is > 0.20 and < 0.32,
            $"(moved={moved}/{keys.Length})");

        // ④ 缩容：只有被删节点自己的键移动，其余玩家一个都不该动
        var shrunk = new PlayerRouter(new[] { "a", "b" });
        var shrunkAfter = keys.Select(shrunk.OwnerOf).ToArray();
        var wrong = 0;
        for (var i = 0; i < keys.Length; i++)
            if (before[i] != "c" && shrunkAfter[i] != before[i]) wrong++;
        CheckEq("[46] 删掉 c 之后，原本不归 c 的键一个都没动", wrong, 0);
        Check("[46] 原本归 c 的键确实被剩下两台接走",
            keys.Where((_, i) => before[i] == "c").All(k => shrunk.OwnerOf(k) is "a" or "b"));

        // ⑤ 没配置集群 = 单机部署，不该被自己的闸门挡住
        var empty = new PlayerRouter(Array.Empty<string>(), "a");
        Check("[46] 空集群时不做归属判定", empty.OwnerOf(42) is null && empty.IsOwnedHere(42));
        Check("[46] 未配 Self 时判归属恒真", new PlayerRouter(new[] { "a", "b" }).IsOwnedHere(42));
        CheckEq("[46] 重复与空白节点名被去重", new PlayerRouter(new[] { "a", "a", " ", "b" }).Nodes.Count, 2);

        // ⑥ 服务端闸门：登录是匿名的（uid 还是 0），业务消息才是判定的对象
        await RoutingGateAsync().ConfigureAwait(false);
    }

    private static async Task RoutingGateAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var notices = new List<string>();
        var server = new ServerHost(transport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            NodeId = "b",
            ClusterNodes = new[] { "a", "b" },
            ActorFactory = (id, clock) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), clock),
        });
        server.Notice += text => { lock (notices) notices.Add(text); };
        server.Serializers.RegisterAll();
        server.Router.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);

        FrameClient? foreign = null;
        FrameClient? home = null;
        try
        {
            var router = server.Ownership!;
            // 账号名 -> uid 是示例宿主的稳定哈希；按归属挑两个账号，而不是假定某个 uid 落在哪
            var foreignAccount = Enumerable.Range(0, 500)
                .Select(i => $"route-away-{i}")
                .First(a => router.OwnerOf(DemoUids.Of(a)) == "a");
            var homeAccount = Enumerable.Range(0, 500)
                .Select(i => $"route-home-{i}")
                .First(a => router.OwnerOf(DemoUids.Of(a)) == "b");

            // 登录本身是匿名的，所以落在错误节点上也会成功——这正是需要下一道闸门的地方
            foreign = new FrameClient(transport.BoundPort);
            await foreign.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred(foreignAccount))).ConfigureAwait(false);
            var foreignLogin = await foreign.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "foreign login").ConfigureAwait(false);
            var foreignSession = G2C_LoginResponse.Parser.ParseFrom(foreignLogin.Payload.ToArray());
            Check("[46] 非归属节点上的登录仍然成功（登录是匿名的）",
                foreignSession.Session.Length > 0 && foreignSession.PlayerId == DemoUids.Of(foreignAccount),
                $"(session={foreignSession.Session.Length}B uid={foreignSession.PlayerId})");

            await foreign.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2,
                new AddCoinsReq { Delta = 5, IdemKey = "route-foreign-1" })).ConfigureAwait(false);
            var rejected = await TryWaitForAsync(foreign, f => f.IsError && f.RequestId == 2)
                .ConfigureAwait(false);
            Check("[46] 非归属节点的业务请求被拒", rejected is not null);
            CheckEq("[46] 拒绝码是 WrongNode（客户端据此重连到 owner）",
                rejected is null ? -1 : RemoteErrorCodeOf(rejected.Value.Payload), ErrorCodes.WrongNode);
            var text = rejected is null
                ? ""
                : Encoding.UTF8.GetString(rejected.Value.Payload.Span[4..]);
            Check("[46] 拒绝文本里指明 owner 节点", text.Contains("a"), $"({text})");

            // 归属本节点的玩家：闸门不能把正常功能一起关掉
            home = new FrameClient(transport.BoundPort);
            await home.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred(homeAccount))).ConfigureAwait(false);
            await home.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "home login")
                .ConfigureAwait(false);
            await home.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2,
                new AddCoinsReq { Delta = 5, IdemKey = "route-home-1" })).ConfigureAwait(false);
            var applied = await home.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 2, "home add coins").ConfigureAwait(false);
            var result = AddCoinsRes.Parser.ParseFrom(applied.Payload.ToArray());
            Check("[46] 归属本节点的玩家照常执行", result.Code == 0 && result.Coins == 5, $"(code={result.Code} coins={result.Coins})");
        }
        finally
        {
            foreign?.Dispose();
            home?.Dispose();
            await server.DisposeAsync().ConfigureAwait(false);
        }

        // ⑦ 配错的节点名必须当场炸：静默当成「不判归属」等于这道闸门不存在
        var threw = false;
        try
        {
            _ = new ServerHost(new TcpServerTransport(IPAddress.Loopback, 0), new ServerOptions
            {
                NodeId = "c",
                ClusterNodes = new[] { "a", "b" },
            });
        }
        catch (ArgumentException) { threw = true; }
        Check("[46] NodeId 不在 ClusterNodes 里时构造抛错", threw);

        // ⑧ 未配置 NodeId 时行为不变（既有部署的回归）
        await using var plain = new ServerHost(new TcpServerTransport(IPAddress.Loopback, 0));
        Check("[46] 未配置 NodeId 时不建归属闸门", plain.Ownership is null);
    }

    private static void CheckHex(string label, uint actual, uint expected)
        => Check(label, actual == expected, $"(预期 0x{expected:X8}，实际 0x{actual:X8})");
}
