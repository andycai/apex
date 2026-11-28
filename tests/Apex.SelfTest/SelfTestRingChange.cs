using System.Net;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Protocol;
using Apex.Routing;
using Apex.Server;
using Apex.Sessions;
using Apex.Transport.Tcp;

namespace Apex.Demo;

/// <summary>
/// [119] 运行期换环：扩容/缩容不用重启，归属立刻按新环判。
///
/// <para>
/// 之前环只在构造期算一次，节点名来自编译期常量表——扩容一次就得重启所有节点，
/// 而重启窗口里「两台机器都认为自己负责同一批玩家」正是归属判定要防的事。
/// </para>
/// <para>
/// 这里钉住三件事：<see cref="PlayerRouter.SetNodes"/> 是幂等的（master 每次重连都推一遍，
/// 不该每次都说「环变了」）、换环之后同一批 uid 的归属真的变了、以及
/// <see cref="ServerHost.UpdateCluster"/> 拒绝用空集合表达「本节点什么都不是」
/// （空集合的语义是「没配置集群」，归属会恒真——那会让被踢出集群的节点把全部玩家认成自己的）。
/// </para>
/// </summary>
internal static class SelfTestRingChange
{
    private static readonly string[] Nodes = ["node-a", "node-b"];

    public static async Task RunAsync()
    {
        RouterAsync();
        TieBreakAsync();
        await HostSwitchAsync().ConfigureAwait(false);
        await SingleNodeAsync().ConfigureAwait(false);
    }

    /// <summary>换环本体的语义：去重、排序、幂等、事件只在该变时触发。</summary>
    private static void RouterAsync()
    {
        var router = new PlayerRouter(["node-b", "node-a", "node-a", "  "], "node-a");
        Check("[119] 节点集合去重排序（空白名字被丢掉）",
            string.Join(",", router.Nodes) == "node-a,node-b", $"（实际 {string.Join(",", router.Nodes)}）");
        CheckEq("[119] 环大小 = 节点数 × 每节点虚拟节点数", router.RingSize,
            PlayerRouter.VirtualNodesPerNode * 2);

        // 节点名两侧空白必须被规范化：它在 --node、--peers、拓扑、节点表里各出现一次，
        // 比较全是 Ordinal，多一个空格就永远不相等——症状是这台机器把全部请求都回 421。
        var padded = new PlayerRouter(["node-a"], "node-a");
        Check("[119] 节点名两侧的空白被规范化（不算新节点）", !padded.SetNodes([" node-a "]),
            $"（环里是 {string.Join(",", padded.Nodes)}）");

        var changes = new List<PlayerRouter.RingChange>();
        router.Changed += change => { lock (changes) changes.Add(change); };

        var sameSet = router.SetNodes(["node-a", "node-b"]);
        Check("[119] 同一份集合重复下发返回 false（master 每次重连都会推）", !sameSet);
        Check("[119] 没变就不发事件（否则日志里全是「环变了」）", changes.Count == 0,
            $"（实际 {changes.Count} 条）");

        var orderOnly = router.SetNodes(["node-b", "node-a"]);
        Check("[119] 只是顺序不同不算变化", !orderOnly && changes.Count == 0, $"（事件 {changes.Count} 条）");

        var grew = router.SetNodes(["node-a", "node-b", "node-c"]);
        Check("[119] 加了节点返回 true", grew);
        CheckEq("[119] 加节点后的环大小", router.RingSize, PlayerRouter.VirtualNodesPerNode * 3);
        CheckEq("[119] 换环事件只发一次", changes.Count, 1);
        var change = changes[0];
        Check("[119] 事件带上了前后两份节点名",
            string.Join(",", change.From) == "node-a,node-b" && string.Join(",", change.To) == "node-a,node-b,node-c",
            $"({string.Join(",", change.From)} → {string.Join(",", change.To)})");
        Check("[119] 事件能直接说出新增与移除的节点",
            string.Join(",", change.Added) == "node-c" && !change.Removed.Any(),
            $"(新增 {string.Join(",", change.Added)} / 移除 {string.Join(",", change.Removed)})");

        // 归属真的会变：这是换环唯一有意义的产出。
        long moved = 0;
        var shrunk = new PlayerRouter(["node-a", "node-b"], "node-a");
        for (long uid = 1; uid <= 2_000; uid++)
            if (router.OwnerOf(uid) != shrunk.OwnerOf(uid))
                moved++;
        Check("[119] 从 3 节点缩到 2 节点会搬走一批玩家（不是全部）", moved is > 0 and < 2_000,
            $"（搬走 {moved}/2000）");
    }

