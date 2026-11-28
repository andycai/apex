# 表结构版本：拒绝「新库跑旧代码」，而不是继续靠 IF NOT EXISTS

- Status: implemented
- Class: architecture
- Date: 2026-11-27

## 问题

建表与建索引原来散在装配期：`MySqlStateRepository.CreateSchemaAsync()`、
`MongoTimerStore.EnsureIndexesAsync()`、`MongoBattleRecordingSink.EnsureIndexes()` …
每个适配器在"自己的创建点"顺手建一次，幂等靠 `IF NOT EXISTS`。

只有一个版本时这是对的。一旦要加列/改类型/回填，它有三个无法修复的缺口：

1. **没有任何地方记得库是哪一版。** 滚动发布窗口里新旧节点同时连同一个库，
   旧代码不知道新列存在，它会写行——新列取默认值，而读的一方会把这个默认值当真数据算下去。
   这个失败没有任何报错，只有账目慢慢对不上。
2. **建索引事实上从没执行过。** `MongoStateRepository.Create()` 只造对象，
   `EnsureIndexesAsync` 在宿主里一次都没被调用——写放大的查询一直在全表扫。
   幂等 + 没人负责 = 静默缺失。
3. **DDL 分散在六个适配器里**，"这次发布到底改了哪些结构"只能靠人肉 grep。

## 决策

`SchemaMigrations`（`src/Apex.Core/Persistence/SchemaMigrations.cs`）做四件事：
比较版本、加锁、按序执行、逐条记账。两条硬规则：

- **库比代码新 → 拒绝启动**（`SchemaTooNewException`）。这是这套机制唯一不可协商的部分：
  静默写坏新列比启动失败贵得多。要撤销一个变更，办法是加一步把它改回去，而不是删步骤。
- **库比代码旧 → 默认迁移，`APEX_SCHEMA=check` 只校验**。默认值必须等于"单机跑得起来"，
  生产要相反的默认就把它反过来。

配套：

- MySQL 用 `GET_LOCK`（连接级锁，进程被 kill -9 会随连接释放），Mongo 用带过期时间的锁文档。
  不用"读一行再写一行"的自旋：那会在被强杀之后留下永久锁。
- 版本写入是单调的：MySQL `ON DUPLICATE KEY UPDATE ... IF(version < @v, ...)`，
  Mongo `$max`。等锁期间另一个节点迁移完时，本节点重读后直接返回，不会把版本写回旧值。
- 每步都要求幂等。DDL 与版本写入进不了同一个事务（MySQL 的 DDL 隐式提交），
  "执行成功但版本没记上"必然存在。
- 各仓储的建表动作不再自己调用，改为登记成 v1 基线的一个步骤（`samples/Server.Host/SchemaSetup.cs`），
  由执行器统一按版本跑。

## 曾考虑的替代方案

- **只加一张版本表，不接管建表。** 那会留下两套建表路径：迁移里的和适配器里的，
  两边一旦不一致，症状和今天完全一样（缺的表只在第一次写时报错）。
- **让 `SaveAsync` 顺带发现结构不对就自愈。** 写路径自愈等于让读流量决定 DDL，
  在高峰期限流下的行为无法预测，而且同样的表结构会被并发 `ALTER`。
- **引入成熟迁移框架（Flyway/Liquibase 等）。** 它们的模型是"外部进程 + SQL 文件"，
  与"两个库 + 两种方言 + 进程内启动校验"对不上；真正需要的只是版本比较与锁，不值得为此引依赖。

### 回滚：步骤自带退路，退不退由命令说

每步可以多带一个 `Rollback` 动作（`SchemaStep(version, name, apply, rollback)`）。
`SchemaMigrations.RunAsync(store, SchemaAction.Rollback, to: N)` 倒序执行、每步把账本改小。
三条硬规则：

- **动手前先扫全表。** 有任何一步没声明回滚动作，就一次性点名全部缺声明的步骤并拒绝，
  连锁都不取、一行都不改。「退到一半发现退不动」比「一开始就说退不动」贵得多。
- **退到 0 被拒绝。** 删掉所有表是 `--reset-store` 的事；两个破坏性动作共用一个开关，
  迟早有人在生产上按错。
- **库比代码新时同样拒绝。** 代码不认识比自己新的版本，没法保证退干净。

### 收尾核对与多库预检（回滚切片之后补的）

