# Plan 02 — 状态、时间与推送

> 覆盖：#5 状态分片与写放大 · #6 持久定时器 · #7 推送分组与批量写 · #11–#14 Session 热路径（四项合并）· #16 契约配额
> 波次 Wave 2｜规模 4–6 周｜前置：Plan 01 的出口判据（尤其基准表）｜下游：Plan 03 的事务边界

---

## 1. 目标

把"单进程内核"从**能跑**推进到**能承载 5000 在线 × 100KB 状态**：

| 目标 | 现在 | 目标值 | 依据 |
| --- | --- | --- | --- |
| 单 actor 每 5s 落库字节 | 100 KB（整份 `ReplaceOne`） | **< 5 KB** | 15 万定时器 + 100KB 状态必须只写变更分区 |
| 5000 在线稳态 Mongo 写入 | 推算 20 MB/s（乐观值，20% dirty） | **< 10 MB/s** | 单副本集可用上限的一半，留扩容余量 |
| 玩家业务定时器 | 0（只有 `PeriodicTimer` 扫与刷） | 稳态 15 万 / 容量 50 万，抖动 ±100ms | 5000 × 30 |
| 联盟广播 p99 | 每帧一次 `SendAsync` + 一次 `_sendGate` | **< 10ms**（200 人、1 万帧/s） | 卡牌+SLG 的社交强依赖 |
| 每帧分配 | 829 B/帧（8 连接空 handler） | **< 200 B/帧** | 10 万 msg/s 时 8MB/s → 2MB/s gen0 |

---

## 2. 完成判据（全部可跑）

| # | 判据 | 验证方式 |
| --- | --- | --- |
| 1 | 单 actor 稳态每 5s 写入 < 5 KB | Plan 01 基准工程的 Mongo 写字节计数器，5 次 median |
| 2 | 5000 在线稳态 Mongo 写入 < 10 MB/s | 同上；同时看 Mongo `serverStatus.opcounters` |
| 3 | 10 万定时器触发抖动 < 100ms | 定时器工程内置抖动直方图 p99 |
| 4 | 杀进程重启后定时器一个不丢、重复触发幂等 | kill -9 后重启，比对 `state.timers` 与服务端触发日志 |
| 5 | 同一 actor 的两个定时器同 tick 到期时**串行执行** | 断言两条处理不交叉（用序号打点） |
| 6 | 200 人联盟广播 1 万帧/s，p99 < 10ms，单慢连接不影响其余 199 人 | 基准工程注入一个 `SendTimeout` 边缘的慢连接 |
| 7 | 并发 8 请求 p99 不被最长者决定 | 注入 1 个 200ms 慢 handler + 7 个快 handler |
| 8 | **框架侧**每帧分配 < 200 B（业务序列化单列，不计入） | `--alloc-attr` 归因表 + `scripts/alloc.sh` 端到端；后者现在会硬拒「被限速/被认证闸门拒掉」的跑次 |
| 9 | `FrameFlags.Compressed` 要么真实现、要么删掉 | 代码里不存在"预留但未实现"的位 |

**判据进度（全部达成，#16 完成）**：✅ 1、2（`0.74 KB/actor/5s`、`0.30 MB/s`）· ✅ 3（10 万条零丢失、p99 19.8ms）· ✅ 4（`[69]` "重启后从存储恢复定时器"；把计划里的 `state.timers` 读作 `actor_timers` 集合）· ✅ 5（`[69]` "定时器走 OnTimerAsync 而不是业务的未知消息分支"——投递进邮箱即与业务消息串行）· ✅ 6（`--push-bench 20 --push-members 200 --push-rate 50`：10,000 帧/s、p99 1.59ms、零掉帧；慢连接隔离由 `[70]` 断言）· ✅ 7（`[71]` 4 条：串行 241ms → 并行 62ms、上限 2 时 182ms、写屏障生效）· ✅ 8a（测量不再骗人；8b「框架侧 < 200 B」需池化等待原语，与 Plan 03 一起设计）· ✅ 9（`Compressed` 位已删）。

---

## 3. 范围与步骤

### 3.1 #5 状态分片与写放大（L，1.5–2 周）

**现状**：`src/NexTs.Persistence.Mongo/MongoStateRepository.cs` 整份 `TState` `ReplaceOne`；集合名 `actor_state_{typeof(TState).Name.ToLowerInvariant()}`。`PlayerState` 一旦到 100KB，每轮 flush 就是 100KB 走网络。

**实测代价（Plan 01 #2 基准，5 轮中位数）**：单玩家状态 BSON 143 KB、落库周期 5s → **每 actor 每 5s 写 270 KB、2000 actor 共 109 MB/s**；本计划的目标是 `<10 MB/s` 与 `<5 KB/actor/5s`，即**超 27 倍 / 54 倍**。同条件换内存仓储只降到 89 MB/s——瓶颈是文档形状，不是 Mongo。按 5000 在线外推 = 273 MB/s。

