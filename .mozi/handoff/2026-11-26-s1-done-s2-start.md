# 交接：S1 完成 + #4 完成，S2 进行中（#12 网格）

- 基线 SHA：`bb69a14`（本地已提交，**未 push**）
- 已完成追加：`34e7ee4` #4 幂等账本（`IdempotencyLedger` + `IIdempotentState` + `ActorBase.AlreadyApplied/RecordApplied`，自测 [93] 9 条）；`bb69a14` #12 第一片（死节点 2s 退避）
- 运行验证的唯一入口：`./scripts/verify.sh`（契约 → 架构边界 → 构建 → tcp/ws/kcp 自测 → Mongo/MySQL 实测 → 战斗）
- 当前断言数：833 × 3 传输

## 已完成（S1 四片）

| 提交 | 内容 | 断言 |
| --- | --- | --- |
| `46b02cb` | 定时器 tick 不再等待投递（`DeliverHandler` 同步 `bool`，`TryTell` 非阻塞重排，`DeferredCount`） | [88] |
| `f773107` | 卡死看门狗（`InFlightSince`/`InFlightMessage`，默认 30s，`apex.actor.stuck`） | [89] |
| `479c19e` | 仓储重试/指数退避/熔断（`ResilientStateRepository` + 分区版，`apex.persist.*`） | [90] |
| `4933480` | 跨 Actor 等待成环 16 跳判死 + 节点级 `InFlightGate`（默认 0=不限，超限 503） | [91][92] |

容量（30s 同机回环，`scripts/capacity.sh`）：基线 8 连接 184,569 msg/s p99 5ms、64 连接 167,803 p99 30ms；现在 202,681 / 4ms、163,861 / 30ms。

## 已完成：#4 幂等落持久层

问题：`RequestDeduplicator` 只在内存里（TTL 2min）。崩溃/重启后幂等表清空，
「请求已执行、响应丢了」的重发会被当成第一次再执行一遍——多进程网格下这条会变成跨节点双扣。

已经拍定的前提（用户 m00237）：多进程网格是主战场；接受 #4 带来的额外一次读写；S1 期间可改公共 API。

### 已排除的做法

- 把幂等键塞进 `StateEnvelope`：要改 Mongo/MySQL 文档形状 + 恢复路径 + 契约生成，收益是「框架自动」，
  代价是三条写路径同时改。留作 #12 需要跨节点共享幂等表时再评估。
- 复用一个全局幂等集合（Redis/DB 单表）：多一次往返，而且「状态已写、幂等键没写」的窗口重新出现。

### 建议做法（待确认）

幂等键与状态**同一次写**落进同一个文档，靠业务状态自己携带账本：

1. `Apex.Persistence.IdempotencyLedger`：有界环（默认容量 128，按时间淘汰），`TryRecord(key)` / `Contains(key)`，
   序列化随 `TState` 一起进入现有 `SaveAsync`——不需要改仓储接口，也不需要第二次写。
2. `IIdempotentState { IdempotencyLedger Ledger { get; } }`；`ActorBase` 在 handler 前置钩子里
   `if (State is IIdempotentState s && s.Ledger.Contains(key)) return 缓存/幂等结果`，
   业务 handler 里只需 `Ledger.TryRecord(key)`。
3. 恢复路径（`ActivateStateAsync`）自然带出账本：重启后重放照样命中。
4. 自测 [93]：同一 key 连发两次只生效一次；停容器 + 重建后重放同一 key 仍只生效一次（这是 [31] 重启语义的延伸）。

### 已定（用户 m00539「按建议做」：128 条/2min、命中回当前结果、outbox 不进门禁）

### 原未定项（留档）

- 账本容量与淘汰策略（按条数还是按时间窗；与 `RequestDeduplicationWindow` 的 2min 必须能对上）。
- 幂等命中时回「上次的结果」还是「OK」：Apex 的 `MsgIds` 里没有统一的 result-cache 形态，前者要额外存响应。
- 与 outbox 的交界：写 outbox 后崩溃、幂等键已记，重放会不会被账本挡掉（这是 #4 与 #5 交叉的地方，必须一起判）。

## 其它待办（S1 留下的缺口）

- 热点 msgId 的注入用例（#5 的动机之一）没有单独写，目前只有 [71] lane 并发覆盖。
- 熔断只装在宿主的状态仓储上，定时器 / outbox 存储未包装。
- KCP 单线程泵（#9）按决策降级为条件性，未动。

## #12 网格：下一步切片（按优先级）

1. **补断言**：死节点 2s 退避目前只有回归证据，没有专项用例（`bb69a14`）。用例：指向未监听端口的 client，连发两次，第二次 <500ms 返回且错误文本含「退避中」。
2. **健康探测**：`CrossServerNode` 现在靠「握手失败/链路关闭」间接知道对端状态，没有主动探活。最小做法：PumpAsync 空闲超过 N 秒发一次 ping 帧，连续 M 次无回应则关闭链路。
3. **端到端两进程自测**：`tests/Apex.SelfTest` 里只有进程内交叉服用例；网格的核心风险在真进程边界（DNS/端口/重启顺序）。建议在 `scripts/` 加 `mesh.sh`：起两个 `Server.Host` 进程 + 一条跨节点调用 + 杀一个看另一个是否 2s 内失败而不是挂死。
4. **归属表的下发**：`ActorPlacement` 依赖编译期 `topology.json`。网格下节点数会变，需要一条「运行期归属变更」的路径；这是 #12 最大的一块，开工前要先定「谁写这张表」（master 节点 / 外部配置中心 / 一致性哈希自算）。

