# S0 止血批报告（Apex）

- 仓库：`/Users/andy/Workspace/github/andycai/apex/.worktrees/apex-s0`
- 分支：`feat/apex-s0`，基线 `ab44103`（main），HEAD：`572e2b8`
- 未 push、未建 PR、未动 `next` 仓；未改 `proto/`，未改任何协议编号。

## 1. 提交序列

```
572e2b8 S0-6 去重表满了一句话都不说：一张全局表、满了就静默，窗口外重发还会再执行一次
d28653f S0-5 三套传输的写失败各记各的账：TCP/WS 静默吞、KCP 抛给调用方
6e1dc92 S0-3 没人订阅的 Notice 静默丢：投递无计数、无兜底日志
6a5992c S0-4 半包超时的告警印的是「已入队帧」的字节数，半包时恒为 0
b82d50a S0-2 RpcResponse 纳入入站字节预算：响应帧原来是字节闸之外的通道
9e46fdf S0-1 跨服帧入队前拷贝：拆包器交出的载荷下一次 Append 就被盖掉
5af1bca S0-7 断言账本 + 三条故障注入自证（慢盘/Saves>0/被拒不当延迟）
```

`git show --stat` 摘要：

| commit | 文件数 | 主要文件 |
| --- | --- | --- |
| 5af1bca | 7 | `scripts/verify.sh`(+95)、`expected-assertions.txt`(新)、`SelfTestChaos.cs`、`SelfTestEconomy.cs`、`Soak.cs`、`Program.cs` |
| 9e46fdf | 7 | `Frame.cs`(+17)、`CrossServerNode.cs`、`TcpLink.cs`、`SelfTestFrameOwnership.cs`(新) |
| b82d50a | 5 | `Session.cs`(+22)、`SelfTestRpcResponseBudget.cs`(新) |
| 6a5992c | 6 | `ServerHost.cs`、`Session.cs`(+8：`BufferedBytes`)、`SelfTestConnectionDeadlines.cs` |
| 6e1dc92 | 5 | `ServerHost.cs`(114 行改动：27 处 `Notice?.Invoke` → `Notify`)、`SelfTestNoticeObservability.cs`(新) |
| d28653f | 10 | `WriteFailureCounter.cs`(新)、`ITransport.cs`、Tcp/Ws/Kcp/Composite、`SelfTestWriteFailures.cs`(新) |
| 572e2b8 | 9 | `RequestDeduplicator.cs`(+297/-94 行改动)、`ServerHost.cs`、`CrossNodeStores.cs`、`LocalPlayerDedupeStore.cs`、`ApexTelemetry.cs`、`SelfTestDedupeShards.cs`(新) |

每个用例都新增了单用例入口（`--chaos-only` / `--economy-failure-only` / `--frame-ownership-only` /
`--rpc-response-budget-only` / `--deadlines-only` / `--notice-only` / `--write-failures-only` /
`--dedupe-shards-only`），所以「旧代码变红」一条可以在几分钟内重放，不必整套自测。

## 2. 每项：根因 / 改法 / 位置 / 用例 / 旧代码变红的证据

### S0-7 门禁可信度（先做，后面六项都靠它）

**根因**：`scripts/verify.sh` 只在三条传输之间比断言数是否相等，没有跨提交基线——删掉 50 个用例，
三传输「一起少 50」仍然通过；而故障注入（慢盘、落库失败、被拒应答）全靠「等了 400ms 大概是慢盘」
这类间接迹象，注入没生效也会算过。

**改法**：
1. 新建 `expected-assertions.txt`（每传输一行、带上次更新时间与原因），`verify.sh` 第 4 步升级为
   「每条传输 `actual == ledger`」，打印 `expected/actual/失败条数`，不匹配即失败；原来的
   「三传输互等」检查保留（一条防跳过用例，一条防净减）。更新入口只有
   `--update-assertions`，降数必须带 `--allow-shrink=<理由>`，理由写进账本注释。
   账本是**下限兼全绿**：任何一条断言变红都会让 PASS 少一条，因此红灯同时被账本拦住。
2. 慢盘注入自证：`SlowRepository` 加 `Delayed` 计数（`tests/Apex.SelfTest/SelfTestChaos.cs`），
   断言注入确实作用在「量到的那一笔」上。
3. 落库失败注入自证：`[31] 落库故障注入确实执行过（Saves > 0）`（`SelfTestEconomy.cs`）。
4. Soak 口径：被拒应答不再进延迟直方图，单独计数（`stats.Rejected`），并断言
   `Samples == Received - Rejected`（`tests/Apex.SelfTest/Soak.cs`）。

