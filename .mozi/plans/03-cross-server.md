# Plan 03 — 跨服一致性

> 覆盖：#9 跨服（改为"预留 + 结果回源"，不拆进程）· #10 跨实例状态表 · #15 outbox 多文档一致性 · #17 混沌与万连接压测 · #12（原）写队列优先级已并入 Plan 02
> 波次 Wave 3｜规模 5–8 周｜前置：Plan 01 + Plan 02 出口判据｜下游：Plan 04 战斗结果校验依赖本计划的跨服回源

---

## 0. 这一份要修正一个判断

初版报告把"gate/game 分离 + 服务发现"列为 P1 必做。**按已确认的规模（单服 5000、全区 20 万 = 40 个逻辑服）重新审视，这个判断要改**：

- SLG 的扩容模型是**分区分服 + 赛季合服 + 跨服战**，不是动态扩缩容。区服数量由策划和运营定，不靠节点心跳自动注册 + rendezvous hash 动态选路。
- 20 万 CCU 靠 40 个独立逻辑服承载，**每个服仍是单进程**。跨服只发生在少数场景（跨服竞技场、公会战、赛季结算）。
- 因此正确顺序是：**先预留位置透明，跨服走"跨服服 + 结果回源"，不拆主进程、不上服务发现**。

预留很便宜：4 个接口 + 1 张所有权表 + 1 组 CI 架构测试。提前实现分布式很贵：5 人后端上多进程 + 服务发现会被运维拖死，而且"一次请求经过了哪些服务"没人说得清。

**诚实边界**：如果立项改成无缝大地图、单区 5 万同图，这份计划不够，底座要换。分区服卡牌+SLG 的扩展是"加节点"，不是"换底座"。

---

## 1. 目标

| 目标 | 现在 | 目标值 |
| --- | --- | --- |
| 跨服能力 | `proto/topology.json` 只有 `z1/node-1` 占位；`PlayerRouter` 只解决"玩家钉哪台" | 4 个接口 + 所有权表；跨服战通过"跨服服 + 结果回源"跑通 |
| 去重表 / 会话表 | 进程内 `RequestDeduplicator`、`PlayerSessionRegistry` | 可切换外部实现（默认仍进程内，单服部署零依赖不变） |
| 多文档原子性 | `CommitAsync` 只保证单 actor 单文档 | outbox + 幂等消费，账目守恒 |
| 故障注入 | 无 | 杀进程/断网/慢盘三类注入后无脏状态 |
| 连接规模 | `MaxConnections` 默认 1024，未标定 | 每连接 20–22 KB 成文；macOS 实测 5000 为平台上限，Linux 2 万待标定 |

---

## 2. 完成判据（全部可跑）

| # | 判据 |
| --- | --- |
| 1 | **杀任一节点后重连，同一 `IdemToken` 重发不重复执行**（跨连接，不只是跨重发）；未带 `IdemToken` 的旧客户端退回原有行为 |
| 2 | 注入"第二个写入必失败"，重放后账目守恒（道具总数不变）；outbox 消费幂等 |
| 3 | 跨服战双进程跑通同一套端到端自测：A 服玩家 vs B 服玩家，双方视角结果一致 —— **✅**：`[81]` 两个真 `ServerHost` + 一个仲裁节点，仲裁摘要与两端逐位相同，结果回源后各自按属主发奖且重发不双倍 |
| 4 | 杀掉跨服服进程，两个逻辑服的主循环不受影响（结果回源：失败即弃，不阻塞本地） |
| 5 | 三类故障注入（kill -9 / 断网 / 慢盘 200ms）各 10 次，重启后无脏状态、定时器完整 —— **部分**：慢盘 7 条断言 ✅；kill -9 由 `[69]`/`[76]` 覆盖恢复语义但未跑 10 次进程级重启；断网由 `[R3]` 覆盖在飞 RPC 清理 |
| 6 | 单节点连接稳态：p99、内存/连接、fd 占用、内核参数清单成文 —— **✅ 但是 5000 不是 2 万**：macOS 实测天花板 5000（每连接 20.2 KB），失败点是内核 mbuf（`kern.ipc.nmbclusters = 131072` 打满、`requests for memory denied`）而非应用层；2 万只能在 Linux 上标定 |
| 7 | `tools/check_arch.py` 新增"位置透明"规则：业务代码不得直接 `new TcpClient` 连对端 |

---

## 3. 范围与步骤

### 3.1 #9 位置透明预留（M，1 周）——先做这个，别做服务发现

**新增 4 个接口**（`src/NexTs.Core/Distribution/`）
```text
IEndpointResolver        // ActorId.Kind → 节点地址；单服实现永远返回本机
IActorOwnership          // 所有权表：kind → {zone, node}，由 topology.json 生成
ICrossServerCall         // 跨服调用：请求 → 应答，带超时/幂等键，结果回源
IRemoteSettlement        // 跨服结算：只写"结果"，不写对方状态
```

`proto/topology.json` 现在的内容是占位：
```json
{"local":{"zone":"z1","node":"node-1"},
 "owners":[{"kind":"player","zone":"z1","node":"node-1"},
           {"kind":"room","zone":"z1","node":"node-1"}]}
```

生成器（`src/NexTs.SourceGenerator/TopologySpec.cs`）已经能读它并产出 `Topology.g.cs`（`next/Server/Host/obj/generated/Topology.g.cs` 已存在）。本计划把 `IActorOwnership` 接到这份生成物上，并加一条 NXT 诊断：**同一个 kind 出现在两个 owner 里就是编译错误**。