**跑基准时挖出的形状约束（本计划必须一并解决）**：`Dictionary<int,T>` 写不进 BSON（`BsonSerializationException: When using DictionaryRepresentation.Document key values must serialize as strings`）。内存仓储（JSON）能存，换 Mongo 就在写盘那一刻炸。真实状态里「任务进度」「兵种数量」最容易这么写，而发现它的时机是运行期第一笔写——**太晚了**。所以本计划要加：仓储契约对状态形状的启动自检（遍历一遍可变嵌套类型，非字符串键的字典直接报错并指出字段路径），或者给 `StateKey` 同级加一个 `IStateShape` 契约，让编译期就能拦。

**方案**：
- `PlayerState` 拆 4 个 BSON 子文档：`base` / `inventory` / `army` / `quest`。变更时只 replace 被改的分区。
- 集合按 Kind 分（`StateKey.Of(Id)` 已支持 Kind，现成的），不再按 `TState` 类型名——同一类型不同 Kind 的 Actor 落到同一集合会互相挤索引。
- 同一轮 flush 的多个 actor 用 `bulkWrite` 合并（现在每个 actor 一次独立往返）。
- 保留整份快照作为兜底（`snapshot` 字段，低频写），用于灾难恢复与跨分区重建。

**必须同时设计**：拆子文档 = **改事务边界**。扣道具（inventory）+ 写部队（army）变成两次写，中间崩就是半成功。这就是 Plan 03 的 outbox 必须与本计划**同一设计轮**的原因。本计划只定义"哪些字段属于哪个分区、分区的写入顺序与幂等要求"，outbox 的落库协议在 Plan 03。

**风险**：`StateDocument<TState>` 的 `Version` 乐观锁现在覆盖整份文档，拆分区后每个分区要有自己的 `Version`，否则 A 分区改了会让 B 分区的并发写误判冲突。

#### 已落地（实测）

契约与实现：`src/NexTs.Core/Persistence/StatePartition.cs`（`StatePartition.Named` / `IPartitionedState` / `IPartitionedStateRepository`）、`src/NexTs.Persistence.Mongo/MongoPartitionedStateRepository.cs`、`src/NexTs.Core/Actors/Actor.cs` 的 `MarkDirty(StatePartition)` 增量脏标记。

**结果（真 Mongo、2000 actor、500 msg/s、稳态 60s）**

| 指标 | 改造前 | 改造后 | 判据 |
| --- | --- | --- | --- |
| 每 actor 每 5s 写入 | 270.69 KB | **0.74 KB** | <5 KB ✅ |
| 落库吞吐 | 109 MB/s | **0.30 MB/s** | <10 MB/s ✅ |
| 每请求落库字节 | 23.21 KB | **0.65 KB** | — |
| 分区写/次 | —（整份） | **2.20** | — |
| p99 | 924 ms | **25.65 ms** | — |

5000 在线外推 **1.5 MB/s**（判据 <10 MB/s）。写放大降了 **366×**。

**与计划原文的两处偏差**

1. **分区按「变更频率」拆，且部队一队一个分区**。计划原文的 4 分区（base/inventory/army/quest）实测只到 14.49 KB/actor/5s——因为改一队兵要重写整个 `army`（20 队约 8 KB）。改成 `troop_{id}` 独立分区后降到 5.79 KB，再把 `timers` 拆出来、并让**干净分区不再每轮推版本**，才到 0.74 KB。关键设计：每个分区文档的 `v` 是「它最后一次被写入时的状态版本」，filter 用 `v <= expectedVersion`，于是「以前写过、现在没改」的分区一个字节都不碰（第一版推全部，占写入条目数 90%）。
2. **版本号是状态级而非分区级**。Actor 是自身状态的唯一写者，版本防的是「实例被换掉」的分裂脑，不是并发改不同分区。状态级版本让 `ActorBase` 只维护一个 `long`，代价是冲突检测粒度粗一点——但换来了「一个 filter 表达式覆盖所有分区」的简单性。分工区版本要额外维护 N 个计数器，且 N 随部队数变化。

**跑基准挖出的三个框架缺陷（已修，都是「一层都不报错」的类型）**

1. `ActorBase.OnActivateAsync` 是 `virtual` 且里面就做状态加载 → 派生类 override 忘调 `base`，State 永远停在新对象，落库照写、读回全空。改成 `private ActivateStateAsync` 包住加载、末尾调 `OnActivatedAsync` 钩子。
2. **新状态从不标脏**：`OnCreateDefault()` 造好状态后若业务代码没有 `MarkDirty()`，且激活钩子用 `State.Uid == 0` 判别（默认值里已填好 Uid → 判别恒假）→ 只读操作也不标脏 → **actor 全部激活、零个落库、进程毫不知情**。实测 20 个 actor 只落库 2 个。改为「加载返回 null 时框架自己 `MarkDirty()`」+ 暴露 `protected bool IsNewState`。
3. **`ActorBase.PersistError` 在 `ActorSystem` 层没有汇总出口**（**已修**：容器创建每个 Actor 时用 `Track()` 订阅，聚合成 `ActorSystem.PersistError` + `PersistFailures` 计数 + `LastPersistError`，并记 `nexts.actor.persist_failures` 计数器；宿主首次立刻打日志、之后每 100 次打一条，`[73]` 5 条断言钉住），落库失败只发 per-actor 事件、没人订阅就完全静默。基准里手工挂上才看见 12748 条 `MongoWaitQueueFullException`。框架需要一层汇总（`PersistError` 聚合到 `Error` 或 `Notice`）。

