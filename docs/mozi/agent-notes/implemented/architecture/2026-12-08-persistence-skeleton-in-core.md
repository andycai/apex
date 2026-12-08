# Agent Note: 持久化适配器的公共骨架放在 Core，且只对适配器可见

Status: implemented

## 问题

五组同构 Store（outbox / 定时器 / 审计 / 表结构版本 / 战斗录像）在 `Apex.Persistence.Mongo` 与 `Apex.Persistence.MySql` 里各写一遍。实际抄得最多的是三样**与方言无关**的壳：

- **单次操作超时壳**：`CreateLinkedTokenSource(ct)` + `CancelAfter(_operationTimeout)`。Mongo 侧有 7 份实现（3 个类里各一个私有 `LinkedTimeout`，加 4 处内联），MySql 侧早已收成 `MySqlSession.LinkedTimeout` 一份。同一条规则「调用方 ct 与适配器超时取先到者」在 38 个调用点上依赖 8 份各自正确的实现。
- **容量守卫**：先取 `limit + 1` 再判 `> limit` 抛 `InvalidOperationException`，理由是「静默截断等于永久丢掉超出部分」。定时器 4 处、outbox 2 处，靠抄写保持一致，其中定时器那 4 处逐字复制了同一句拒绝文案。
- **键集分页壳**：`LoadAllChunkedAsync` 的控制流（`chunkSize <= 0` 抛、游标推进、空页终止、逐条判超限、不满一页终止）在 Mongo 与 MySql 各一份，45 行 / 71 行，只有「按游标取一页」不同。

这些壳承载的都不是方言细节而是不变式。抄写让不变式有两个存放处：改一处忘一处不会编译失败，只会让「重启恢复静默丢几条定时器」或「超时只认一边」在某一侧单独发生——而这正是适配器存在的意义所在，它必须两侧行为一致。

调查阶段量出的可抽量约 90 行重复，加上骨架自身约 50 行，净省 40–60 行（`.mozi/reports/2026-12-08-perf-and-slim.md` 阶段 5 执行记录）。这不是「省行数」的决策，是「不变式单点化」的决策。

## 决策

- 骨架落在 `src/Apex.Core/Persistence/PersistenceSkeleton.cs`，三个机制：`LinkedTimeout(ct, timeout)`、`EnsureCapacity(count, limit, message)`、`ReadByKeysetAsync<TItem, TCursor>(...)`（异步枚举壳，方言提供「按游标取一页」的委托与新游标）。
- 骨架是 **`internal`**，通过 `Apex.Core.csproj` 的 `InternalsVisibleTo` 只对 `Apex.Persistence.Mongo` 与 `Apex.Persistence.MySql` 开放。`Apex.Core` 是随版本发布的包，骨架是适配器之间的内部约定，不是给业务用的 API——不加进公开面，就不需要为它守兼容。
- 两条拒绝文案跟着各自的接口住在 Core：`TimerRecoveryLimits.OverLimit(limit)`（与 `IChunkedTimerStore` 同处 `Apex.Core/Timers/`）、`OutboxLimits.OverLimit(limit)`（与 `IOutboxStore` 同处 `Apex.Core/Persistence/Outbox.cs`）。文案是契约语义的一部分（拒绝启动而不是截断），只能有一份。
- 方言层保留：查询文本 / 文档与行结构、行→领域对象的映射、游标的构造、每页的连接开合。骨架不碰驱动类型，也不碰序列化。
- **不抽**的三样，理由写在代码注释与报告里：序列化（Mongo 落 BSON、MySql 落 JSON，是格式不是壳，合并只会把两种格式变成一种格式加一层 if）；重试与指标（`ResilienceKernel` 已是唯一实现，适配器里零重复）；逐点参数校验（`limit <= 0` 一处一行，抽成带 paramName + message 的调用反而更长）。

## 曾考虑的替代方案

- **骨架做成 `public` 放 Core**：最省事，业务侧也能复用。代价是 Apex.Core 的公开面多出三个与适配器耦合的类型，从此要为它们守兼容——而它们唯一的使用者是两个适配器工程，这等于把内部约定写进对外契约。
- **两个适配器各自保留一份**（现状）：重复实现已经证明会漂移（MySql 集中了超时壳，Mongo 没有；分页壳的两份终止条件已经不完全一样）。保留它等于接受「不变式有两个存放处」。
- **新建一个 `Apex.Persistence.Shared` 工程**：分层干净，但要新增一个包、一条打包链、一条版本边界，而它只有两个消费者、约 50 行。包数等于工程数是打包脚本的判据，为一个骨架工程改它不划算。

## 后果

- `Apex.Core.csproj` 里出现两个 `InternalsVisibleTo`：Core 从此知道这两个适配器程序集的名字。新增适配器要用骨架，必须显式加一条 IVT——这是有意的摩擦，比「谁都能用」的公开面便宜。
- 公开契约零改动：骨架与两条文案助手全部 `internal`，`Apex.Core` 的公开面与改动前逐字相同（`git diff -U0 -- src/ | grep -E "^[-+].*public (interface|record|class|sealed)"` 输出为空）。
- 分页不变式（不重读、不漏读、超限拒绝、页边界终止）只有一份实现；两份方言层只剩「取一页」。
- Mongo 的分页路径不再多打一次空页查询（骨架统一按「不满一页即终止」收尾）——对外可观察结果不变，少一次往返。
- 两侧适配器的 `LoadAllChunkedAsync` 从此是同一个壳的两个方言注入点；改分页行为必须改 `PersistenceSkeleton`，不可能只改一侧。