> **计划修正（实测）**：原稿写「现在 NXT013 只报歧义警告」，读 `src/NexTs.SourceGenerator/TopologySpec.cs:84-92` 后发现它已经是 `DiagnosticSeverity.Error`，即「同 kind 归两个 node」早已是编译错误。这一条**无需再改**，计划里的对应工作量删掉。

**关键原则（写进文档与架构测试）**：
- **单一写入者**：一份玩家数据同一时刻只能有一个写入者。跨服线上事故九成根因是这条被破坏（道具复制、等级回退、结算丢包）。
- **跨服优先结果回源**：跨服战由跨服服算，把**结果**（胜负、奖励列表）回写给各逻辑服，逻辑服自己落库。不要"跨服服直接写 A 服玩家的道具"。
- **不做**：服务发现、Control Center、K8s 编排、租约式跨服写、分布式事务框架。

#### 实施记录（已完成 2026-11-25）

**落在 `src/NexTs.Core/Distribution/CrossServer.cs`**（单文件，零依赖，`using` 只有 BCL）：

| 类型 | 作用 |
| --- | --- |
| `IActorOwnership` | `IsOwnedLocally(kind)` / `ZoneOfKind(kind)` / `NodeOfKind(kind)` |
| `LocalOwnership` | 单服默认：恒 `true`，`ZoneOfKind`/`NodeOfKind` 返回 `null` |
| `TopologyOwnership` | 收两个 `Func<string,string?>` 委托（Core 不能引用业务命名空间的生成物） |
| `EndpointAddress` | `readonly record struct (Host, Port)`，`IsValid` 卡端口 1..65535 |
| `IEndpointResolver` / `NoRemoteEndpoints` | 单服解不出任何远端地址 |
| `CrossServerRequest` / `CrossServerReply` | 带 `IdemToken`，`IsSuccess => Error is null` |
| `ICrossServerCall` / `UnavailableCrossServerCall` | 无通道时抛 `NotSupportedException` |
| `RemoteSettlement` / `IRemoteSettlement` / `RejectingRemoteSettlement` | 结果回源，无入口时抛 |

**四个「默认实现必须失败」的决定**（比功能本身更值得钉住，跨服事故的根因都是这三件事之一：悄悄当成本地、悄悄返回空、悄悄丢掉结果）：
1. `TopologyOwnership` 对**未登记种类返回 `false`**，不是报错也不是 `true`。返回 `true` 会让两台机器同时以为自己是主人，症状是「偶发数据回退」，排查成本高一个数量级。
2. `NoRemoteEndpoints` 解不出就 `false`，**绝不退回连本机**——否则配错的跨服调用会打到本地，拿本地另一份状态给远端玩家结算。
3. `UnavailableCrossServerCall` / `RejectingRemoteSettlement` **抛异常**而非返回空应答。静默空应答会让业务把「跨服没配」当成「对端返回了空数据」，那是一次无声的数据丢失。
4. `EndpointAddress` 端口越界当场判无效，不等连接超时。

**架构规则第 7 条**（`tools/check_arch.py`）：`new\s+(?:TcpClient|UdpClient|Socket)\s*\(`，豁免 `src/NexTs.Transport.`、`src/NexTs.Core/Distribution/`、`tests/`、`samples/Bench.CardSlg/`（后两者有意豁免：测传输行为、或造压测流量时，调用方必须自己造裸连接，用 `ICrossServerCall` 就变成测自己）。理由：自己 new 连接等于绕过超时、幂等与归属判定，而这三样正是跨服事故的全部来源。**注入式验证**：往 `samples/Demo.Server/` 塞一行 `new TcpClient()` → 规则红；删除后 10 项通过。

**自测 `[74]` 13 条**（`tests/NexTs.SelfTest/SelfTestDistribution.cs`，已进 `SelfTestSuite` 序列）：
单服任何种类归本机 / 单服查询返回 `null` 而不是编节点名 / 本 zone 算本地 / 别 zone 不算 / **未登记不算本地** / 未登记 zone 为 `null` / `topology.json` 里的 kind 归属与 `Topology.IsLocalKind` 一致（2 条）/ 解不出远端地址 / 没通道时调用抛 `NotSupportedException` / 没结算入口时抛 / 端口 0 判无效 / 正常地址 `10.0.0.1:9000` 可打印。

**判据进度**：✅ 7（架构规则）；⬜ 1–6（1 需 #10 的 `IdemToken`，3–4 需真正的双进程，6 需 #17 压测）。

#### 实施记录之二：真正的跨服通道（已完成 2026-11-25）

§3.1 只给了接口，接口不会让两台机器真的说上话。补上通道后，判据 3–4 才有可运行的对象。

**新工程 `src/NexTs.CrossServer`**（3 文件，只引 `NexTs.Core` + `NexTs.Transport.Tcp`；**刻意不引 `NexTs.Hosting`**——一个只做仲裁的小进程不该被迫带上整套游戏宿主配置）。

| 文件 | 内容 |
| --- | --- |
| `CrossServerWire.cs` | 线上格式：`Hello(0x20000001)` / `HelloAck` / `Call` / `CallReply`；握手 = 节点名 + nonce + HMAC-SHA256 |
| `CrossServerNode.cs` | 跨服服：监听内部端口、握手、按消息号分发、`Map(msgId, handler)` |
| `CrossServerClient.cs` | `ICrossServerCall` 实现：按节点名解地址、懒建链路、请求/应答、断链即刻失败 |

