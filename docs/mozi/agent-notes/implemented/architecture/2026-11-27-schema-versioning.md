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

## 明确不做

在线变更（大表加列、双写、分批回填）与回滚。这些是具体某次发布的内容，
框架只负责"记录 + 顺序 + 拒绝不兼容的组合"，替业务猜迁移策略只会多一种错法。

## 验证

- `[108]` 十九条：顺序、逐条记账、已最新不执行、库更新时拒绝且不取锁、
  check 模式列出待执行步骤、拿不到锁超时、等锁期间别人迁完不重写版本、中途失败停在真实进度、重跑接着走、列表校验。
- 真库（`./scripts/verify_mongo.sh`、`./scripts/verify_mysql.sh`）：首跑 0→1、重跑零步、读回 1、锁已释放。
- 宿主实测：`--mysql` 打 `[schema] v0 → v1，执行 1 步` 后 TimerService 恢复不再报 `Table 'apex_timers' doesn't exist`；
  `APEX_SCHEMA=check` 对空库抛 `SchemaOutOfDateException` 并列出待执行步骤。