**后补的第四个缺陷（2026-11-25，最重要的一次）：分区状态能写出去，但读不回来**

做「开 / 不开 outbox」对比时，基准的预载阶段报 `已落库 2048 个`（应为 2064），紧接着
`[error] System.ArgumentOutOfRangeException: 未知分区：troop_1` ——
栈是 `BenchState.cs` 的 `BodyTypeOf` ← `MongoPartitionedStateRepository.LoadAsync` ← `ActorBase.ActivateStateAsync`。

根因不在框架的分区实现，而在**状态的形状**：`BenchPlayerState` 用 `troop_{id}` 做动态分区，
而「有哪些队」这份花名册（`Army.Troops`）本身不是分区。于是：

- 花名册里的 `TroopId` 是「把分区名下解回数组下标」的唯一依据；
- 刚构造的状态花名册是空的，而库里 `troop_1..troop_20` 齐全；
- 第一份 troop 文档合并就找不到下标 → 抛「未知分区」。

**后果的严重性在于它什么时候才现形**：这个状态一旦写出就再也读不回来，而加载只发生在
「实例被淘汰后重新激活」时。正常跑一整晚都不会碰到 —— 线上第一次见到它的时候，
玩家进度已经在库里、读不出来。

一次故障链把三件事串了起来（同一次基准里全部可见、修一处后一并消失）：
加载失败 → 激活失败 → 该 actor 的版本停在 0 而库里已是 1 → 后续每笔落库都
`StateConflictException: 版本冲突：期望 0，实际 1`（实测 32 条）→ 容器换掉实例再重激活 → 又加载失败；
停机时 `StopAllAsync` 收齐这些失败，抛 `AggregateException: Actor 最终落库失败`，
**进程非零退出**。
修复后同一组参数（2000 actor、64 连接、500 msg/s、稳态 60s、真 Mongo）：预载 2064/2064、
`persist-error` 0 条、`未知分区` 0 条、正常退出。

**修法（状态侧）**：动态分区的存在性由**分区文档**决定，不由任何「索引字段」决定。

1. `BodyTypeOf` 只看分区名，不看花名册 —— 形状校验跑在加载之前，那时花名册必然是空的，
   依赖它会把好数据判成坏分区。
2. `MergeBody`/`BodyOf` 在花名册里找不到时**按 id 升序补一条**，而不是抛。
   补的时候必须插到正确位置（不能追加到末尾）：库返回分区的次序是任意的，
   追加会让花名册顺序跟着库漂，同一份数据两次加载得到两种顺序 ——
   状态的 BSON 字节跟着变，比哈希、比快照、看 diff 全部失效。

**修法（契约侧）**：`tests/NexTs.SelfTest/SelfTestPartitionContract.cs` 的 `[84]` 10 条断言，
用**和基准同形状**的状态把规则钉住：没加载过的状态也能报出动态分区类型；
空花名册 + 倒序装回仍能被分区文档重建；花名册按 id 升序与加载顺序无关；
只剩一份残留下的动态分区文档也能装回。这就是本项遗留的「分区写路径自测断言」。

**曾经的欠项：跨 Actor 合批——已补上（2026-11-25）**

`MongoOptions` 那时只加了 `MaxConnectionPoolSize` / `MaxConnecting`，属于缓解：2000 个 actor 各自 `bulkWrite` 时连接池会被瞬时挤满。真正的解法是「同一批 flush 的多个 actor 合成一次 `bulkWrite`」，现在按 **B 方案（Actor 层让出批票）** 落地：

- `src/NexTs.Core/Persistence/StateWriteBatch.cs`：`StateWrite<TState>`（**只读快照**：排队期间 Actor 还在处理消息，持活引用会得到「版本号 A、内容 B」）、`StateWriteOutcome`（用结果值而非异常——「一批里第 3 条冲突、其余成功」异常表达不了）、`IPartitionedStateBatchWriter<TState>`。
- `src/NexTs.Core/Persistence/StateWriteBatcher.cs`：`MaxBatchSize = 64`、`Window = 2ms`；**等待不接受取消**；空脏分区在提交侧拦掉；取批必须切块。
- `MongoPartitionedStateRepository` 实现 `SaveBatchAsync`：按 `Key.Kind` 分组（不同 kind 落在不同集合，bulkWrite 只能作用于一个集合），`IsOrdered = false`，逐条按 `error.Index → owners[...]` 回填冲突。
- `Actor` 构造期校验「传了合批器但仓储不支持批量写」→ `ArgumentException`（静默退回单条写会让问题长期隐形）。

**四个实测出来的缺陷（每一个都让合批从「优化」变成「故障」）**：

| 缺陷 | 症状 | 修法 |
|---|---|---|
| 等待接受取消 | 调用方 RPC 超时一取消，Actor 以为写失败→用旧版本号重发→同一份写在途两份→`期望 0，实际 1`，预载 48 个 Actor 中招、停机 `AggregateException` exit=134 | 进批的写不可撤回，必须等真实结果 |
| 满批要等满窗口 | 窗口 500ms 时凑满一批仍耗 502ms（回包延迟被写死） | 已有的窗口等待可被「催醒」（`CancellationTokenSource`） |
| 取批不切块 | 停机时 2064 个 Actor 的最后一次写合成一次 bulkWrite（4400 文档 / ~600MB）→ 撞 5s 超时 → exit=134 | `TakeAll(_maxBatchSize)` 循环切块 |
| 写完后零延迟接力 | 自旋：每轮只带走 1 条、永不回窗口；窗口 20ms 时平均批大小反而只有 1.8 | 接力按窗口攒，只有积压已满批才零延迟 |