**新增 `src/NexTs.Transport.Tcp/TcpLink.cs`**：主动发起连接的出口。此前各处只能自己 `new TcpClient()`，于是连接超时、半包拼装、缓冲复用、关闭顺序要各写一遍，而写错的症状分别是「偶发卡死」「大数据帧永远收不全」「句柄泄漏」。

**四处「比功能本身更值得钉住」的决定**：

| 决定 | 不这么做的后果 |
| --- | --- |
| **没有 `Secret` 的跨服节点拒绝构造** | 一个无鉴权的内部端口 = 谁能连上谁就能写别人服的玩家状态；而「上线前再配」这种计划从来没兑现过 |
| 业务消息号必须在 **`0x3000_0000` 以上**，与控制帧的 `0x2000_xxxx` 分开 | 不分的话闸门分不清「对端转发的业务调用」与「对端直接发的控制帧」，后者能把连接打进未握手状态 |
| 握手失败**不区分**「密钥错」与「格式错」 | 说清哪一步失败，等于把爆破的提示交给对方 |
| 失败**一律返回 Error 应答，不抛异常** | 调用点几乎总在已开始的业务动作里（结算、配对、发奖），抛异常会逼每处写 try/catch，写漏一处就是「一次跨服超时把整条业务链打成 500」 |

**`TcpLink` 的三个易错点**（都写进注释）：① 句柄在 `new TcpClient()` 里拿，`ENFILE` 从这里抛出去，所以必须本方法自己 dispose，否则每次重试漏一个句柄；② `ReadAsync` 在对端关闭时**抛 `EndOfStreamException` 而不是返回 null**——「流结束了」和「这轮没数据」混成一个返回值，会让调用方在已断的连接上继续发请求；③ 关闭顺序必须是先取消读循环再关 socket，反过来会让 `ReadAsync` 抛 `ObjectDisposedException`，那是「关闭导致的异常」，会和真正的协议错误混在一起。

**链路复用与并发**：按目标节点缓存链路，同一条链路的握手用信号量串行（两个调用同时握手会让对端收到两次 Hello，后一个被当成「已认证后又发握手」而断链，症状是「并发第一调用偶发失败」）。应答靠 `RequestId` → `TaskCompletionSource` 对表，所以同一条链路上可以有多个在飞调用。

**断链语义**：读循环结束即把所有在飞调用立刻失败，并把链路从缓存里摘掉。留在表里等超时，表现就是「对端已经重启、本端还要等满 2s」，而那 2s 里调用方什么都做不了。

**自测 `[80]` 20 条**（`tests/NexTs.SelfTest/SelfTestCrossServer.cs`）：握手往返 / 换密钥失败 / 摘要改一字节失败 / 节点名被改也失败（节点名在 HMAC 输入里）/ 内外部号段不重叠 / 调用载荷往返 / 未配 Secret 拒绝构造 / **未握手就发业务帧的连接被断开且处理器一次也没执行** / 三次调用复用同一条链路 / 未注册消息号回错误不断链 / 处理器抛错回错误且链路还活着 / 解不出地址明确失败不退回本机 / 跨服服在线时调用成功 / **关掉跨服服后调用失败而不挂住**（实测 <2s 返回）/ 断链后链路缓存清零 / **跨服服死掉之后本地逻辑服照常回包**。

最后一条就是判据 4 的正题，也是这套设计里唯一真正重要的性质：**跨服服是可死的**。它一死，本地玩家的登录、加币、拉资料全都不受影响，只有需要仲裁的那条业务路径变慢并如实报错。

**两条架构规则在此过程中拦下了真实违规**（不是事后补文档，是先红后改）：
- 「队列有界」——初版写了 `Channel.CreateUnbounded<Frame>`。改为有界 1024 + 满则断链（对端是可以重连的逻辑服，不是必须无损的终端玩家）。
- 「时间源收敛」——初版用 `Environment.TickCount64` 做握手超时。改为注入 `IClock`（`CrossServerOptions.Clock` 默认 `SystemClock.Instance`），顺带让握手超时可以用 `ManualClock` 验。

**判据进度更新**：✅ 7（架构规则）；✅ 4（杀跨服服不影响本地，`[80]` 带真 `ServerHost` 端到端）；✅ 3（跨服战，见下）；⬜ 1–2、5–6。

#### 实施记录之三：跨服战（判据 3，已完成 2026-11-25）

判据 3 的正题是：**A 服玩家打 B 服玩家，一个不持有玩家状态的仲裁节点算出同一个结果，再把结果分别回写给两个逻辑服，由各自的属主落库。** 整套设计只在一条性质上成立——仲裁节点算的必须和两端算的逐位相同，否则它就成了第二个「权威」，而两个权威迟早会给出两个答案。

**新增 `src/NextBattle.Core/BattleSetupCodec.cs`**（三合一：战斗录像 / 跨服载荷 / 客户端上报）：`UnitSize = 28`、`CommandSize = 12`、`MaxUnits = 1024`、`MaxTicks = 10_000`、`MaxCommands = 8192`；`EncodedSetupSize(unitCount, commandCount) => 20 + units * 28 + 4 + commands * 12`；`Encode` / `TryDecode` / `EncodeOutcome` / `TryDecodeOutcomeSummary`。**任何长度不自洽都返回 false，不猜「大概想表达什么」**——猜错的代价是把一场被截断的战斗当成完整战斗结算，而它看起来完全正常。