**文件**：`scripts/verify.sh`（参数解析 + 第 4 步）、`expected-assertions.txt`、
`tests/Apex.SelfTest/SelfTestChaos.cs`、`SelfTestEconomy.cs`、`Soak.cs`。

**用例**：`[77] 慢盘注入作用在这一笔上`、`[77] 慢 Actor 的落库确实在注入里执行`、
`[31] 落库故障注入确实执行过（Saves > 0）`、`[29] 拒绝路径真的被走到`、`[29] 被拒应答不进延迟样本`，
以及 `scripts/verify.sh` 的账本校验本身。

**旧代码变红（实跑）**：
- 慢盘延迟改成 0（注入没生效）：`FAIL [77] 慢盘注入作用在这一笔上… (注入延迟 0 → 0 次)`、
  `FAIL [77] 慢 Actor 的落库确实在注入里执行… (注入延迟 0 次)`。
- `Saves` 计数挪到 `throw` 之后（等价于「没数到」）：`FAIL [31] 落库故障注入确实执行过（Saves > 0） (Saves=0)`。
- 去掉 Soak 里被拒的 `continue`（被拒照进样本）：`FAIL [29] 被拒应答不进延迟样本 (样本 71003，被拒 5460，收到 71003)`。
- 不制造被拒流量：`FAIL [29] 拒绝路径真的被走到（被拒帧单独计数） (被拒 0 帧)`。
- 账本：把账本临时改成 1300（真值 1395），`bash scripts/verify.sh` 在第 4 步红并停在那里
  （输出见 §4 门禁）。

### S0-1 跨服帧入队前拷贝

**根因**：`FrameCodec.TryRead` 交出的 `Payload` 是拆包器内部缓冲的切片（零拷贝）；
`CrossServerNode.Sink.OnData`（`src/Apex.CrossServer/CrossServerNode.cs:427`）和
`TcpLink.ReadLoopAsync`（`src/Apex.Transport.Tcp/TcpLink.cs:158`）把切片直接放进队列。
`FrameAssembler` 读完一帧即 `_start = _end = 0`，下一次 `Append` 从偏移 0 原地写——生产者再收一帧，
消费者读到的就是被覆盖后的字节。（`Session.OnData` 本来就有 `CopyFrame`，缺口只在跨服/链路这两处。）

**改法**：`Frame.CopyOwned()`（`src/Apex.Core/Protocol/Frame.cs:73`）——`Payload.ToArray()`；
两处入队改用它。不用 `ArrayPool`：队列本身有界（`InboxCapacity`），漏 `Release` 的代价比一次 gen0 分配更贵。

**用例**：`tests/Apex.SelfTest/SelfTestFrameOwnership.cs` —
`[S0-1] 出队的是先到的那一帧`、`[S0-1] 链路入队的帧是拷贝过的（生产者复写缓冲后，读到的仍是旧内容）`。

**旧代码变红**：`FAIL [S0-1] 链路入队的帧是拷贝过的… (读到 16 字节：00000000000000000000000000000000)`。

### S0-2 RpcResponse 纳入入站字节预算

**根因**：`Session.OnData` 里 `RpcResponse` 分支排在字节闸之前，
`Server.ProcessRpcResponse(this, inbound); inbound.Release(); continue;`——
响应帧完全不经过 `_queuedBytes > _maxInboundBytes` 判定，对端可以只用响应帧绕过预算
（代码注释自己写着「这条路径不经过入站队列的字节闸」）。

**改法**：`src/Apex.Core/Sessions/Session.cs` OnData：响应帧先入账
（超预算即 `Overflow(Bytes)` + `Close`），处理后出账并释放；同步改掉那处过时注释。

**用例**：`tests/Apex.SelfTest/SelfTestRpcResponseBudget.cs`（`InboundQueueBytes=2048`、响应帧 8192）——
`[37] 只发 RpcResponse 也会撞入站字节预算`、`[37] 响应帧超预算后连接被断开`。

**旧代码变红**：
`FAIL [37] 只发 RpcResponse 也会撞入站字节预算… (连接 1 的 uid=… 发来无人等待的响应帧（请求号 9001），已忽略)`、
`FAIL [37] 响应帧超预算后连接被断开… (客户端仍可读 = 连接还活着)`。

**语义边界（重要）**：响应是同步处理并立刻释放的，所以这里的「预算」是**逐帧准入**，
不是「积压计费」——能拦住的是「单帧就超过预算的响应洪流」，拦不住「大量小响应帧的持续灌注」
（后者由节点在途上限 `MaxConcurrentHandlers` 兜着）。

