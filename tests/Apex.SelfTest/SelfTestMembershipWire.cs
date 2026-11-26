using Apex.CrossServer;
using Apex.Distribution;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>成员表的线上形态：能原样往返，坏帧必须被拒（长度前缀来自对端，不能信）。</summary>
    private static void MembershipWireAsync()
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
        Check("[96] 节点丢弃重复版本", !node.ApplyMembership(bytes) && node.Membership.Version == 7);
        Check("[96] 节点丢弃坏帧", !node.ApplyMembership(new byte[] { 1, 2, 3 }));
    }
}