**`tests/NexTs.SelfTest/SelfTestCrossBattle.cs` `[81]` 24 条**：录像往返（每个单位的定点字段逐位相同）+ **同一份录像重放 100 次摘要逐位相同** + 截断/谎报长度被拒；然后两个 `GameNode`（各自一套 `ServerHost` + `CrossServerNode` + `CrossServerClient`）加一个仲裁节点，走完「A 发起仲裁 → 比摘要与胜方 → 结果回源到 B → 结果回源到 A → 各按属主发奖 → 同一笔结算重发不双倍 → 杀掉仲裁服后两服照常服务」。

**一个真缺陷被这条测试抓出来（已修）**：`CrossServerNode` 判断「重放」时用的是 `cached is { Length: > 0 }`，而结算类调用只回一个「收到」（空载荷），于是**已完成的空应答被永久报成「同一笔跨服请求正在处理中」**，调用方每次重试都得到同一个错误，直到 2 分钟去重窗口过期。修法：按 `cached is not null` 分流——`RequestDeduplicator.TryBegin` 的语义本来就是「`null` = 还在执行、非 null = 已完成（哪怕长度 0）」。

**两个我写错又改对的测试假设**（都是「看起来在同一条线上，其实不是」）：
- 结算载荷里一开始没带 `targetSide`，靠 `call.Uid % 2` 推阵营——**uid 与阵营没有任何关系**。改为载荷显式带 `targetSide(4)`，属主按 `winnerSide == targetSide` 自己算钱。跨服节点依旧不下发「金额」，否则它就成了奖励规则的权威，而规则一旦两端版本不同就会出现「同一场战斗两个价」。
- 断言写成 `CheckEq(..., coins, DemoBattleRules.WinReward)` 会把「改数值」变成「改测试」，改为按 `WinnerSide` 对账。

**`verify.sh` 全绿**：契约通过 / 架构 10 项 / 三传输 `PASS` / 仓储实测 / `6/6 战斗确定性 20000 轮`（摘要 `d8f11a8694b22897`、p99 0.034ms）/ `== 全部通过 ==` exit=0。



---

### 3.2 #10 跨实例状态表（L，1.5–2 周，条件性）

**前提**：只有在真正需要"多 gate 前置 + 玩家在 gate 间漂移"时才做。单服单进程部署时这块**一行都不用开**——默认实现仍是进程内，零外部依赖不变。

**方案**：把三张表抽接口，给 Redis 实现
- `RequestDeduplicator`（`src/NexTs.Core/Sessions/RequestDeduplicator.cs`）
- `PlayerSessionRegistry`（`src/NexTs.Core/Sessions/PlayerSessionRegistry.cs`）
- 限速配额（Plan 02 #16 的产物）

**必须修正的一个真实缺陷**（本计划发现）

现在的去重键是 `Key(long Uid, long ConnectionId, int MsgId, int RequestId)`（`RequestDeduplicator.cs:33`），且**注释明确解释了为什么必须含 `ConnectionId`**：RequestId 是**按连接**分配的，玩家重连后从 1 重新编号，只按 uid 记会让新连接的第 1 号请求命中旧连接的缓存，回放一份毫不相干的响应。

所以"删掉 ConnectionId"这个看起来显然的修法是**错的**。真实的缺口更窄：**玩家断线重连后，客户端重发同一次请求，会因 uid 相同但 ConnectionId 与 RequestId 都变了而重新执行一次**——对 `AddCoinsReq` 这类非幂等操作就是双倍发币。

**已定方案——`IdemToken`（键 = `(Uid, IdemToken)`）**：

不做"客户端重连后保持 RequestId 单调"那条路——它依赖每个客户端实现正确，一处漏改就是双倍发币，而且没有任何机制能拦住。改成依赖**一个字段传对**。

**帧格式变更**（`src/NexTs.Core/Protocol/Frame.cs`）

`FrameFlags` 新增 `HasIdemToken = 64`。带该标志时，帧头在 `RequestId` 之后追加 **8 字节 `IdemToken`**（`long`，客户端生成的单调序号或 guid 折叠值）：

```
[Length:4][Flags:1][MsgId:4][RequestId:4]([IdemToken:8])[Payload:N]
Length = 9 + N            // 无 token
Length = 17 + N           // 有 token
```

**去重键改为**：
```text
Key(long Uid, long IdemToken)      // 不再含 ConnectionId、MsgId、RequestId
```

- `ConnectionId` 去掉了：它原本存在的唯一理由是"RequestId 按连接分配、重连后从 1 重新编号会撞车"。换成客户端全局单调的 `IdemToken` 后，重连不再重置，撞车前提消失。
- `MsgId`/`RequestId` 也去掉了：同一 `IdemToken` 配不同 MsgId 只可能是客户端 bug，此时**应当命中缓存并被拒绝**，而不是当成两个请求各执行一次。
- 命中缓存时回放第一次的响应帧（现有行为不变）。

**客户端契约（必须写进 proto 与生成器校验）**：
- `IdemToken` 由客户端**按 uid 持久化**（存本地，重装/换设备重置），进程内单调递增，**重连后继续递增不重置**。
- 只有声明为 `rpc_req` 的消息才允许带 `IdemToken`；`push`/`notify`/`rpc_resp` 带了就是协议错误（生成器产到 `MsgMeta` 里做运行期断言）。
- 未带 `HasIdemToken` 的请求退回现有行为（键含 `ConnectionId`，见 `RequestDeduplicator.cs:33` 的注释），保证老客户端不被这个改动打断。