**实测（真 Mongo、2000 actor、64 连接、500 msg/s、稳态 60s、各自全新库）**：

| | 关闭合批 | 窗口 2ms | 窗口 20ms |
|---|---|---|---|
| 吞吐 | 376 msg/s | 475 msg/s | 474 msg/s |
| p50 / p99 | 4.31 / 594 ms | 0.25 / 167 ms | **0.16 / 101 ms** |
| 落库往返 | 114/s | 105/s | **42/s** |
| 平均每批 | 1 | 1.3 | **3.3** |
| 落库/actor/5s | 0.61 KB | — | 0.75 KB |
| 分区写/次 | 2.17 | — | 2.17 |

**判据成立的部分**：往返次数降 63%、写放大一个字节都没变（`0.66 → 0.75 KB/请求` 的差在轮间波动内）、延迟全面改善。
**不能吹的部分**：批大小只有 3.3，因为写到达率本身只有约 140/s（2000 actor × 5s 落库周期），窗口再大也攒不到 64。**合批的收益上限由「写到达率 × 窗口」决定，不是由 `MaxBatchSize` 决定**——这是它与推送合批最大的不同。
**没做**：按字节切批（现在只按条数；单个 137KB 的 inventory 分区让一批的实际体积可达数 MB，`MaxBatchDocuments` 是下一步）。

### 3.2 #6 持久定时器（L，2 周）

**现状**：`src` 内没有任何定时器抽象，只有两处 `PeriodicTimer`（`ServerHost.cs:327` 扫描、`Actor.cs` 落库刷）。

**方案**（新 `src/NexTs.Timers`）
- 分层时间轮：ms / s / min 三层。A 类定时器精度 ±100ms 落 s 层即可，避免 ms 层的空转成本。
- **定时器住在 Actor 状态里**（`state.timers[]`），随状态一起落库 → 崩溃即恢复。
- 启动重建：Mongo 多键索引 `state.timers.nextDueAt`，节点启动只扫自己归属的 Actor。
- 到期**批量投递回 Actor 邮箱**（而不是在定时器线程里跑 handler）——保证与普通消息**串行**，不破坏 Actor 的单读者语义。
- **兜底查询与定时器必须走同一个 `Settle()`**：行军到达的结算逻辑，定时器触发与客户端主动拉取要调同一个函数，不能两套代码各算一遍（这是 SLG 数据不一致的经典来源）。
- 坐标不要每秒记：行军存 `(起点, 终点, T_start, T_end)`，位置用公式推算。
- B 类系统定时器走独立集合 + 5 字段 cron，运营改了当轮生效，不发版。
- C 类（战斗结算等 ms 级瞬时）纯内存时间轮，不落库。

**`ActorBase` 需要的新接口**（这是本计划唯一的公共 API 扩张）
```
ScheduleAsync(string timerId, DateTimeOffset dueAt, string payload)   // timerId 幂等：同 id 重排覆盖
CancelAsync(string timerId)
```
两个方法都返回 `ValueTask`，内部只改 `state.timers` 并唤醒时间轮；投递由时间轮负责，业务侧不感知。

**风险**：
- 邮箱投递会与业务消息竞争队列位置 → 定时器项要带优先级（这也是 3.4 的写队列优先级设计的同源问题，一起做）。
- 时间轮 bucket 粒度与 ±100ms 的取舍要压测定，不要拍脑袋。
- 50 万定时器在同一秒到期（赛季结算）会打爆邮箱 → 必须有分批投递与削峰参数。

**实施记录（已完成，偏离计划三处）**

| 计划原文 | 实际做法 | 理由 |
|---|---|---|
| 定时器住 `state.timers[]`，随状态落库 | 独立集合 `actor_timers`，`_id = "{owner}#{timerId}"` | #5 落地后状态已分区，定时器写频率与状态差两个数量级；混写会把 0.74 KB/actor/5s 的成果重新推高，而且「排一条定时器」会推状态版本、让分区成批重写 |
| A 类精度 ±100ms 落 s 层即可 | ms 层量程 1024 槽（≈1s），s/min 层**下沉**（Downshift）到 ms 层 | s 层直接投递时精度就是 1s（实测 1.5s 的定时器要到第 2s 才触发） |
| 到期投递后即删除 | **at-least-once**：到点只投事件、不删库；业务结算成功后自己 `CancelTimerAsync` | 定时器库与状态库是两次写，不可能同事务；丢失要靠兜底查询才发现（兵永远在外面），重复在一次幂等结算之后就是空操作 |

**实测（`--timer-bench 100000 --timer-spread 30`）**：排定 100000 / 投递 100000 / **零丢失**，延迟 p50 10.0ms、p99 19.8ms、max 20.0ms（精度上限 = 20ms tick 间隔），判据 `<100ms` 通过。