### S0-4 半包超时判定与注释不一致

**根因**：判据本身（`ServerHost.cs:1002` 附近，`StalledSinceUtc` + `PartialFrameTimeout`）与注释一致，
但告警里印的是 `session.QueuedBytes`（已入队帧的字节），半包时恒为 0——运维看到的永远是
「缓冲区 0 字节」，与「半包停留超过 N 秒」这句话对不上。

**改法**（选了成本低的一边：改实现对齐注释，不动判据）：`Session.BufferedBytes`
（`src/Apex.Core/Sessions/Session.cs:206`，= `_assembler.Buffered`）新增，告警改用它，
文案 `半包停留超过 {N}s（已收到 {X} 字节、还没凑成一帧），断开`。
**为什么不动判据**：把「半包停留」改成「拆到一半的总时长」会让既有的
`SlowSenderAsync`（每片推进的慢发送不该断）变红——那是产品意图，不该由我猜，留给孔子裁。

**用例**：`tests/Apex.SelfTest/SelfTestConnectionDeadlines.cs` —
`[42] 半包告警带上了真实半包字节数（不是已入队的队列字节）`。

**旧代码变红**：`FAIL [42] 半包告警带上了真实半包字节数… (连接 1 的半包停留超过 0.4s（缓冲区 0 字节），断开)`。

### S0-3 无人订阅的 Notice 静默丢

**根因**：`Notice` 是事件，`Notice?.Invoke` 在没有订阅方时是空操作，也没有任何计数；
27 处告警（慢消费者、半包、越权、去重表不可用…）在「宿主忘了订阅」时全部消失。

**改法**：`ServerHost.Notify(string)`（`src/Apex.Core/Server/ServerHost.cs:692`）统一出口：
`NoticesRaised` / `NoticesUnsubscribed` / `NoticeSinkFailures` 三个计数，无人订阅走 stderr 兜底，
单个订阅方抛异常不影响其余订阅方（与 `TransportEvents` 的兜底口径一致）。27 处调用点全部改过去。

**用例**：`tests/Apex.SelfTest/SelfTestNoticeObservability.cs` —
`[43] 没有订阅方时 Notice 也算一次投递（不再静默丢）`、`[43] 「没有订阅方」有独立计数，不混进正常投递`、
`[43] 没有订阅方时告警落进 stderr（兜底日志）`、`[43] 告警场景先真的连上了`（前置判据）。

**旧代码变红**（`Notify` 体退回旧的一行 `Notice?.Invoke(text)`）：
`FAIL [43] 没有订阅方时 Notice 也算一次投递（不再静默丢） (raised=0, unsubscribed=0)`、
`FAIL [43] 「没有订阅方」有独立计数… (unsubscribed=0, raised=0)`、
`FAIL [43] 没有订阅方时告警落进 stderr（兜底日志） ()`。

### S0-5 三套传输写失败统一计数

**根因**：TCP 与 WebSocket 的 `SendAsync` 把 `ObjectDisposedException`/`IOException`/`SocketException`
全吞掉，KCP 则把失败交回调用方——同问「有多少帧没送出去」，TCP/WS 的答案永远是 0。

**改法**：新增 `WriteFailureCounter`（`src/Apex.Core/Transport/WriteFailureCounter.cs`），
`IConnection.WriteFailures`（`src/Apex.Core/Transport/ITransport.cs:44`，默认 `null` = 该传输不报账），
TCP/WS/KCP 的每条「没送出去」路径都记账（吞异常/抛异常的语义原样保留），Composite 转发子连接计数。

**用例**：`tests/Apex.SelfTest/SelfTestWriteFailures.cs`（真传输 + 真客户端，三条传输各两条断言）——
`[S0-5] {Tcp|Ws|Kcp} 关闭连接上的写进了同一本账`、`[S0-5] {Tcp|Ws|Kcp} 记账带上字节数（123 字节这一帧）`。

**旧代码变红**（`Record` 改空实现）：六条全红，例如
`FAIL [S0-5] Tcp 关闭连接上的写进了同一本账 (tcp: 写失败 0 次 / 0 字节)`。

**证据边界**：变红只覆盖「关闭后跳过」这条路径；异常路径（`IOException`/`WebSocketException`/KCP 队列满）
的计数写在同一处代码里，但没有单独的确定性用例——见 §6。

### S0-6 去重账本分片 + 满表可见（含 D1）