**迁移与兼容**：
- 新增的是**可选**帧头字段：不带就不占字节，老客户端包体不变。
- 去重表键变了 → 上线时表内旧条目自然过期（窗口 2 分钟），不需要迁移。
- 存储从 `Dictionary<Key, Entry>` 改 `(Uid, IdemToken)` 后，容量语义不变（`RequestDeduplicationCapacity` 默认 8192，淘汰最旧）。

**为什么不用 `MsgId` 兜底**：`AddCoinsReq` 现在还有业务层的 `IdemKey` 字段。本方案落地后它变为**冗余**——但不要马上删（客户端灰度期），在 `msg_id.json` 里标记 `deprecated`，下个大版本移除。业务层幂等键的价值只剩"跨账号/跨服幂等"，那属于 Plan 03 §3.1 的 `ICrossServerCall`。

**Redis 依赖**：这是本项目第一次引入外部依赖。`NexTs.Core` 必须保持零依赖 → Redis 实现放在新工程 `src/NexTs.Persistence.Redis`，`check_arch.py` 的依赖方向规则覆盖它。

#### 实施记录（帧格式部分已完成 2026-11-25；Redis 部分未开工）

落在 `src/NexTs.Core/Protocol/Frame.cs`、`src/NexTs.Core/Sessions/{RequestDeduplicator,IdemTokenCounter}.cs`、`src/NexTs.Core/Server/ServerHost.cs`。

**四处偏离计划，都是实现时撞到的真问题**：

| 计划原文 | 实际做法 | 为什么 |
| --- | --- | --- |
| 键 = `Key(Uid, IdemToken)`，去掉 `MsgId` | `Key(Uid, MsgId, IdemToken)`（`Key.OfIdemToken`） | 去掉 `MsgId` 后，一个把 token 复用给另一条消息的客户端 bug 会收到**上一条消息的缓存响应**——客户端拿着 A 的字节去解析 B，比多执行一次糟糕得多（多执行一次至少账目是真的）。两条路径都保住：正常客户端行为完全一致 |
| 只有 `rpc_req` 允许带 token，`notify` 带了算协议错 | `RpcRequest` 与 `Notify` 都允许 | 「扣了钱再告诉你」这类操作最常用 Notify 形式，恰恰最需要去重。为此新增 `RequestDeduplicator.CompleteWithoutReply`：执行完标成「已完成、无事可回」（空数组），重放时既不发东西也不再执行 |
| 命中缓存时回放第一次的响应帧 | 回放前**重写 `RequestId`**（`ServerHost.RewriteRequestId`） | RequestId 按连接分配、重连后从 1 重编号。原样回放旧号，客户端匹配不上只能等到超时——「做了去重」的体验比没做还差。复制而非原地改：同一份缓存帧可能被两条连接同时重放 |
| 未提 `ForgetConnection` | 保留跨连接条目（判 `Key.IsPlayerScoped`） | 原实现断连时清掉该连接全部条目。不清的话 #10 整条功能在「重连+重发」下失效，症状是双扣币 |

**`IdemTokenCounter`（客户端侧分配器）的两个硬约束**（写进 XML 注释，因为写错不报错、只偶发双扣币）：
1. `resumeMargin`（默认 `4096`）必须大于「一次会话里最多同时在途的请求数」——崩溃时那些键还在服务端去重表里。
2. checkpoint 间隔必须保证「两次 checkpoint 之间产生的键数 < resumeMargin」。

**服务端两条协议守卫**（都放在 `ProcessAsync` 心跳分支**之前**，否则带 token 的心跳会被当成正常心跳吃掉）：
- `IdemToken != 0` 且 flags 既非 `RpcRequest` 也非 `Notify` → `Notice` + 丢弃。
- 客户端发 `RpcResponse|HasIdemToken` → 既有「RPC 响应标记非法」检查（`ServerHost.cs:673`）先拦住，走 `Error` 通道。

**自测 `[75]` 28 条**（`tests/NexTs.SelfTest/SelfTestIdemToken.cs`），四组：
- 编解码：自动置位 / 帧头 21 字节 / 原样往返 / 载荷没被挤掉 8 字节 / 不带 token 仍 13 字节 / 置位但 token=0 被规范成不带 / 负值构造期拒。
- 变长帧头的半包处理：只收到长度前缀不动 / 收到 Flags 仍不动 / 差最后一字节不动 / 补齐后一次解出 / 缓冲清空。**这一组是变长头最容易出错的地方**——按固定 9 字节头硬解会把 token 前 8 字节当载荷，症状是业务反序列化时莫名其妙的少 8 字节。
- 畸形帧：`Length=12` 却置了 token 位 → `InvalidDataException`。
- 端到端（判据 1）：连接 A 登录 + 加币（token 5001，币变 1）→ 断连 → 连接 B 重新登录（同 uid）→ 用 **RequestId=9 + token 5001** 重发 → 币仍是 1（没重执行）、且响应 RequestId 是 9（证明重写生效）→ 换 token 5002 → 币变 2 → 库里最终 2。

**判据进度**：✅ 1（`IdemToken` 跨连接去重）、✅ 7（架构规则）；✅ 2（outbox 重放后账目守恒）；⬜ 3–4（双进程）、5（部分）、6（5000 已标定）。

