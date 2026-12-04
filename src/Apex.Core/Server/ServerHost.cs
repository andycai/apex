using System.Buffers.Binary;
using System.Collections.Concurrent;
using Apex.Actors;
using Apex.Battle;
using Apex.Diagnostics;
using Apex.HotReload;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Push;
using Apex.Routing;
using Apex.Rpc;
using Apex.Security;
using Apex.Sessions;
using Apex.Time;
using Apex.Transport;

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

/// <summary>把序列化、路由、RPC、中间件、热更、传输层组装起来。</summary>
public sealed class ServerHost : ITransportSink, IAsyncDisposable, ISessionAuthenticator
{
    private readonly ITransport _transport;
    private readonly ServerOptions _options;
    private readonly InFlightGate _inFlight;
    private readonly ConcurrentDictionary<long, Session> _sessions = new();
    private readonly ServerMetrics _metrics = new();
    private readonly object _stopGate = new();
    private readonly HashSet<Task> _consumptions = new();
    private volatile bool _stopping;
    private bool _inputClosed;
    private Session[]? _stoppingSessions;
    private Task? _draining;
    private Task? _stopTask;
    private CancellationTokenSource? _sweepCts;
    private Task? _sweep;
    private CancellationTokenSource? _claimCts;
    private Task? _claimSweep;
    private readonly LoginClaimRegistry? _claims;
    private readonly ConcurrentDictionary<long, LoginClaimEntry> _myClaims = new();
    // 同一账号的占位写入必须按登录顺序排队：否则「先登录那条连接的慢写入」可能后落库，
    // 用更大的号把刚登录的新连接顶掉——两条都以为自己是最新一代，下一轮校验必然误踢一条。
    private readonly ConcurrentDictionary<long, Task> _claimChain = new();
    private Task? _disposeTask;
    private MiddlewarePipeline _pipeline = null!;
    private readonly HashSet<int> _anonymousMsgIds;
    private readonly HashSet<int>? _concurrentLaneMsgIds;
    private readonly Dictionary<int, MessageQuota> _quotas;
    private readonly IReadOnlyDictionary<int, int> _messageMinProtocol;
    private readonly RequestDeduplicator? _dedupe;
    private readonly IPlayerDedupeStore? _playerDedupe;
    private readonly IPlayerBindingStore? _bindings;
    private readonly IQuotaStore? _quotaStore;
    private readonly PlayerRouter? _ownership;
    private Apex.Distribution.ICrossServerForwarder? _forwarder;
    private Apex.Distribution.IMeshObservability? _mesh;
    private readonly object _meshGate = new();
    private bool _disposed;

    /// <summary>当前生效的配置。handler 要取时钟与会话票有效期时只能从这里读。</summary>
    public ServerOptions Options => _options;

    public SerializerRegistry Serializers { get; } = new();
    public MessageRouter Router { get; }
    public List<IMessageMiddleware> Middlewares { get; } = new();
    public HotReloadHost HotReload { get; }

    /// <summary>按 ActorId 串行的状态层；未配置 ActorFactory 时为 null。</summary>
    public ActorSystem? Actors { get; }

    /// <summary>uid -> 当前连接，用于推送与断线重连。</summary>
    public PlayerSessionRegistry Players { get; }

    /// <summary>进程内推送分组的订阅表（guild / alliance / zone / channel）。</summary>
    public PushGroups Push { get; }

    /// <summary>
    /// 战斗票：服务端签发种子 + 一次性兑换。战斗规则本身属于业务，框架只负责
    /// 「种子不能由客户端挑」与「一个种子只能交一份结果」这两件与公平相关的事。
    /// </summary>
    public BattleTicketStore BattleTickets { get; }

    /// <summary>运维审计。谁在什么时候踢了谁、封了谁——只能追加，不能改也不能删。</summary>
    public AuditLog Audit { get; }

    /// <summary>向推送组广播。编码一次、多连接共享。</summary>
    public PushBroadcaster Broadcaster { get; }

    /// <summary>
    /// 组装期服务表。生成器按 handler / 热更模块的构造参数从这里取依赖，
    /// 所以「这条消息需要什么」写在构造函数签名上，而不是藏在对 <see cref="Session"/> 的调用里。
    /// 框架自带的那几项在构造时已登记；宿主自有的服务在 <c>RegisterGenerated()</c> 之前 Add。
    /// </summary>
    public ServerServices Services { get; }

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

    /// <summary>
    /// 是否已开始摘流。编排系统（/healthz、负载均衡）据此把本节点从池里摘掉，
    /// 而不是等传输层真的关掉——这中间那几个 RTT 正是「新连接打到正在退出的进程上」的窗口。
    /// </summary>
    public bool IsDraining => _stopping;

    /// <summary>
    /// 摘流：只置标志，不停传输也不排空。给编排系统一个观察窗（先让探针回 503、让负载均衡
    /// 把节点摘掉），随后再调 <see cref="StopAsync"/> 停传输并排空。重复调用无副作用。
    /// 摘流期间已经连上的连接照常收发：砍掉它们等于把正在玩的人踢下线，那不是停机，是事故。
    /// </summary>
    public void BeginDraining()
    {
        lock (_stopGate) _stopping = true;
    }

    public event Action<Exception>? Error;

    /// <summary>
    /// 预期内的拒绝（连接超限、慢消费者被踢）。它们不是程序缺陷，但运维必须看得见。
    /// 和 <see cref="Error"/> 分开：混在一起时，告警要么被正常拒绝刷爆，要么把真异常一起降级。
    /// <para>
    /// 没订阅方时不再静默丢：框架会把这条写到 stderr 并计入 <see cref="NoticesUnsubscribed"/>。
    /// 线上最常见的形态恰恰是「订阅忘了接上」——那时所有拒绝都安静地发生，只有计数能揭出来。
    /// </para>
    /// </summary>
    public event Action<string>? Notice;

    private long _noticesRaised;
    private long _noticesUnsubscribed;
    private long _noticeSinkFailures;

    /// <summary>框架抛出的 Notice 条数，不论有没有人订阅。</summary>
    public long NoticesRaised => Interlocked.Read(ref _noticesRaised);

    /// <summary>抛出去时没有任何订阅方的 Notice 条数（改造前这些是静默丢的）。</summary>
    public long NoticesUnsubscribed => Interlocked.Read(ref _noticesUnsubscribed);

    /// <summary>订阅方自己抛异常的次数。异常被隔离在单个订阅者内，不影响其他订阅者收到这条。</summary>
    public long NoticeSinkFailures => Interlocked.Read(ref _noticeSinkFailures);

