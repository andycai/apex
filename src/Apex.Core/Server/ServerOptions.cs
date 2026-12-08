using Apex.Actors;
using Apex.Battle;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Routing;
using Apex.Rpc;
using Apex.Security;
using Apex.Sessions;
using Apex.Time;

namespace Apex.Server;

public sealed class ServerOptions
{
    public TimeSpan RpcTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 帧长度上限，**读与写两侧共用**：超过它的入站帧按畸形帧处理，
    /// 超过它的出站帧在编码时抛 <see cref="InvalidOperationException"/>（不会发出去让对端断连）。
    /// 实际生效值是它与连接声明的 <see cref="Transport.IConnection.MaxFrameSize"/> 的较小者——
    /// KCP 的可靠消息上限（约 148 KB）比这里的默认值小得多，推送超过它的帧会在本端就被拒。
    /// </summary>
    public int MaxFrameSize { get; init; } = FrameCodec.DefaultMaxFrameSize;
    public bool AutoPong { get; init; } = true;

    /// <summary>
    /// 不传则服务端不带 Actor 层（纯无状态转发也能用）。
    /// 第二个参数就是 <see cref="Clock"/>：容器把时钟递给工厂，而不是让工厂自己去取——
    /// 忘了传就是「Actor 盖的时间戳来自另一个钟」，空闲回收会静默失效或提前开火。
    /// </summary>
    public Func<ActorId, IClock, IActor>? ActorFactory { get; init; }

    /// <summary>空闲 Actor 回收时间；到期会先 flush 再移除。</summary>
    public TimeSpan ActorIdleTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 同时驻留的 Actor 上限，0 = 不限。超限时按「最久没活动」退休空闲实例。
    /// 不配这一项时，一个能打开任意多玩家档的服务端是否 OOM 取决于扫街速度与内存预算的运气。
    /// </summary>
    public int ActorMaxCount { get; init; }