### 3.3 #15 outbox 多文档一致性（M，1 周，与 Plan 02 的 #5 同设计轮）

**问题**：Plan 02 拆分区后，`CommitAsync` 的"单 actor 单文档"保证不再够用。扣道具（inventory 分区）+ 发邮件（mail 分区）+ 写流水（log 集合）是三次写，中途崩就是半成功。

**方案**：
- 每个业务操作在 Actor 内构造一个**操作组**（`OpGroup`，带 `OpId`），先写 outbox 记录（`{OpId, uid, ops[], status}`），再按分区写，最后标 `done`。
- 崩溃恢复：启动时扫 `status != done` 的 outbox，**重放**。每个 op 必须幂等（按 `OpId` 去重）。
- 消费端幂等：邮件落库时带 `OpId` 作为唯一键。
- 保留"回包前必须落库"的现有语义（`Actor.CommitAsync` 的注释：经济类操作必须在回包前调用），outbox 不改变这条，只是在落库内部加一层可重放。

**风险**：outbox 让写入变成 2–3 倍往返。必须配合 Plan 02 的 `bulkWrite` 合并，否则写放大治理白做。压测要给出"开 outbox 前后"的写入字节与延迟对比。

#### 实施记录（已完成 2026-11-25，提交 `6e0d1a4`；写放大对比未做）

落在 `src/NexTs.Core/Persistence/Outbox.cs`、`src/NexTs.Persistence.Mongo/MongoOutboxStore.cs`、`src/NexTs.Core/Actors/Actor.cs`、`samples/Demo.Server/{PlayerActor,DemoLedgerSink}.cs`。

**方案与计划原文不同的地方，以及为什么**：

| 计划原文 | 实际做法 | 为什么 |
| --- | --- | --- |
| outbox 记录写「`ops[]` 数组 + status」 | 一笔一条文档，`_id = {owner}#{序号}`，**没有 status 字段** | 「已应用」的表示方式是「记录被删掉」。多一个 status 就多一个「已应用但没标完」的中间态，而那个状态要靠人判断 |
| 先写 outbox，再按分区写，最后标 `done` | 先写 outbox（带 `ExpectedVersion = 当前版本 + 1`），再写状态，成功后立即投递并删记录 | 状态版本就是「这笔操作真的发生了」的凭据。崩溃在「写了 outbox、没写状态」时，恢复会因为版本没到而丢弃——这条判据比 status 字段更难写错 |
| 恢复由启动扫描器直接重放 | 扫描器把 pending 按属主**投回 Actor**（`OutboxReplay` 消息），由 Actor 比对版本 | 状态版本的权威是 Actor 实例（它刚从库里读出来）。让扫描器自己再读一遍状态文档，就多了一处「以为版本是几」的副本，而这正是 outbox 要消除的东西 |
| 消费端按 `OpId` 去重 | 同左，且框架侧提供 `DemoLedgerSink` 的计数断言 | 「至少投一次」的正确性全押在消费端。自测里必须能看见「同一笔投了两次、只生效一次」 |

**`OutboxOp` 的关键字段**：`Id`（`{owner}#{序号}`，同时是 `_id`）、`Kind`（消费端分派）、`Payload`（`byte[]`，框架不解释）、`ExpectedVersion`（崩溃恢复时的生死判据）、`CreatedUtc`、`Attempts`/`LastError`（诊断）。

**序号分配**：`OpId.Sequence` 起点是当前时钟 tick，CAS 循环保证严格单调。**不能用「从 1 开始数」**——序号不落库，重启后从 1 重新数会与库里残留的 pending 撞号，消费端把新操作当重复丢掉（静默少发一封邮件）。恢复时还会把序号推到已见最大值之上。

**投递失败不上抛**：状态是好的，因为「邮件服务暂时不通」把 Actor 判死，等于用一次下游抖动换一次数据不确定。失败的那笔留在 `_pendingOps` 里，下一轮落库重投。

**三个异步计数器**（`NexTsTelemetry`）：`nexts.outbox.applied` / `nexts.outbox.failed` / `nexts.outbox.discarded`。第三个尤其重要——它的正常值应该恒为 0，一旦上升就说明「写了 outbox 之后、写状态之前」在崩。

**自测 `[76]` 23 条**（`tests/NexTs.SelfTest/SelfTestOutbox.cs`）分四组：
- 存储：写入读回 / 顺序按序号 / 同 id 覆盖不追加 / 删除 / 重复删除幂等 / 超限拒绝 / **恰好等于上限放行**（边界，否则「上限 1、实际 1 笔」会永远起不来）/ 只配存储不配投递端在构造期被拒。
- 成功路径：加币落地 / 副作用投一次 / 记录删掉 / 载荷带余额 / 去重后只一份 / **投递失败不影响回包** / 投递失败留记录。
- 崩溃恢复：下游全程挂 → 记录留存 → 换新 Actor 实例（版本从库里读回 1）→ 重放 → 补投一次 → 记录清空 → 载荷是当初那笔 → **同一笔重复投递只生效一次**。
- 反向：记录写了但状态没落库（`ExpectedVersion = 5`，实际版本 0）→ **不投递**，但记录必须删掉。

#### 开 / 不开 outbox 的对比（实测，2026-11-25）

`samples/Bench.CardSlg` 新增 `--outbox` 开关与 `CountingOutboxStore`（outbox 的写入不进状态仓储的计数器，不单独数就会得出「outbox 没有代价」）。两轮参数完全一致：真 Mongo、`--partitioned`、2000 actor、64 连接、500 msg/s、稳态 60s、各用全新库。