- **跑完必须核对账本落在预期版本**（`SchemaLedgerException`）。迁移锁只挡得住「同时进来的人」，
  挡不住「写账本没生效」；不核对的话「回滚成功」是句假话，而下一次迁移从错的起点开始。
  单独成一类异常而不是归进失败：真实结构可能已经改了，重跑与当成成功都错。
- **多库先各做一遍只读预检**（`PrecheckAsync`，不取锁、不改版本），全部通过才动手。
  否则会出现「MySQL 已经退到 v1，Mongo 因为缺回滚动作拒绝了」，而两个库之间没有事务能救它。
- **锁超时用 `SchemaLockTimeoutException`**（`TimeoutException` 子类）。笼统的 `TimeoutException`
  把「并发保护生效」和「库连不上」混成一个，而两者的处置完全相反。
- **回滚失败的文案要说「别直接重跑」**：升级失败可以重跑（每一步幂等），回滚失败不行——
  真实结构可能已经退了一半。`SchemaStepFailedException` 因此带上 `Action`。

**明确留下的窗口**：DDL 自动提交，账本回退是下一条语句，两条之间崩溃会留下「结构已退、账本没退」。
此时启动看到「已是最新」，不再做结构自检，症状是零星 `Unknown column` 而不是「表结构退化」。
堵它需要给每步加 `Verify`（拿真实表结构反查），属于另一次改动；在那之前崩溃后按备份恢复处理。

`ISchemaVersionStore` 因此多了一个 `RewindAsync`，并且**不复用** `RecordAsync`：
后者的单调性（MySQL `IF(version < @v, …)`、Mongo `$max`）正是「并发节点把版本写回旧值」的保护，
而回滚要做的恰是写小。两者合并会让保护失效。

### 账本落在哪：默认独立表，可选状态表里的一行

默认 `{prefix}_schema`。另给一个 `MySqlStateVersionStore`：账本记在状态表 `id = "__schema"`
的那一行上（`--mysql-state-version` 打开）。存在的唯一理由是有的部署只批了既有表的 DDL 权限，
建不出新表；没有它，那类环境的正确答案是「永远手工迁移」，而版本号迟早和代码不一致，
且没有人能证明一致。代价写在类注释里：状态表被 DROP 重建时，状态与版本一起丢。

## 明确不做

在线变更（大表加列、双写、分批回填）与**数据**回滚。前者是具体某次发布的内容，
后者不在表结构这一层：`Rollback` 只把结构退回去，删掉的列/表里的数据不会回来，
要数据得恢复快照（见 README 的[备份与恢复]）。框架只负责"记录 + 顺序 + 拒绝不兼容的组合"。

## 验证

- `[108]` 三十二条（含回滚 13 条）：顺序、逐条记账、已最新不执行、库更新时拒绝且不取锁、
  check 模式列出待执行步骤、拿不到锁超时、等锁期间别人迁完不重写版本、中途失败停在真实进度、重跑接着走、列表校验。
- 回滚的 13 条断言：倒序执行、每退一步改小版本、停在目标版本、也走迁移锁、
  缺声明时点名并一行不动、目标为 0/高于当前/不给目标各自的错法、回滚到当前版本是空操作、库比代码新时拒绝。
- 真库（`./scripts/verify_mongo.sh`、`./scripts/verify_mysql.sh`）：首跑 0→1、重跑零步、读回 1、锁已释放；
  账本落在状态表上时能迁到 v2、读回 2、不建独立账本表、记版本不碰业务行、回滚把账本改小。
- 真库 + CLI 实测（`apex_rb`）：`--mysql-state-version` 首启 `v0 → v2，执行 2 步` 且只有
  `__schema` 一行、没有 `apex_schema` 表；`--schema-rollback-to 1 --schema-rollback-confirm apex_rb`
  → `v2 → v1，回滚 1 步`、`fence` 列消失、账本行变 1；再启动 → `v1 → v2，执行 1 步`、`fence` 列回来。
  三种错法（目标 0 / 复述库名不符 / 缺复述）都是 `[args]` 一行 + exit 2。
- 宿主实测：`--mysql` 打 `[schema] v0 → v1，执行 1 步` 后 TimerService 恢复不再报 `Table 'apex_timers' doesn't exist`；
  `APEX_SCHEMA=check` 对空库抛 `SchemaOutOfDateException` 并列出待执行步骤。
