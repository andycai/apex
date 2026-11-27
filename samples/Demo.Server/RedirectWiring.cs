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
    /// <summary>
    /// 解析一条 <c>--node-address 节点名=主机:端口</c>。
    /// <para>
    /// 写在这个库里而不是宿主的 <c>Program.cs</c> 里，是为了让自测能直接测它——
    /// 解析器（IPv6 方括号、端口越界、重复节点名）是最容易被手敲错的地方，
    /// 而它一旦写错，表现是「配了地址却只推节点名」，没有任何信号。
    /// </para>
    /// <para>参数错误一律抛 <see cref="ArgumentException"/>（<c>ParamName = "args"</c>）：宿主会翻成一句话 + 退出码 2。</para>
    /// </summary>
    public static void ParseAddress(IDictionary<string, (string Host, int Port)> into, string text)
    {
        ArgumentNullException.ThrowIfNull(into);
        int eq = text.IndexOf('=');
        int colon = text.LastIndexOf(':');
        if (eq <= 0 || colon <= eq + 1)
            throw new ArgumentException(
                $"--node-address 要写成 节点名=主机:端口（例如 node-2=10.0.0.2:7102）：{text}", "args");

        // 去空白：`--node-address " node-1=10.0.0.1:7101"` 存成 " node-1" 会让它永远拼不上
        // 拓扑里的节点名，表现为「配了却拿不到地址」——又是一种没有信号的失败。
        string node = text[..eq].Trim();
        string host = text[(eq + 1)..colon].Trim();
        // IPv6 字面量习惯写成 [::1]：剥掉方括号再存，别把括号推给客户端。
        if (host.Length >= 2 && host[0] == '[' && host[^1] == ']')
            host = host[1..^1];
        // 主机名以冒号结尾说明这个「地址」没写端口（`n=fe80::1` 会被 LastIndexOf 切成
        // host="fe80:"、port=1）：静默猜一个端口比报错危险得多。
        if (host.EndsWith(':'))
            throw new ArgumentException(
                $"--node-address 缺端口，IPv6 要写成 节点名=[地址]:端口：{text}", "args");
        if (node.Length == 0)
            throw new ArgumentException($"--node-address 缺节点名：{text}", "args");
        if (host.Length == 0)
            throw new ArgumentException($"--node-address 缺主机名：{text}", "args");
        if (!int.TryParse(text[(colon + 1)..], out int port) || port is <= 0 or > 65535)
            throw new ArgumentException($"--node-address 的端口需要 1..65535：{text}", "args");
        // 同一个节点给两次是手误，不是「后者覆盖前者」——覆盖会让第一份静默消失。
        if (!into.TryAdd(node, (host, port)))
            throw new ArgumentException($"--node-address 里节点「{node}」给了两次：{text}", "args");
    }

    /// <summary>
    /// 按**出现次数**核对 <c>--node-address</c>：宿主那个 <c>for (i = 0; i + 1 &lt; args.Length; i++)</c>
    /// 循环读不到末尾孤立的开关，不核对的话结果就是「没有地址表」，运维侧一点信号都没有。
    /// <para>按次数比，不按「有没有条目」：`--node-address n1=… --node-address` 时循环看不到最后一项。</para>
    /// </summary>
    public static void EnsureAddressArgs(IReadOnlyList<string> args, IReadOnlyDictionary<string, (string Host, int Port)> table)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(table);
        int given = 0;
        foreach (var arg in args)
        {
            // `--node-address=节点名=主机:端口` 这种带等号的写法，宿主那个循环和这里的计数
            // 都看不见它：检查通过、地址表为空，正好是这条防线要消灭的「配了却拿不到地址」。
            if (arg.StartsWith("--node-address=", StringComparison.Ordinal))
                throw new ArgumentException(
                    $"--node-address 要用空格分隔的写法（--node-address 节点名=主机:端口）：{arg}", "args");
            if (arg == "--node-address")
                given++;
        }
        if (given != table.Count)
            throw new ArgumentException(
                $"--node-address 缺少值：出现了 {given} 次但只读到 {table.Count} 条，要写成 节点名=主机:端口", "args");
    }
}