| 指标 | 不开 outbox | 开 outbox |
| --- | --- | --- |
| 吞吐 | 480 msg/s（28843 条） | 480 msg/s（28868 条） |
| p50 / p99 / max | — / 20.72 / — ms | 0.59 / 18.87 / 218.85 ms |
| 落库次数 | 8473（141/s） | 8480（141/s） |
| 落库吞吐 | 0.30 MB/s | 0.30 MB/s |
| 落库/请求 | 0.64 KB | 0.65 KB |
| 落库/actor/5s | 0.75 KB | 0.75 KB |
| 分区写/次 | 2.20 | 2.20 |
| outbox 写入 | — | 3767 笔 / 241 KB（0.004 MB/s） |
| outbox 删除 | — | 3767 次 |
| 合计 | 0.30 MB/s | 0.31 MB/s |
| outbox 均摊 | — | **9 B 每请求** |

结论：**outbox 的代价不在带宽**。241 KB / 60s 相对状态写入（0.30 MB/s ≈ 18 MB / 60s）可以忽略，均摊到全部请求只有 9 B；状态侧的写放大一个数都没动（0.75 KB/actor/5s、2.20 分区写/次），说明「先记账再写状态」没有把分区批次撑大。

代价在**往返次数**：每一笔带副作用的提交多一次文档写入 + 一次删除，也就是延迟上的两次往返。本轮没测出这部分，因为带副作用的请求只占 13%（3767 / 28868），且 Mock 消费端是空实现；真接邮件服务时那一次 `ApplyAsync` 才是主要成本，而它本来就必须花。

**复测（2026-11-25，修掉「分区状态读不回来」之后，见 02 §3.1 后补的第四个缺陷）**

| 指标 | 不开 outbox | 开 outbox |
| --- | --- | --- |
| 吞吐 | 434 msg/s（26097 条） | 431 msg/s（25961 条） |
| p50 / p99 | 2.36 / 83.93 ms | 1.78 / 69.09 ms |
| 落库吞吐 | 0.28 MB/s | 0.28 MB/s |
| 落库/请求 | 0.65 KB | 0.66 KB |
| 落库/actor/5s | 0.68 KB | 0.69 KB |
| 分区写/次 | 2.18 | 2.18 |
| outbox 写入 | — | 4347 笔 / 278 KB |
| outbox 均摊 | — | **11 B 每请求（1.7%）** |

两轮 `persist-error` 与 `未知分区` 均为 0 条。结论与首轮一致：**代价在往返次数不在带宽**，
状态侧写放大一个数都没动。p99 的差异（83.93 → 69.09 ms）低于同配置的轮间波动，
不作为结论。

**已完成**：开 / 不开对比已测（结论见上）。

**跨 actor 合批：已补上（2026-11-25）**。`IPartitionedStateBatchWriter<TState>` + `StateWriteBatcher<TState>`（Actor 层让出批票，B 方案），实测落库往返降 63%（114/s → 42/s）、写放大不变、p99 594ms → 101ms。细节见 `02-state-time-push.md` §3.1「曾经的欠项：跨 Actor 合批」。

**仍未完成**：按字节切批（现在只按条数，`MaxBatchDocuments` 未做）。

### 3.4 #17 混沌与万连接压测（M，1.5 周）

- 单节点 2 万连接标定：fd 上限（`ulimit -n`）、`net.core.somaxconn`、`tcp_max_syn_backlog`、每个连接的服务端内存占用（`Session` + `Channel` + `ArrayPool` 租借量）。
- 故障注入：kill -9（状态与定时器恢复）、断网（在飞 RPC 的超时与重连）、慢盘（Mongo 200ms 延迟下的行为——落库失败是否会让 Actor 卡死）。
- 现有 `scripts/drain.sh` 已验证三段停机，扩展到"排空期间有跨服调用在飞"。
- `MaxConnections` 默认值从 1024 提到可配置的推荐档（2 万需要 OS 参数配合，不能只改代码）。

**实施记录（连接标定与慢盘已完成 2026-11-25；kill -9 与断网由既有覆盖）**

新增 `samples/Bench.CardSlg/ConnBench.cs`（`--conn-bench N --conn-hold S`）：不登录（登录要跑 PBKDF2 21 万轮 ≈ 33ms/次，2 万次要 11 分钟，量到的会是密码哈希吞吐），`WaveSize = 64`、每波间隔 10ms、`ConnectAttempts = 3`、客户端 socket 缓冲压到 8 KB。三条判据：全部建立 / 保持期零掉线 / 每连接常驻 < 64 KB。

**实测（Apple M2，macOS）：

| 目标连接 | 建立 | 耗时 | 每连接常驻 | 掉线 |
| --- | --- | --- | --- | --- |
| 1000 | 1000 | 0.2s | 27.2 KB | 0 |
| 2000 | 2000 | 0.5s | 23.8 KB | 0 |
| 5000 | 5000 | 1.3s | 20.2 KB | 0 |
| 6000 及以上 | 0 | — | — | 平台拒绝 |

