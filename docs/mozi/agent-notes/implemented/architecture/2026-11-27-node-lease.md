# Agent Note: 节点级归属租约，续租失败即关闸

Status: implemented

## 问题

`ActorPlacement` / `PlayerRouter` 回答的是「按节点集合算，这个 uid 归谁」。它有一个隐含前提：节点集合、以及「我还活着」这两件事都是真的。这个前提在多实例下不成立——一次网络分区或一次 GC 长停顿，两台机器会各自算出同一个答案（「这批玩家归我」），然后同时写。落库层有乐观锁（`SaveAsync` 带 `expectedVersion`），所以不会静默覆盖，但会持续冲突失败，玩家侧表现为一批写操作随机报错，而两台机器都认为自己健康。

缺的是一层「我现在还算这个节点吗」的判定，而且它必须在**没有故障检测**的前提下也能给出结论：任何一个实例都不可信，唯一的真相源必须是一个外部、可 CAS 的地方。

## 决策

`ClusterLeaseKeeper`（`src/Apex.Core/Routing/ClusterLeaseKeeper.cs`）用 `IStateRepository<LeaseState>` 存一条按**节点名**的租约记录，TTL 15s 默认、按 TTL/3 续租。字段：`NodeId` / `Holder`（`machine:pid`）/ `Term` / `ExpiresAtUtc`。

- **租约按节点名，不按玩家**。玩家归属是算出来的，需要租约的不是玩家而是「算它的那个节点还在不在」。按玩家租约意味着每次归属变化都要抢锁，成本和故障面都大一个量级。
- **复用 `IStateRepository` 的 CAS**，不新造存储接口：`SaveAsync(key, state, expectedVersion)` 的版本不符抛 `StateConflictException`，正好是抢锁需要的原语，而且 Mongo/MySQL/内存三种实现都已经有。
- **同名节点第二个进程当场抛**（`InvalidOperationException`，消息带当前持有者 `machine:pid` 与改 `--node` 的提示）。两个进程顶同一个节点名时，正确结局是停一个，而不是都跑起来。
- **续租 CAS 失败 = 立刻关闸**（失败关闭）。租约过期的含义就是「别人可以接手了」，此刻还在重试的旧持有者正是要防的双写来源。
- **正常停机把 `ExpiresAtUtc` 推到过去**：接手不必等 TTL；这一步刻意不用 CAS，因为别人已经接手时写失败也无所谓，目的只是「别让它继续有效」。
- **`Term` 每次易手 +1，只增不减**。它是将来做写入 fencing 的挂载点——当前**没有** fencing，老进程失去租约后仍可能完成一次已经开始的写。
- 闸门挂在 `ServerHost` 的请求入口，**在 uid 路由闸之前**：失去租约时连自己名下的玩家都不能服务。闸门关上后 RPC 回 `ErrorCodes.WrongNode` 并附带原因，单向消息走 `Notice`。

## 曾考虑的替代方案

- **只读/只排队降级**：失去租约后不执行写、只回读或排队等重连。放弃了——降级路径的行为没有任何一方验证过，等于把一个未测试的分支挂到最需要确定性的时刻。`421` + 一句人话让客户端重连，是唯一在故障下仍然可预测的选择。
- **把租约塞进 `PlayerRouter`**：让路由自己带过期时间。放弃了——路由是纯函数，测试靠「给定节点集合和 uid，答案固定」；掺进时间与存储会让所有路由断言都需要一个时钟，而那正是它现在好测的原因。
- **靠跨服节点互探（`CrossServerNode` 心跳）做故障检测**：放弃了——它只覆盖逻辑服之间的连通，不知道「同一个节点名有没有两个进程」，而且分区时两侧都看不到对方，结论会退化成「都很健康」。
- **每次请求都 CAS 一次租约**：放弃了——每请求一次存储往返，成本与请求量线性相关；TTL 到期的风险窗口（≤ TTL）在「落库有乐观锁」的前提下是可接受的。

## 后果

- 多节点部署必须提供共享 MongoDB（`--mongo`），否则宿主拒绝启动并给出两条出路（配 `--mongo`，或 `--no-lease` 明确接受无保护）。MySQL 目前**不能**承载租约：`LeaseState` 不在源生成器的 POCO 名单里，`MySqlStateRepository<LeaseState>` 拿不到序列化元数据。这是已知缺口，不是设计选择。
- 失去租约后本节点整体不可服务，直到重启或重新抢到租约（当前**不会**自动重抢：`Lose` 之后续租循环退出，需要重启进程）。这是刻意的保守做法——自动重抢会在「以为自己失去了、其实只是抖了一下」的情况下产生新一任持有者，而旧任期可能还在写。
- `ClusterLeaseKeeper` 非线程安全的部分只有 `_expiresAtUtc` 的发布（`DateTimeOffset` 64 位字段，读侧容忍旧值一瞬）；`IsHeld` / `Term` / 计数都是 `Volatile`/`Interlocked`。
- 自测 `[109]`（`tests/Apex.SelfTest/SelfTestLease.cs`）钉住行为：同名第二进程被拒、前任过期后接手且 `Term` +1、旧进程被接手后立刻 `IsHeld == false`、释放让接手立即发生，以及闸门端到端（`SwitchableOwnershipGuard.Lose(...)` 后同一条 RPC 必须回 `421` 且带原因，`Regain()` 后恢复）。反向验证：把 `ServerHost` 里那道判断改成 `false && …`，`[109]` 两条变红。

## 回归入口

```bash
dotnet run --project samples/Server.Host            # 自测里含 [109]
dotnet run --project samples/Server.Host -- --serve --addr 0.0.0.0 --port 7000   # 多节点未配 --mongo → exit 2
./scripts/verify.sh                                  # 全量，tcp/ws/kcp 各一遍
```

`grep "\[109\]"` 应出现 15 条 PASS。`[lease]` 开头的日志是运行时唯一的租约观测面（拿到 / 失去 / 释放）。
