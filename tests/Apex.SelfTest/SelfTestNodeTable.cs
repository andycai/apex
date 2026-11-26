using Apex.CrossServer;
using Apex.Distribution;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>
    /// 运行期节点表：master 下发的表必须「版本更大才生效」。
    /// 乱序到达的旧表如果被当成新表，刚下线的节点会复活，请求就会打到已停的机器上。
    /// </summary>
    private static void NodeTableAsync()
    {
        var table = new NodeTable();
        int changes = 0;
        table.Changed += _ => changes++;

        Check("[95] 空表时解析失败（还没收到下发）", !table.TryResolve("logic-a", out _));

        Check("[95] 收到第一份表", table.TryApply(1, Map(
            ("logic-a", "127.0.0.1:7001"), ("logic-b", "127.0.0.1:7002"))));
        Check("[95] 解析到下发地址", table.TryResolve("logic-a", out var a)
            && a.Port == 7001 && table.Count == 2 && table.Version == 1);

        Check("[95] 同版本重复下发被丢弃", !table.TryApply(1, Map(("logic-c", "127.0.0.1:7003"))));
        Check("[95] 旧版本被丢弃，表不变", !table.TryApply(0, Map()) && table.Version == 1 && table.Count == 2);

        Check("[95] 新版本整表替换", table.TryApply(2, Map(("logic-b", "127.0.0.1:7002"))));
        Check("[95] 被移出的节点不再可解析（下线不靠超时靠表）", !table.TryResolve("logic-a", out _));
        Check("[95] 版本与变更事件各记一次", table.Version == 2 && changes == 2);

        // 它是 IEndpointResolver：客户端零改动即可换成运行期表
        IEndpointResolver resolver = table;
        Check("[95] 可直接当 IEndpointResolver 用", resolver.TryResolve("logic-b", out var b) && b.Port == 7002);
    }

    private static Dictionary<string, EndpointAddress> Map(params (string Node, string Address)[] items)
    {
        var map = new Dictionary<string, EndpointAddress>(StringComparer.Ordinal);
        foreach (var (node, address) in items)
        {
            var parts = address.Split(':');
            map[node] = new EndpointAddress(parts[0], int.Parse(parts[1]));
        }
        return map;
    }
}
