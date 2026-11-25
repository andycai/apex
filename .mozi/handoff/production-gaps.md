# NexTs 生产化缺口清单（本轮未取证项）

本轮交付的三片（经济幂等、入站字节预算、权限/密钥轮换）只覆盖了「逻辑正确」。下面两项是
把它们放到真实流量与真实故障下仍然会漏的地方，**本轮没有取得证据**，因此不能当作已具备
生产条件。

每项都写成可判定的完成条件：能跑出一条命令、能看到一个数字或一次断连，才算完成。

## (d) 未认证连接、半包与慢发送的截止时间治理

> 状态补充（2026-11-22）：前四条完成条件已由自测 `[42]`（`SelfTestConnectionDeadlines.cs`）覆盖，
> KCP 建连上限由 `[43]`（`SelfTestKcpCap.cs`）覆盖。仍然未取证的是「真实网络下的半开连接
> 行为」（NAT 超时、丢包重传、内核 listen 队列打满时客户端的表现）——那只在真实链路上能测。

现状（读代码得出，未跑压测）：

- 连接一建立就占一个名额：`src/NexTs.Core/Server/ServerHost.cs:230` 在 `OnConnected` 里
  `Interlocked.Increment(ref _connectionCount) > MaxConnections` 就拒连，而认证发生在之后
  （`ServerHost.cs:308` 的认证闸门）。也就是说 1024 个「连上就沉默」的 socket 就能把在线
  玩家挡在门外，且不违反任何一条现有断言。
- 没有「未认证连接存活上限」：`Session` 只在收到帧时判断是否已认证，从未按时间判断。
  握手完成后一直不发登录的连接可以永久占位（KCP 层同理，见下条）。
- KCP 层连上限都没有：`src/NexTs.Transport.Kcp/KcpServerTransport.cs:43` 的
  `ConcurrentDictionary<int, KcpConnection> _connections` 只增不减，`MaxConnections` 在
  `ServerHost` 那层才拦，而 KCP 的对端状态、发送窗口、`PumpLoop`（每 2ms 遍历全部连接，
  见 `KcpServerTransport.cs:119-125`）是按连接计的。握手前（CONNECT 到达、还没发任何业务帧）
  的资源开销没有闸门。
- 半包：`src/NexTs.Core/Protocol/Frame.cs` 的 `FrameAssembler` 有 `MaxBufferBytes` 上限
  （超限即抛，由传输层断连，见 `src/NexTs.Transport.Tcp/TcpServerTransport.cs:130`），所以
  单连接半包不会无限吃内存；但没有「半包停留时长」概念——一个每 30 秒发 1 字节的连接可以
  永远停在半个帧上而不触发任何上限。
- 慢发送：出站侧有字节预算（`KcpServerTransport.cs:48` `MaxQueuedBytes = 8MB`、
  :247 的 `_sends.Count >= MaxQueuedSends || data.Length > MaxQueuedBytes - _queuedBytes`
  直接抛 `IOException`）；TCP/WebSocket 侧只有 `Session.SendFrameAsync` 的
  `SemaphoreSlim _sendGate` 串行化。慢客户端把内核发送缓冲塞满后，`WriteAsync` 会一直挂着，
  而它的挂起不会让任何计数器变红——只有间接的入站队列溢出会把它踢掉。

完成条件（缺一不可）：

1. `ServerOptions` 增加 `AuthenticationTimeout`（默认 10s）与 `IdleTimeout`（默认 5min）：
   超时未认证 / 长时间既无入站帧也无出站吞吐的连接，服务端主动关闭，并留下
   `Notice`（沿用 `Detach` + 可观测文案的既有做法）。
2. 未认证连接的**独立**名额上限（例如 `MaxUnauthenticatedConnections`，默认 ≤
   `MaxConnections` 的 10%），使沉默连接无法挤掉在线玩家。判定方式：建 N 个只连不发的
   连接，第 N+1 个官方客户端仍能登录成功——一条自测即可证明。
3. KCP 传输层的连接闸门（握手前后都要有），以及 `_connections` 在异常路径上的回收证明。
4. 慢发送的显式判据：出站积压超阈值即判定慢消费者并断连（与入站 `SessionOverflowReason`
   对称），而不是靠对端内核缓冲慢慢消化。
5. 上面的每一条都要有可复跑的压测：`scripts/soak.sh` 增加「沉默连接」「半包连接」
   「只收不发」三类客户端，跑 10 分钟输出：连接数曲线、被踢次数与原因分布、进程 RSS。