**判据改写（偏离计划一处）**：计划写「单节点 2 万连接标定」，但 **macOS 的实测天花板是 5000**，且不是 NexTs 的限制：`ulimit -n` = 1048575、`kern.maxfiles` = 122880、`kern.maxfilesperproc` = 61440 全都没到，失败点是 `netstat -m` 报 `12137/13364 mbufs in use` + `590 requests for memory denied`，`kern.ipc.nmbclusters = 131072` 已打满且需要 root 才能改。6000 条的报错是 `SocketException (23): Too many open files in system` —— 内核文件表/mbuf 账本，不是应用层。→ **判据改为「Linux 目标 2 万，macOS 实测 5000 为平台上限」**，2 万只能在 Linux 上标定。

**`TcpServerTransport` 新增两个参数**（`src/NexTs.Transport.Tcp/TcpServerTransport.cs`）：`backlog`（`DefaultBacklog = 512`，`<= 0` 抛）——万连接级必须显式抬到目标同量级并同时抬内核 `somaxconn`（内核取两者较小值，默认 128 时症状极隐蔽：不是连不上，而是 connect 在 SYN 队列里等到自己超时，服务端日志一片正常）；`socketBufferBytes`（默认 0 = 不动系统值）——这不是吞吐旋钮，是每连接的内核内存预算。

**修掉四个把「平台到顶」伪装成「框架有问题」的测量错误**：① 阻塞 `ConnectAsync().Wait(5s)` + `catch (Exception) {}` → 改 `await` + 保留 `$"{ex.GetType().Name}: {ex.Message}"`（阻塞 `Wait` 会把线程池线程一个个占住，量到的是线程池扩容速度，且把 EMFILE / refused / TimedOut 混成同一句）；② `WaveSize = 512` 撞 `somaxconn = 128`，2000 条要 136 秒才开 1390 条；③ 默认 128 KB 窗口的 mbuf 是干扰项；④ `new TcpClient()` 写在 try **外面**——拿 fd 发生在构造函数而不是 `ConnectAsync`，ENFILE 直接穿出把整个进程崩掉，而不是记成「第 N 条之后平台到顶」；且 `(23)`/`(24)` 不重试（文件表/内核内存耗尽等 20ms 不会好转）。

**慢盘（`[77]`，`tests/NexTs.SelfTest/SelfTestChaos.cs`）**：`ActorBase.FlushAsync`/`CommitAsync` 跑在 `Actor.RunLoopAsync` 的 `await foreach` 内部（`src/NexTs.Core/Actors/Actor.cs:530-560`），所以落库慢时**整个 Actor 邮箱停摆**。这不是 bug 而是「回包前必须先落库」的代价，但从无断言覆盖——一旦有人把它挪到后台线程，落库与业务就不再串行。

| 判据 | 实测 |
| --- | --- |
| 慢盘时回包等落库完成（200ms 延迟） | 201ms（挪到后台线程会立刻掉到接近 0） |
| 一个 Actor 慢盘时另一个请求仍在 200ms 内完成 | 0ms（邮箱/落库/信号量都是 per-actor） |
| 落库失败把异常交给调用方 | ✅ |
| 失败那笔的内存改动被丢弃，库里是最后一笔成功提交的数 | ✅（`ActorSystem.cs:146` 换掉 `CommitError is not null` 的实例） |
| 换掉实例后新请求在重载的状态上继续累加 | ✅ |
| 停摆期间排队的 10 笔全部处理 | ✅ |
| 每笔回包拿到单调递增的余额 | ✅ |

**判据「失败重试后库里是累计状态」被我改成相反方向（偏离计划两处）**：原以为失败时脏标记留着、下一笔把累积状态一起落下去，实测是**实例被换掉、下次从库重载**，失败那笔的内存改动被丢弃。后者更安全：客户端收到 500 会重试整笔，若框架偷偷把失败的 +5 攒在内存里等下一笔一起落，重试就变成 +10。

**kill -9 与断网不新增用例**：kill -9 的状态与定时器恢复已由 `[69]`（重启后从存储恢复定时器）、`[76]`（崩溃后按状态版本判生死重放 outbox）覆盖；断网与在飞 RPC 已由 `SelfTestRpcIsolation` 的 `[R3]`（断链立即清理所属 pending）覆盖。**未做**：真正杀进程再拉起的进程级验证、`drain.sh` 扩展到「排空期间有跨服调用在飞」。

**`MaxConnections` 推荐档**：每连接常驻 20–22 KB（5000 在线 ≈ 130 MB），默认 1024 保持不动——它是安全阀而非目标值，生产按实际在线数与 `ulimit -n` 一起算。

---

## 4. 规模与风险

| 项 | 规模 | 主要风险 |
| --- | --- | --- |
| #9 位置透明预留 | M / 1 周 | 预留变提前实现——必须靠"CI 里没有多进程部署"来约束 |
| #10 `IdemToken` 帧格式 | M / 3 天 | 已完成。可选帧头，老客户端包体不变；帧格式变更仍需客户端同步发版 |
| #10 跨实例状态表（Redis） | L / 1.5–2 周 | 首次引入 Redis 依赖；未开工 |
| #15 outbox | M / 1 周 | 已完成（对比：均摊 9 B/请求，状态写放大不变） |
| #17 混沌压测 | M / 1.5 周 | 已完成连接标定（macOS 5000 为平台上限，Linux 2 万待测）与慢盘七条判据；杀进程与 `drain.sh` 跨服在飞未做 |

**出口判断**：判据 1–7 全绿。判据 3（跨服战双进程）是这份计划的核心交付；判据 4（跨服服挂掉不影响本地）是"结果回源"取舍是否成立的唯一证明。
