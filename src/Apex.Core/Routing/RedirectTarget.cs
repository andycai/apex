namespace Apex.Routing;

/// <summary>
/// 「这个玩家不归我」的重定向目标：节点名 + 可选的连接地址。
///
/// <para>
/// 之前这条信息只有一句人话（「该玩家归节点 node-2，请重连」），客户端能做的只有
/// 回登录页重新走一遍 DNS——它不知道 node-2 在哪，甚至不知道它是不是另一个进程。
/// 把节点名与地址分开，是因为它们来自不同地方：节点名是
/// <see cref="PlayerRouter.OwnerOf"/> 算出来的（拓扑 + uid 环，编译期已知），
/// 地址是部署事实（哪台机器、哪个端口），只有运维知道。
/// </para>
///
/// <para>
/// 地址允许为空：多节点部署但没配地址表时，至少节点名还能进日志与客户端提示，
/// 比丢掉整条信息强。<see cref="HasAddress"/> 用来区分这两种情况。
/// </para>
///
/// <para>
/// 刻意不带租约任期。<see cref="Apex.Routing.ClusterLeaseKeeper.Term"/> 是服务端
/// fencing 用的（「拿到更大任期的写者才有权写」），客户端拿到它没有任何用处；
/// 而且本节点根本不知道 <em>别人</em> 的任期——任期是本机租约记录里的字段。
/// 把它塞进重定向消息只会给将来的人一个错误暗示：以为客户端能据此判断谁是正统。
/// </para>
/// </summary>
public readonly record struct RedirectTarget(string? Node, string? Host = null, int Port = 0)
{
    /// <summary>是否有可直接连接的地址。没有时客户端只能退回「回登录页重来」。</summary>
    public bool HasAddress => !string.IsNullOrEmpty(Host) && Port is > 0 and <= 65535;

    /// <summary>
    /// 给人看的形状：有地址时带地址，没有时只有节点名。
    /// IPv6 要补回方括号——`node-1（::1:7101）` 分不清端口从哪开始，而这句话是给人照着连的。
    /// <see cref="Node"/> 是可空的（record struct 总有 `default`）：宿主漏填时退化成空节点名，
    /// 而不是在拼字符串时抛 `NullReferenceException`。
    /// </summary>
    public override string ToString()
    {
        var name = Node ?? string.Empty;
        if (!HasAddress) return name;
        var host = Host!;
        if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";
        return $"{name}（{host}:{Port}）";
    }
}