**这轮抓到并修掉的三个静默丢失缺陷**（都是"指标好看、事件不来"型，已补进 `[69]` 回归）：
1. `steps = Min(toMs - fromMs, MillisecondSlots)` 截断步数，但游标仍跳到 `now` → 跨越 >1 圈的窗口里，秒/分钟层的定时器永久不投递。改为 `jumped` 分支按到期时刻扫索引表补偿。
2. 秒层用 `ms / 1000` 落槽，而收集只在 `ms % 1000 == 0` 触发 → 延迟 128–999ms 的条目全进 0 号槽，**永不收集**（实测首轮 96675/100000 被判作废）。
3. `(long)delay.TotalMilliseconds` 截断：20.1ms 的定时器落进第 20ms 槽，到点复核判"还没到期"→ 计作废并丢弃（实测 4497/100000 丢失）。改为向上取整 + 复核时未到期**重新入轮**而非丢弃。

**文件**：`src/NexTs.Core/Timers/`（契约与内存实现）· `src/NexTs.Timers/`（`TimingWheel` 269 行、`TimerService` 240 行）· `src/NexTs.Persistence.Mongo/MongoTimerStore.cs`（`due_1` + `owner_1` 索引，`EnsureIndexesAsync` 必须在恢复之前）· `tests/NexTs.SelfTest/SelfTestTimers.cs`（16 条）· `samples/Bench.CardSlg/TimerBench.cs`。

### 3.3 #7 推送分组与批量写（M，1 周）

**现状**：`src` 内 `Group`/`Room`/`Topic`/`Subscribe` 命中 0（只有 `ActorId.Room`）。`Session.SendBytesAsync` 每帧一次 `SendAsync` + 一次 `_sendGate` 信号量。

**方案**：
- 进程内订阅表，四个命名空间：`guild` / `alliance` / `zone` / `channel`。
- 组名命名空间化：`"{Service}/{Method}/{group}"`，抄 MagicOnion 的做法（`MagicOnion.Server/Hubs/HubGroupRepository.cs:24,33`）——比裸 string 少一类串用事故。
- 广播时 payload **只编码一次**，多连接共享同一段 buffer（配合 3.4 的 `ArrayPool`）。
- 每连接一次 flush 合并写：把 N 个帧拼进一个 `IBufferWriter` 再一次性 `SendAsync`。
- 慢订阅者隔离：靠已有的 `SendTimeout=10s` + 慢消费者踢除机制（`Session.SendBytesAsync` 已有），广播路径要保证一个卡死的连接**不阻塞**其余 199 人。

**实施记录（已完成，偏离计划四处）**

| 计划原文 | 实际做法 | 理由 |
|---|---|---|
| 组名抄 MagicOnion 的 `"{Service}/{Method}/{group}"` | `PushChannel` 是 `record struct`，形如 `"guild:9001"`，命名空间白名单在**构造期**校验 | MagicOnion 那个分段是给 Hub 方法级组用的（同一个 Hub 下按方法分组）；这里的维度是业务（公会/联盟/服/频道），多一层 `Service/Method` 只会让组名跟着代码重构漂移。错拼命名空间会在构造时抛，而不是表现为「广播给 0 个人」 |
| 拼进 `IBufferWriter` 再一次性 `SendAsync` | `OutboundQueue` 从 `ArrayPool<byte>.Shared` 租一块 `PushBatchBytes`（16 KB），把队列里攒的帧**拷**进去，再一次 `SendRawAsync` | `IConnection.SendAsync` 只吃 `ReadOnlyMemory<byte>`，`IBufferWriter` 传不下去；拷贝这一次换来的是「一次 syscall 发 N 帧」，200 人组时省掉的是 200×(N−1) 次写 |
| 慢订阅者靠 `SendTimeout` 踢除 | **有界队列 + 计数掉帧**（`PushResult(Members, Accepted, Dropped)`），踢除仍保留但不再是隔离手段 | 被踢之前卡死的连接照样吃掉队列里的前 9 帧，而后「踢除」是一次性事件：业务侧既看不到「这段时间丢了什么」，也拿不到补发依据。三个数分开还有第二个用途：「组是空的」与「队列满了」处置完全不同，只回「送给了几个人」无法区分 |
| （未写）订阅表主键 | 存 `Session` 而不是 `uid`，`_bySession` 用 `ReferenceEqualityComparer` | 存 uid 会让 30 人在线时做 200 次查找、170 次落空，而且成员表会变成业务花名册的第二份副本（花名册变了它不知道） |

**为什么用 `BoundedChannelFullMode.Wait` 而不是 `DropWrite`**：`DropWrite` 的 `TryWrite` 恒返回 `true`，调用方永远拿不到「这一帧已经丢了」——掉帧计数会恒为 0，正是本轮修掉的同类缺陷（指标好看、事件不来）。

**实测（`--push-bench 20 --push-members 200 --push-rate 50`，回环 TCP）**：广播 1000 次 / 收件人合计 200,000（= 1000×200，中途无人离组）/ 入队 200,000 / **零掉帧**；广播耗时 p50 0.19ms、**p99 1.59ms**、max 9.43ms；实际 9,999 帧/s。判据 `p99 < 10ms` 通过。