**根因**：`RequestDeduplicator` 只有一张全局字典：任何一条连接灌满它都会挤掉别人的重放保护，
而「满了」只有一个累加数、看不出是哪一片；更严重的是**窗口外的同键重发**——过期条目被 `Sweep`
清掉，于是它长得跟第一次请求一模一样，服务端照旧再执行一次（经济操作即双扣）。

**改法**：
- 按容量分 `min(16, capacity/64)` 片，每片自己的表/淘汰队列/锁/计数；`IndexOf` 用 splitmix64 混合
  （连号 `ConnectionId` 直接取模会全挤进同一片）。对外 `ShardCount` / `ShardDropped` / `FullShardCount` /
  `ShardOfConnection`，某片第一次满打一行 stderr（每片只打一次）。
- **D1**：`DedupeOutcome` 增加 `Expired`；过期条目在 `Sweep` 里保留（它是「窗口外重复」的唯一证据，
  内存仍有界——照样按最旧顺序被容量淘汰）；`ServerHost` 两条去重路径都回 503
  （`ErrorCodes.Unavailable`，其文档口径就是「退避后重试」）+ `Notify` 一条可查的日志。

**文件**：`src/Apex.Core/Sessions/RequestDeduplicator.cs:205`（`TryBegin(..., out DedupeOutcome)`）、
`ServerHost.cs:1953-1985`、`CrossNodeStores.cs:31`（`DedupeSlot.Expired`）、
`LocalPlayerDedupeStore.cs`、`ApexTelemetry.cs`（`apex.dedupe.expired`）。

**用例**：`tests/Apex.SelfTest/SelfTestDedupeShards.cs` —
`[S0-6] 1024 条切成 16 片`、`[S0-6] 满载这一片自己看得见（ShardDropped）`、`[S0-6] 满过一片就算一片（FullShardCount），不再静默`、
`[S0-6] 别的分片照常登记（一片满不牵连其他连接）`、`[S0-6] 窗口外的同键重发被拒（不重放、也不重新执行）`、
`[S0-6] 窗口外的重发回的是错误帧（不重新执行）`、`[S0-6] 错误码是可重试的那一档（503）`、
`[S0-6] 被拒的那次没有加币（账目没变）`。

**旧代码变红**（三次，各改一处重建后实跑）：
1. 一张全局表（`shards = 1`）：`FAIL [S0-6] 1024 条切成 16 片（预期 16，实际 1）`、
   `FAIL [S0-6] 满载这一片自己看得见（预期 1，实际 0）`、`FAIL [S0-6] 满过一片就算一片（预期 1，实际 0）`、
   `FAIL [S0-6] 条目总数按分片汇总（预期 65，实际 66）` 等 6 条。
2. 满表静默（不计数不打日志）：`FAIL [S0-6] 满载这一片自己看得见（预期 1，实际 0）` 等 3 条。
3. 过期条目照旧清掉（D1 之前）：`FAIL [S0-6] 窗口外的重发回的是错误帧… (msg=18005, flags=RpcResponse)`、
   `FAIL [S0-6] 被拒的那次没有加币（账目没变） (预期 1，实际 2)` 等 5 条——**旧代码真的多加了一次币**。

**证据边界**：D1 只能拒绝「表里还记得那次登记」的重发；条目被容量淘汰之后，同键重发仍会被当成第一次执行。
要彻底解决得靠持久化账本（G1，需真 Mongo 副本集），本批未做。

## 3. 断言数 before / after

账本口径：**等值**，按传输各一行；`scripts/verify.sh` 第 4 步打印 `expected/actual/失败条数`。

| 传输 | 基线（ab44103 实测） | 本批结束时（账本值） |
| --- | --- | --- |
| tcp | 1395 | 1432 |
| ws | 1395 | 1432 |
| kcp | 1395 | 1432 |

初值的来源（命令与输出）：
```
APEX_WAIT_MS=15000 dotnet run --project samples/Server.Host --no-build            → PASS 1400 / FAIL 0
APEX_WAIT_MS=15000 dotnet run --project samples/Server.Host --no-build -- --ws    → PASS 1399 / FAIL 1
APEX_WAIT_MS=15000 dotnet run --project samples/Server.Host --no-build -- --kcp   → PASS 1400 / FAIL 0
```
（这三条是 S0-1 之后的实测；三者 PASS+FAIL 恒为 1400，倒推回基线 ab44103 即 1395 =
1400 − S0-1 的 2 条 − S0-7 的 3 条（本批新增的 3 条注入自证里有 3 条在三条传输里都计数）。）
逐commit 递增：1395（基线）→ 1398（S0-7 +3）→ 1400（S0-1 +2）→ 1402（S0-2 +2）→ 1403（S0-4 +1）
→ 1407（S0-3 +4）→ 1413（S0-5 +6）→ 1432（S0-6 +19）。

