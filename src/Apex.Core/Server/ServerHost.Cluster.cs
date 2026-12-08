using Apex.Routing;

namespace Apex.Server;

public sealed partial class ServerHost
{
    /// <summary>
    /// 运行期换环：节点集合变了（扩容、缩容、下线）时调用，之后<strong>立刻</strong>按新环判归属。
    /// <para>
    /// 为什么需要它：环是在构造期按 <see cref="ServerOptions.ClusterNodes"/> 算死的，而那些名字来自
    /// 编译期常量表。扩容一次就得重启所有节点——重启本身不贵，贵的是「重启窗口里两台机器都认为自己
    /// 负责同一批玩家」，以及「新节点上线后没有人把老节点手上的玩家交出去」。
    /// </para>
    /// <para>
    /// 换环不等于迁移：状态在共享库里，换环只是让新主人开始接、旧主人开始回
    /// <see cref="ErrorCodes.WrongNode"/>。所以这条命令是安全的，而它省掉的是「全部重启」。
    /// </para>
    /// <para>
    /// 拒绝空集合：空集合在本类里的语义是「没配置集群」（归属恒真）。用它表达「我们什么都不是」
    /// 会让一台被踢出集群的节点把全部玩家都认成自己的——正是这个功能要防的事。
    /// </para>
    /// </summary>
    /// <returns>节点集合是否真的变了（同一份集合重复下发返回 false）。</returns>
    public bool UpdateCluster(IReadOnlyList<string> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (Ownership is not { } router)
        {
            Notify("[placement] 单节点部署没有环，忽略换环请求");
            return false;
        }

        // 判空要对**规范化之后**的集合判：SetNodes 会 Trim 并丢掉空白项，
        // 所以 ["  "] / ["", ""] 在 Count 上不是空、在环里是空。放到规范化之后才判，
        // 才不会出现「守卫没拦住、环变空、OwnerOf 恒 null、归属恒真」的 fail-open。
        if (!nodes.Any(n => !string.IsNullOrWhiteSpace(n)))
            throw new ArgumentException(
                "空节点集合不能用来表示「本节点什么都不是」：空集合的语义是「没配置集群」，归属会恒为真，" +
                "被踢出集群的节点会把全部玩家都认成自己的。要从环里摘掉本节点，就把集合设成剩下的节点。",
                nameof(nodes));

        var changed = router.SetNodes(nodes);
        if (!changed)
            return false;

        var self = router.Self;
        // 用环里的名字判，不用入参：入参可能带空白项，判断与真正生效的环必须同源。
        // Ownership 非空 ⟹ 构造期已经要求 self 可判定（见 ctor 的两条守卫），所以这里不写
        // 「self 为空就当拥有」——那种兜底正是这道闸门被悄悄打开时的形状。
        var owns = self is not null && router.Nodes.Contains(self, StringComparer.Ordinal);
        Notify(
            $"[placement] 环已更新：{string.Join(",", router.Nodes)}；本机「{self ?? "?"}」在环里：{(owns ? "是" : "否——本节点不再拥有任何玩家，请求会全部回 421")}");
        return changed;
    }

    /// <summary>玩家归属判定；未配置 <see cref="ServerOptions.NodeId"/> 时为 null。</summary>
    public PlayerRouter? Ownership { get; }

    /// <summary>
    /// 转发的接收方。装配得比 <see cref="ServerOptions.Forwarder"/> 晚是常态：
    /// 跨服客户端要等节点起来、成员表就位才能建，而构造函数早就跑完了。
    /// 所以这里既可 init、也可运行期设置——null 表示「不转发，只回 WrongNode」。
    /// </summary>
    public Apex.Distribution.ICrossServerForwarder? Forwarder
    {
        get => Volatile.Read(ref _forwarder);
        set => Interlocked.Exchange(ref _forwarder, value);
    }

    /// <summary>
    /// 换观测源：先退订旧的再订阅新的，同一个对象重复设置不重复订阅
    /// （重复订阅的后果是每断一条链路打两行日志、计数翻倍）。
    /// </summary>
    public Apex.Distribution.IMeshObservability? MeshObservability
    {
        get => Volatile.Read(ref _mesh);
        set => AttachMesh(value);
    }

