# Agent Note: 恢复按 Actor 归属过滤，归属源接进真宿主

Status: implemented

## 问题

「这台机器是不是这个 Actor 的主人」有两个独立答案，却都没有接进真实部署：kind 归属来自 `proto/topology.json` 生成的 `TopologyOwnership`，uid 归属来自 `PlayerRouter` 的一致性哈希。`ServerOptions.NodeId` / `ClusterNodes` 此前只在测试里被赋值，`ServerHost` 建出的 `_ownership` 因此在所有真实宿主里恒为 null，归属闸（`ErrorCodes.WrongNode`）从未在部署中生效。

后果不只是「闸没开」：`TimerService.RecoverAsync` 用 `ITimerStore.LoadAllAsync` 读全库，`OutboxRecovery.ReplayAsync` 同样扇出全库。两台机器起同一个库时，每条定时器会被投递两次（各自在本进程激活一份 Actor），待投递的副作用也会被两台各投一遍。而单机部署下这两个行为看起来完全正常——这就是它一直没被发现的原因。

## 决策

`ActorPlacement.IsLocal(ActorId)` 按 kind 是否走 uid 环分成两条路，**两条路的判据不一样**：

- **走 uid 环的 kind（默认只有 `player`）**：先过 `IsOwnedLocally`（zone 层），然后**只**由 `PlayerRouter.IsOwnedHere(uid)` 决定。**不过节点层。**
- **不走环的 kind（`room` 等）**：过 zone 层，再过节点层（`NodeOfKind(kind)` 与本节点名比较），没有 uid 层。节点层不能省——`TopologyOwnership.IsOwnedLocally` 只比 zone，同 zone 内的两个节点会得到同一个答案，而 room 这类 kind 就会两台机器都写。

「走环的 kind 不过节点层」这条不是遗漏，是必须：`proto/topology.json` 的 schema 规定**一个 kind 只能登记到一台节点**，而 `player` 的成员按 uid 散在全部节点上。若拿节点层判它，`player → node-1` 会让 node-2 上的全部玩家都判成「归别的节点」而永远不被恢复，且谁也不会收到错误——环说归我、拓扑说归你，冲突被静默吞掉。所以 `KindLevelOwned` 是私有的，对外只给 `ClassifyKinds(kinds)` 让启动日志把 kind 分成「整体归本机 / 归别的节点 / 按 uid 环分」三栏；让调用方自己拿 kind 层去分类，日志就会用错的判据描述系统行为。

第三层有个容易写错的边界：`ActorId` 的 key 大多数字，`room:7` 也解析得成 `long`，拿 7 去问「这个玩家归谁」会得到一个看起来很像答案的错误答案——房间和 id 相同的玩家被绑定到同一台机器，于是 kind 层刚说的「room 归本节点」被 uid 层悄悄推翻。所以走环的 kind 是个显式白名单（`DefaultUidRoutedKinds = { "player" }`），而不是「key 能解析成数字就走环」。

反向的边界同样明确：**走环的 kind 而 key 解析不出 uid，判否**（没人认领，放行一次就是两台机器同时写它），且 uid 解析用 `NumberStyles.None`——整数样式会放过前导空格与正号，于是 `" 42"`、`"+42"`、`"42"` 是三个字符串却被哈希成同一个玩家，三份状态互相覆盖。

- 恢复写入阶段会重建**空集合**（`CreateCollectionAsync`）：drop 之后没人写它，不建就整个消失，而「集合不存在」与「集合存在但没有数据」在下游是两件事。
- 宿主从生成物取节点身份：`NodeId = Topology.LocalNode`、`ClusterNodes = Topology.Nodes`（**仅当 `Topology.Nodes.Length > 1`**）。单节点时刻意不填：填了会让「未登记的 kind」从「单机不用管」变成「一律不归本地」，一个漏登记的新 kind 的定时器就永远不被装回来。同理单节点直接取 `ActorPlacement.Local`，不走「构造出来反正恒真」的两层。
- 启动日志打一行 `[placement]`：整体归本机的 kind、归别的节点的 kind、哪些 kind 还要过 uid 环。用 `ClassifyKinds` 而不是拿空 key 问 `IsLocal`——后者会把 player 报成「归别的节点」（空 key 解析不出 uid），比不打印更误导。
- `TimerOptions.Placement`（`Func<ActorId, bool>?`，null = 全部本地）让 `RecoverAsync` 跳过不归本节点的定时器，`RecoveredSkipped` 把这个数字打进启动日志。
- `OutboxRecovery.ReplayAsync` 增加 `isLocal` 并返回 `OutboxReplayResult(Owners, Skipped)`。**跳过的不删**：定时器可以按 due 时间重放，副作用删掉就是永久丢一次发奖。
- 单节点部署下两个来源都给不出别的答案，默认行为不变。

