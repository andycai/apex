using Apex.Demo.Proto;
using Google.Protobuf;
using Apex.Protocol;
using Apex.Routing;

namespace Apex.Demo;

/// <summary>
/// 把「玩家归别的节点」这件事接成线上能用的形状：节点名 → 目标，目标 → 一帧通知。
/// <para>
/// 放在库里而不是宿主的 <c>Program.cs</c> 里，是为了让自测用的就是生产用的那一份映射。
/// 自测自己写一份 lambda 时，宿主把 <c>Port</c> 丢了也照样全绿——那种断言测的是自测自己。
/// </para>
/// </summary>
public static class RedirectWiring
{
    /// <summary>
    /// 按运维给的地址表解析节点地址。表里没有这个节点（或没有 <c>--node-address</c>）时
    /// 只带节点名：客户端至少能知道「不是你连错了机器」。
    /// </summary>
    public static RedirectTarget Resolve(
        IReadOnlyDictionary<string, (string Host, int Port)> table, string node)
        => table.TryGetValue(node, out var addr)
            ? new RedirectTarget(node, addr.Host, addr.Port)
            : new RedirectTarget(node);

    /// <summary>
    /// 目标 → <c>G2C_RedirectPush</c>。
    /// <para>
    /// 两个字段都不能是 null（protobuf 拒绝 null 字符串，异常会被框架的 try/catch 吞掉，
    /// 表现成「配了推送却没有推送」）；端口用 <see cref="RedirectTarget.HasAddress"/> 的口径收敛，
    /// 越界值当「没有地址」而不是塞一个客户端连不上的端口。
    /// </para>
    /// </summary>
    public static Frame Notice(RedirectTarget target)
        => new(FrameFlags.Notify, MsgIds.G2C_RedirectPush, 0,
            new G2C_RedirectPush
            {
                Node = target.Node ?? string.Empty,
                Host = target.HasAddress ? target.Host! : string.Empty,
                Port = target.HasAddress ? (uint)target.Port : 0,
            }.ToByteArray());
}
