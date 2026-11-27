# Agent Note: 节点级归属租约，续租被抢即关闸

Status: implemented

## 问题

`ActorPlacement` / `PlayerRouter` 回答的是「按节点集合算，这个 uid 归谁」。它有一个隐含前提：节点集合、以及「我还活着」这两件事都是真的。这个前提在多实例下不成立——一次网络分区或一次 GC 长停顿，两台机器会各自算出同一个答案（「这批玩家归我」），然后同时写。落库层有乐观锁（`SaveAsync` 带 `expectedVersion`），所以不会静默覆盖，但会持续冲突失败，玩家侧表现为一批写操作随机报错，而两台机器都认为自己健康。

缺的是一层「我现在还算这个节点吗」的判定，而且它必须在**没有故障检测**的前提下也能给出结论：任何一个实例都不可信，唯一的真相源必须是一个外部、可 CAS 的地方。

## 决策

`ClusterLeaseKeeper`（`src/Apex.Core/Routing/ClusterLeaseKeeper.cs`）用 `IStateRepository<LeaseState>` 存一条按**节点名**的租约记录，TTL 15s 默认、按 TTL/3 续租。字段：`NodeId` / `Holder`（`machine:pid#随机尾巴`，尾巴让「同机器同 pid 复用」不会互相认成自己）/ `Machine`（单独一栏，用来判「本机上一代」）/ `Term` / `ExpiresAtUtc`。

- **租约按节点名，不按玩家**。玩家归属是算出来的，需要租约的不是玩家而是「算它的那个节点还在不在」。按玩家租约意味着每次归属变化都要抢锁，成本和故障面都大一个量级。
- **复用 `IStateRepository` 的 CAS**，不新造存储接口：`SaveAsync(key, state, expectedVersion)` 的版本不符抛 `StateConflictException`，正好是抢锁需要的原语，而且 Mongo/MySQL/内存三种实现都已经有。
- **同名节点第二个进程当场抛**（`InvalidOperationException`，消息带当前持有者 `machine:pid` 与改 `--node` 的提示）。两个进程顶同一个节点名时，正确结局是停一个，而不是都跑起来。
- **续租 CAS 失败先读回，确认被别人接手才关闸**（失败关闭，但「失败」要确认过）。直接关闸会让一次响应丢失把健康节点打下线；读回同样是自己的 holder 就继续续租。读回本身失败只算「本轮失败」，到期才关闸。
- **观测管道坏掉不是失去归属**：日志 sink 抛异常只记 `LogFailures`，不关闸、不退出。一次 stdout 故障不该被升级成节点腾挪；代价是此时只剩探针计数，所以 `logFailures` 必须出现在 `/debug/config` 里。
- **单节点也必须有一行可读的观测**：`[placement] node=…，拓扑里只有 1 个节点…不需要归属租约`；给了 `--lease-ttl` 而租约不生效时另起一行说它被忽略。静默忽略一个开关，与静默降级是同一类错误。
- **参数错误的形态要一致**：`SecretSource` 抛的是库异常（`InvalidOperationException`），宿主经 `AsArgError` 翻译成 `ArgumentException(…, "args")`，于是 `--secret` 过短也是「一句话 + exit 2」，而不是 CLR 默认的 exit 134 加一段栈。
- **正常停机把 `ExpiresAtUtc` 推到过去**：接手不必等 TTL。这一步仍带 `_version`（CAS），但**失败不重试也不报错**：别人已经接手时写失败正合意，目的只是「别让它继续有效」。释放失败一律只记日志——停机路径上抛异常等于「数据库连不上时进程关不掉」。
- **判「本机上一代」用 `Machine` 字段，不切 holder 字符串**：同机崩溃重启后 PID 变了，
  拿 `machine:pid` 比永远不匹配，于是「等它过期再接手」的分支是死代码，每次重启都报「它在别的机器上」。
- **续租写库带「到期上界」**（`CancelAfter(剩余时间)`）：存储单次调用自带超时（Mongo 默认 5s），
  租约比它还短时，一次慢调用会在租约已经过期之后才返回，「到期必关闸」只是纸面上的上界。
  `--lease-ttl` 由此必须长于存储超时，启动时就拦。
- **停机先关闸再等续租循环退出**，且等循环时不传调用方的 ct：停机期间不该有一瞬间仍声称自己握着租约。
- **抢不到租约的失败要有三种人话**（版本冲突耗尽 / 存储连不上 / 时钟差太大），统一 exit 2；
  原样冒出 `StateConflictException` 的结果是宿主打印栈，运维看不出这是「有人在同时抢」。
- **「被抢」与「存储抖动」分开处理**：续租抛 `OperationCanceledException` 有两种来源（自己停机取消 / 存储单次调用超时）。只按类型判断会把后者当成前者，续租循环静默退出而 `IsHeld` 仍为 true。判定改看 `ct.IsCancellationRequested` 与**到期时间**：未到期只计失败并打日志，到期即关闸。
- **`Term` 每次易手 +1，只增不减**。它已经接进写入路径：每次落库都带上本节点的任期，仓储只接受不小于库里已记任期的写入（见[写入围栏](./2026-11-27-write-fencing.md)）。分区仓储与写合批暂不支持，配了任期会明确抛错而不是静默忽略。
- 闸门挂在 `ServerHost` 的请求入口，**在 uid 路由闸之前、心跳回包之前**：失去租约时连自己名下的玩家都不能服务，也不回 pong（pong 是客户端判断「这台机器还能用」的依据，先回再拒等于让客户端一直挂在这台机器上重试）。闸门关上后 RPC 回 `ErrorCodes.Unavailable`（503，不是 421），文案固定为「本节点已失去归属租约，请重连到其它节点」；`LostReason` 只进日志与 `Notice`，因为它带 holder、任期、存储异常文本，是运维看的。