    /// <summary>
    /// 虚拟节点撞哈希时的顺序必须确定：<c>Array.Sort</c> 不稳定，两进程排出的顺序可以不同，
    /// 于是同一批节点在不同机器上算出不同归属——而固定哈希的存在理由就是跨进程一致。
    /// </summary>
    private static void TieBreakAsync()
    {
        var forward = new PlayerRouter(["node-a", "node-b", "node-c", "node-d"], "node-a");
        var reversed = new PlayerRouter(["node-d", "node-c", "node-b", "node-a"], "node-a");
        var mismatched = 0;
        for (long uid = 1; uid <= 500; uid++)
            if (forward.OwnerOf(uid) != reversed.OwnerOf(uid))
                mismatched++;
        Check("[119] 输入顺序不同也算出同一个环（跨进程归属一致的前提）", mismatched == 0,
            $"（不一致 {mismatched}/500）");
    }

    /// <summary>真宿主：环变了之后，同一个会话的请求从 421 变成正常处理，再变回去。</summary>
    private static async Task HostSwitchAsync()
    {
        // 环是算出来的，不写死：找一个归 node-a 的 uid，本节点扮 node-b。
        var probe = new PlayerRouter(Nodes, "node-b");
        long uid = 0;
        for (long candidate = 1; candidate < 5_000; candidate++)
        {
            if (probe.OwnerOf(candidate) != "node-a") continue;
            uid = candidate;
            break;
        }
        if (uid == 0) throw new InvalidOperationException("找不到归 node-a 的 uid（环配置有问题）");

        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            NodeId = "node-b",
            ClusterNodes = Nodes,
        });
        var notices = new List<string>();
        host.Notice += text => { lock (notices) notices.Add(text); };
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.AddCoinsReq, new Holder(host, uid), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        using var client = new FrameClient(transport.BoundPort);
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);
        var login = await client.ReadAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        Check("[119] 登录不受归属影响（闸门在请求上，不在登录上）", !login.IsError, $"(msgId={login.MsgId})");

        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);
        var rejected = await client.ReadAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        var first = ErrorPayload.Decode(rejected.Payload.Span);
        Check("[119] 换环之前这个 uid 归 node-a，本节点回 421",
            rejected.IsError && first.Code == ErrorCodes.WrongNode, $"(code={first.Code})");

        // 缩到只剩本节点：同一批玩家立刻归本节点。
        var changed = host.UpdateCluster(["node-b"]);
        Check("[119] 换环成功", changed);
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 3, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);
        var served = await client.ReadAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        Check("[119] 换环之后同一个会话的请求直接处理（不用重连、不用重启）",
            !served.IsError && served.MsgId == MsgIds.AddCoinsRes, $"(msgId={served.MsgId}, error={served.IsError})");

        Check("[119] 换环在日志里留下可读的一行", notices.Any(n =>
                n.Contains("[placement] 环已更新", StringComparison.Ordinal) && n.Contains("在环里：是", StringComparison.Ordinal)),
            $"（notice={string.Join(" | ", notices)}）");

        var again = host.UpdateCluster(["node-b"]);
        Check("[119] 重复下发同一份集合不算变化", !again);
        CheckEq("[119] 重复下发不会多打日志",
            notices.Count(n => n.Contains("[placement] 环已更新", StringComparison.Ordinal)), 1);

        // 再把 node-a 加回来：玩家又归别人了，同一个会话立刻开始收到 421。
        host.UpdateCluster(Nodes);
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 4, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);
        var back = await client.ReadAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        Check("[119] 加回节点后同一个会话立刻按新环被判给别人",
            back.IsError && ErrorPayload.Decode(back.Payload.Span).Code == ErrorCodes.WrongNode,
            $"(error={back.IsError})");

        // 空集合是「没配置集群」的意思，不能用它表达「本节点什么都不是」。
        var emptyRejected = false;
        try { host.UpdateCluster([]); }
        catch (ArgumentException ex) { emptyRejected = ex.Message.Contains("空集合", StringComparison.Ordinal); }
        Check("[119] 空集合被拒绝（否则被踢出集群的节点会把所有玩家认成自己的）", emptyRejected);

        // NodeId 只有空白 + 空集群：判空若用原始值，会得到「Ownership 非空 + 环空 + Self 非空」，
        // 而空环的语义是归属恒真。这条在构造期就该炸，而不是等第一帧请求进来才发现。
        await using var blankSelf = new ServerHost(new TcpServerTransport(IPAddress.Loopback, 0),
            new ServerOptions { NodeId = "  " });
        Check("[119] 只有空白的 NodeId 被当成「没有名字」，不留下「有 Self 但环是空的」这种 fail-open",
            blankSelf.Ownership is null);

        // 只有空白项的集合 Count 不为 0、但规范化之后是空环——同一个 fail-open，走另一条路进来。
        var blankRejected = false;
        try { host.UpdateCluster(["  ", "\t"]); }
        catch (ArgumentException ex) { blankRejected = ex.Message.Contains("空集合", StringComparison.Ordinal); }
        Check("[119] 只有空白项的集合也被拒绝（Count 不为 0，环却是空的）", blankRejected);

        // 反方向：给了环却说不出自己是谁。规范化后 self 为 null，若还建 PlayerRouter，
        // 它的 Self 就是 null，而 IsOwnedHere 在 Self 为 null 时恒真——整台机器把全部玩家认成自己的。
        var namelessRejected = false;
        try
        {
            await using var nameless = new ServerHost(new TcpServerTransport(IPAddress.Loopback, 0),
                new ServerOptions { NodeId = "  ", ClusterNodes = ["node-a", "node-b"] });
        }
        catch (ArgumentException ex)
        {
            namelessRejected = ex.ParamName == "options"
                && ex.Message.Contains("本机名", StringComparison.Ordinal);
        }
        Check("[119] 给了 ClusterNodes 却没有可用的 NodeId 时拒绝构造（否则归属恒真）", namelessRejected);
    }

    /// <summary>单节点部署没有环：换环请求是空操作，但要说出来（静默 no-op 会被当成生效）。</summary>
    private static async Task SingleNodeAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var host = new ServerHost(transport, new ServerOptions { NodeId = null });
        var notices = new List<string>();
        host.Notice += text => { lock (notices) notices.Add(text); };
        await host.StartAsync().ConfigureAwait(false);
        var changed = host.UpdateCluster(["node-a", "node-b"]);
        Check("[119] 单节点部署的换环请求是空操作", !changed);
        Check("[119] 单节点部署的换环请求留下了一行说明",
            notices.Any(n => n.Contains("单节点部署没有环", StringComparison.Ordinal)),
            $"（notice={string.Join(" | ", notices)}）");
    }

    private sealed class Holder(ServerHost host, long uid) : MessageHandlerBase<AddCoinsReq>
    {
        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
        {
            host.CompleteLogin(session, uid);
            return new ValueTask<object?>(new AddCoinsRes { Coins = 1 });
        }
    }

    private static void Check(string label, bool ok, string detail = "") => SelfTestSuite.Check(label, ok, detail);

    private static void CheckEq(string label, long actual, long expected)
        => SelfTestSuite.CheckEq(label, actual, expected);
}