    /// <summary>
    /// 抛一条 Notice。所有出口都必须走这里：直接对事件取 <c>?.Invoke</c> 会绕过计数与兜底日志，
    /// 于是「没人订阅」就又变回静默丢（这是 S0-3 的根因）。
    /// </summary>
    private void Notify(string text)
    {
        Interlocked.Increment(ref _noticesRaised);
        if (Notice is not { } sinks)
        {
            // 静默丢是这里唯一不能接受的选项：拒绝发生了，总得在某个地方留下痕迹。
            Interlocked.Increment(ref _noticesUnsubscribed);
            Console.Error.WriteLine($"[notice] {text}");
            return;
        }
        // 逐个订阅者兜底：一个坏订阅者不该让别人的告警消失，也不该让业务路径抛出。
        foreach (var one in sinks.GetInvocationList())
        {
            try { ((Action<string>)one)(text); }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _noticeSinkFailures);
                Console.Error.WriteLine($"[notice] 订阅方抛出异常（其余订阅方照常收到）：{ex.GetType().Name}: {ex.Message}（{text}）");
            }
        }
    }

    /// <summary>
    /// 某次落库被围栏拒绝（库里那份状态的任期比本节点新）。
    /// <para>
    /// 这不是「偶发失败」，是<b>本节点已经不该再服务</b>的硬证据：租约被别人接手了，
    /// 本进程接下来写什么都写不进去，而内存里的状态还在往前走。所以宿主要拿它触发停机，
    /// 而不是记一笔日志继续跑——继续跑的唯一结果是对玩家显示成功、对库没生效。
    /// </para>
    /// </summary>
    public event Action<ActorId, Persistence.StateFencedException>? FencedWrite;

    /// <summary>被围栏拒绝的落库次数，供探针与日志尾部看出趋势。</summary>
    public long FencedWrites => Interlocked.Read(ref _fencedWrites);

    private long _fencedWrites;

    /// <summary>最近一次围栏处置（自愈 + 可能停机）。停机路径要等它，否则退出码可能被算成 Ok。</summary>
    private Task _fencedHandling = Task.CompletedTask;

    /// <summary>
    /// 停机时等围栏自愈落定的上界。这是一笔**额外**预算，叠在 <see cref="ServerOptions.ShutdownDrainTimeout"/>
    /// 之后（最坏停机时间 = 排空超时 + 这个值）。取小值是因为自愈本身只是两三笔 CAS：
    /// 等不到就照原样退出，让编排按退出码重试，好过把停机拖成不可预测。
    /// </summary>
    private static readonly TimeSpan FencedSettleTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 围栏拒绝的处理顺序：**先看能不能抬任期，抬不动才停机**。
    /// <para>
    /// 两种情况长得一模一样（都是「库里的任期比我高」），但正确的反应相反：
    /// </para>
    /// <list type="bullet">
    /// <item>租约记录被清过 / 恢复到旧快照：租约还是我的，只是任期从 1 重新开始了。
    /// 这时拒绝服务只会把节点打进「写不进去 → 退出 → 拉起 → 又从 1 开始」的循环，
    /// 而库里的数据一点问题都没有。抬到「库里任期 + 1」就继续——库里的状态说明
    /// 有过一个任期 N 的写者，那我声明自己是 N+1，语义上完全成立。</item>
    /// <item>真的被别人接手了：<see cref="IOwnershipGuard.RaiseTermAsync"/> 会返回 false
    /// （持有者不是自己、或记录已不在），这时停机是对的。</item>
    /// </list>
    /// <para>
    /// 被拒的那一笔写入的结局取决于它从哪条路径来，这两条不要混：
    /// <c>Ask</c> 路径把异常当场交给调用方（这一笔作废，客户端看到失败）；
    /// 后台落库 / <c>Flush</c> 路径会保留脏状态，在**新的任期**下重试（此时它已经合法），
    /// 一直到排空时才把仍然失败的原因抛出来。所以「客户端一定只看到一次失败」只对 Ask 成立；
    /// 副作用重放与否由调用方的幂等键决定，不能由这里替它决定。
    /// </para>
    /// </summary>
    private async Task OnFencedWriteAsync(ActorId id, StateFencedException fenced)
    {
        try
        {
            if (_options.OwnershipGuard is { } guard && fenced.Determined && fenced.StoredFence >= 0)
            {
                var raised = await guard
                    .RaiseTermAsync(fenced.StoredFence + 1, CancellationToken.None)
                    .ConfigureAwait(false);
                if (raised)
                {
                    Notify(
                        $"[fence] 已把租约任期抬到 {fenced.StoredFence + 1} 并继续服务（库里那份状态的任期是 {fenced.StoredFence}）：" +
                        "被拒的那一笔没有落库；Ask 路径当场失败，后台落库路径会在新任期下重试");
                    return;
                }
            }

            RaiseFencedWrite(id, fenced);
        }
        catch (Exception ex)
        {
            // 自愈路径自己抛出去就成了「静默不停机」：宿主要么停机，要么明确继续，不能什么都不做。
            Notify($"[fence] 抬任期失败：{ex.Message}；按失去归属处理");
            RaiseFencedWrite(id, fenced);
        }
    }

    /// <summary>
    /// 通知订阅者「这个 Actor 的写入被围栏拒了」。订阅者是宿主代码（通常会触发停机），
    /// 它抛异常不该逃逸成一个没人观察的 Task 异常——那时进程既没停机也没继续，只是静默地什么也没做。
    /// </summary>
    private void RaiseFencedWrite(ActorId id, StateFencedException fenced)
    {
        try
        {
            FencedWrite?.Invoke(id, fenced);
        }
        catch (Exception ex)
        {
            // 只发 Notice 不够：Notice 是「给人看的一行」，唯一宿主的实现里根本没订阅它；
            // 订阅者抛异常时进程既没停机也没继续，必须同时走 Error（默认打到 stderr）才有人发现。
            Notify($"[fence] FencedWrite 订阅者抛出异常：{ex.Message}（按失去归属处理）");
            Error?.Invoke(new InvalidOperationException(
                $"FencedWrite 订阅者抛出异常：{ex.Message}（围栏拒绝的处置没生效）", ex));
        }
    }

    public ServerHost(ITransport transport, ServerOptions? options = null)
    {
        _transport = transport;
        _options = options ?? new ServerOptions();
        _inFlight = new InFlightGate(_options.MaxConcurrentHandlers);
        Players = new PlayerSessionRegistry(_options.Clock);
        // 没有共享仓储就没有跨节点这回事：建 registry 只会让每次登录多一次存储往返。
        _claims = _options.LoginClaims is null
            ? null
            // 节点名与环同源规范化：这里 Trim 一次，占位记录里的节点名才不会和环里的名字分叉。
            : new LoginClaimRegistry(_options.LoginClaims,
                string.IsNullOrWhiteSpace(_options.NodeId) ? "unknown" : _options.NodeId.Trim(),
                _options.Clock, message => Notify(message));
        Push = new PushGroups();
        BattleTickets = new BattleTicketStore(_options.Clock, _options.BattleTicketCapacity);
        Audit = new AuditLog(_options.AuditSink, _options.Clock);
        if (_options.PushQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "PushQueueCapacity 必须为正数");
        if (_options.PushBatchBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "PushBatchBytes 必须为正数");
        if (_options.InboundQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "InboundQueueCapacity 必须为正数");
        if (_options.MaxConnections <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConnections 必须为正数");
        if (_options.ShutdownDrainTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ShutdownDrainTimeout 必须为正数");
        if (_options.SessionTicketLifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "SessionTicketLifetime 必须为正数");
        if (_options.UnauthenticatedTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "UnauthenticatedTimeout 不能为负");
        if (_options.PartialFrameTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "PartialFrameTimeout 不能为负");
        if (_options.SendTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "SendTimeout 不能为负");
        if (_options.IdleTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "IdleTimeout 不能为负");
        if (_options.ConnectionSweepInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ConnectionSweepInterval 必须为正数");
        _anonymousMsgIds = new HashSet<int>(_options.AnonymousMsgIds);
        if (_options.MaxLaneConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(_options), "MaxLaneConcurrency 必须为正数");
        _concurrentLaneMsgIds = _options.ConcurrentLaneMsgIds.Count == 0
            ? null
            : new HashSet<int>(_options.ConcurrentLaneMsgIds);
        _quotas = new Dictionary<int, MessageQuota>(_options.MessageQuotas);
        _messageMinProtocol = _options.MessageMinProtocol;
        _dedupe = _options.RequestDeduplicationWindow > TimeSpan.Zero
            ? new RequestDeduplicator(
                _options.RequestDeduplicationCapacity, _options.RequestDeduplicationWindow, _options.Clock)
            : null;
        // 没配共享表时用本进程的表包一层，请求管线于是只有一条路径。
        _playerDedupe = _options.PlayerDedupe ?? (_dedupe is null ? null : new LocalPlayerDedupeStore(_dedupe));
        _bindings = _options.PlayerBindings;
        _quotaStore = _options.Quotas;
        Router = new MessageRouter();
        Broadcaster = new PushBroadcaster(Push, Serializers, _options.MaxFrameSize);
        // 只给 NodeId 时就当单节点集群：否则「配了本节点名却什么都没配」会被静默当成不判归属。
        // 规范化**先于**「要不要判归属」这个决定：PlayerRouter 建环时会 Trim 并丢掉空白项，
        // 若这里用原始值判空，`NodeId = "  "` 会得到「Ownership 非空 + 环空 + Self 非空」，
        // 而空环的语义是「归属恒真」——一次配置手滑就把闸门变成 fail-open。
        var cluster = (_options.ClusterNodes.Count > 0
                ? _options.ClusterNodes
                : _options.NodeId is null ? Array.Empty<string>() : new[] { _options.NodeId })
            .Select(n => n?.Trim() ?? string.Empty)
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string? self = string.IsNullOrWhiteSpace(_options.NodeId) ? null : _options.NodeId.Trim();
        if (self is not null && cluster.Length > 0 && !cluster.Contains(self, StringComparer.Ordinal))
            throw new ArgumentException($"NodeId「{self}」不在 ClusterNodes 里", nameof(options));
        if (self is not null && cluster.Length == 0)
            throw new ArgumentException(
                $"NodeId「{self}」配了，但规范化之后没有任何节点名：空环的语义是「不判归属」，"
                + "用它表达「本节点谁也不拥有」会让这台机器把所有玩家都认成自己的。要单节点就把它自己写进 ClusterNodes，"
                + "要退役就别给 NodeId。", nameof(options));
        // 反方向同样不许静默：给了环却说不出自己是谁 → PlayerRouter 的 Self 是 null，
        // 而 IsOwnedHere 在 Self 为 null 时恒真。这条以前会撞上上面那条「不在 ClusterNodes 里」而报错，
        // 规范化之后不再撞了（空白 NodeId 会被规范成 null），所以这里单独兜住。
        if (self is null && cluster.Length > 0)
            throw new ArgumentException(
                "ClusterNodes 配了，但本机名（NodeId）是空的或只有空白：节点名不知道自己是哪一个，"
                + "归属判定会退化成「全部玩家都归我」。要嘛补 NodeId，要嘛去掉 ClusterNodes 走单节点。",
                nameof(options));
        _ownership = cluster.Length == 0 && self is null ? null : new PlayerRouter(cluster, self);
        Forwarder = _options.Forwarder;
        // 观测源优先用显式声明的那个；没声明时退回「转发表也实现了观测接口」的老路子。
        // 不回退到「转发表也实现观测接口」：那种合并实现只看得到出站那一半
        // （入站连接、验签拒绝、连接数都在节点对象上），而它会让装配看起来是完整的。
        MeshObservability = _options.MeshObservability;
        Ownership = _ownership;
        HotReload = new HotReloadHost(this);
        Actors = _options.ActorFactory is null
            ? null
            : new ActorSystem(_options.ActorFactory, _options.ActorIdleTimeout, _options.Clock, _options.ActorMaxCount,
                _options.ActorStuckThreshold,
                // 围栏只在配了租约时挂：单节点没有「任期」这回事，编一个 0 会让库记下 0
                // 并让之后启用的多节点部署永远写不进去（0 不大于任何已经记下的任期）。
                _options.OwnershipGuard is { } ownershipGuard ? () => ownershipGuard.Term : null,
                // 最终落库与排空共用一个预算：一次永不返回的写不能让停机永远挂着（next 的 [S1] 就挂在这里）。
                stopTimeout: _options.ShutdownDrainTimeout);
        if (Actors is not null)
        {
            // 围栏拒绝必须是「立刻停机」，不能像普通落库失败那样重试：任期已经被别人抬高了，
            // 这个进程写进去的每一笔都会被拒，而它内存里的状态还在往前走——那是最坏的一种「看起来在服务」。
            Actors.PersistError += (id, error) =>
            {
                if (error is not StateFencedException fenced) return;
                Interlocked.Increment(ref _fencedWrites);
                Notify($"[fence] 写入被围栏拒绝：{id}（{error.Message}）");
                // 先尝试自愈，再决定要不要停机：见 OnFencedWriteAsync 的注释。
                // 任务要留个引用：自愈里可能调 RaiseTermAsync 写库，停机路径必须等它落定，
                // 否则「抬任期还在飞」与「进程已经退出」会同时发生，退出码还可能被算成 Ok。
                // 多个 Actor 可能同时被拒，各起一个自愈任务。只存最后一个的话，
                // 前面那些在停机时不会有人等，而它们正在写租约记录——所以串成一条链。
                _fencedHandling = Task.WhenAll(_fencedHandling, OnFencedWriteAsync(id, fenced));
            };
        }

        // 这里就是「handler 的依赖从哪来」的唯一答案。故意不登记 ServerHost 自己：
        // 登记了等于把 session.Server 那条后门换个门牌重新开出来。
        Services = new ServerServices()
            .Add(_options)
            .Add(_options.Clock)
            .Add(Players)
            .Add(Router)
            .Add(Serializers)
            .Add(HotReload)
            .Add(BattleTickets)
            .Add<ISessionAuthenticator>(this);
        if (Actors is not null) Services.Add(Actors);
        if (Ownership is not null) Services.Add(Ownership);
        _transport.Attach(this);
        RebuildPipeline();
    }

    /// <summary>热更模块增删中间件后调用；引用赋值是原子的，运行期切换无锁。</summary>
    public void RebuildPipeline() => _pipeline = new MiddlewarePipeline(Middlewares, TerminalAsync);

    public Task StartAsync(CancellationToken ct = default)
    {
        RebuildPipeline();
        _sweepCts = new CancellationTokenSource();
        _sweep = SweepLoopAsync(_sweepCts.Token);
        if (_claims is not null)
        {
            _claimCts = new CancellationTokenSource();
            _claimSweep = ClaimSweepLoopAsync(_claimCts.Token);
        }
        return _transport.StartAsync(ct);
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.ConnectionSweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                SweepDeadlines();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 断开超过截止时间的连接。判据只看 Session 自己的时间戳与 <see cref="ServerOptions.Clock"/>，
    /// 所以手动推进时钟就能整段复验，不需要等真实时间。
    /// </summary>
    public void SweepDeadlines() => SweepDeadlines(_options.Clock.UtcNow);

    internal void SweepDeadlines(DateTimeOffset now)
    {
        if (_options.UnauthenticatedTimeout <= TimeSpan.Zero && _options.PartialFrameTimeout <= TimeSpan.Zero
            && _options.IdleTimeout <= TimeSpan.Zero)
            return;
        foreach (var session in _sessions.Values)
        {
            string? reason = null;
            // 「在飞」豁免：首包正在处理时不算连着不说话。PBKDF2 抖动、DB 慢查询都会让登录
            // 跨过窗口，而此时杀连接就是玩家看到登录无响应——最难查的一类线上问题。
            // 豁免本身必须有界：无凭据客户端持续刷登录请求就能一直保持一帧在飞，
            // 所以超过 <see cref="ServerOptions.RpcTimeout"/> 还在飞的那帧不再受保护——
            // handler 本来就该在这个尺度内结束。
            bool inFlight = session.InFlightSinceUtc is { } since
                && now.UtcDateTime - since < _options.RpcTimeout;
            if (_options.UnauthenticatedTimeout > TimeSpan.Zero && !session.IsAuthenticated && !inFlight
                && now.UtcDateTime - session.CreatedUtc >= _options.UnauthenticatedTimeout)
            {
                reason = $"连接 {session.Id} 在 {_options.UnauthenticatedTimeout.TotalSeconds:0.#}s 内没有完成认证，断开并归还名额";
            }
            else if (_options.PartialFrameTimeout > TimeSpan.Zero && session.StalledSinceUtc is { } stalled
                && now.UtcDateTime - stalled >= _options.PartialFrameTimeout)
            {
                // 判据是「最近一次收到字节之后停了多久」，不是「半包存在了多久」：
                // 一路推进的慢发送（每片几十毫秒）不算半包停住，否则移动网络下的慢客户端
                // 会被集体误杀（SelfTestConnectionDeadlines.SlowSenderAsync 锁的就是这条）。
                // 告警里的字节数必须取拆包器缓冲（session.BufferedBytes = assembler.Buffered），
                // 不能取 session.QueuedBytes——那是「已入队的完整帧」，半包时恒为 0（S0-4）。
                reason = $"连接 {session.Id} 的半包停留超过 {_options.PartialFrameTimeout.TotalSeconds:0.#}s（已收到 {session.BufferedBytes} 字节、还没凑成一帧），断开";
            }
            else if (_options.IdleTimeout > TimeSpan.Zero && session.IsAuthenticated
                && now.UtcDateTime - session.LastActiveUtc >= _options.IdleTimeout)
            {
                // 未认证的连接由上面那条更短的截止时间管，这里只管已认证的。
                reason = $"连接 {session.Id}（uid={session.UserId}）空闲超过 {_options.IdleTimeout.TotalSeconds:0.#}s，断开并归还名额";
            }
            if (reason is null) continue;
            // 先发信号再关：否则观察者看到连接消失时还看不到原因（这是唯一可观测的出口）。
            Notify(reason);
            // 再 Detach 后关：Detach 幂等（TryRemove），传输层随后报的 OnDisconnected 不会二次扣名额。
            Detach(session);
            session.Connection.Close();
        }
    }

    public Task StopAsync()
    {
        lock (_stopGate)
        {
            if (_stopTask is { IsCompleted: false } or { IsCompletedSuccessfully: true }) return _stopTask;
            _stopping = true;
            _sweepCts?.Cancel();
            if (_draining is null)
            {
                // 断链会从在线表摘除 Session，但它的消费链可能仍在写状态。
                // 只拍一次原消费链；超时后重试仍等待它们，不从已空的在线表重建。
                _stoppingSessions = _sessions.Values.ToArray();
                _draining = Task.WhenAll(_consumptions);
            }
            return _stopTask = StopCoreAsync();
        }
    }

    private async Task StopCoreAsync()
    {
        if (!_inputClosed)
        {
            await _transport.StopAsync().ConfigureAwait(false);
            foreach (var session in _stoppingSessions!) session.Complete();
            _stoppingSessions = null;
            _inputClosed = true;
        }

        // WaitAsync 超时只终止本轮等待，不取消原消费链；更不能提前关闭 Actor。
        await _draining!.WaitAsync(_options.ShutdownDrainTimeout).ConfigureAwait(false);

        // 围栏自愈可能正在写租约记录。它没落定就退出，「停机」与「抬任期」会同时发生，
        // 而调用方拿到的退出码可能还是 Ok。给一个短上界：等不到就照原样退出（异常已经被记过）。
        try
        {
            await _fencedHandling.WaitAsync(FencedSettleTimeout).ConfigureAwait(false);
        }
        catch
        {
            // 自愈任务自己的异常不该覆盖停机结果；它的结论已经通过 FencedWrite/Notice 出去了。
        }

        if (Actors is not null) await Actors.DisposeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_stopGate)
        {
            if (_disposeTask is { IsCompleted: false } or { IsCompletedSuccessfully: true }) return new(_disposeTask);
            return new(_disposeTask = DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await StopAsync().ConfigureAwait(false);
        if (_sweep is not null)
        {
            try { await _sweep.ConfigureAwait(false); } catch (Exception ex) { Error?.Invoke(ex); }
        }
        _sweepCts?.Dispose();
        _claimCts?.Cancel();
        if (_claimSweep is not null)
        {
            try { await _claimSweep.ConfigureAwait(false); } catch (Exception ex) { Error?.Invoke(ex); }
        }
        _claimCts?.Dispose();
        // 退订跨服观测：宿主先关，观测源可能还活着（它由宿主自己的装配代码持有），
        // 留着订阅就是在让一个已释放的 host 继续被回调。先立旗再退订，setter 之后一律被拒。
        lock (_meshGate) _disposed = true;
        AttachMesh(null);
        await _transport.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>当前还没认证完成的会话数（未认证名额的判据）。</summary>
    private int CountUnauthenticated()
    {
        int count = 0;
        foreach (var session in _sessions.Values)
            if (!session.IsAuthenticated) count++;
        return count;
    }

    void ITransportSink.OnConnected(IConnection connection)
    {
        lock (_stopGate)
        {
            if (_stopping) { connection.Close(); return; }
            // 连接数是这里唯一能拦的地方：超限就当场关，不建 session、不入字典。
            // 「+1 并判断」必须在 metrics 里一次做完，否则多条连接会同时看到同一个空位。
            if (!_metrics.TryOpen(_options.MaxConnections))
            {
                _metrics.RejectedOverflow();
                Notify($"连接数已达上限 {_options.MaxConnections}，拒绝连接 {connection.Id}");
                connection.Close();
                return;
            }

            // 未认证名额：只连不登录的连接不能把 MaxConnections 吃满（RequireAuthentication=false 时不适用，
            // 那种配置下「未认证」本来就是常态）。数一遍比维护一个增量计数器便宜，也不会与真实状态漂移。
            if (_options.RequireAuthentication)
            {
                int budget = _options.EffectiveUnauthenticatedConnections;
                if (budget < _options.MaxConnections && CountUnauthenticated() >= budget)
                {
                    _metrics.ConnectionClosed();
                    _metrics.RejectedUnauthenticated();
                    Notify(
                        $"未认证连接已达 {budget} 个（MaxConnections={_options.MaxConnections} 的未认证名额），拒绝连接 {connection.Id}");
                    connection.Close();
                    return;
                }
            }

            var session = new Session(
                this, connection, Serializers, _options.Clock, ProcessAsync,
                _options.MaxFrameSize, _options.RpcTimeout, _options.SendTimeout, _options.InboundQueueCapacity,
                _options.InboundQueueBytes,
                _options.MessagesPerSecondPerConnection, _options.MessageBurst,
                _options.PushQueueCapacity, _options.PushBatchBytes,
                _concurrentLaneMsgIds, _options.MaxLaneConcurrency);
            session.HandlerError += (_, ex) => Error?.Invoke(ex);
            // 推送抽水失败与业务异常分开报：前者是“连接写不动了”，后者是“代码抛了”。
            // 两者都上错误通道，但文本不同——告警分得清是网络还是 bug。
            session.PushError += (s, ex) =>
                Error?.Invoke(new IOException($"连接 {s.Id} 推送写出失败：{ex.Message}", ex));
            session.Overflow += (s, reason) =>
            {
                // 必须走 Detach：只从字典里删掉会漏掉 uid 解绑，注册表里留着一个永远不会断的会话
                _metrics.SlowConsumerDropped();
                ApexTelemetry.SlowConsumerDropped.Add(1);
                Detach(s);
                Notify(reason switch
                {
                    SessionOverflowReason.Frames
                        => $"连接 {s.Id} 入站队列已满（{s.InboundCapacity} 帧），判定为慢消费者并断开",
                    _ => $"连接 {s.Id} 入站队列字节超限（{s.QueuedBytes}/{s.InboundByteLimit}），判定为慢消费者并断开",
                });
            };
            session.OrphanResponse += (s, requestId) => Notify(
                $"连接 {s.Id} 的 uid={s.UserId} 发来无人等待的响应帧（请求号 {requestId}），已忽略");
            session.MalformedFrame += (s, inbound) => Notify(
                $"连接 {s.Id} 的 uid={s.UserId} 发来带请求号 {inbound.RequestId} 却没有 RpcRequest 标志的帧（msg={inbound.MsgId}），已丢弃");
            _sessions[connection.Id] = session;
            _consumptions.Add(session.Consumption);
            _ = session.Consumption.ContinueWith(task =>
            {
                // 失败消费链留到 Stop 报错；成功项可移除，避免随连接总数增长。
                if (task.IsCompletedSuccessfully)
                    lock (_stopGate) _consumptions.Remove(task);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    void ITransportSink.OnDisconnected(IConnection connection)
    {
        _dedupe?.ForgetConnection(connection.Id);
        if (_sessions.TryGetValue(connection.Id, out var session)) Detach(session);
    }

    /// <summary>
    /// 登录成功后由 handler 调用：把连接绑定到 uid 并登记进注册表。
    /// 走框架而不是让 handler 自己写 State，是为了让「已认证」只有一处真相。
    /// </summary>
    public void CompleteLogin(Session session, long uid) => CompleteLogin(session, uid, deviceId: null);

    /// <param name="deviceId">
    /// 客户端上报的设备标识（可为 null）。只用于「踢掉某一台设备」，不参与鉴权。
    /// </param>
    public void CompleteLogin(Session session, long uid, string? deviceId)
    {
        session.MarkAuthenticated(uid, deviceId);
        // 顶号：同账号还有一条活着的连接时，它必须先收到顶号通知再被断开。
        // 只覆盖绑定、不踢旧连接的话，两条连接都「活着」：旧连接仍带着 UserId、
        // 仍能通过鉴权，而 Players 里指向新连接 —— 两边的 actor 状态与推送各走一半。
        if (_options.KickDuplicateLogins
            && Players.TryGet(uid, out var existing) && existing is not null && !ReferenceEquals(existing, session))
            _ = KickDuplicateLoginAsync(existing, uid);
        Players.Bind(uid, session);
        if (_claims is not null) _ = RecordClaimAsync(uid, session);
        // 分布表只汇报「这个账号现在挂在哪」，不是归属的权威（权威是上面的 LoginClaim），
        // 所以不 await、失败只记一条 Notice：登录应答不该为观测数据多等一次往返。
        if (_bindings is not null) _ = RecordBindingAsync(uid, session);
    }

    /// <summary>
    /// 登录占位的写入。不 await：登录应答不该为了「顶号信息落库」多等一次往返。
    /// 失败已在 registry 里计过数——登录照常成功，代价只是顶号慢一个周期。
    /// </summary>
    private Task RecordClaimAsync(long uid, Session session)
    {
        // 入队必须是原子的：读到「链尾是谁」和「把自己挂上去」之间若被插进另一个登录，
        // 两笔就会以为自己都排在队首而并发写库——排队等于没排。
        // 做法是先用一个占位任务占住链尾，再用它的完成来放行真正的工作。
        var slot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        while (true)
        {
            var has = _claimChain.TryGetValue(uid, out var pending);
            previous = pending ?? Task.CompletedTask;
            // 只有「链尾仍是我刚才读到的那个」才算挂上去，否则重读再来。
            if (has ? _claimChain.TryUpdate(uid, slot.Task, pending!) : _claimChain.TryAdd(uid, slot.Task)) break;
        }

        _ = RecordClaimCoreAsync(uid, session, previous, slot);
        // 完成且仍是链尾就摘掉，否则这张表会按「登录过的账号数」无界增长。
        _ = slot.Task.ContinueWith(
            _ => _claimChain.TryRemove(new KeyValuePair<long, Task>(uid, slot.Task)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return slot.Task;
    }

    private async Task RecordClaimCoreAsync(long uid, Session session, Task previous, TaskCompletionSource slot)
    {
        try
        {
            try { await previous.ConfigureAwait(false); }
            catch (Exception) { /* 上一笔失败与本笔无关：它自己已经计过数 */ }

            var holder = $"{_claims!.Node}:{session.Id}";
            var term = await _claims.ClaimAsync(uid, holder).ConfigureAwait(false);
            // term = 0 表示写失败：不登记本地这一代，于是校验时不会拿一份没落库的号去比。
            if (term <= 0) return;

            // 落库是异步的，这期间连接可能已经断了、或者玩家已经在本机又登了一次。
            // 两种情况都不能登记：登记了就是「一个没有会话的占位」或「用旧号覆盖新号」，
            // 后者更糟——下一轮校验会拿旧号去比，把刚进来的那条连接判成被抢。
            if (IsCurrent(uid, session))
            {
                // 号只增不减：即使引用比对过了，也不让更小的号覆盖更大的号。
                if (_myClaims.TryGetValue(uid, out var existing) && existing.Term > term) return;
                _myClaims[uid] = new LoginClaimEntry(uid, holder, term);
                return;
            }

            await RepairClaimAsync(uid, session).ConfigureAwait(false);
        }
        finally
        {
            slot.TrySetResult();
        }
    }

    private bool IsCurrent(long uid, Session session)
        => session.UserId == uid
           && _sessions.TryGetValue(session.Id, out var current)
           && ReferenceEquals(current, session);

    /// <summary>
    /// 这一笔占位属于一个已经不在的会话：库里的号却是它拿去写的。
    /// 本机若还有当前会话，就把号收回到当前会话名下——否则库里最大的号挂在一条死连接上，
    /// 下一轮校验会把活着的那条判成被顶号，玩家好端端被踢下线。
    /// </summary>
    private async Task RepairClaimAsync(long uid, Session gone)
    {
        if (_claims is null) return;
        if (!Players.TryGet(uid, out var live) || live is null || ReferenceEquals(live, gone)) return;
        if (!_sessions.TryGetValue(live.Id, out var current) || !ReferenceEquals(current, live)) return;

        // 只在「库里那条死了的号确实是本机写的」时才收回。若期间别的节点已经登录过
        // （库里换成了它的号），收回就等于把后登的一方顶回去——后登赢是这条线的全部语义。
        var dead = $"{_claims.Node}:{gone.Id}";
        var record = await _claims.ReadAsync(uid, CancellationToken.None).ConfigureAwait(false);
        if (record is null || !string.Equals(record.Holder, dead, StringComparison.Ordinal)) return;

        var holder = $"{_claims.Node}:{live.Id}";
        var term = await _claims.ClaimAsync(uid, holder).ConfigureAwait(false);
        if (term <= 0) return;
        if (_myClaims.TryGetValue(uid, out var existing) && existing.Term > term) return;
        _myClaims[uid] = new LoginClaimEntry(uid, holder, term);
    }

    private async Task ClaimSweepLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.LoginClaimInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await SweepClaimsAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 校验一轮登录占位；返回被踢掉的会话数。
    /// 与 <see cref="SweepDeadlines()"/> 同样公开：诊断与测试都靠它，不必等真实时间。
    /// </summary>
    public async Task<int> SweepClaimsAsync(CancellationToken ct = default)
    {
        if (_claims is null) return 0;
        var live = _myClaims.Values.ToArray();
        if (live.Length == 0) return 0;

        var stolen = await _claims.StolenAsync(live, ct).ConfigureAwait(false);
        if (stolen.Count == 0) return 0;

        var kicked = 0;
        foreach (var uid in stolen)
        {
            // 先取再按值删：取不到说明这一代已经被别人（Detach / 并发的另一轮 sweep）摘掉了，
            // 这时候 mine 是 default，holder 守卫会形同虚设 —— 直接跳过，不能踢。
            if (!_myClaims.TryGetValue(uid, out var mine)) continue;
            if (!_myClaims.TryRemove(new KeyValuePair<long, LoginClaimEntry>(uid, mine))) continue;
            if (!Players.TryGet(uid, out var session) || session is null) continue;
            // 只踢「我记着的那一代」：这期间玩家可能已经在本机重新登录过一次，
            // 那个新连接持有的是更大的号，踢它就是把刚进来的玩家又踢出去。
            if (!string.Equals(mine.Holder, $"{_claims.Node}:{session.Id}", StringComparison.Ordinal)) continue;
            // 与进程内顶号走同一条路径：先推一条通知再断，客户端才分得清「被顶」和「掉线」。
            await KickDuplicateLoginAsync(session, uid, "同一账号已在其它节点登录（跨节点顶号）").ConfigureAwait(false);
            kicked++;
        }
        return kicked;
    }

    /// <summary>
    /// 踢掉某账号在某台设备上的会话（只踢这一台，不动同账号的其他设备）。
    /// <para>
    /// 与「顶号」分开：顶号是同一账号又登了一次（新连接接管，旧连接收到通知后走）；
    /// 这里是运维动作——丢手机、设备落入二手市场、客服收到「我另一台设备被盗」。
    /// 两者都不能靠关连接就完事：活连接关掉了，客户端拿着还没过期的票重连又回来了，
    /// 所以配套要用 <see cref="TokenRevocations.RevokeDevice"/> 把该设备的存量票作废。
    /// </para>
    /// </summary>
    /// <returns>被断开的连接数（该账号此刻在这台设备上是 0 或 1 条；重连风暴中可能更多）。</returns>
    /// <param name="operatorUid">发起这次踢人的操作者（客服/GM）；0 = 系统自动。它会进审计记录。</param>
    public async Task<int> KickDeviceAsync(long uid, string deviceId, long operatorUid = 0,
        CancellationToken ct = default)
    {
        if (uid <= 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 必须为正数");
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("设备标识不能为空白", nameof(deviceId));
        if (operatorUid < 0) throw new ArgumentOutOfRangeException(nameof(operatorUid), "操作者 uid 不能为负");

        var kicked = 0;
        foreach (var session in _sessions.Values)
        {
            if (session.UserId != uid) continue;
            // Ordinal：设备标识是客户端自己起的名字，与区域文化无关。
            if (!string.Equals(session.DeviceId, deviceId, StringComparison.Ordinal)) continue;
            await KickSessionAsync(session, uid, $"设备 {deviceId} 被踢下线").ConfigureAwait(false);
            kicked++;
        }

        // 记录写的是「做了什么」而不是「成功了几条」：断了 0 条也是一次真实的运维动作
        // （例如设备已经自己下线了），审计要能回答「他确实按过这个键」。
        await Audit.WriteAsync("kick.device", operatorUid, uid, deviceId, $"断开 {kicked} 条连接", ct)
            .ConfigureAwait(false);
        return kicked;
    }

    /// <summary>
    /// 把某个账号在线的那条连接断掉（强制下线）。
    /// </summary>
    /// <remarks>
    /// 注意它**不是封号**：断掉之后客户端拿票或密码重新登录就会立刻回来。
    /// 真正的封禁需要在登录路径上判一个账号级状态（且要落库），这里只负责「现在请他下线」。
    /// 与 <see cref="KickDeviceAsync"/> 一样，配套要用
    /// <see cref="Security.TokenRevocations.RevokeIssuedBefore"/> 把存量票作废，否则票没过期就白断。
    /// </remarks>
    /// <returns>被断开的连接数（0 表示这人此刻不在线）。</returns>
    public async Task<int> KickUserAsync(long uid, long operatorUid = 0, string reason = "被运维强制下线",
        CancellationToken ct = default)
    {
        if (uid <= 0) throw new ArgumentOutOfRangeException(nameof(uid), "uid 必须为正数");
        if (operatorUid < 0) throw new ArgumentOutOfRangeException(nameof(operatorUid), "操作者 uid 不能为负");
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("原因不能为空白", nameof(reason));

        var kicked = 0;
        foreach (var session in _sessions.Values)
        {
            if (session.UserId != uid) continue;
            await KickSessionAsync(session, uid, reason).ConfigureAwait(false);
            kicked++;
        }

        await Audit.WriteAsync("kick.user", operatorUid, uid, null, $"{reason}；断开 {kicked} 条连接", ct)
            .ConfigureAwait(false);
        return kicked;
    }

    /// <summary>
    /// 关掉一条会话并记账。先摘字典再关连接：只关连接不摘的话，
    /// 在下一次 Detach 之前它仍然能通过鉴权、仍然在 Players 里被找到。
    /// </summary>
    private Task KickSessionAsync(Session session, long uid, string reason)
    {
        Notify($"uid={uid} {reason}，连接 {session.Id} 已断开");
        ApexTelemetry.Kicked.Add(1);
        Detach(session);
        session.Connection.Close();
        return Task.CompletedTask;
    }

    /// <summary>
    /// 节点名 → 重定向目标。没配解析钩子时只带节点名，文本与改动前一致。
    /// <para>
    /// 解析本身也包在 try 里：钩子是宿主的业务（查配置、查服务发现），它抛异常不能把
    /// 「拒绝」换成别的码——否则一条配置错误会让本该收到 421 的客户端收到 500，
    /// 而 421 是它唯一能据此重连的信号。
    /// </para>
    /// </summary>
    private RedirectTarget Target(string? node)
    {
        var name = node ?? string.Empty;
        try
        {
            if (_options.ResolveRedirect?.Invoke(name) is not { } resolved)
                return new RedirectTarget(name);

            // 节点名**只信路由**（owner 是 OwnerOf 算出来的权威归属），钩子只提供地址：
            // 漏填名字会让 421 文案里那条「稳定、逐字节可比」的通道断掉，填了别的名字更糟
            // ——会把客户端指向一个错误的节点。两种都靠这一行收口，不留分支。
            return new RedirectTarget(name, resolved.Host, resolved.Port);
        }
        catch (Exception ex)
        {
            // 不豁免 OperationCanceledException：解析钩子（查服务发现之类）在 token 已取消时
            // 抛的是 TaskCanceledException，那是 OCE 的子类，放过它就会让整条归属闸静默跳过，
            // 客户端连 421 都收不到。这两处都没有调用方的 ct 需要向上传播。
            // Notice 的订阅者（日志）自己抛也不能改写拒绝语义：这条 421 是客户端唯一能据此
            // 重连的信号，而日志失败只是日志失败。
            try { Notify($"解析节点「{name}」的地址失败：{ex.Message}（退回只报节点名）"); }
            catch { /* 观测失败不影响拒绝 */ }
            return new RedirectTarget(name);
        }
    }

    /// <summary>
    /// 推一帧「去这个节点」。发不出去只记一句，不拦 421——
    /// 客户端的兜底路径（回登录页重来）还在，为了一条通知把拒绝本身也吞掉才是更坏的结果。
    /// </summary>
    private async Task SendRedirectAsync(Session session, RedirectTarget target)
    {
        if (_options.RedirectNotice is not { } notice)
            return;
        try
        {
            // 推送本身要有上界：出站队列被慢客户端撑满时，没有上界的写入会把这条拒绝一起拖住，
            // 而拒绝才是客户端唯一的救援信号。超时按「没推出去」处理，421 照发。
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await session.SendFrameAsync(notice(target), deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 上界开火时这一帧可能已经写出了一半（socket 缓冲区恰好快满），而**调用方取消**
            // 是这条写路径上唯一不会自动关连接的取消源（框架自己的发送超时会 Close）。
            // 接着的 421 会写进同一条流，被客户端的 FrameAssembler 当成截断帧的剩余载荷，
            // 于是「421 照发」在服务端成立、在客户端读不出来。已取消的写不可续用：
            // 关掉这条连接，让客户端重连（收不到拒绝，好过收一条解析不了的拒绝）。
            try { Notify($"连接 {session.Id} 的重定向通知在 2 秒内没写完，已断开该连接（421 不再发）"); }
            catch { /* 观测失败不影响断开 */ }
            session.Connection.Close();
        }
        catch (Exception ex)
        {
            try { Notify($"连接 {session.Id} 的重定向通知没发出去：{ex.Message}（421 照发）"); }
            catch { /* 观测失败不影响拒绝 */ }
        }
    }

    private async Task KickDuplicateLoginAsync(Session existing, long uid, string? reason = null)
    {
        try
        {
            if (_options.DuplicateLoginNotice is { } notice)
                await existing.SendFrameAsync(notice(uid)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 推不出去也算踢掉：旧连接无论如何都要走，否则顶号就变成「两条都在」。
            Error?.Invoke(ex);
        }
        await KickSessionAsync(existing, uid, reason ?? "在另一条连接上重新登录（顶号）").ConfigureAwait(false);
    }

    /// <summary>
    /// 连接离开的唯一出口：摘出字典、解绑 uid、归还名额、封住入站队列。
    /// 「先摘字典」是幂等的关键：慢消费者断开走一次 Detach，传输层随后又报一次
    /// OnDisconnected 走第二次。无条件递减会让一次断开扣两个名额，别人反复踢自己
    /// 就能把 MaxConnections 变成没有上限——上限是唯一的内存闸门，不能这么漏。
    /// </summary>
    private void Detach(Session session)
    {
        if (!_sessions.TryRemove(session.Id, out _)) return;
        // 只删「这条连接自己那一代」：断开事件可能晚到（顶号时新连接已经登录并登记过了），
        // 无条件按 uid 删会把新会话的登记摘掉，于是这个账号从此不再被校验——顶号静默失效。
        if (_claims is not null && session.UserId != 0
            && _myClaims.TryGetValue(session.UserId, out var mine)
            && string.Equals(mine.Holder, $"{_claims.Node}:{session.Id}", StringComparison.Ordinal))
            _myClaims.TryRemove(new KeyValuePair<long, LoginClaimEntry>(session.UserId, mine));
        _metrics.ConnectionClosed();
        if (session.UserId != 0)
        {
            Players.Unbind(session.UserId, session); // 比对引用，旧断连不会踢掉重连的新连接
            // 带上这条连接自己的 Id：顶号时旧连接的断开事件可能晚到，按 uid 直接删
            // 会把新连接的记录擦掉（和前面 _myClaims 的处理同一个道理）。
            if (_bindings is not null) _ = DropBindingAsync(session.UserId, session.Id);
        }
        // 订阅表存的是连接，所以断连必须把它从所有组里摘掉。漏了的话这个 Session
        // 会活在组里直到进程重启：广播照常往一排死连接上写，而新登录的同一个人
        // 收不到——因为组里只有旧连接。
        Push.RemoveAll(session);
        session.Complete();
    }

    void ITransportSink.OnData(IConnection connection, ReadOnlyMemory<byte> data)
    {
        if (_sessions.TryGetValue(connection.Id, out var session)) session.OnData(data);
    }

    // 传输的单读循环只处理应答；不执行中间件或业务 handler，业务仍由 Session 队列串行。
    internal void ProcessRpcResponse(Session session, InboundFrame inbound)
    {
        try
        {
            if (!session.TryConsumeMessage()) return;
            if (_options.RequireAuthentication && !session.IsAuthenticated && !_anonymousMsgIds.Contains(inbound.MsgId))
                return;
            if (inbound.Flags != FrameFlags.RpcResponse && inbound.Flags != (FrameFlags.RpcResponse | FrameFlags.Error))
                throw new RpcProtocolException("RPC 响应标记非法");
            session.CompleteRpc(inbound);
        }
        catch (Exception ex) { Error?.Invoke(ex); }
    }

    /// <summary>异常类型 -> 契约错误码。只有这几种是「客户端可以据此行动」的。</summary>
    private static int CodeOf(Exception ex) => ex switch
    {
        UnknownMessageException => ErrorCodes.NotFound,
        UnauthenticatedException => ErrorCodes.Unauthorized,
        RpcProtocolException => ErrorCodes.BadRequest,
        RateLimitedException => ErrorCodes.RateLimited,
        OperationCanceledException => ErrorCodes.Unavailable,
        _ => ErrorCodes.Internal,
    };

    /// <summary>给对端看的一句话。内部异常只回类型名，不回消息体。</summary>
    private static string Describe(Exception ex) => ex switch
    {
        UnknownMessageException unknown => unknown.Message,
        UnauthenticatedException unauthenticated => unauthenticated.Message,
        RpcProtocolException protocol => protocol.Message,
        RateLimitedException limited => limited.Message,
        ActorOutcomeUnknownException => "请求已受理，但没能确认结果：请刷新后再操作，不要原样重试",
        OperationCanceledException => "服务正在停机",
        _ => "服务端内部错误",
    };

    /// <summary>
    /// 给缓存的响应帧换上这次请求的 <paramref name="requestId"/>。
    ///
    /// <para>
    /// 跨连接重放必须换：RequestId 是**按连接**分配的，重连后客户端的第一次请求通常又是 1。
    /// 原样发回旧 RequestId，客户端匹配不上，只能等到 RPC 超时——于是「做了去重」的用户体验
    /// 比「没做去重」还差（至少没去重时会再执行一次并回来）。
    /// </para>
    /// <para>
    /// 复制而不是原地改：同一份缓存帧可能被两条连接同时重放，原地改会让它们互相覆盖
    /// 对方的 RequestId。重放本身就是罕见路径，一次拷贝无所谓。
    /// </para>
    /// </summary>
    private static byte[] RewriteRequestId(byte[] encodedFrame, int requestId)
    {
        // 布局：[Length:4][Flags:1][MsgId:4][RequestId:4][...]，RequestId 在第 9 字节。
        const int RequestIdOffset = FrameCodec.LengthPrefixSize + 1 + 4;
        var copy = (byte[])encodedFrame.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(RequestIdOffset, 4), requestId);
        return copy;
    }

    private async ValueTask TerminalAsync(Session session, MessageContext ctx, CancellationToken ct)
    {
        if (ctx.ShortCircuited) return;
        ctx.Reply = await Router.DispatchAsync(session, ctx.MsgId, ctx.Message, ct).ConfigureAwait(false);
    }

    private readonly struct DedupeHandle
    {
        private DedupeHandle(bool isPlayer, RequestDeduplicator.Key local, PlayerDedupeKey player, string lease)
        {
            IsPlayer = isPlayer;
            Local = local;
            Player = player;
            Lease = lease;
        }

        public bool IsPlayer { get; }
        public RequestDeduplicator.Key Local { get; }
        public PlayerDedupeKey Player { get; }
        public string Lease { get; }

        public static DedupeHandle ForConnection(in RequestDeduplicator.Key key, string? lease) =>
            new(false, key, default, lease ?? string.Empty);

        public static DedupeHandle ForPlayer(in PlayerDedupeKey key, string lease) =>
            new(true, default, key, lease);
    }

    /// <summary>
    /// 完成一次去重登记。<paramref name="frame"/> 为 null 表示「已完成、无事可回」（Notify 那次），
    /// 和 <see cref="RequestDeduplicator.CompleteWithoutReply"/> 是同一套语义。
    /// </summary>
    private async ValueTask CompleteDedupeAsync(DedupeHandle handle, byte[]? frame)
    {
        if (handle.IsPlayer)
        {
            await _playerDedupe!
                .CompleteAsync(handle.Player, handle.Lease, frame ?? Array.Empty<byte>(), CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        if (frame is null) _dedupe!.CompleteWithoutReply(handle.Local, handle.Lease);
        else _dedupe!.Complete(handle.Local, handle.Lease, frame);
    }

    /// <summary>释放登记，让同一个键可以重新开始（执行失败、没执行到的情况）。</summary>
    private async ValueTask ForgetDedupeAsync(DedupeHandle handle)
    {
        if (handle.IsPlayer)
        {
            await _playerDedupe!.ForgetAsync(handle.Player, handle.Lease, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        _dedupe!.Forget(handle.Local, handle.Lease);
    }

    /// <summary>
    /// 按用途配额。<see cref="ServerOptions.Quotas"/> 为 null 或未认证时退回按连接计（登录本身就该被限速），
    /// 否则问共享表。
    ///
    /// <para>
    /// 共享表抛异常时**放行**：配额是保护 CPU 的闸门，把它变成「Redis 一抖全站 429」
    /// 是把可用性问题放大成业务中断。放行的代价是一段时间内限流失效，这比拒绝所有请求小得多。
    /// </para>
    /// </summary>
    private async ValueTask<bool> QuotaAllowsAsync(Session session, int msgId, MessageQuota quota)
    {
        if (_quotaStore is null || session.UserId == 0) return session.TryConsumeQuota(msgId, quota);

        try
        {
            return await _quotaStore.TryConsumeAsync(session.UserId, msgId, quota, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Notify($"配额表不可用，已放行 uid={session.UserId} msg={msgId}：{ex.Message}");
            return true;
        }
    }

    private async Task RecordBindingAsync(long uid, Session session)
    {
        try
        {
            var binding = new PlayerBinding(
                uid, _options.NodeId ?? string.Empty, session.Id,
                _options.Clock.UtcNow + _options.SessionTicketLifetime);
            await _bindings!.BindAsync(binding, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Notify($"绑定表写入失败 uid={uid}：{ex.Message}");
        }
    }

    private async Task DropBindingAsync(long uid, long connectionId)
    {
        try
        {
            await _bindings!.UnbindAsync(uid, connectionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Notify($"绑定表删除失败 uid={uid}：{ex.Message}");
        }
    }

    /// <summary>
    /// 查这个账号现在挂在哪。只读查询，给路由/运维用；不在任何鉴权路径上。
    /// 表未配置或查询失败返回 null（与「查不到」同解：调用方只能退回自己的判断）。
    /// </summary>
    public async ValueTask<PlayerBinding?> LookupPlayerNodeAsync(long uid, CancellationToken ct = default)
    {
        if (_bindings is null) return null;

        try
        {
            return await _bindings.LookupAsync(uid, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Notify($"绑定表读取失败 uid={uid}：{ex.Message}");
            return null;
        }
    }

    private async ValueTask ProcessAsync(Session session, InboundFrame inbound)
    {
        _metrics.Frame();
        var flags = inbound.Flags;
        // 在 try 之外声明：catch 里也要能放手，否则异常会把这条请求永远钉成「执行中」。
        DedupeHandle? dedupeKey = null;
        try
        {
            // 限速在认证之前：连登录都刷的连接不该走到鉴权逻辑里去比对 HMAC。
            // 心跳也要占额度——否则它在限速之外，一条连接光刷心跳就能把带宽和 CPU 打满。
            if (!session.TryConsumeMessage())
            {
                // 429 有两条出口（这里的令牌桶 + handler 抛出的限速异常），两边都要计数，
                // 否则「到底拒了多少」这个问题只有一半答案。
                _metrics.RateLimited();
                ApexTelemetry.RateLimited.Add(1);
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.RateLimited, "请求过于频繁").ConfigureAwait(false);
                return;
            }

            // 按用途配额：在认证/归属/去重之前，和连接级限速同一层。
            // 放在去重之前是对的——被配额拒掉的请求根本不该占用幂等键，
            // 否则「先被拒、再合法重试」会被当成重放而拿回 429。
            if (_quotas.Count > 0
                && _quotas.TryGetValue(inbound.MsgId, out var quota)
                && !await QuotaAllowsAsync(session, inbound.MsgId, quota).ConfigureAwait(false))
            {
                _metrics.RateLimited();
                ApexTelemetry.RateLimited.Add(1);
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.RateLimited, "该操作过于频繁，请稍后再试")
                        .ConfigureAwait(false);
                return;
            }

            // 协议版本闸：只在客户端声明过版本、且这条消息比它更新时才拒。
            // 未声明（0）不拦——老客户端根本不会发这个声明，挡它等于把灰度的另一半关在门外。
            if (_messageMinProtocol.Count > 0
                && session.ProtocolVersion > 0
                && _messageMinProtocol.TryGetValue(inbound.MsgId, out int minProtocol)
                && session.ProtocolVersion < minProtocol)
            {
                _metrics.ProtocolRejected();
                ApexTelemetry.ProtocolRejected.Add(1);
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.UpgradeRequired,
                        $"这条消息需要客户端协议 v{minProtocol} 及以上，当前 v{session.ProtocolVersion}")
                        .ConfigureAwait(false);
                return;
            }

            // 幂等键只对「客户端要求服务端做事」的帧有意义。心跳/响应带 token 是协议错——
            // 它进不了去重表（uid 是服务端自己的），但也不能默默当正常帧放行：
            // 那种帧背后一定有个客户端实现错了，现在报出来比上线后查双扣币便宜。
            // 放在心跳分支之前：否则一条带 token 的心跳会在下面被当成正常心跳吃掉。
            if (inbound.IdemToken != 0 && (flags & (FrameFlags.RpcRequest | FrameFlags.Notify)) == 0)
            {
                Notify(
                    $"连接 {session.Id} 的 uid={session.UserId} 在 flags={flags} 的帧上带了幂等键 {inbound.IdemToken}，已丢弃");
                return;
            }

            // 认证闸门放在最前面：未认证的连接连消息体都不该被路由/执行。
            if (_options.RequireAuthentication && !session.IsAuthenticated && !_anonymousMsgIds.Contains(inbound.MsgId))
            {
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.Unauthorized,
                        "未认证：请先完成登录").ConfigureAwait(false);
                return;
            }

            // 租约闸门在路由闸门之前：「我还算这个节点吗」是比「这个 uid 归谁」更靠前的问题。
            // 失去租约时连自己名下的玩家都不能服务——那批玩家此刻可能已经在别人的进程里活着，
            // 继续服务就是两份可写状态。这里不做「看起来更友好」的降级（只读、只排队），
            // 因为降级后的行为没有任何一方验证过。
            if (_options.OwnershipGuard is { IsHeld: false } leaseGuard)
            {
                // 503 而不是 421：421 的语义是「这个玩家归别的节点」，答案是一次路由查询；
                // 整台机器失去归属是「这个进程现在不该服务任何人」，客户端该做的是换一台重连。
                // 两者混用会让客户端按「问 owner 要地址」的逻辑处理一次整机下线。
                //
                // 回给客户端的话是固定的：LostReason 带 holder、任期、时钟差，是运维看的，
                // 而这个分支在鉴权之后、业务之前，回显内部状态没有任何用处。
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.Unavailable,
                        "本节点已失去归属租约，请重连到其它节点").ConfigureAwait(false);
                else
                    Notify(
                        $"连接 {session.Id} 的消息被拒：本节点已失去归属租约（{leaseGuard.LostReason ?? "原因未知"}）");
                return;
            }

            // 心跳回在闸门之后：pong 是客户端判断「这台机器还能用」的依据。放在闸门之前，
            // 一个已经不该服务任何人的进程会照常回 pong，客户端就一直挂在这台机器上重试。
            if ((flags & FrameFlags.Heartbeat) != 0)
            {
                if (_options.AutoPong)
                    await session.SendFrameAsync(
                        new Frame(FrameFlags.Heartbeat, 0, 0, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
                // 只带心跳就到此为止；但 Heartbeat|RpcRequest 的组合帧不能在这里 return，
                // 否则 pong 回了、请求被静默丢掉，客户端只能等到超时。
                if ((flags & FrameFlags.RpcRequest) == 0) return;
            }

            // 归属闸门：这个 uid 归别的节点时，在本节点执行就会出现「同一个玩家两份可写状态」。
            // 放在权限闸与去重之前：幂等键在错误的节点上占位，会把发给 owner 的那一份当成重放。
            if (_ownership is not null && session.UserId != 0 && !_ownership.IsOwnedHere(session.UserId))
            {
                var owner = _ownership.OwnerOf(session.UserId);
                // 转发优先于「请重连」：客户端不知道自己该连哪台，能接住请求的就只有 owner。
                // 只有配置了转发器（集群装配时才有）且这条帧带请求号时才走这条路——
                // 单向帧没有回程，转发失败连一句“没送到”都回不去，留在本地拒掉更好排查。
                if (_forwarder is not null && (flags & FrameFlags.RpcRequest) != 0 && owner is not null)
                {
                    var forwarded = await _forwarder.ForwardAsync(
                            owner, inbound.MsgId, inbound.IdemToken, inbound.Payload, session.UserId,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    if (forwarded.Ok)
                    {
                        _metrics.Forwarded();
                        ApexTelemetry.Forwarded.Add(1);
                        // 对端已经序列化好了：这里只搬字节，不动契约。
                        await session.SendFrameAsync(
                                new Frame(FrameFlags.RpcResponse, inbound.MsgId, inbound.RequestId, forwarded.Payload))
                            .ConfigureAwait(false);
                        return;
                    }

                    _metrics.ForwardFailed();
                    // 转发失败正是客户端最需要知道「该去哪儿」的时刻：503 的文案让它
                    // 「重连到其它节点」，却不说其它节点在哪。这里与 421 走同一套推送。
                    await SendRedirectAsync(session, Target(owner)).ConfigureAwait(false);
                    await session.ReplyErrorAsync(
                            inbound.RequestId, ErrorCodes.Unavailable,
                            $"该玩家归节点 {owner}，转发失败：{forwarded.Error}")
                        .ConfigureAwait(false);
                    return;
                }

                if ((flags & FrameFlags.RpcRequest) != 0)
                {
                    // 先把「去哪儿」推给客户端，再回 421。顺序不能反：421 之后客户端
                    // 多半立刻断开，这一帧就发不出去了。
                    var target = Target(owner);
                    await SendRedirectAsync(session, target).ConfigureAwait(false);
                    await session.ReplyErrorAsync(
                            inbound.RequestId, ErrorCodes.WrongNode,
                            $"该玩家归节点 {target}，请重连")
                        .ConfigureAwait(false);
                }
                else
                {
                    // 单向帧不推：它本来就没有应答通道，客户端不会因此换节点；而一条
                    // 停在错误节点上的连接每发一条单向帧就多收一帧推送，出站缓冲区会
                    // 被自己的错误放大。要拿到目标，它得发一条 RPC。
                    Notify(
                        $"连接 {session.Id} 的 uid={session.UserId} 发送 msg={inbound.MsgId} 被拒：该玩家归节点 {owner}");
                }
                return;
            }

            // 带请求号却没有 RpcRequest 标志的帧既不会回包、也不进去重表，
            // 等于把「同号只执行一次」整条绕过（handler 照跑，客户端却得不到应答）。
            // 正常客户端的单向消息请求号是 0（见 RpcManager.NextRequestId 的注释），
            // 所以这里可以安全地把它当成畸形帧丢掉，而不是猜它想干什么。
            if (inbound.RequestId != 0 && (flags & FrameFlags.RpcRequest) == 0)
            {
                session.ReportMalformedFrame(inbound);
                return;
            }

            // 权限闸门在认证之后、去重之前：没权限的请求不应占一个去重键，
            // 否则同一个请求号先被拒一次、拿到权限再发就会被当成重放。
            if (_options.MessagePermissions.Count != 0
                && _options.MessagePermissions.TryGetValue(inbound.MsgId, out var requiredPermission)
                && !session.HasPermission(requiredPermission))
            {
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.Forbidden,
                        "无权限：该操作需要「" + requiredPermission + "」").ConfigureAwait(false);
                else
                    // 单向消息回不了包（没有请求号可配），只能靠 Notice 让运维看见
                    Notify(
                        $"连接 {session.Id} 的 uid={session.UserId} 发送 msg={inbound.MsgId} 被拒：需要权限「{requiredPermission}」");
                return;
            }

            // 重放保护，两种作用域：
            //   带 IdemToken → 玩家级（跨重连），这才是「断线重发」的真需求；
            //   没带 → 退回原来的连接内去重（RequestId 按连接分配，重连后重编号）。
            // 未认证的连接不参与：登录本身就允许重试，用 uid=0 当键会把两个玩家的登录合并。
            bool hasIdemToken = inbound.IdemToken != 0;
            if (_dedupe is not null
                && session.UserId != 0
                && (hasIdemToken || ((flags & FrameFlags.RpcRequest) != 0 && inbound.RequestId != 0)))
            {
                if (hasIdemToken)
                {
                    var playerKey = new PlayerDedupeKey(session.UserId, inbound.MsgId, inbound.IdemToken);
                    DedupeSlot slot;
                    try
                    {
                        slot = await _playerDedupe!.TryBeginAsync(playerKey, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 去重表不可用：不执行。退回本地等于把跨节点保护关掉，
                        // 而它的症状只在「重连 + 重发」时出现——双倍发币，且没有日志。
                        Notify(
                            $"去重表不可用，已拒绝 uid={session.UserId} msg={inbound.MsgId}：{ex.Message}");
                        if ((flags & FrameFlags.RpcRequest) != 0)
                            await session.ReplyErrorAsync(
                                inbound.RequestId, ErrorCodes.Unavailable, "去重表不可用，请稍后重试")
                                .ConfigureAwait(false);
                        return;
                    }

                    if (!slot.IsFirst)
                    {
                        // 窗口外的同键重发（D1）：不重放、也不重新执行。重放会回一份可能
                        // 早已被后续请求改过的结果，重新执行则是双扣；两种都比「让客户端
                        // 换个幂等键重来」糟。计数分两条路：进程内表在它的 TryBegin 过期分支里
                        // 已经记过一次（LocalPlayerDedupeStore 只是包了它），共享表却不归
                        // 本进程管、自己不记，所以这里给共享表记；否则跨节点部署上
                        // dedupeExpired 恒 0。这里只负责把结果说出来。
                        if (slot.ExpiredOutcome)
                        {
                            // 共享表那条路（Redis）在 Lua 里只返回状态码，不碰本进程指标；
                            // 进程内那条路已经在 RequestDeduplicator.Emit 里记过，再记就双计。
                            if (_playerDedupe is not LocalPlayerDedupeStore)
                                ApexTelemetry.DedupeExpired.Add(1);
                            Notify(
                                $"uid={session.UserId} msg={inbound.MsgId} 的幂等键 {inbound.IdemToken} 已出窗口，拒绝重发（请用新幂等键重试）");
                            if ((flags & FrameFlags.RpcRequest) != 0)
                                await session.ReplyErrorAsync(
                                    inbound.RequestId, ErrorCodes.Unavailable,
                                    "这次操作已经出了幂等窗口，不能再重发；请用新的幂等键重试")
                                    .ConfigureAwait(false);
                            return;
                        }

                        // 与进程内那条路径同一套语义：已完成就重放，执行中就什么都不发。
                        if (slot.Frame is { Length: > 0 })
                            await session.SendEncodedAsync(RewriteRequestId(slot.Frame, inbound.RequestId))
                                .ConfigureAwait(false);
                        return;
                    }

                    dedupeKey = DedupeHandle.ForPlayer(playerKey, slot.Lease ?? string.Empty);
                }
                else
                {
                    var key = RequestDeduplicator.Key.OfRequest(
                        session.UserId, session.Id, inbound.MsgId, inbound.RequestId);
                    if (!_dedupe.TryBegin(key, out var cachedFrame, out var outcome, out var lease))
                    {
                        // 窗口外的同键重发（D1）：不回放旧结果、也不重新执行，回可重试错误。
                        if (outcome == DedupeOutcome.Expired)
                        {
                            Notify(
                                $"连接 {session.Id} 的 uid={session.UserId} msg={inbound.MsgId} req={inbound.RequestId} 已出幂等窗口，拒绝重发");
                            if ((flags & FrameFlags.RpcRequest) != 0)
                                await session.ReplyErrorAsync(
                                    inbound.RequestId, ErrorCodes.Unavailable,
                                    "这次操作已经出了幂等窗口，不能再重发；请重新发起一次请求")
                                    .ConfigureAwait(false);
                            return;
                        }

                        // 重放：把第一次的响应再发一遍；还在执行时什么都不发，
                        // 因为那次的响应会带回同一个 RequestId。
                        // 空数组 = Notify 那次已完成、无事可回（见 CompleteWithoutReply）。
                        if (cachedFrame is { Length: > 0 })
                            await session.SendEncodedAsync(RewriteRequestId(cachedFrame, inbound.RequestId))
                                .ConfigureAwait(false);
                        return;
                    }
                    dedupeKey = DedupeHandle.ForConnection(key, lease);
                }
            }

            var message = Serializers.Deserialize(inbound.MsgId, inbound.Payload);
            var ctx = new MessageContext
            {
                MsgId = inbound.MsgId,
                RequestId = inbound.RequestId,
                Flags = flags,
                Message = message,
            };

            // 只量管线执行，不含上面的闸门与反序列化：运维问「哪个 handler 慢」时，
            // 把限速/鉴权/去重的开销摊进 handler 耗时只会让数字无法归因。
            // 没有监听者时 activity 为 null、histogram 的 Record 是一次空委托调用。
            // 节点级在途上限：拒绝比排队好——排队的请求最后一样超时，还占着连接与内存。
            if (!_inFlight.TryEnter())
            {
                _metrics.Shed();
                ApexTelemetry.Shed.Add(1);
                // 被拒的请求根本没执行：去重键必须放手。留在「执行中」的话，
                // 客户端照提示退避后原样重发，会被当成「还在处理」静默吞掉，直到去重窗口过期。
                if (dedupeKey is { } shedKey) await ForgetDedupeAsync(shedKey).ConfigureAwait(false);
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(inbound.RequestId, ErrorCodes.Unavailable,
                        $"本节点在途请求已达上限 {_options.MaxConcurrentHandlers}，请退避后重试").ConfigureAwait(false);
                return;
            }

            long startedAt = MonotonicTimer.GetTimestamp();
            var activity = ApexTelemetry.StartHandler(inbound.MsgId, session.UserId);
            try
            {
                await _pipeline.InvokeAsync(session, ctx, CancellationToken.None).ConfigureAwait(false);
                ApexTelemetry.HandlerDuration.Record(
                    MonotonicTimer.ElapsedMs(startedAt, MonotonicTimer.GetTimestamp()),
                    new KeyValuePair<string, object?>("apex.msg_id", inbound.MsgId),
                    new KeyValuePair<string, object?>("apex.outcome", "ok"));
            }
            catch
            {
                ApexTelemetry.HandlerDuration.Record(
                    MonotonicTimer.ElapsedMs(startedAt, MonotonicTimer.GetTimestamp()),
                    new KeyValuePair<string, object?>("apex.msg_id", inbound.MsgId),
                    new KeyValuePair<string, object?>("apex.outcome", "error"));
                throw;
            }
            finally
            {
                _inFlight.Exit();
                activity?.Dispose();
            }

            if ((flags & FrameFlags.RpcRequest) == 0)
            {
                // Notify 也带了幂等键：执行完了要标一声，否则重发会被当成第一次请求再执行一遍。
                // 标成「已完成、无事可回」而不是丢掉条目。
                if (dedupeKey is { } notifyKey) await CompleteDedupeAsync(notifyKey, null).ConfigureAwait(false);
                return;
            }

            var reply = ctx.ShortCircuited || ctx.Reply is null
                ? Session.BuildError(
                    inbound.RequestId,
                    ctx.ErrorCode == 0 ? ErrorCodes.Internal : ctx.ErrorCode,
                    ctx.Error ?? "handler 未返回响应")
                : session.BuildReply(inbound.RequestId, ctx.Reply.Value.MsgId, ctx.Reply.Value.Body);

            // 成功的响应才进去重表：失败可能是瞬时的（数据库抖了一下），
            // 把错误也缓存两分钟等于让玩家在两分钟内反复拿到同一个失败。
            if (dedupeKey is { } completedKey)
            {
                if ((reply.Flags & FrameFlags.Error) == 0)
                    await CompleteDedupeAsync(completedKey, FrameCodec.ToArray(reply)).ConfigureAwait(false);
                else
                    await ForgetDedupeAsync(completedKey).ConfigureAwait(false);
            }
            await session.SendFrameAsync(reply).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 细节只进服务端日志；对端只拿到一个稳定错误码和人话。
            // 原来这里直接回 ex.Message：仓储连接串、驱动类型名、文件路径都会漏给客户端。
            Error?.Invoke(ex);
            var code = CodeOf(ex);
            if (dedupeKey is { } failedKey)
            {
                if (ex is ActorOutcomeUnknownException)
                {
                    // 结果未知（Actor 已经开始执行却没等到它做完）：这一次可能已经生效了。
                    // 放手的话，同一个 RequestId/幂等键的重发会把同一笔操作再做一遍。
                    // 把这次的错误当成「这次请求的结果」记下来，重发拿到的是同一句话。
                    if ((flags & FrameFlags.RpcRequest) != 0)
                        await CompleteDedupeAsync(failedKey,
                            FrameCodec.ToArray(Session.BuildError(inbound.RequestId, code, Describe(ex))))
                            .ConfigureAwait(false);
                    else
                        await CompleteDedupeAsync(failedKey, null).ConfigureAwait(false);
                }
                else
                {
                    // 其余失败必须放手：不放的话这个 (uid, 连接, MsgId, RequestId) 会永远停在「执行中」，
                    // 客户端重发只能等到 RPC 超时——比根本没做去重更糟。
                    await ForgetDedupeAsync(failedKey).ConfigureAwait(false);
                }
            }
            if (code == ErrorCodes.RateLimited) _metrics.RateLimited();
            if ((flags & FrameFlags.RpcRequest) != 0)
                await session.ReplyErrorAsync(inbound.RequestId, code, Describe(ex)).ConfigureAwait(false);
        }
    }
}