风险（为什么不能跳过）：这些都是**零成本**的攻击面——不需要登录、不需要构造合法帧，
只要会连 socket。现有 [37] 只证明了「已认证的慢消费者会被踢」，它无法覆盖认证之前的资源。

## (e) 真实环境验证、容量与运维闭环

现状：

- 真 Mongo 只证明了单进程、单库、无故障的读写与幂等（`samples/Server.Host/MongoProbe.cs`，
  库名 `nexts_probe`，跑法 `scripts/verify_mongo.sh`）。**没有**验证：主从切换、写关注等级
  （WriteConcern/ReadConcern 与 `CommitAsync` 的语义是否匹配）、网络分区下的
  `StateConflictException` 重试、`SaveAsync` 部分成功（写入成功但客户端超时）时的行为。
  经济幂等账本 `PlayerState.AppliedOps`（上限 1024 条 + 120s 时间窗，`samples/Server.Host/Domain.cs`）在
  「同一键在窗口之后被重放」时会**再执行一次**——这是有意的边界，但需要一条明确的
  业务规则（按时间窗拒绝旧请求）才能上线：现在窗口外的重放会当成新操作执行。
  （替换掉原来的「上限 64 条、按条数淘汰」：那个版本在忙碌玩家身上几十秒就写满，
  重发窗口里最早的键被静默挤掉，同一操作重发就会重复生效。判据 [55]。）
- 发布产物：**Native AOT 已跑通**（`scripts/aot.sh`：发布 + 用同一套断言跑发布件，345 条全绿，
  单文件 25MB vs JIT 目录 209MB；8 连接浸泡 28 万 msg/s vs JIT 8.6 万）。AOT 下 JSON 必须走
  source-gen 元数据（`samples/Server.Host/DemoJson.cs`），漏登记的表现是每次落库都抛
  `Reflection-based serialization has been disabled` 然后 Actor 逐个停机——已记在
  `docs/mozi/agent-notes/implemented/architecture/2026-11-22-aot-json-source-gen.md`。
  **MongoDB 存储在 AOT 下已定性为不可用**（不是「未验」）：驱动的 BSON 类映射与序列化器靠运行时反射，
  不裁剪时启动炸 `MissingMethodException: No suitable constructor found for serializer type:
  'StringSerializer'`；把 `MongoDB.Bson`/`MongoDB.Driver` 声明成 `TrimmerRootAssembly` 之后
  `BsonClassMap.AutoMap()` 映射到 0 个成员，写入只落一个 ObjectId `_id`、`state/version/updatedAt` 全丢、
  读回 null（`/tmp/dumpdoc` 直查库取证）——静默丢数据。现在按 `RuntimeFeature.IsDynamicCodeSupported`
  在 `MongoStateRepository` 构造时直接拒跑，判据在 `scripts/aot.sh` 最后一段。
  仍未验：IL2CPP（Unity 侧）、Linux 交叉发布的运行时验证。
- 长稳：单机回环 1 小时已跑过（AOT 发布件、8 连接、内存仓储，`/tmp/soak3600c.log` 形态的日志）：
  5.26 亿帧、平均 146091 msg/s、p50 1.0ms / p99 9.0ms / max 450ms，托管堆 0.7MB → 2.7MB、
  RSS 22.5MB → 25.4MB，收尾后 Session 绑定表与 Actor 容器都回落到 0，零服务端错误。
  但这轮**中途机器被外部负载压到 load 61**（同机上 Unity 与其他代理），吞吐在 5 万–22 万之间
  跟着外部负载走，所以那个平均数不是容量数字，只能当「长跑不劣化、不泄漏」的证据。
  仍未验：Mongo 存储下的长跑、真网卡/跨机。
- 长稳（≥100 连接，2026-11-23 补）：新增 `scripts/soak-split.sh` 分进程装置，128 连接 / 300s 全绿——
  8416 万帧、零丢帧、零登录失败、服务端入站 306048 msg/s、p50 10ms / p99 60ms、服务端 451B/帧，
  收尾后在线连接回落到 0、SIGTERM 退出码 0。300 连接 / 180s：2992 万帧、零丢帧、服务端 181335 msg/s、
  p50 26ms / p99 504ms，但**6/300 建连失败**（超时 0 / 拒连 2 / 其它 4），服务端日志无任何拒绝行——
  未归因（机器同时被外部构建压到 load 13→51）。**128 连接 / 1800s 也是绿的**：3.18 亿帧、零丢帧、
  527B/帧（与 300s 那轮的 451B 同量级，不随时长爬升）、在线连接 0→0、SIGTERM 退出码 0；
  该轮的 p99 336ms 是机器 load 30–80（8 核）造成的，不可引用。两轮都是内存仓储；
  Mongo 存储下的长跑仍未做。