## 4. 门禁结果（命令原样，输出照抄）

### 4.1 `bash scripts/verify.sh`

本机必须带 `APEX_WAIT_MS=15000`（默认 3000ms 在 load 260+ 的机器上会 `等待「tls login」超时` 直接崩掉自测进程）。
实际执行的是 `APEX_WAIT_MS=15000 bash scripts/verify.sh`，跑了两次：

第 1 次（`/tmp/s0-verify-final.log`）：
```
== 4/9 端到端自测（tcp / ws / kcp） ==
  FAIL [RAsk] 「结果未知」之后那条消息的失败被观察（不会变成 UnobservedTaskException） (预期 0，实际 1)
[tcp] 自测失败：
[tcp] 断言 expected=1432 actual=1431（失败 1 条）
[tcp] 断言条数与账本不符：1432 → 1431（失败 1 条）
       注意：本次有 1 条断言变红，PASS 条数因此比账本少——先修红的那几条
       新增用例请在同一 commit 更新 expected-assertions.txt；条数变少还要求 '--allow-shrink=<理由>'
```
第 2 次（`/tmp/s0-verify-final2.log`）：
```
[tcp] 断言 expected=1432 actual=1432（失败 0 条）
[ws] 自测失败：
  FAIL [RAsk] 「结果未知」之后那条消息的失败被观察（不会变成 UnobservedTaskException） (预期 0，实际 1)
[ws] 断言 expected=1432 actual=1431（失败 1 条）
```
两次都停在第 4 步（脚本设计如此：一条传输不匹配就停，不让后面的步骤为红灯背书）。
红的永远是同一条 `[RAsk]`，且两次红的传输不同——**这是基线自带的 flake，不是本批引入**：

- **[实测]** 基线 `ab44103` 上第一次跑 `bash scripts/verify.sh` 时它就是红的（tcp 的 `[15]`/`[88]` 也红过），
  同一个二进制上 `[RAsk]` 反复红绿；
- **[实测]** 同一份构建连跑两次 `--ask-outcome-only`：第一次 16 条全 PASS，第二次 `[RAsk]` FAIL
  `(预期 0，实际 1)` → 非确定性；
- 该用例判的是「TaskScheduler.UnobservedTaskException 有没有被触发」，靠 3 轮 `GC.Collect()` 逼终结器，
  在满载机器上时序不稳定。

三传输单独跑（同一条命令去掉脚本外壳，也是账本口径的来源）：

| 传输 | 命令 | PASS | FAIL |
| --- | --- | --- | --- |
| tcp | `APEX_WAIT_MS=15000 dotnet run --project samples/Server.Host --no-build` | 1432 | 0（verify 第 2 次） |
| ws | `APEX_WAIT_MS=15000 dotnet run --project samples/Server.Host --no-build -- --ws` | 1431 | 1（`[RAsk]`） |
| kcp | `APEX_WAIT_MS=15000 dotnet run --project samples/Server.Host --no-build -- --kcp` | 1432 | 0 |

### 4.2 `bash scripts/aot.sh`

```
== AOT 发布（rid=osx-arm64 → …） ==
== AOT 发布件自测 ==
[aot] 自测失败：
Unhandled exception. System.AggregateException: Actor 最终落库失败，保留实例以便重试
(Reflection-based serialization has been disabled for this application. Either use the source
generator APIs or explicitly configure the 'JsonSerializerOptions.TypeInfoResolver' property.)
   at Apex.Actors.ActorSystem.<StopAllAsync>d__58.MoveNext()
   at Apex.Demo.SelfTestSuite.<IdempotencyLedgerAsync>d__189.MoveNext()
```
退出码 1。**这是既有问题，不是本批引入**：[实测] 在 `ab44103` 的独立 worktree 上跑同一条命令，
输出一模一样（同一个 `IdempotencyLedgerAsync` + `Reflection-based serialization has been disabled`）。
根因方向：`IdempotencyLedgerAsync` 用 `InMemoryStateRepository<LedgerState>` 在 AOT 下走反射式 JSON。
本批没有触碰持久化与账本序列化，按约束也不在这批修。

### 4.3 `bash scripts/soak.sh`