## 曾考虑的替代方案

**只在 kind 层判定（不接 PlayerRouter）。** 便宜，但 SLG 里一个 zone 的玩家分布在同一 kind 的多个节点上，kind 层永远说「归我」，等于没判。

**把跳过也删掉（把不归本节点的记录清出库）。** 看起来能「让另一台机器重新拿到」，实际上让记录消失：真正的主人也读不到它了。恢复只读不写，跳过的原样留着，等它的主人来装。

**在恢复阶段就把 Actor 按 router 迁移到正确节点。** 那是重平衡，不是恢复。恢复的契约是「重启后把属于我的东西装回来」，跨节点搬东西需要租约与 fencing，见下面「未解决」。

## 后果

多节点部署下每台机器只装自己那份，定时器与 outbox 不再扇出；代价是跳过的记录依赖它的主人启动才会被装上，所以「某台机器长期不起」会表现为那部分定时器堆在库里——`RecoveredSkipped` 与 `[outbox] N 笔不归本节点` 两行日志是这个状态唯一的观测面。

## 已知的边界

- **环不知道 zone。** `PlayerRouter` 只认节点名列表，`ClusterNodes` 拿到的是 `Topology.Nodes`（全部 zone 的节点）。单 zone 拓扑下这是精确的；多 zone 时玩家可能被分到别的 zone 的节点上。要修得让生成器输出 zone→nodes，那是拓扑契约的改动，不是这里加个参数。
- **构造即校验。** 环的本节点名（`PlayerRouter.Self`）与 `localNode` 不一致时构造函数直接抛：那个组合下的行为无法解释（环说归我、拓扑说归别人）。
- **参数错误只接自己抛的。** `Main` 的 `catch (ArgumentException ex) when (ex.ParamName == "args")` —— 程序缺陷抛的 `ArgumentException` 必须原样带栈冒出去，不能被降级成一句用法提示。

## 观测面的边界

`[placement]` 只说「这门手艺配成什么样」，不说「实际跳过了多少」——那是 `RecoveredSkipped` 与 `[outbox] N 笔不归本节点` 两行。单节点部署下这两行恒为 0 且不打印，所以**这两行缺失不等于过滤生效**：判断依据是节点数，不是日志有没有出现。

## 未解决

这一片只做了「不该我装的不装」。真正要多实例跑还缺：租约与故障检测（`PlayerRouter.SetNodes` 至今无调用者，环是启动时固定的）、节点故障时的接管协议与 fencing token、`WrongNode` 带上目标地址让客户端能被重定向、登录阶段的归属互斥、以及跨节点幂等去重表。在这些补齐之前，README 里「多实例部署（当前不支持）」的结论不变。

回归入口 `dotnet run --project samples/Server.Host` 的 `[87]` 用例：放置判定的 kind/uid/非数字 key 三档，定时器恢复只装归本节点的（含「全部不归本地时一条都不装」），outbox 恢复只投归本节点的属主且跳过的留在库里。

## 还没解决的一条，先写在明处

`PlayerRouter` 的节点集合来自 `Topology.Nodes`（全集群），而 zone 否决在 `IsLocal`
第一层就返回。若将来 `owners[]` 登记了第二个 zone，环可能把 z1 的某个 uid 判给 z2 的
节点，而该节点被 zone 层否掉、z1 的其它节点又被环否掉——那个玩家谁都恢复不了，且没有
任何日志。当前拓扑只有 `z1/node-1` 且宿主走单节点分支，所以今天不可达。
两条出路：宿主侧把环的节点集合按 zone 过滤，或在 `ActorPlacement` 里断言两者一致。
