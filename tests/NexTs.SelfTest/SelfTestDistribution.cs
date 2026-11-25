using NexTs.Actors;
using NexTs.Distribution;

namespace NexTs.Demo;

/// <summary>
/// 位置透明的语义断言（Plan 03 §3.1）。
///
/// <para>
/// 这一组全部是「失败要响」的断言：跨服没配置时，四个接口都必须明确拒绝，
/// 而不是悄悄当成本地、悄悄返回空、悄悄丢掉结果。跨服事故的根因几乎都是
/// 这三件事之一——所以默认实现的行为比功能本身更值得钉住。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task DistributionAsync()
    {
        LocalOwnershipIsDefault();
        TopologyOwnershipRejectsUnknown();
        await CrossServerDefaultsFailLoudlyAsync().ConfigureAwait(false);
        OwnershipMatchesGeneratedTopology();
    }

    private static void LocalOwnershipIsDefault()
    {
        var local = new LocalOwnership();
        Check("[74] 单服：任何种类都归本机", local.IsOwnedLocally("player") && local.IsOwnedLocally("room"));
        Check("[74] 单服：查询归属返回 null 而不是编一个节点名",
            local.ZoneOfKind("player") is null && local.NodeOfKind("player") is null);
    }

    private static void TopologyOwnershipRejectsUnknown()
    {
        // 假拓扑：player 归 z1，arena 归 z2。
        var zones = new Dictionary<string, string> { ["player"] = "z1", ["arena"] = "z2" };
        var nodes = new Dictionary<string, string> { ["player"] = "node-1", ["arena"] = "node-9" };
        var ownership = new TopologyOwnership(
            "z1",
            kind => zones.TryGetValue(kind, out var z) ? z : null,
            kind => nodes.TryGetValue(kind, out var n) ? n : null);

        Check("[74] 本 zone 的种类算本地", ownership.IsOwnedLocally("player"));
        Check("[74] 别的 zone 的种类不算本地", !ownership.IsOwnedLocally("arena"));
        // 未登记必须是 false：true 会让两台机器同时以为自己是主人。
        Check("[74] 未登记的种类不算本地（宁可失败，不要两台都写）", !ownership.IsOwnedLocally("guild"));
        Check("[74] 未登记的种类 zone 为 null", ownership.ZoneOfKind("guild") is null);
    }

    private static void OwnershipMatchesGeneratedTopology()
    {
        // 生成物来自 proto/topology.json，是编译期常量；这里只是确认接线没接反。
        var ownership = new TopologyOwnership(Topology.LocalZone, Topology.ZoneOfKind, Topology.NodeOfKind);
        foreach (var kind in Topology.Kinds)
            Check($"[74] topology.json 里的 {kind} 归属与生成本地判定一致",
                ownership.IsOwnedLocally(kind) == Topology.IsLocalKind(kind));
    }

    private static async Task CrossServerDefaultsFailLoudlyAsync()
    {
        var endpoints = new NoRemoteEndpoints();
        Check("[74] 单服：解不出任何远端地址（而不是退回本机）",
            !endpoints.TryResolve("node-9", out var address) && !address.IsValid);

        Exception? callError = null;
        try
        {
            await UnavailableCrossServerCall.Instance.CallAsync(
                new CrossServerRequest("node-9", 18001, 1, ReadOnlyMemory<byte>.Empty), CancellationToken.None);
        }
        catch (Exception ex) { callError = ex; }
        Check("[74] 没有跨服通道时调用明确抛错（不是回一个空应答）",
            callError is NotSupportedException, $"({callError?.GetType().Name ?? "没抛"})");

        Exception? settleError = null;
        try
        {
            await RejectingRemoteSettlement.Instance.ApplyAsync(
                new RemoteSettlement("arena", 7001, 1, 18002, ReadOnlyMemory<byte>.Empty), CancellationToken.None);
        }
        catch (Exception ex) { settleError = ex; }
        Check("[74] 没有结算入口时明确拒绝（不把来历不明的结果写进库）",
            settleError is NotSupportedException, $"({settleError?.GetType().Name ?? "没抛"})");

        // 地址格式是运维唯一会手抄的东西：端口越界要当场判无效，不能等到连接超时。
        Check("[74] 端口 0 的地址判为无效", !new EndpointAddress("10.0.0.1", 0).IsValid);
        Check("[74] 正常地址有效且可打印", new EndpointAddress("10.0.0.1", 9000) is { IsValid: true } a
                                          && a.ToString() == "10.0.0.1:9000");
    }
}
