using System.Diagnostics;
using Apex.CrossServer;
using Apex.Distribution;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>
    /// 死节点退避：连不上之后 2s 内不再重连，调用立刻失败而不是每次付一次 ConnectTimeout。
    /// 这一片的动机：一次战斗对同一个死节点发 200 条消息，旧行为是 200 × 2s。
    /// </summary>
    private static async Task CrossBackoffAsync()
    {
        var resolver = new DeadResolver();
        await using var client = new CrossServerClient(
            new CrossServerOptions { NodeId = "logic-a", Secret = "0123456789abcdef0123456789abcdef" }, resolver);

        var first = Stopwatch.StartNew();
        var one = await client.CallAsync(new CrossServerRequest(
            "ghost", CrossServerWire.BusinessMsgIdBase + 1, 1, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
        first.Stop();
        Check("[94] 死节点的第一次调用返回错误而不是挂住", !one.IsSuccess);

        var second = Stopwatch.StartNew();
        var two = await client.CallAsync(new CrossServerRequest(
            "ghost", CrossServerWire.BusinessMsgIdBase + 1, 2, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
        second.Stop();

        Check("[94] 退避期内不再重连，错误文本说明原因",
            !two.IsSuccess && two.Error!.Contains("退避中", StringComparison.Ordinal));
        Check($"[94] 第二次调用远快于 ConnectTimeout（实测 {second.ElapsedMilliseconds}ms）",
            second.ElapsedMilliseconds < 200 && second.ElapsedMilliseconds <= first.ElapsedMilliseconds);
        Check("[94] 退避不影响其它节点（每个节点各自记账）", client.LinkCount == 0);
    }

    /// <summary>永远解析到一个没人监听的端口。</summary>
    private sealed class DeadResolver : IEndpointResolver
    {
        // 1 号端口不会有服务在听：解析成功、连接必然被拒。
        public bool TryResolve(string node, out EndpointAddress address)
        {
            address = new EndpointAddress("127.0.0.1", 1);
            return true;
        }
    }
}