    /// <summary>
    /// 一条消息在 Actor 里待多久算「卡住」（默认 30s）。看门狗按它的三分之一扫描，
    /// 点名时带 ActorId + 消息类型 + 时长。
    /// <para>
    /// 不要为了「少刷日志」把它调大：卡死本来就该是罕见的，罕见事件值得报得早。
    /// 真正的长任务（一次全服结算）应该在 handler 里切块，而不是靠放宽这个阈值来掩盖。
    /// </para>
    /// </summary>
    public TimeSpan ActorStuckThreshold { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 节点级在途 handler 上限（0 = 不限，默认 0）。超限的请求直接回 503，<b>不排队</b>。
    /// <para>
    /// 为什么需要它：单连接有 lane 上限、整机有连接上限，但「所有连接加起来有多少个 handler 在跑」
    /// 没有任何闸门。一次慢查询就能让线程池与 Actor 邮箱一起被填满，症状是「全服都在超时」，
    /// 而不是「某个接口慢」。这里拒绝的那部分请求是可重试的，代价远小于整体雪崩。
    /// </para>
    /// </summary>
    public int MaxConcurrentHandlers { get; init; }

    /// <summary>每轮停服等待原消费链的上限；超时抛错并保留 Actor，调用方可重试。</summary>
    public TimeSpan ShutdownDrainTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>每条连接的入站队列上限；写满说明对端发得比处理快，断链而不是无限缓冲。</summary>
    public int InboundQueueCapacity { get; init; } = 1024;

    /// <summary>
    /// 每条连接入站队列的字节上限（帧数之外的第二道闸）。
    /// 只数帧数拦不住「1024 个满尺寸帧」：<see cref="MaxFrameSize"/> 放宽到 1MB 时，
    /// 一条连接就能让服务端为它留 1GB。默认 8MB ≈ 正常客户端几十秒的积压量。
    /// </summary>
    public long InboundQueueBytes { get; init; } = 8L * 1024 * 1024;

    /// <summary>同时在线连接上限；超过直接拒连。</summary>
    public int MaxConnections { get; init; } = 1024;

    /// <summary>
    /// 每条连接的出站推送队列容量（帧数）。<see cref="TimeSpan.Zero"/> 无关——这是帧数不是时长。
    /// <para>
    /// 256 帧 ≈ 200 人联盟广播频率下几秒的积压量：短时抖动（GC、切网）吸收得下，
    /// 真正卡死的连接几秒内就会开始丢帧并出现在 <c>apex.push.dropped</c> 上。
    /// 调大会把“掉帧”换成“内存”，并不会让卡死的连接恢复。
    /// </para>
    /// </summary>
    public int PushQueueCapacity { get; init; } = 256;

    /// <summary>战斗票表的容量。5000 在线、每人每秒 1 场、5 分钟有效期 → 峰值约 25 万，按需调。</summary>
    public int BattleTicketCapacity { get; init; } = BattleTicketStore.DefaultCapacity;

    /// <summary>
    /// 审计落地端（只追加）。null = 不配，这时候运维动作照旧可做，但不会留下任何记录，
    /// <see cref="AuditLog.Enabled"/> 会是 false——启动日志应该把这件事说出来。
    /// </summary>
    public IAuditSink? AuditSink { get; init; }

    /// <summary>
    /// 一次合并写的字节上限。放队列里攒的帧拼进同一段 buffer 再一次 <c>SendAsync</c>。
    /// 太小（等于单帧）就退化成每帧一次系统调用；太大则小消息的投递延迟变长。
    /// 16 KB 大约相当于几十条典型状态推送。
    /// </summary>
    public int PushBatchBytes { get; init; } = 16 * 1024;

    /// <summary>
    /// 连接必须在这么久之内完成认证，否则断开并归还名额。<see cref="TimeSpan.Zero"/> = 关闭。
    ///
    /// 存在的理由：名额是连接建立时就占的，认证发生在之后。没有这个截止时间，
    /// 一批「连上就不说话」的半开连接就能把 MaxConnections 吃满，把真玩家挡在门外，
    /// 而唯一信号是一条 Notice 文本。
    /// </summary>
    public TimeSpan UnauthenticatedTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 一帧只收到一部分、且之后再也没有新字节，最多让它停这么久。<see cref="TimeSpan.Zero"/> = 关闭。
    /// 字节上限拦的是「半包很大」，拦不住「半包很小但永远不补齐」——那是最便宜的资源占用方式。
    /// </summary>
    public TimeSpan PartialFrameTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 已认证连接的空闲超时：这么久没收到任何字节就断开。<see cref="TimeSpan.Zero"/> = 关闭。
    /// <para>
    /// 只由「收到数据」刷新（<c>Session.LastActiveUtc</c>），代理层的 keepalive 不算——
    /// 否则探活会把一条早已死掉的连接一直续命。客户端心跳间隔 5s，默认 60s 是 12 倍余量。
    /// 拔网线、进程被杀这类断法不会发 FIN，只能靠这个数把名额与内存收回来。
    /// </para>
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 未认证连接的独立名额上限；<c>0</c>（默认）= 自动取 <see cref="MaxConnections"/> 的 10%（至少 1）。
    /// <para>
    /// 独立名额的理由：只连不登录的连接（扫描器、半开 TCP）不该吃掉 MaxConnections 的全部名额，
    /// 否则「不认证 15s 就断」只是把攻击窗口压到 15s——攻击者靠足够多的并发连接照样能把表占满，
    /// 让真玩家登不进来。只读这些名额的连接在认证成功时立刻把它换回普通名额。
    /// </para>
    /// <para>
    /// 但它必须容得下「同时正在登录」的正常流量：断网恢复、停服重启后的重连风暴里，
    /// 几十个真客户端会同时处于未认证状态。按百分比算的小值（小服务上是 1）会把这种风暴
    /// 变成“一律拒绝”，而拒绝看起来和“服务器入口坏了”一模一样。
    /// </para>
    /// </summary>
    public int MaxUnauthenticatedConnections { get; init; }

    /// <summary>
    /// 一帧交给传输的截止时间；<see cref="TimeSpan.Zero"/> = 不给，只认调用方的 ct。
    /// <para>
    /// 没有它，一个只连不读的对端（TCP 窗口满）会让 <c>SendAsync</c> 永远不返回，
    /// 这条连接的发送闸一直被占着——广播方、心跳回包、错误回包全排在它后面，
    /// 一条死连接就能拖住整台服务器的推送。超时即断开该连接：死的是对端，不该是服务端。
    /// </para>
    /// </summary>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 顶号时先推给旧连接的那一帧（uid -> Frame）；返回 null 或留空 = 只断开、不推送。
    /// <para>
    /// core 不认识业务消息（<c>G2C_LoginPush</c> 属于契约层），所以这一帧由宿主提供。
    /// 必须「先推再断」：直接关连接，客户端只会看到一次断线，把它当成网络抖动自动重连，
    /// 于是两台设备来回互踢——而玩家看到的只是「一直在重连」。
    /// </para>
    /// </summary>
    public Func<long, Frame>? DuplicateLoginNotice { get; init; }

    /// <summary>
    /// 同账号再次登录时把旧连接踢掉（顶号）。默认关：关着时同一账号允许多条连接共存
    /// ——自测与内部工具靠它压同一个玩家的 actor，行为与改动前一致。
    /// <para>
    /// 线上应当打开：两条连接都「活着」时，旧连接仍带着 UserId、仍能通过鉴权，
    /// 而 <c>Players</c> 指向新连接，两边各写一半状态。打开后与
    /// <see cref="DuplicateLoginNotice"/> 配合：先推通知再断。
    /// </para>
    /// </summary>
    public bool KickDuplicateLogins { get; init; }

    /// <summary>
    /// 节点名 → 可连接的地址。只有「该玩家归别的节点」这条拒绝路径会用到。
    /// <para>
    /// 节点名是算出来的（拓扑 + uid 环），地址是部署事实，两者本来就来自不同的地方，
    /// 所以不塞进拓扑表：换台机器不该重新生成拓扑代码。
    /// 返回 null 或没配这个钩子，都退化成「只知道节点名」——与改动前完全一致。
    /// </para>
    /// <para>
    /// 返回值的 <c>Node</c> 一律被忽略：节点名是路由算出来的权威归属，钩子只提供地址。
    /// 填了别的名字会让客户端被指向一台并不拥有这个号的机器，所以这里不留情面。
    /// </para>
    /// </summary>
    public Func<string, RedirectTarget?>? ResolveRedirect { get; init; }

    /// <summary>
    /// 把重定向目标变成一帧推给客户端。<see cref="ResolveRedirect"/> 给出什么、
    /// 客户端认哪种消息形状，都是业务的事，框架不规定。
    /// <para>
    /// 单独一帧、而不是塞进 <c>ErrorPayload</c> 的文本里：错误载荷的布局是
    /// <c>[Code][UTF8 文本]</c>，4 字节之后整段都被当成文本读，往中间插结构化字段
    /// 等于让旧客户端把二进制当人话显示。新增一条号表里的推送则天然向后兼容——
    /// 旧客户端不认识这个号，丢掉就是了，421 照样到达。
    /// </para>
    /// <para>
    /// null = 不发这一帧。<b>但不等于「与改动前逐字节一致」</b>：只要宿主还配了
    /// <see cref="ResolveRedirect"/>，421 的文本就会带上地址。真正的「逐字节一致」条件是
    /// 两个钩子都不配、或解析不出地址。
    /// </para>
    /// </summary>
    public Func<RedirectTarget, Frame>? RedirectNotice { get; init; }

    /// <summary>扫查上述截止时间的周期。与业务无关，只是「多久发现一次」。</summary>
    public TimeSpan ConnectionSweepInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 跨节点登录占位的共享仓储；null = 只做进程内顶号（旧行为）。
    /// <para>
    /// 给它的理由：进程内的 <see cref="PlayerSessionRegistry"/> 答不了「同一账号在别的节点上是否也登录着」，
    /// 于是两台机器各登一次就有两条会话、两份状态。给了共享库之后，登录会写一条带 TTL 的占位，
    /// 后登的那台拿到更大的 term，先登的那台在校验时把本地会话踢掉。
    /// </para>
    /// </summary>
    public IStateRepository<Sessions.LoginClaim>? LoginClaims { get; init; }

    /// <summary>
    /// 多久校验一次「我的占位还是我的」。发现窗口就是它——顶号不是实时的，
    /// 但读者应该知道这个数字：窗口内两条连接可能都在。
    /// </summary>
    public TimeSpan LoginClaimInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 未认证名额的实际生效值：显式配了就用配置，没配取 MaxConnections 的 25%（至少 <see cref="MinUnauthenticatedConnections"/>）。
    /// 下限的意义：百分比在小服务上会退化到 1，而重连风暴里同时处于登录中的真客户端远不止一个。
    /// 上限永远是 MaxConnections 本身，所以不会把表留空。
    /// </summary>
    internal const int MinUnauthenticatedConnections = 32;

    internal int EffectiveUnauthenticatedConnections =>
        MaxUnauthenticatedConnections > 0
            ? Math.Min(MaxUnauthenticatedConnections, MaxConnections)
            : Math.Min(MaxConnections, Math.Max(MinUnauthenticatedConnections, MaxConnections / 4));

    /// <summary>
    /// 未认证连接只允许发这些消息（通常只有登录）。
    /// 默认开启：没有它，任何连上来的客户端都能直接发业务消息，
    /// 身份只能靠 handler 自觉检查——只要漏一处就是越权。
    /// </summary>
    public bool RequireAuthentication { get; init; } = true;

    /// <summary>未认证时可以发的 MsgId。忘配置的表现是登录请求自己也被拦，立刻可见。</summary>
    public IReadOnlyCollection<int> AnonymousMsgIds { get; init; } = Array.Empty<int>();

    /// <summary>
    /// 允许在同一个连接上并行执行的 MsgId（只读类请求）。空 = 全部串行。
    /// <para>
    /// 只放<b>不改状态</b>的请求：登录后客户端常一口气发 5–8 个拉取，串行时一个慢查询
    /// 会把后面全堵住，而这些请求彼此没有顺序依赖。写类必须串行，否则同一连接上
    /// 「刚读到的余额」与「刚写下的余额」会互相覆盖。
    /// </para>
    /// </summary>
    public IReadOnlyCollection<int> ConcurrentLaneMsgIds { get; init; } = Array.Empty<int>();

    /// <summary>单连接同时执行的只读请求上限。默认 4：再多只是把慢查询的排队搬到内存里。</summary>
    public int MaxLaneConcurrency { get; init; } = 4;

    /// <summary>
    /// 按用途配额：MsgId → 令牌桶。默认空 = 不受配额限制。
    /// <para>
    /// 与 <see cref="MessagesPerSecondPerConnection"/> 互补：那个防「一条连接刷屏」，
    /// 这个防「一个玩法被刷」。值来自契约（<c>msg_id.json</c> 的 <c>quota</c>），
    /// 不写死在业务代码里——改配额该被评审。
    /// </para>
    /// </summary>
    public IReadOnlyDictionary<int, MessageQuota> MessageQuotas { get; init; }
        = new Dictionary<int, MessageQuota>();

    /// <summary>
    /// 本端同时支持的协议版本区间；<c>null</c> = 不做协议版本闸。
    ///
    /// 默认 null 而不是精确匹配：框架不知道业务的契约版本，凭空造一个默认值
    /// 只会让「忘了配」表现成「所有客户端版本不符」。
    /// </summary>
    public ProtocolRange? Protocol { get; init; }

    /// <summary>
    /// 消息号 → 最小协议版本（由号表的 since 推导）。空表 = 所有消息对所有版本可用。
    /// </summary>
    public IReadOnlyDictionary<int, int> MessageMinProtocol { get; init; } =
        new Dictionary<int, int>();

    /// <summary>
    /// 消息 → 必需权限。空 = 不做权限判断（旧行为）。
    ///
    /// 存在的理由：认证只回答「你是谁」，不回答「你能干什么」。没有这一层，
    /// 任何登录成功的玩家都能调管理侧接口（广播、发币、改配置），而这类越权
    /// 不会报错、不会报警，只会被利用。
    /// 权限由登录流程授予（见 <c>Session.GrantPermission</c>），来源必须是
    /// 服务端可信数据（令牌里的 uid 映射出来的角色），不能是客户端自报的账号名。
    /// </summary>
    public IReadOnlyDictionary<int, string> MessagePermissions { get; init; } =
        new Dictionary<int, string>();

    /// <summary>
    /// 每条连接每秒允许的消息数（令牌桶）；0 = 不限。
    /// 默认值给的是「正常客户端不会碰到，刷子一眼被拦」的量级。
    /// </summary>
    public double MessagesPerSecondPerConnection { get; init; } = 100;

    /// <summary>允许的突发帧数；默认允许 1 秒的额度一次性用掉。</summary>
    public int MessageBurst { get; init; }

    /// <summary>
    /// 同 (uid, MsgId, RequestId) 的去重窗口；<see cref="TimeSpan.Zero"/> = 关闭。
    /// 客户端超时重发在移动端是常态，没有这一层重发就真的执行两次。
    /// </summary>
    public TimeSpan RequestDeduplicationWindow { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>去重表上限；重放窗口有限，不追全历史。</summary>
    public int RequestDeduplicationCapacity { get; init; } = 8192;

    /// <summary>
    /// 跨实例的玩家级去重表（IdemToken 那一半）；null = 只用本进程的表。
    /// <para>
    /// 给它的理由：进程内的表答不了「这条请求是不是已经在别的节点上执行过」。玩家重连
    /// 落到另一台机器后重发，两台各自执行一次——对经济操作就是双倍发币。连接内去重
    /// （没带 IdemToken 的那些）永远留在本地：它按 <c>ConnectionId</c> 作用域，跨进程共享没有意义。
    /// </para>
    /// <para>
    /// 注意：它和本地表共用同一个开关——<c>RequestDeduplicationWindow = Zero</c> 是「去重关闭」，
    /// 那时这张共享表也不会被查（没有人会想要「本地关、远端开」这种半开状态）。
    /// </para>
    /// </summary>
    public IPlayerDedupeStore? PlayerDedupe { get; init; }

    /// <summary>
    /// 跨实例的 uid→连接分布表；null = 不记录（旧行为）。
    /// 它只服务「这个 uid 现在挂在哪」，不是登录归属的权威——归属由 <see cref="LoginClaims"/> 裁决。
    /// 所以写失败只发 <see cref="Notice"/>，不影响登录应答。
    /// </summary>
    public IPlayerBindingStore? PlayerBindings { get; init; }

    /// <summary>
    /// 跨实例的按用途配额表；null = 按连接计（旧行为）。
    /// 未认证请求（uid=0）仍走进程内配额：登录就该被限速，不能按 uid 合并。
    /// </summary>
    public IQuotaStore? Quotas { get; init; }

    /// <summary>
    /// 会话票有效期。登录成功时签一张，断线重连拿它静默重登。
    /// 默认 7 天：要跨过「用户睡一觉」与「手机上切个网」；再长就该重新授权了。
    /// 必须小于 <c>SignedToken</c> 的有效期上限，否则签发时会直接抛错。
    /// </summary>
    public TimeSpan SessionTicketLifetime { get; init; } = TimeSpan.FromDays(7);

    /// <summary>
    /// 本节点名。与 <see cref="ClusterNodes"/> 一起启用「玩家归属」判定：已登录的连接如果
    /// 其 uid 归别的节点，请求一律回 <see cref="ErrorCodes.WrongNode"/>，不在本节点执行。
    /// 不传 = 单机部署，不判归属（默认行为不变）。
    /// </summary>
    public string? NodeId { get; init; }

    /// <summary>集群里的全部节点名（含本节点）。只有 <see cref="NodeId"/> 时等价于单节点集群。</summary>
    public IReadOnlyList<string> ClusterNodes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 本节点不负责的玩家请求转给 owner 节点（见 <see cref="Apex.Distribution.ICrossServerForwarder"/>）。
    /// null = 只回 <see cref="ErrorCodes.WrongNode"/> 让客户端重连（默认，行为不变）。
    /// </summary>
    public Apex.Distribution.ICrossServerForwarder? Forwarder { get; init; }

    /// <summary>
    /// 跨服通道的观测源（典型实现是 <c>CrossServerNode</c>），断连与验签拒绝从这里来。
    /// <para>
    /// **它是独立的一个口子，不是从 <see cref="Forwarder"/> 上顺手取的**：转发表（<c>CrossServerForwarder</c>）
    /// 只包着出站的客户端，入站那一半的断连、验签拒绝、连接数在节点对象上。早先把「装转发表」
    /// 当成「装观测源」，结果是生产里一个数都看不到——自测里那个既转发又观测的假对象永远不会存在。
    /// </para>
    /// <para>
    /// 不传时退回「转发表要是也实现了观测接口就用它」，为的是不让既有的合并实现失效。
    /// </para>
    /// </summary>
    public Apex.Distribution.IMeshObservability? MeshObservability { get; init; }

    /// <summary>
    /// 「本进程现在还该不该服务自己名下的玩家」的运行时闸门，典型实现是
    /// <see cref="ClusterLeaseKeeper"/>。为 null 时只剩 <see cref="PlayerRouter"/> 的静态判定。
    /// <para>
    /// 两条闸门管的是不同问题：路由回答「按节点名该不该归我」，它假定节点集合与自己都还活着；
    /// 这一层回答「我还算这个节点吗」。少了后者时，一次分区就能让两台机器都算出「归我」并同时写。
    /// 闸门为 false 时拒绝的理由用 <see cref="ErrorCodes.WrongNode"/>：客户端该做的是重连到别人，
    /// 而不是在本节点上换个玩法——重试在这里没有意义（租约只会在别的进程手里）。
    /// </para>
    /// </summary>
    public IOwnershipGuard? OwnershipGuard { get; init; }


    /// <summary>
    /// 框架内所有时间读取的唯一入口（限速窗口、去重窗口、Actor 空闲回收）。
    /// 不传用系统时钟；传 <see cref="ManualClock"/> 就能把"过了两分钟"变成一次函数调用。
    /// </summary>
    public IClock Clock { get; init; } = SystemClock.Instance;
}
