# Agent Note: 恢复按 Actor 归属过滤，归属源接进真宿主

Status: implemented

## 问题

「这台机器是不是这个 Actor 的主人」有两个独立答案，却都没有接进真实部署：kind 归属来自 `proto/topology.json` 生成的 `TopologyOwnership`，uid 归属来自 `PlayerRouter` 的一致性哈希。`ServerOptions.NodeId` / `ClusterNodes` 此前只在测试里被赋值，`ServerHost` 建出的 `_ownership` 因此在所有真实宿主里恒为 null，归属闸（`ErrorCodes.WrongNode`）从未在部署中生效。

后果不只是「闸没开」：`TimerService.RecoverAsync` 用 `ITimerStore.LoadAllAsync` 读全库，`OutboxRecovery.ReplayAsync` 同样扇出全库。两台机器起同一个库时，每条定时器会被投递两次（各自在本进程激活一份 Actor），待投递的副作用也会被两台各投一遍。而单机部署下这两个行为看起来完全正常——这就是它一直没被发现的原因。

## 决策

`ActorPlacement` 把两个来源合成一个判定：先按 kind 过 `IActorOwnership.IsOwnedLocally`（粗，只认拓扑），再对能解析成 `long` 的 key 过 `PlayerRouter.IsOwnedHere`（细，一致性哈希）。非数字 key 停在 kind 层——为它编一个数字哈希等于凭空发明路由规则，而规则一旦被发明出来就再没人知道它是怎么来的。

- 宿主从生成物取节点身份：`NodeId = Topology.LocalNode`、`ClusterNodes = Topology.Nodes`。配置写错在编译期红，不是一个运行时开关。
- `TimerOptions.Placement`（`Func<ActorId, bool>?`，null = 全部本地）让 `RecoverAsync` 跳过不归本节点的定时器，`RecoveredSkipped` 把这个数字打进启动日志。
- `OutboxRecovery.ReplayAsync` 增加 `isLocal` 并返回 `OutboxReplayResult(Owners, Skipped)`。**跳过的不删**：定时器可以按 due 时间重放，副作用删掉就是永久丢一次发奖。
- 单节点部署下两个来源都给不出别的答案，默认行为不变。

## 曾考虑的替代方案

**只在 kind 层判定（不接 PlayerRouter）。** 便宜，但 SLG 里一个 zone 的玩家分布在同一 kind 的多个节点上，kind 层永远说「归我」，等于没判。

**把跳过也删掉（把不归本节点的记录清出库）。** 看起来能「让另一台机器重新拿到」，实际上让记录消失：真正的主人也读不到它了。恢复只读不写，跳过的原样留着，等它的主人来装。

**在恢复阶段就把 Actor 按 router 迁移到正确节点。** 那是重平衡，不是恢复。恢复的契约是「重启后把属于我的东西装回来」，跨节点搬东西需要租约与 fencing，见下面「未解决」。

## 后果

多节点部署下每台机器只装自己那份，定时器与 outbox 不再扇出；代价是跳过的记录依赖它的主人启动才会被装上，所以「某台机器长期不起」会表现为那部分定时器堆在库里——`RecoveredSkipped` 与 `[outbox] N 笔不归本节点` 两行日志是这个状态唯一的观测面。

## 未解决

这一片只做了「不该我装的不装」。真正要多实例跑还缺：租约与故障检测（`PlayerRouter.SetNodes` 至今无调用者，环是启动时固定的）、节点故障时的接管协议与 fencing token、`WrongNode` 带上目标地址让客户端能被重定向、登录阶段的归属互斥、以及跨节点幂等去重表。在这些补齐之前，README 里「多实例部署（当前不支持）」的结论不变。

回归入口 `dotnet run --project samples/Server.Host` 的 `[87]` 用例：放置判定的 kind/uid/非数字 key 三档，定时器恢复只装归本节点的（含「全部不归本地时一条都不装」），outbox 恢复只投归本节点的属主且跳过的留在库里。