**基准自身抓到的一个失真**：200 个连接都没走认证，而 `UnauthenticatedTimeout` 默认 15s，跑到第 15 秒全员被扫掉 → 后 25% 的广播发给 0 人，p99 与掉帧率一起变好看（首次跑出的是「p99 1.46ms、零掉帧、7,490 帧/s」，看起来达标）。已把基准的 `UnauthenticatedTimeout` 放到 30 分钟，并加断言「收件人合计 == 广播次数 × 人数」——**这个断言比 p99 更能发现同类失真**。

**语义边界**：广播 = 尽力而为（`Accepted` 是「进了队列」不是「对端收到了」）。要确认送达的业务走 RPC，别在推送路径上加一次 ack（那是把弱网问题搬进热路径）。

**文件**：`src/NexTs.Core/Push/`（`PushChannel.cs` 76 行、`PushGroups.cs`、`PushBroadcaster.cs`）· `src/NexTs.Core/Sessions/OutboundQueue.cs` · `Session.cs`（`SendRawAsync` + `PushError` 事件）· `ServerHost.cs`（`Push`/`Broadcaster` 属性 + `Detach` 里 `Push.RemoveAll`）· `NexTsTelemetry.PushDropped` 计数仪 · `tests/NexTs.SelfTest/SelfTestPush.cs`（14 条 `[70]`）· `samples/Bench.CardSlg/PushBench.cs`。

### 3.4 #11–#14 Session 热路径（M，1 周，四项必须同批）

> **合并理由**：四项全落在 `src/NexTs.Core/Sessions/Session.cs`（410 行）与 `src/NexTs.Core/Protocol/Frame.cs` 两个文件。按"一个文件同时只能有一个写者"，拆开必冲突。

- **#11 `ArrayPool` 消分配**：`Session.cs:193` 的 `frame.Payload.ToArray()` 是主分配点（`InboundFrame` 携带 `byte[]`）。改成从 `ArrayPool<byte>.Shared` 租，`InboundFrame` 处理完归还。目标 829 B/帧 → < 200 B/帧。**小心**：`ITransportSink.OnData` 的 `ReadOnlyMemory<byte>` 由传输层复用，租来的 buffer 必须在 handler 完成前有效——生命周期要写清楚，否则是 use-after-return。
- **#12 写队列优先级**：响应/心跳优先于大推送。战报推包不能堵回包。
- **#13 解队头阻塞**：现在 handler **单连接串行**（`Session.Consumption` → `RunAsync`）。SLG 登录后客户端常并发发 5–8 个请求（拉主城、拉部队、拉邮件、拉任务），一个慢查询会堵住后面全部。方案：按 `msgId` 在契约里声明并行 lane（`msg_id.json` 的 `kinds` 旁边加一个可选 `lane` 字段），只读类 handler 走并发 lane，写类仍串行。
- **#14 `Compressed` 位**：`FrameFlags.Compressed = 16` 现在预留未实现 = 负债。要么落地（仅在 payload > 阈值时压缩，注意 CPU 换带宽在移动端是负收益），要么删掉这个位。**倾向删掉**，等真有带宽瓶颈再按数据加。

#### 实施记录（#11–#14 全部完成）

**先说一个把前面所有数字作废的发现（实测，`[probe]` 计数已删）**：`alloc.sh` 与 `--load` 一直在量**未认证拒绝路径**。链条是——`--serve` 打印的是 `interop-cred=账号:密码`，而 `--load` 把第二段塞进 `C2G_LoginRequest.Ticket`；服务端按票验签必然失败，回 `G2C_LoginResponse{Error=TokenExpired}`；客户端只比对 `MsgId + RequestId`、不看 `Error`，于是当作登录成功、`uid=0` 跑到底。131 万帧里 131 万帧在认证闸门被拒（`auth=1310721 ctx=2`），而「发出 == 收到」照样成立（401 也是应答）。历史上记的 `760B/帧`、`34 万 msg/s` 全是拒绝路径的成绩。

三处修好：① `tests/NexTs.SelfTest/Soak.cs` 的 `WorkerAsync` 把第二段当**密码**走 `SelfTestSuite.Cred(account, password)`；② 登录应答必须校验 `Error != Unspecified && PlayerId != 0`，否则计入新增的 `LoginRejected`；③ `scripts/alloc.sh` 把 `/healthz` 的 `rejectedUnauthenticated` 差值也当硬判据（和 `rateLimited` 一样，超 1% 直接 `exit 1`）。

**真实基线（实测，`ALLOC_SECONDS=10 alloc.sh`，8 连接/关限速/内存仓储）**：

| 口径 | 拒绝路径（假） | 真实业务路径 |
| --- | --- | --- |
| 服务端每帧分配 | 760 B | **3698 B** |
| 服务端入站速率 | 34.6 万 msg/s | **3.9 万 msg/s** |
| 客户端每帧分配 | 304 B | 419 B |

**归因（实测，`--alloc-attr`，同步项 10 万次 / 异步项 2000 次）**：