## #12 剩余胶水（2026-11-26 停在这里，下一步从这里开工）

已就位：`src/Apex.CrossServer/NodeTable.cs`（版本化运行期表，实现 `IEndpointResolver`）、
`src/Apex.CrossServer/CrossServerWire.cs` 的 `MembershipMsgId = 0x2000_0005` /
`EncodeMembership` / `TryDecodeMembership`、`Apex.Distribution.EndpointAddress.TryParse`。

关键发现：`samples/Server.Host/Program.cs` **完全没有接 CrossServer**（grep `CrossServerClient|CrossServerNode` 无命中）。
所以「两进程网格」不是接线，是先建装配：

1. `CrossServerNode`（`src/Apex.CrossServer/CrossServerNode.cs:461` 的 `frame.MsgId != CallMsgId` 判断处）
   加一条 `MembershipMsgId` 分支：解码 → `NodeTable.TryApply` → 记日志 `[membership] v{n} nodes={k}`。
   注意别把这条帧交给 handler 注册表：它是框架帧，走业务路由会得到「没有为消息号注册处理器」。
2. master 侧广播：`NodeTable.Changed` 事件 → 对 `table.Nodes` 里每个节点 `client.CallAsync(MembershipMsgId, EncodeMembership(...))`。
   谁当 master 需要一个参数（`--master`）或由一个约定推出（表里第一个节点）；**不要**做自动选主。
3. `Program.cs` 加 `--node <name>` 与 `--peers host:port,...`，装配 `CrossServerNode` + `CrossServerClient(table)`，
   `Topology.Nodes` 退成初始表（`TryApply(1, ...)`），运行期表接管。
4. `scripts/mesh.sh`：起 logic-a / logic-b 两个进程（不同 `--port`），A 调 B 一条业务消息；
   再 kill B，验证 A 的调用 2s 内返回「退避中」而不是挂住。

判据：`mesh.sh` 两个分支都 exit 0，且 A 的日志里能看到 `[membership] v1`。

## 宿主装配的确切坐标（2026-11-26 探测结果，写代码前已确认）

`CrossServerNode`（src/Apex.CrossServer/CrossServerNode.cs）
- ctor `CrossServerNode(CrossServerOptions options)`；`public Task StartAsync(CancellationToken ct = default)`（:239）；`public ValueTask DisposeAsync()`（:615）；`public int Port => _transport.BoundPort`（:175）。
- `CrossServerOptions`（同文件 :17）已确认字段：`NodeId`（默认 "node-1"）、`Secret`、`Port`（:30）、`ListenAddress`（`IPAddress?`，:33）。另有 CallTimeout/ConnectTimeout/HandshakeTimeout/InboxCapacity/Dedupe*/MaxConnections（见 b3 摘要）。

`CrossServerClient`（src/Apex.CrossServer/CrossServerClient.cs）
- ctor `CrossServerClient(CrossServerOptions options, IEndpointResolver resolver)`（:50）
- `public ValueTask<CrossServerReply> CallAsync(CrossServerRequest request, CancellationToken ct = default)`（:61）；`LinkCount`（:59）；`ValueTask DisposeAsync()`（:320）。
- `CrossServerReply` 构造形如 `new CrossServerReply(msgId, ReadOnlyMemory<byte> payload, string? error)`（:164/:302/:311）；判断成功用 `reply.Error is null`。
- **未确认**：`CrossServerRequest` 的字段名（TargetNode/MsgId/Payload 猜测为 init 属性）。`grep -rln CrossServerRequest src/` 只命中编译产物，源码里的定义还没定位到——写装配前先 `grep -rn "CrossServerRequest" src/Apex.CrossServer/*.cs | grep -v obj`。

`Program.cs` 插入点
- 参数解析：`:130-142`（`--load*`/`--addr`/`--port`；`Number(name, text)` 与 `PositiveLimit` 在 `:145-154`）。新增 `--node <名>`、`--peers a=127.0.0.1:7001,b=...`、`--master <名>`、`--secret <hex>`。
- `ServerOptions` 初始化块 `:450-470`（`NodeId = Topology.Nodes.Length > 1 ? Topology.LocalNode : null`、`ClusterNodes`、`ConcurrentLaneMsgIds`）。
- `var server = new ServerHost(transport, options);` `:489` —— 跨服件应在这之后、`StartAsync` 之前创建，`TryApply(1, …)` 把 `--peers` 灌成初始表。
- serve 分支 `:672-698`：`using var metrics/health/stats`、`new GameHost(server, new HostOptions{...})` `:689`、`RunUntilShutdownAsync()`。跨服件在这里 Start，并在 `gameHost.RunUntilShutdownAsync()` 之后按 `publisher → client → node` 顺序 `DisposeAsync`（先停推，再断链，最后关监听）。

判据（不变）：`scripts/mesh.sh` 两分支 exit 0 + A 日志有 `[membership] v1`；`verify.sh` 全绿。