- 分配归因（2026-11-22 补）：同进程 soak 量到的「每帧 2.4KB」是客户端+服务端合计。
  拆成两个进程后（服务端 `--serve`，客户端 `--load`，`scripts/alloc.sh`）：服务端 829B/帧
  （8 连接）/ 866B/帧（64 连接），客户端 301B / 298B，两者都不随连接数增长。
  所以「一次请求在服务端造多少垃圾」约 0.85KB，其余是同进程测量自带的（监视线程采样、
  堆测量、两侧抢同一批核）。仍未验：Mongo 存储路径下的每帧分配、以及入站大包（>几 KB）
  时的分配——现在的负载只有加币与读数两种小帧。
- 没有监控与告警出口：`NexTs.Core` 只暴露 `Notice`、`PersistError` 两个事件和
  `ConnectionCount`/`OrphanResponseCount` 之类的属性（`ServerHost`、`Session`、`NetSession`），
  没有指标快照结构、没有 /healthz、没有告警规则。经济提交失败（`IActor.CommitError`）、
  入站溢出（`SessionOverflowReason`）、权限拒绝（[38] 的 Notice）现在都只是日志文本。
- 没有恢复演练：`ActorSystem.StopAllAsync` 失败会保留实例（“Actor 最终落库失败，保留实例
  以便重试”），但没有「进程被杀 → 重启 → 经济状态与账本是否自洽」的演练脚本。

完成条件：

1. Mongo 故障注入矩阵：副本集切主、写关注不足、网络分区各一次，每次给出
   「提交失败的请求收到 500 而不是成功」+「重启后余额与账本自洽」两条实测结论。
2. 幂等键的时间窗规则落地并有测试：超出保留窗口的键必须被拒绝（而不是重放执行）。
3. ~~`dotnet publish -c Release -r linux-x64`（以及一个 AOT 目标）跑通默认自测~~ —— AOT 在本机
   osx-arm64 上已过（`scripts/aot.sh`）。**剩余**：Linux x64 交叉发布跑通自测。
   ~~AOT 下用 `--mongo` 跑 `--mongo-probe`~~ —— 已定性为不可用并改为启动即拒（见上），
   不再是「待验」。
4. 长稳压测基线：≥1 小时已过（8 连接、内存仓储，见上）；≥100 连接已过（128 连接 / 300s 与 / 1800s，分进程）。
   **剩余**：300 连接那 2% 建连失败要归因（要一台空闲机器，把内核 backlog / accept 循环分开）、
   Mongo 存储下的长跑、真网卡/跨机。
5. 指标快照 + /healthz：`ServerHost` 暴露一个只读快照（连接数、入站溢出次数按原因分、
   RPC 错误按 code 分、Actor 提交失败数、在途请求数），并有一条自测断言「溢出一次，
   快照里对应计数 +1」。
6. 演练脚本：SIGKILL 一个正在提交经济操作的进程，重启后校验「账本命中或余额只生效一次」。

## (f) 冷眼审查发现、但本轮未修的问题

它们是「已知的行为选择或已知的窄缺口」，不是未知风险。每一条都附了判据，修的时候不必再推理。

1. **重登不踢掉仍在线的旧连接（`ServerHost` 的 resume 分支）**：会话票认回同一 uid 时，
   若该 uid 仍有一条活连接，新一轮登录会拿到新的 `SessionId`，旧连接的那张票因为 id 不匹配
   而失效——但**旧连接本身仍在**，它的 socket 继续收发，直到自己超时。对端「占着连接不干活」
   就是白拿一个名额。判据：登录成功后同一 uid 的旧连接必须被服务端主动关闭，并有一条
   `[38]` 风格的断言。
2. **`RpcResponse` 帧不进字节预算**（`Session.OnData` 的 response 分支）：它不排队、当场处理，
   所以不受 `InboundQueueBytes` 约束，只受 `MaxFrameSize` 约束。判据：一条连接持续发大体积
   响应帧时的 CPU 占用有上限证据，或在解析前也过一道字节闸。
3. **幂等账本的淘汰按时间戳、不是插入序**：同一毫秒内写入的键谁先淘汰不确定（键是客户端
   一次性键，不会重复，所以影响仅是「淘汰顺序不可预测」）。要按插入序淘汰就得在
   `AppliedOp` 上加序号字段（状态文档格式变更），本轮不做。