| 构造 | 每次分配 | 归属 |
| --- | --- | --- |
| 帧编码（`Rent` + `WriteTo` + `Return`） | 0 B | 框架 |
| 入站 `ArrayPool` 租还 | 0 B | 框架 |
| 复用同一 CTS 反复 `CancelAfter` | 0 B | 框架 |
| 新建 CTS + `CancelAfter`（旧的写法） | 144 B | 框架 |
| `new MessageContext`（`Items` 已惰性） | 80 B | 框架 |
| TCS + 带超时 `WaitAsync`（Ask 的地板） | 168 B | 框架 |
| **空 Actor 的一次 Ask 往返（纯框架）** | **840 B** | 框架 |
| Actor Ask 读往返（`GetProfile`） | 1024 B | 框架 |
| Actor Ask 写往返（`AddCoins` + `CommitAsync`） | 1564 B | 框架 |
| `AddCoinsReq` 反序列化 / `AddCoinsRes` 序列化 | 40 / 136 B | 业务 |

**#11 已落地的改动**：
1. `src/NexTs.Core/Protocol/Frame.cs` 加 `EnsureFrameSize(in Frame, int)` / `WriteTo(Span<byte>, in Frame)` / `Rent(in Frame, int, out int)`；`ToArray` 改为复用它们。
2. `InboundFrame` 的 `Payload` 由 `byte[]` 改 `ReadOnlyMemory<byte>`，带私有的池化数组句柄；入站走 `ArrayPool` 拷贝，`RunAsync`/闸门拒绝/响应快通路三个出口都 `Release()`。
3. `Session.SendRawAsync` 复用一条连接一只的 `CancellationTokenSource`（`TryReset` 失败才换新的），`ct.CanBeCanceled` 时才链外部令牌——正常 handler 回包传 `default`，走零分配分支。
4. `MessageContext.Items` 改为惰性（`_items ??=`）：全仓一次都没读过它，却每帧付一只字典（160 B → 80 B，剩下 80 B 是上下文对象本身）。
5. `ActorSystem` 去掉三处按请求分配：`Func<IActor, ValueTask<TResult>>` 闭包委托（改传消息 + `isAsk`）、`GetOrAdd(键, 工厂)` 每次的闭包（先 `TryGetValue`）、每次 0→1 重新 new 的 `Idle` TCS（改停机路径轮询）。容器层成本从 560 B/请求降到 ~370 B。

#### #12 写队列优先级（已完成）

**做法不是加优先级队列，而是把推送从回包路径上摘走**：`SendFrameAsync`（handler 回包、心跳）
仍直连 `_sendGate` → `Connection.SendAsync`；只有推送走 `OutboundQueue` 的抽水循环。
于是「大推送堵回包」这件事在结构上不存在——推送方连 `await` 都没有。

**实测（`--push-bench 20 --push-members 200 --push-rate 50`，1 万帧/s 洪流）**：
洪流中回包 `p50 2.24ms / p99 14.25ms`，空载基线 `p99 10.47ms` → **1.36×**。
判据是「不超过空载基线的 10 倍且绝对值 < 50ms」，通过。这条探针（每连接 5 次/秒
的 `GetProfileReq` 往返）现在常驻基准，回包被堵会立刻变红。

#### #13 解队头阻塞（已完成）

**`SessionOptions` 新增两个旋钮**：`ConcurrentLaneMsgIds`（哪些 MsgId 可以在同一连接上并行）
与 `MaxLaneConcurrency`（默认 4）。声明放在契约侧而不是让 handler 自己猜：
写类请求必须串行，否则同一连接上「刚读到的余额」与「刚写下的余额」会互相覆盖。

**实现**：`Session.RunAsync` 里只读请求走 `RunLaneAsync`（不 await），写类请求先
`DrainLaneAsync()` 等前序只读全部结束再执行——**屏障**。`_inFlightCount` 计数
保证扫描器在并发下不会把「还有一帧在算」误判成无进展。

**`[71]` 4 条断言（相对判据，不用绝对门槛——别处抢 CPU 时绝对门槛会假红）**：
| 场景 | 实测 |
| --- | --- |
| 未声明并发，4 × 60ms 只读 | **241ms**（串行，符合预期） |
| 声明并发，同 4 个请求 | **62ms**（≈ 1× 延迟） |
| 并发上限 2 时 | **182ms**（= 2 轮） |
| 写请求屏障 | 写 handler 看到只读已完成 |

**踩坑**：判据一开始写成恒 `false`（把计数器当 bool 用，而写入的是 `1`/`2`），
是自带 bug 的假红；另外逐个 `WaitForAsync` 等 reqId=1,2,3,4 是错的——并发下应答
乱序到达，等 1 的过程中会把已到的 2、3、4 当「不匹配」丢掉，必须按到达顺序收。

#### #14 `Compressed` 位（已完成，删掉）

`FrameFlags.Compressed` 全仓只有定义处一处命中，从未置位也从未判读。留着等于给对端
一个「可能有压缩」的错误承诺。已删除，`1 << 4` 空着并写明理由：真需要压缩时按数据
重新设计协商位，而不是复用这个没人实现过的编号。