实际执行 `APEX_WAIT_MS=15000 bash scripts/soak.sh 30 4`（脚本是位置参数：秒、连接数；默认 120 秒 / 8 连接，
本机负载 260+ 取最短合法参数）。退出码 1，唯一红的是延迟门禁：
```
  PASS [29] 所有连接都登录成功
  PASS [29] 没有连接被服务端判为慢消费者
  PASS [29] 请求不丢帧（收到 == 发出）
  FAIL [29] p99 <= 50ms (p99 132.0ms)
  PASS [29] 拒绝路径真的被走到（被拒帧单独计数）
  PASS [29] 被拒应答不进延迟样本
  PASS [29] 托管堆增长 <= 10MB（无随请求增长的残留）
  PASS [29] 重发不重复执行（负载后）
  PASS [29] Actor 回收后状态从仓储接上（uid=42992）
  PASS [29] Session 绑定表回落到 0
  PASS [29] Actor 容器在空闲回收后归零
== soak 失败：1 项 ==
```
`p99 50ms` 是绝对阈值，对机器负载极敏感（同机多个 worker，load average 260–440）；本批新加的两条判据
（被拒单独计数、被拒不进延迟样本）都 PASS。

### 4.4 `dotnet build Apex.sln -c Release -v q --nologo`

```
    0 Warning(s)
    0 Error(s)
Time Elapsed 00:01:23.94
```

## 5. 四条 D 决定怎么落地的

- **D1 幂等窗口外 = 拒绝**：已实现（S0-6）。`DedupeOutcome.Expired` + 503 可重试错误 +
  `apex.dedupe.expired` 计数 + 端到端用例（余额仍是 1）。**边界**：只在「表里还记得那次登记」时生效。
- **D2 归属表 master 下发 + 本地缓存（只留接缝）**：**本批未加代码**。现有接缝是
  `ErrorCodes.WrongNode`(421) 与 `ServerHost` 的重定向钩子（`tests/Apex.SelfTest/SelfTestRedirect.cs` 覆盖的那条路径）。
  要落地需要 master 下发通道与接收端缓存，属 G2 范围，本批按约束不实现。[实测：钩子存在且自测覆盖 421 拒绝]
- **D3 网关终止 TLS + 内网 AEAD（留接缝）**：**本批未加代码**。现有接缝是 `TcpConnection` 的 `_tls`
  参数（`TcpServerTransport` 已支持在连接上套 TLS）。内网 AEAD 需要一个新的传输装饰器（与
  `CompositeTransport` 同层），本批不实现。[实测：TLS 参数存在；AEAD 无代码 = 未验证]
- **D4 单节点 5k 标尺**：只进压测标尺，未改代码。标尺入口 `bash scripts/soak.sh <秒> <连接数>`；
  本机（load average 260–440，同机多 worker）无法跑 5k 连接，见 §6「未验证」。

## 6. 剩余不确定性与未验证项

- **[实测]** 基线 `ab44103` 上 `bash scripts/verify.sh` 第 4 步就是红的（tcp）：
  `FAIL [15] 慢消费者断开后连接名额已归还 (MaxConnections=1，名额没还就会一直拒连)`。
  在本机重复跑，红的用例每次不同（`[RAsk]`、`[88] 邮箱满时 TryTell`、`[80] 断连原因`），
  且 `--ask-outcome-only` 连跑两次结果不同 → **既有 flake，非本批引入**。机器负载 260–440 是主因。
- **[实测]** 因此本机跑门禁必须带 `APEX_WAIT_MS=15000`（默认 3000ms 时 `等待「tls login」超时` 会直接崩掉自测进程）。
- **[实测]** AOT 门禁在基线 `ab44103` 上同样红（`IdempotencyLedgerAsync` 在 AOT 下走反射式 JSON），
  本批未修、也未引入；见 §4.2。
- **[实测]** `[29] p99 <= 50ms`（Soak）在满载机器上极易红；本批只改了「被拒不进样本」的口径，没有放宽阈值。
- **[未验证]** D3 的内网 AEAD、D2 的归属表下发：没有代码，也没有用例——**按规矩记「未验证」，不写「已覆盖」**。
- **[未验证]** S0-5 的异常路径计数（`IOException`/`WebSocketException`/KCP 队列满）：代码在同一处，但没有确定性用例。
- **[未验证]** D4 的 5k 单节点标尺：本机跑不动，未执行。
- **[推断]** S0-2 的「逐帧准入」足以挡住「响应帧绕过预算」这一类，但挡不住大量小响应帧的持续灌注
  （推理依据：响应在 OnData 里同步处理并立刻释放，没有积压形态）。
