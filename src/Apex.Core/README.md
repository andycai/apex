# Apex.Core

框架的全部机制都在这里：帧编解码、会话、路由、Actor、持久化契约、RPC、安全、跨服契约。
其它 `Apex.*` 工程只往里填**实现**（传输、存储、宿主、诊断），不往里加概念。

- 目标框架：`net10.0`
- 依赖：**零 PackageReference、零 ProjectReference**（`Apex.Core.csproj` 只有属性块）。这条约束是整套设计的起点：
  基底一旦引了包，「零反射 + AOT 可用 + 双端可编」就都变成事后解释。
- 规模：43 个 `.cs` / 约 7330 行（不含 `bin/`、`obj/`）

## 目录

| 目录 | 职责 | 关键类型 |
| --- | --- | --- |
| `Protocol/` | 线上字节 | `Frame`、`FrameCodec`（`DefaultMaxFrameSize = 1 << 20`）、`FrameAssembler`、`FrameFlags`、`ErrorCodes`、`ErrorPayload`、`MessageQuota`、`IMessageSerializer` |
| `Server/` | 装配与总闸 | `ServerHost`、`ServerOptions`、`ServerServices`、`ServerCounters`、`ISessionAuthenticator` |
| `Sessions/` | 单连接生命周期 | `Session`、`InboundFrame`、`OutboundQueue`、`RequestDeduplicator`、`IdemTokenCounter`、`PlayerSessionRegistry` |
| `Routing/` | 消息分发 | `MessageRouter`、`MessageHandlerBase<T>`、`MessageHandlerBase<TReq,TResp>`、`MessageHandlerAttribute`、`MessageContext`/`MiddlewarePipeline`、`PlayerRouter` |
| `Actors/` | 按 id 串行的状态层 | `ActorId`、`IActor`、`ActorBase<TState>`、`ActorSystem` |
| `Persistence/` | 存储契约（不含实现） | `StateKey`、`StatePartition`、`IStateRepository<TState>`、`StateEnvelope<TState>`、`StateConflictException`、`StateWriteBatcher`、`IOutboxStore`/`OutboxRecovery`、`IAtomicListAppend` |
| `Rpc/` | 请求-应答配对 | `RpcManager` |
| `Push/` | 服务端主动推送 | `PushChannel`、`PushGroups`、`PushBroadcaster` |
| `Security/` | 票据、吊销、审计 | `SignedToken`、`TokenClaims`、`TokenRevocations`、`AuditLog` |
| `Distribution/` | 本机/远端归属判定契约 | `IActorOwnership`、`TopologyOwnership`、`InternalMsgId`、`CrossServerRequest`、`ICrossServerCall`、`IRemoteSettlement` |
| `Battle/` | 战斗入场券 | `BattleTicketStore` |
| `Timers/` | 持久定时器契约 | `ScheduledTimer`、`ITimerStore`、`InMemoryTimerStore` |
| `Diagnostics/` | 指标/追踪的**产生端** | `ApexTelemetry`（`ActivitySource` + `Meter`，无监听者时零分配） |
| `Time/` | 唯一时间源 | `IClock`/`SystemClock`、`MonotonicTimer` |
| `HotReload/` | 热更模块钩子 | `HotReloadHost` |
| `Transport/` | 传输抽象 | `ITransport`、`IConnection`、`ITransportSink` |

## 对外契约（写新代码时会用到的那些）

- `ServerHost(ServerOptions)` → `StartAsync()` → 运行 → `StopAsync()`。`Snapshot()` 给只读计数，`IsDraining` 给探针。
- handler 只需继承 `MessageHandlerBase<TReq, TResp>` 并标 `[MessageHandler(MsgId.X)]`；响应的 MsgId **不能自己写**，
  它由契约 `kinds[req].resp` 推导成 `MsgMeta.ResponseOf`（写错即 APX008）。
- 依赖从构造参数拿：`ServerServices` 按类型查表，生成器把注册代码编出来，没有字符串 key、没有反射。
- 状态层二选一：直接 `IStateRepository<TState>.SaveAsync(state, expectedVersion)`，或交给 `ActorBase<TState>`
  （脏分区由框架 `MarkDirty` 后批量提交）。版本号是**状态级**的，不是分区级的。

## 不变量 / 约束

- **`FrameCodec` 的长度上限读写共用**：超过 `MaxFrameSize` 的入站帧按畸形帧处理，出站帧在编码时抛
  `InvalidOperationException`——不发出去让对端断连。
- **`RequestId` 从 1 开始**，`0` 保留给 Notify/心跳；`RpcManager` 完成调用时校验 MsgId 必须是注册时声明的响应号，
  只按 RequestId 认领会让任何一条 `RpcResponse` 提前完成别人的调用。
- **`InboundFrame` 是租来的**（`ArrayPool`），必须恰好 `Release()` 一次。四个处置点：响应快通路、
  字节闸拒绝、入队失败、消费循环 `finally`。
- **Actor 内存上限不是限流**：超 `ActorMaxCount` 时退休「最久没活动的空闲实例」，走 `StopAsync`（先落库）；
  没有可退休实例时**拒绝**新 Actor，而不是把内存涨到 OOM。
- **推送命名空间是白名单**：只有 `guild` / `alliance` / `zone` / `channel`；`PushGroups` 存的是连接不是 uid。
  序列化一次、编码一次、非阻塞入队。
- **`TopologyOwnership` 未登记的 kind 一律「非本地」**（`null`/`false`），不写成「没登记就归本地」。
- **注册表唯一写者**：`PlayerSessionRegistry.Bind/Unbind` 只允许 `Server/ServerHost.cs` 调，`tools/check_arch.py` 规则 7 守。
- 时间只能从 `IClock` 读；`DateTime.Now`/`Stopwatch.GetTimestamp` 只允许出现在 `Time/` 与两个 `Persistence.*` 适配器里（check_arch 规则 3）。
- 队列必须有界：`Channel.CreateUnbounded` 被 check_arch 规则 2 直接拦；满了的正确反应是断链/拒绝，不是等。
- 业务代码不得 `new TcpClient/UdpClient/Socket`（规则 6 位置透明）、不得 `Assembly.GetTypes`/`Activator.CreateInstance`（规则 5 零反射）。

## 验证

```bash
python3 tools/check_arch.py                                     # 规则 1–7 + 工程引用规则
dotnet build Apex.sln
dotnet run --project samples/Server.Host                        # 裸跑 = 全套自测
dotnet run --project samples/Server.Host -- --actor-lifecycle-only
```

覆盖面在 `tests/Apex.SelfTest/SelfTest*.cs`：`Session`/配额 → `SelfTestQuotas`、`SelfTestRateLimit`、`SelfTestInboundByteBudget`、
`SelfTestConnectionDeadlines`；路由/RPC → `SelfTestRouting`、`SelfTestRpcIsolation`、`SelfTestLanes`；
持久化契约 → `SelfTestPersist`、`SelfTestPartitionContract`、`SelfTestWriteBatch`、`SelfTestOutbox`；Actor → `SelfTestActorLifecycle`。