4. **自测里有几处假覆盖**：早期用例中「重放返回当初的结果」这类断言是拿同一个值跟自己比；
   `[38]` 的「越权广播只回 Notice」没有断言「对端确实没收到 ChatPush」。判据改成
   行为断言（对端收不到 push）而不是文本断言。

## (g) 通道加密与身份吊销

这两片是「身份在公网上能被冒用多久」的问题，2026-11-22 补齐了 TCP 通道与令牌吊销，
但都还有明确的未完成面：

1. **WS 与 KCP 通道仍是明文**。TCP 之外的加密需要在各自传输里单独做，本轮只做了裸 TCP。
   完成条件：WS 走 `https://` 前缀 + 系统证书绑定后 `[45]` 同款端到端用例跑通；KCP 是 UDP、
   套不上 TLS，要么经内网 TLS 中继（部署侧），要么在 `ITransport` 之上加 AEAD 帧
   （会话密钥 + 递增序号抗重放），并各有一条「篡改/重放被拒」的自测。
2. **吊销表是进程内内存表**（`src/NexTs.Core/Security/TokenRevocations.cs`）：重启即遗忘，
   被封的账号在重启后拿封号前签的票还能进。完成条件：吊销记录落 Mongo（或 Redis）后
   重启仍拒绝，且过期条目有清理与测试。
3. **运营触发路径只做到框架层**：`ServerHost.KickDeviceAsync`（踢设备 + 写审计）与
   `TokenRevocations.RevokeDevice` / `RevokeNow` 都有了、也有 `[82]` 19 条断言，
   但**没有一条带权限闸（`admin`）的管理消息**把它们接上去，所以现在只有代码调用、没有运营后台入口。
   完成条件：一条 `rpc_req` 的 GM 指令（`MessagePermissions` 要求 `admin`）、
   它调 `KickDeviceAsync` + `RevokeDevice`、自测里断言「非 admin 调它是 403」且审计里留下操作者 uid。
4. **TLS 默认关闭**（`src/NexTs.Transport.Tcp/TlsServerOptions.cs`）：唯一理由是已发出去的
   客户端还没有 TLS 能力，一旦默认打开会让它们全部连不上。这是迁移问题，不是省事——
   完成条件：客户端支持 TLS 后把默认值改成「必须显式声明明文」，并给迁移期开关一个到期时间。
5. **证书是单个静态证书**（`--tls` 只读 `NEXTS_TLS_PFX`）：到期即全站连不上，也没有轮换窗口。
   完成条件：双证书热切换 + 到期前告警。

## 结论

在有 (e)(f)(g)(h) 证据之前，本项目适合：**内部联调、单机小规模、非经济敏感玩法**。
不适合：**公开网络上的大型游戏生产业务**——理由不是功能缺失，而是「未认证资源」与
「故障下的经济一致性」这两处仍然只有推理，没有实测。

## (h) 停机与灰度

已取证（2026-11-22）：

- 信号：SIGTERM 显式注册（`PosixSignalRegistration`），不再靠 `ProcessExit`；SIGINT 走
  `Console.CancelKeyPress`。`scripts/drain.sh` 用真进程 + 真 SIGTERM 验到三件事：
  `/healthz` 运行时 200、摘流窗口内 503、退出码 0 而不是被信号打断的 143。
- 顺序：`BeginDraining()`（探针 503 + `OnConnected` 关新连接 + 已有会话照常收发）→
  `DRAIN_GRACE_MS` 观察窗 → `StopAsync()`（停传输、Complete 会话、等在途消费链）→ 关 Actor。
  自测 `[65]` 八条，含「摘流期间已连上的会话照常收发」与「先摘流再停服，在途写入仍然落库」。
- 退出码：0 = 排空完成，2 = 排空超时。2 的判定来自 `StopAsync` 抛出的 `TimeoutException`
  （`[RStop]` 已证明超时确实抛）。

仍未取证：

1. 退出码 2 的端到端证据：需要一个超过 `ShutdownDrainTimeout`（5s）的在途 handler，
   `--serve` 里没有这种操作。完成条件：`scripts/drain.sh` 增加一条 case，模拟慢 handler
   使排空超时，断言退出码 2 且日志出现「排空超时」。
2. 灰度语义本身：摘流窗口假设「负载均衡会在这段时间里把节点摘掉」，本轮没有 LB 参与，
   也没有「两个实例交替重启、玩家不掉线」的证据。完成条件：两个实例 + 一轮滚动重启，
   期间客户端持续收发包，断言零失败、零重连。
3. SIGINT（Ctrl-C）在脚本里测不出来：非交互 shell 用 `&` 起的进程按 POSIX 继承 `SIGINT=SIG_IGN`。