- **[猜测]** G1（跨节点幂等）需要真 Mongo 副本集（事务/会话），本机只有单机 mongod；这属于环境需求，未验证。

## 7. 我认为「做完了但证据偏弱」的项（拿这条去回孔子）

1. **S0-5 异常路径**：只有「关闭后跳过」这条路径有变红证据；异常分支的计数没有独立用例。
2. **S0-2**：证据只覆盖「单帧超预算」；「大量小响应帧」这种形态没有用例（设计上也拦不住，见 §6 的 [推断]）。
3. **S0-4**：选的是「改实现对齐注释」，判据本身的语义歧义（半包停留 vs 拆包总时长）没裁，留给孔子。
4. **S0-6 的 D1**：只在「表里还记得」时拒绝；容量淘汰后的同键重发仍会执行（旧行为），
   这条边界无法在本批消除。
5. **`[RAsk]` 这条既有 flake**：已在 §8 查清并修掉（超时后那条消息的失败确实没人观察）。
6. **门禁本身**：账本机制能抓「条数漂移」和「变红」，但抓不到「断言还在、判据变弱」
   （例如把 `Check(x, cond)` 改成 `Check(x, true)`）——这一层需要评审，不是门禁能解决的。

## 8. `[RAsk]` flake 根因与修法

### 8.1 根因

`src/Apex.Core/Actors/Actor.cs:1065` 的 `tcs.Task.WaitAsync(timeout, ct)` 超时之后，**这条**
`TaskCompletionSource.Task` 就再没有任何读者了，而 `RunItemAsync` 的 catch（同一文件 `:815-822`）
稍后仍会往它身上 `TrySetException`：

1. 超时时 `.NET` 的 `CancellationPromise<TResult>.TimerCallback` 先让 promise 失败（调用方由此拿到
   `TimeoutException`），**再由同一个回调** 调 `Cleanup()` → `_task.RemoveContinuation(this)`
   （`Task.cs:2934-2939`，release/10.0：`Cleanup()` 在 `:2934`、`_task.RemoveContinuation(this)` 在 `:2938`）。
   摘钩之后源任务上不留任何观察者。
2. `ActorBase.AskAsync` 的 catch 分支里 `item.TryAbandon()` 已失败（消息在跑），于是抛
   `ActorOutcomeUnknownException`（`:1059-1062`）——调用方走了，那条 `tcs.Task` 成了没人等的任务。
3. 消息随后失败，`RunItemAsync` 的 catch（`:815-824`）把异常写进那条任务并在 `:824` 调
   `OnHandlerError(ex)`。异常**写进去了却没有读者**：**[实测]** `TaskExceptionHolder.m_isHandled`
   保持 false。
4. **[推断]** 这条没人观察的故障任务被回收时，终结器会把它报成进程级 `UnobservedTaskException`
   （`TaskExceptionHolder.cs:44-70`：`if (m_faultExceptions != null && !m_isHandled)`）。
   **本套自测宿主里没有观测到该进程级事件**（同一进程内随手丢掉一条故障任务，16 跑 0 次事件），
   所以这一条是源码阅读 + 判据等价推出来的，不是实测；用例因此不监听那个事件，而是直接读 holder
   的 `m_isHandled`（见 8.2）。

为什么偶尔不红：超时回调是「先完成 promise、再 `RemoveContinuation`」两步，**调用方可能在这两步之间
就拿到超时异常、消息也已经失败**。此时 promise 还挂在源任务上，它的 `Invoke` 会把异常读走
（`TrySetException` 失败无副作用），holder 被标成已观察——于是这一跑就绿了。实测这个竞态的窗口
在 `--ask-outcome-only` 里约 1/10（见 8.2 的 18/20）。

**旧注释（`:1048-1050`）是错的，而且错得有害**：它写「WaitAsync 的续体会读取源任务的结果，所以超时
之后那条消息才失败，也不会变成没人观察的异常（实测 .NET 10：0 次）」。前半句只在「故障早于超时」
时成立；后半句那个「0 次」是 GC 时机凑巧（同一个探针改装成必读 holder 状态后，超时后失败的
`m_isHandled` 恒为 false）。这段注释会诱导下一个人把 `WaitAsync` 换回 `WhenAny`（一样红），
或者删掉 `:821` 那行标记。

### 8.2 确定性复现形态（不靠压负载）

用例里加两道确定性的闸，红绿就不再取决于 GC 或线程调度：