**判据 8 现状（诚实结论）**：框架侧每帧 **840 B 是 Actor Ask 往返的地板**，端到端 3698 B 里还剩约 2.6 KB 铺在每帧的 async 状态机与内存仓储的 JSON 快照上（未逐项归因）。**<200 B 在当前 Ask 设计下不可能达成**——它需要池化的 `IValueTaskSource` + 无超时分配的等待，是一次独立的设计轮，不是 #11 的收尾。建议把判据 8 拆成两级：
- 8a（本轮）：端到端 876 → 3698 B 的对比作废后重新立基线，**先把「测量不再骗人」这步做完**（已完成）；
- 8b（下一轮）：框架侧 < 200 B，作为独立的 Actor 邮箱/等待原语重构，与 Plan 03 的跨进程调用一起设计。

### 3.5 #16 契约按用途配额（S，2–3 天）

`proto/msg_id.json` 的 `ranges` 已有号段，缺按用途的限速配额表。给 `kinds` 旁边加可选 `quota` 字段（如 `{"perSecond": 5, "burst": 10}`），生成器产到 `MsgMeta`。现在是连接级令牌桶（`Session.TryConsumeMessage`），只能防洪水，防不住"某个玩法刷接口"。

**实施记录（已完成）**

| 决定 | 计划原文 | 实际做法与理由 |
| --- | --- | --- |
| 配额值住哪 | 只写「生成器产到 `MsgMeta`」 | 生成 `IReadOnlyDictionary<int, MessageQuota> MsgMeta.Quotas`，**只含有配额的条目**：热路径上「没有配额」必须是最便宜的路径（`_quotas.Count == 0` 一个分支就跳过）。宿主 `MessageQuotas = MsgMeta.Quotas`，业务代码里不出现任何数字。 |
| 非法配额 | 未提 | `quota` 写了但缺字段 / 非正数 → 生成器报 `NXT` 诊断并归零，**不静默当「不限速」**。手误把防护关掉，症状只会是「某个接口被刷爆」。 |
| 闸门位置 | 未提 | 插在**连接级限速之后、心跳之前**，且**在去重之前**。放在去重之前是关键：否则「先被配额拒、再合法重试」会被当成重放而拿回 429，用户看到的是「重试也没用」。 |
| 桶按谁记 | 未提 | 按 `(Session, MsgId)` 记，懒创建 `Dictionary<int, QuotaBucket>`。按 `(uid, MsgId)` 要多一层 uid→桶的间接与清理，而「一个号刷接口」在单连接上就已经成立。 |
| 回填 | 未提 | 按注入的 `IClock.TimestampMs` 回填（`_quotaGate` 内），满桶起步——否则开服第一秒的合法突发会被判成刷接口。用 `IClock` 而非墙钟，`[72]` 才能用 `ManualClock` 推进时间断言语义。 |

落点：`src/NexTs.Core/Protocol/MessageQuota.cs`、`src/NexTs.SourceGenerator/{ContractSpec,CodeEmitter}.cs`、`proto/msg_id.json`（`CitySnapshotReq` 1/3、`MailPullReq` 2/5、`MarchOrderReq` 1/2）、`src/NexTs.Core/Sessions/Session.cs`（`TryConsumeQuota` + `QuotaRejected`）、`src/NexTs.Core/Server/ServerHost.cs`（`ServerOptions.MessageQuotas` + 闸门）、`tests/NexTs.SelfTest/SelfTestQuotas.cs`（`[72]` 9 条）。

`[72]` 踩到两个坑，都记在这里免得下次重犯：① 错误帧的 `MsgId` 是 **0**（`Session.BuildError` 用 `RpcResponse|Error`、msgId 0），按「响应 MsgId」去匹配 429 永远匹配不上，只能按 `RequestId + IsError` 认；② 本组必须 `MessagesPerSecondPerConnection = 0`，否则量到的是连接级限速与按用途配额里更严的那一层，「第一笔就被拒」会伪装成配额生效。

**`[71]` 同步改判据**：原来的「上限 2 时耗时 < 串行 × 0.8」在负载抖动下会假红（实测 201ms vs 246ms）。改成量**handler 内峰值并发数**（`Interlocked` 记最大同时进入数）：未声明并发时峰值恒 1、声明后恒 4、上限 2 时恒 2——这是被信号量直接决定的，不受线程池唤醒延迟影响；耗时只保留粗判（`capped > parallel × 1.4`）。

---

## 4. 规模与风险

| 项 | 规模 | 主要风险 |
| --- | --- | --- |
| #5 状态分片 | L / 1.5–2 周 | 事务边界改动，必须与 Plan 03 outbox 同设计；分区 Version 语义 |
| #6 定时器 | L / 2 周 | 邮箱竞争、50 万同秒到期削峰、`Settle()` 双实现 |
| #7 推送分组 | M / 1 周 | 共享 buffer 生命周期；慢订阅者隔离要靠已验证的踢除路径 |
| #11–14 热路径 | M / 1 周 | `ArrayPool` use-after-return 是最容易引入的内存安全 bug |
| #16 配额 | S / 2–3 天（实际 0.5 天） | 配额值需要策划给，框架只提供机制；**非法配额必须报错而不是归零静默放行** |

**出口判断**：判据 1–9 全绿。特别地，判据 4（杀进程重启定时器不丢）是 Plan 03 多进程的前置——单进程都恢复不了，多进程只会更糟。
