using System;
using System.Net;

namespace Apex.Transport;

/// <summary>
/// 明文监听的闸门：绑到非环回地址、又没有加密的入口，必须由部署方一次性显式承认。
///
/// <para>
/// 这条闸门挡的是「默认值最省事」这种失败方式，而不是仇人：框架里所有传输的地址参数
/// 都接受 <see cref="IPAddress.Any"/>，而把 <c>127.0.0.1</c> 换成 <c>0.0.0.0</c>
/// 只改一个词——改完编译通过、自测照过、流量全裸。凭据、推送、玩家状态都在里面，
/// 而这件事在日志里<b>不会留下任何痕迹</b>，因为从服务端视角看它工作得非常好。
/// </para>
/// <para>
/// 环回直接放行：本机回环不经过任何网络，没有可窃听的路径。
/// 公网/内网地址上的明文只有在两种情况下成立——TLS 由本端处理（<c>encrypted</c>），
/// 或者加密由本端之外的一跳负责（可信代理、受控内网、加密隧道），后者无法从代码里观察到，
/// 所以只能由人显式声明。
/// </para>
/// </summary>
public static class PlaintextBinding
{
    /// <summary>
    /// 启动前调用。不满足条件时抛 <see cref="InvalidOperationException"/>，
    /// 消息里带具体补救办法——拒绝启动但不说怎么改，最可能的结局是被注释掉。
    /// </summary>
    /// <param name="endPoint">即将监听的地址。</param>
    /// <param name="encrypted">本条传输自己是否做了加密（TCP 有 TLS = true；WS/KCP 恒为 false）。</param>
    /// <param name="declared">部署方是否已显式承认「加密由本端之外负责」。</param>
    /// <param name="transport">传输名，进消息。</param>
    /// <param name="remedy">该传输专属的补救办法。</param>
    public static void EnsureAllowed(
        IPEndPoint endPoint, bool encrypted, bool declared, string transport, string remedy)
    {
        ArgumentNullException.ThrowIfNull(endPoint);

        if (encrypted || declared || IPAddress.IsLoopback(endPoint.Address)) return;

        throw new InvalidOperationException(
            $"{transport} 在 {endPoint} 上明文监听，且没有声明这是有意为之。" +
            "这样起来只会得到一条「凭据与游戏流量都能被完整读走」的入口，" +
            "而服务端自己看不出任何异常。补救办法：" + remedy);
    }
}
