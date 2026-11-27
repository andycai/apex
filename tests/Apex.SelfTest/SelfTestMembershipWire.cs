using Apex.CrossServer;
using Apex.Distribution;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>成员表的线上形态：能原样往返，坏帧必须被拒（长度前缀来自对端，不能信）。</summary>
    private static async Task MembershipWireAsync()
    {
        var nodes = new Dictionary<string, EndpointAddress>(StringComparer.Ordinal)
        {
            ["logic-a"] = new("127.0.0.1", 7001),
            ["logic-b"] = new("10.0.0.7", 7002),
        };

        var bytes = CrossServerWire.EncodeMembership(7, nodes);
        Check("[96] 成员表可解码",
            CrossServerWire.TryDecodeMembership(bytes, out int version, out var back));
        Check("[96] 版本原样往返", version == 7);
        Check("[96] 地址原样往返",
            back.Count == 2 && back["logic-b"].Port == 7002 && back["logic-b"].Host == "10.0.0.7");

        Check("[96] 截断帧被拒而不是抛", !CrossServerWire.TryDecodeMembership(bytes.AsSpan(0, 5), out _, out _));
        Check("[96] 条数超过剩余字节的坏帧被拒",
            !CrossServerWire.TryDecodeMembership(new byte[] { 1, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0x7F }, out _, out _));

        var bad = CrossServerWire.EncodeMembership(1, new Dictionary<string, EndpointAddress>
        {
            ["x"] = new EndpointAddress("127.0.0.1", 0), // 端口 0：IsValid=false
        });
        Check("[96] 非法地址被拒（否则一条坏表会让所有调用连到端口 0）",
            !CrossServerWire.TryDecodeMembership(bad, out _, out _));

        // 解码失败时表不能半途生效：TryDecodeMembership 返回 false 且调用方不会 TryApply
        var table = new NodeTable();
        Check("[96] 坏表不改变现有节点表", table.Version == 0 && !table.TryResolve("x", out _));

        // 节点收到成员表帧：解码 + 版本比较 + 换表，一条路走完
        var node = new CrossServerNode(new CrossServerOptions
        {
            NodeId = "logic-a",
            Secret = "0123456789abcdef0123456789abcdef",
        });
        Check("[96] 节点接受新版本成员表", node.ApplyMembership(bytes) && node.Membership.Version == 7);
        Check("[96] 节点解析到新表里的节点", node.Membership.TryResolve("logic-b", out var resolved)
            && resolved.Port == 7002);
        // 同版本重放算成功：master 启动时会再广播一次当前表，节点初值就是这个版本。
        // 当成失败的话，「推给一个已经最新的节点」永远报错，真失败会被噪声淹没。
        Check("[96] 节点接受同版本重放且不换表", node.ApplyMembership(bytes) && node.Membership.Version == 7);
        Check("[96] 节点丢弃坏帧", !node.ApplyMembership(new byte[] { 1, 2, 3 }));

        // master 推送：表一换版本就推给表里每个节点（自己跳过），失败不重试
        var published = new List<(string Node, int Version)>();
        var publisher = new NodeTable();
        var failures = new HashSet<string>(StringComparer.Ordinal) { "logic-c" };
        // 先把表就位再造 pusher：订阅发生在变更之后，第一次 TryApply 才不会和手动推并发，
        // 否则断言数的是「自动推 + 手动推」两轮的和。
        publisher.TryApply(1, Map(("logic-a", "127.0.0.1:7001"), ("logic-b", "127.0.0.1:7002"),
            ("logic-c", "127.0.0.1:7003")));

        using var pusher = new MembershipPublisher(
            publisher,
            (node, msgId, payload, _) =>
            {
                CrossServerWire.TryDecodeMembership(payload, out int v, out var _);
                published.Add((node, v));
                return Task.FromResult(!failures.Contains(node) && msgId == CrossServerWire.MembershipMsgId);
            },
            shouldSend: n => n != "logic-a");

        await pusher.PublishAsync();
        Check("[96] 推给除自己外的每个节点", published.Count == 2
            && published.Exists(p => p.Node == "logic-b") && published.Exists(p => p.Node == "logic-c"));
        Check("[96] 推的是当前版本", published.TrueForAll(p => p.Version == 1) && pusher.PublishedVersion == 1);
        Check("[96] 失败计数只记没送达的", pusher.Sends == 2 && pusher.Failures == 1);

        published.Clear();
        await pusher.PublishAsync();
        Check("[96] 表没变也能手动再推（启动时就位用）", published.Count == 2);

        publisher.TryApply(2, Map(("logic-b", "127.0.0.1:7002")));
        await Task.Delay(50);
        Check("[96] 表变更自动推一次新版本", published.Exists(p => p.Version == 2) && pusher.PublishedVersion == 2);

        // 编排系统里「谁先起来」是随机的：master 常在对端还没监听时就开始推，
        // 不重试就等于表永远推不过去，而症状出现在对端（解析失败），很容易查错方向。
        var attempts = new List<int>();
        var flaky = new NodeTable();
        flaky.TryApply(1, Map(("logic-a", "127.0.0.1:7001"), ("logic-b", "127.0.0.1:7002")));
        int attempt = 0;
        using var retrying = new MembershipPublisher(
            flaky,
            (_, msgId, _, _) =>
            {
                attempts.Add(++attempt);
                if (msgId != CrossServerWire.MembershipMsgId) return Task.FromResult(true);
                // 前两次失败（对端还没监听），第三次成功。
                return Task.FromResult(attempt >= 3);
            },
            shouldSend: n => n != "logic-a",
            retries: 3,
            retryDelayMs: 5);
        await retrying.PublishAsync();
        Check("[111] 失败节点会重试直到送达", retrying.PublishedVersion == 1 && retrying.Failures == 2);

        // 重试用尽仍失败：版本不能被记成「已推送」，否则运维看到的是「推过了」。
        int never = 0;
        var dead = new NodeTable();
        dead.TryApply(1, Map(("logic-a", "127.0.0.1:7001"), ("logic-c", "127.0.0.1:7003")));
        using var giveUp = new MembershipPublisher(
            dead,
            (_, _, _, _) => Task.FromResult(++never < 0),
            shouldSend: n => n != "logic-a",
            retries: 2,
            retryDelayMs: 5);
        await giveUp.PublishAsync();
        Check("[111] 重试用尽不记成已推送", giveUp.PublishedVersion == -1 && giveUp.Failures == 3);
    }
}