- **屏障**：`WaitUntilNoObserverAsync`（`tests/Apex.SelfTest/SelfTestAskOutcome.cs`）在释放 handler
  之前，等那条任务上的观察者真的摘干净（读 `Task.m_continuationObject`：单个观察者 / 带 null 位置的
  列表 / 空列表 / sentinel）。它等价于「等待方已经彻底走了」，正好是根因场景；没有它，上面那个
  1/10 的竞态会让旧代码偶然变绿——那是**竞态的绿**，不是被测代码的正确。
- **闸门**：`OnHandlerError` 被调用的那一刻（`RunLateFailureProbeAsync` 里的 `handed`）才判定，
  保证「故障已落地」；同时把上报次数计入断言（失败不是被谁吞了）。
- **判据**：不再等 `UnobservedTaskException` 事件（这条通道在本套自测宿主里不可靠：同一进程里
  随手丢掉的一条故障任务，16 跑 0 次事件），而是直接读终结器的判据 `m_isHandled`——为 true 就是
  「已观察」。读之前先经 holder 的 `m_faultExceptions` 认异常身份，避免 `Task.Exception` 把任务
  顺手标成已观察。

实测 20 跑（每跑 `dotnet run --project samples/Server.Host --no-build -- --ask-outcome-only`，16 条断言）：

| 形态 | 结果 |
| --- | --- |
| 旧代码 + 旧断言（GC 逼终结器） | 18 红 2 绿（碰运气） |
| 旧代码 + 屏障 + `m_isHandled` 断言 | **20 红** |
| 修后 + 屏障 + `m_isHandled` 断言 | **20 绿** |

### 8.3 改动点（一个 commit）

1. `src/Apex.Core/Actors/Actor.cs:815-822`：`TrySetException` 之后 `_ = failed.Tcs.Task.Exception;`
   当场标记已观察（`OnHandlerError(ex)` 在 `:824` 照旧无条件调用，失败没有因此被吞）。
2. `src/Apex.Core/Actors/Actor.cs:1054-1064`：注释改成两段式（故障早于超时 / 故障晚于超时），
   并写明「别把第二段当成 WaitAsync 都会读异常」。
3. `tests/Apex.SelfTest/SelfTestAskOutcome.cs`：`LateFailureIsObservedAsync` 换成上面三道闸；
   `AskProbeActor` 加一个可选的 `OnHandlerError` 回调；`PendingAskTask` 从挂起的 Ask 上取下那条任务。
4. 账本：断言条数不变（改造既有用例，不新增条目），`expected-assertions.txt` 未改。

### 8.4 原始输出

修复前（`src` 回滚到 4ec707f，测试为新版）：

```text
  PASS [RAsk] 执行中失败且已超时：报「结果未知」（前置）
  FAIL [RAsk] 「结果未知」之后那条消息的失败被观察（不会变成 UnobservedTaskException） m_isHandled=False、无观察者=True、失败「InvalidOperationException: late-failure-probe」、OnHandlerError 1 次
```

修复后：

```text
  PASS [RAsk] 执行中失败且已超时：报「结果未知」（前置）
  PASS [RAsk] 「结果未知」之后那条消息的失败被观察（不会变成 UnobservedTaskException）
```

`bash scripts/verify.sh` 第 4 步（整跑 rc=0，输出照抄）：

```text
== 4/9 端到端自测（tcp / ws / kcp） ==
[tcp] 断言 expected=1432 actual=1432（失败 0 条）
[ws] 断言 expected=1432 actual=1432（失败 0 条）
[kcp] 断言 expected=1432 actual=1432（失败 0 条）
```

### 8.5 仍未覆盖项

- **[实测]** 同一台机器上还撞到两条与 [RAsk] 无关的既有 flake：`FAIL [88] 邮箱满时 TryTell
  立刻返回而不是等空位（实测 112ms）`（kcp 一次）与 `FAIL [42] 只连不发的连接被服务端断开`
  （ws 一次）；本批未动这两处，重跑即绿。
- **[推断]** `PendingAskTask` 靠反射走状态机 box（`ValueTask._obj` → box 字段 →`AskItem`→`Tcs`）。
  运行时改字段名时会红并打印「自测装置取不到 Ask 内部的任务」，不会静默通过；换 SDK 大版本时
  要跟着看一眼。
- **[未验证]** 同一条泄漏在 `ActorSystem.AskAsync` 的准入/退休路径（`ActivationError`/`CommitError`）
  上没有单独用例；那条路径的 AskItem 由 `Reject` 结束，语义不同，本批没有覆盖。