## 曾考虑的替代方案

- **只读/只排队降级**：失去租约后不执行写、只回读或排队等重连。放弃了——降级路径的行为没有任何一方验证过，等于把一个未测试的分支挂到最需要确定性的时刻。`503` + 一句人话让客户端重连，是唯一在故障下仍然可预测的选择。选 `503` 而不是 `421`：421 的语义是「这个玩家归别的节点」，答案是一次路由查询；整机失去归属是「这个进程现在不该服务任何人」。混用会让客户端按「问 owner 要地址」处理一次整机下线。
- **把租约塞进 `PlayerRouter`**：让路由自己带过期时间。放弃了——路由是纯函数，测试靠「给定节点集合和 uid，答案固定」；掺进时间与存储会让所有路由断言都需要一个时钟，而那正是它现在好测的原因。
- **靠跨服节点互探（`CrossServerNode` 心跳）做故障检测**：放弃了——它只覆盖逻辑服之间的连通，不知道「同一个节点名有没有两个进程」，而且分区时两侧都看不到对方，结论会退化成「都很健康」。
- **每次请求都 CAS 一次租约**：放弃了——每请求一次存储往返，成本与请求量线性相关；TTL 到期的风险窗口（≤ TTL）在「落库有乐观锁」的前提下是可接受的。

## 后果

- 多节点部署必须提供共享 MongoDB（`--mongo`），否则宿主拒绝启动并给出两条出路（配 `--mongo`，或 `--no-lease` 明确接受无保护）。MySQL 目前**不能**承载租约：`LeaseState` 不在源生成器的 POCO 名单里，`MySqlStateRepository<LeaseState>` 拿不到序列化元数据。这是已知缺口，不是设计选择。
- 失去租约后本节点整体不可服务，直到重启或重新抢到租约（当前**不会**自动重抢：`Lose` 之后续租循环退出，需要重启进程）。这是刻意的保守做法——自动重抢会在「以为自己失去了、其实只是抖了一下」的情况下产生新一任持有者，而旧任期可能还在写。
- `ExpiresAtUtc` 存成 `_expiresAtTicks` 并用 `Interlocked.Read` 发布（`DateTimeOffset` 不是原子读写的别名，用 `Volatile` 发布它既编译不过也不解决问题）；`IsHeld` / `Term` / 各计数器都是 `Volatile`/`Interlocked`。`StartAsync`/`StopAsync` 由 `_lifecycle`（`SemaphoreSlim(1,1)`）串行化，重复 `StartAsync` 会先停掉旧循环——两个续租循环拿同一个版本号 CAS 会把对方打成「被接手」。
- 自测 `[109]`（`tests/Apex.SelfTest/SelfTestLease.cs`，当前 43 条）钉住行为：同名第二进程被拒、前任过期后接手且 `Term` +1、旧进程被接手后立刻 `IsHeld == false`、释放让接手立即发生，以及闸门端到端（`SwitchableOwnershipGuard.Lose(...)` 后同一条 RPC 必须回 `503`、文案固定且不含内部标识，`Regain()` 后恢复）。另有几条钉「时间与假冲突」：冲突后读回也失败时仍算持有（存储抖动不等于被接手）、到期后即使续租 tick 没跑也不算持有、续租写生效但响应丢了不判成被接手且之后还能接着续租。以及钉「退出入口」：外部令牌取消后闸门必须关、续租循环被日志 sink 抛异常打断后闸门也必须关（`ObserveLoop` 兜底）。以及钉「通知与退出」：失去归属时 `Lost` 通知恰好一次、通知文案含「不再有权服务」、未失租时不通知、`HostExitCodes.LeaseLost` 既不等于 0 也不等于 `DrainTimeout`。以及钉「静默退出」与「口径不一致」：续租真的发起过（`RenewAttempts > 0`）、**写库挂住（挂起式仓储，写库被到期上界取消）跨过到期点后必须关闸**且原因为「续租一直失败」、**一步跨过到期点**走另一条分支且原因为「还没赶上」（两条分支的文案不同，运维看日志就知道是哪一种）、续租失败未到期时不掉闸门、同机上一代占着时必须先等过期再接手、不健康时 `/healthz` 的 body 不能还写 `ok:true` 而 `/metrics` 与 `/debug/*` 仍须 200。反向验证（实测）：把 `catch (OperationCanceledException) when (ct.IsCancellationRequested)` 退回无 filter 的 `catch (OperationCanceledException) { return; }`，`[109]` 三条变红（写库挂住关闸 + 原因文案 + 失败计数）；把 `ServerHost` 那道判断改成 `false && …`，另两条变红。

## 回归入口

```bash
dotnet run --project samples/Server.Host            # 自测里含 [109]
dotnet run --project samples/Server.Host -- --serve --mongo "mongodb://127.0.0.1:27017" --lease-ttl 15   # 多节点拓扑下的正常启动
dotnet run --project samples/Server.Host -- --serve   # 多节点拓扑但没配 --mongo → exit 2（需先把 proto/topology.json 改成多节点）
./scripts/verify.sh                                  # 全量，tcp/ws/kcp 各一遍
```

`grep -c "PASS \[109\]"` 应出现 43。`[lease]` 开头的日志是运行时唯一的租约观测面（拿到 / 失去 / 释放）。