    /// <summary>
    /// 换观测源。setter 与 <see cref="DisposeCoreAsync"/> 并发时由 <c>_meshGate</c> 排序：
    /// 没有它，两个线程可以一个订阅新的、一个退订旧的，最后订阅泄漏在已释放的宿主上。
    /// </summary>
    private void AttachMesh(Apex.Distribution.IMeshObservability? next)
    {
        lock (_meshGate)
        {
            var previous = _mesh;
            if (ReferenceEquals(previous, next)) return;
            // 已释放之后只允许「退订」：拒绝的是新装，不是拆除——把这两个混在一起，
            // 释放在退订那一步自己就被拒了，订阅就永久留在已释放的宿主上。
            if (_disposed && next is not null)
            {
                // 静默忽略会让调用方以为装上了；说一句才有机会发现装配顺序错了。
                Notify("[mesh] 宿主已释放，不再接受观测源（这次设置被忽略）");
                return;
            }
            if (previous is not null) previous.LinkClosed -= OnMeshLinkClosed;
            _mesh = next;
            if (next is not null) next.LinkClosed += OnMeshLinkClosed;
        }
    }

    /// <summary>
    /// 跨服链路断了。没有订阅者的话，「对端说连不上、本端一点动静都没有」——
    /// 所以框架自己当这个消费者：进日志、进计数、进事件，三者都不拦。
    /// </summary>
    private void OnMeshLinkClosed(string remoteNode, string reason)
    {
        var peer = string.IsNullOrEmpty(remoteNode) ? "（未报名的对端）" : remoteNode;
        // 已释放的宿主不再产出日志与事件：那之后没有任何东西会消费它们，
        // 而订阅者集合可能已经销毁——往里投递只会在别人的收尾流程里炸一下。
        if (Volatile.Read(ref _disposed)) return;
        // 先记账再观测、每条观测各自兜底：这段代码声称的是「进日志、进计数、进事件，三者都不拦」。
        // 原来 Notice 在 try 之外、计数之前，订阅者一抛就同时丢掉「这次断连的账」和所有事件订阅者；
        // 而多播委托遇到第一个抛异常的订阅者就停，后面的永远收不到——一个坏的观测订阅者
        // 不该决定别人的观测是否发生（同 CrossServerNode.RaiseConnectionClosed）。
        Interlocked.Increment(ref _meshClosesObserved);
        Say($"[mesh] 与节点「{peer}」的链路关闭：{reason}");
        if (MeshLinkClosed is { } handlers)
        {
            foreach (var one in handlers.GetInvocationList())
            {
                try { ((Action<string, string>)one)(remoteNode, reason); }
                catch (Exception ex) { Say($"[mesh] 宿主订阅者处理「{peer}」断连时抛出异常：{ex.Message}"); }
            }
        }

        // 日志也是一条观测通道：走同一个出口，兜底与计数都不重复实现。
        void Say(string line) => Notify(line);
    }

    /// <summary>宿主自己的跨服断连处理（框架已经记过日志与计数，这里只做业务反应）。</summary>
    public event Action<string, string>? MeshLinkClosed;

    private long _meshClosesObserved;

    /// <summary>
    /// 框架自己观察到的跨服断连次数。
    /// <para>
    /// 它与对端的 <c>MeshStats.Closes</c> **不是同一个口径**：观测源在装配之前或卸下之后发生的关闭，
    /// 这里数不到，而对端数得到。所以两个数的差是一个「装配之前的那段盲区」，不是错误；
    /// 装配好之后两者应当同步增长，不同步才是信号。
    /// </para>
    /// </summary>
    public long MeshClosesObserved => Interlocked.Read(ref _meshClosesObserved);

    /// <summary>
    /// 读一次计数快照。只读：给 /healthz、周期日志与告警用，不提供任何写入口。
    /// 各计数各自读，所以不保证同一瞬间的原子快照，但每个数本身都是准的。
    /// <para>
    /// 跨服那四个数与其余计数**来自两个不同时刻**（先读 <see cref="ServerMetrics"/>，再问观测源）。
    /// 所以不要拿它们的比例做判断：把两个时刻的数贴进同一个结构是为了少一次往返，不是为了让它们互相对齐。
    /// </para>
    /// </summary>
    public ServerCounters Snapshot()
    {
        var counters = _metrics.Snapshot();
        // 跨服那四个数只有观测源读得到：不把 MeshStats 塞进 ServerMetrics（那层不该知道网络），在这里贴上去。
        var mesh = Volatile.Read(ref _mesh);
        if (mesh is null) return counters with { MeshAttached = false };
        var m = mesh.Snapshot();
        return counters with
        {
            MeshAttached = true,
            MeshLinks = m.Links,
            MeshCloses = m.Closes,
            MeshFrameRejects = m.FrameRejects,
            MeshCloseFaults = m.CloseHandlerFaults,
            MeshConnectionRejects = m.ConnectionRejects,
        };
    }
}
