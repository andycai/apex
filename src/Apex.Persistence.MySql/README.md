# Apex.Persistence.MySql

MySQL 适配器：状态、分区、outbox、定时器、审计、战斗录像。与 `Apex.Persistence.Mongo` **共享契约、不共享代码**——
两边逐字段对应，换库时改的是装配行，不是业务行。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`、`NextBattle.Core`、`MySqlConnector 2.6.2`
- 规模：9 个 `.cs` / 约 1570 行

## 目录

| 文件 | 职责 |
| --- | --- |
| `MySqlSchema.cs` | **表结构的唯一创建点**：DDL 全在这里，适配器方法里不出现 `CREATE TABLE` |
| `MySqlStateRepository.cs` | `IStateRepository<TState>` |
| `MySqlPartitionedStateRepository.cs` | 按分区落库：一行 = 一个分区，主键 `{状态键}#{分区名}` |
| `MySqlOutboxStore.cs` / `MySqlTimerStore.cs` / `MySqlAuditSink.cs` / `MySqlBattleRecordingSink.cs` | 其余四类存储 |
| `MySqlOptions.cs` | 连接串、表名前缀、超时、池上限 |
| `MySqlAotGuard.cs` | AOT 启动自检：拦的不是驱动，是我们自己的 JSON 序列化 |

## 对外契约

- `MySqlOptions`：`ConnectionString`（库必须在里面，适配器不会自己 `USE`）、`TablePrefix = "apex"`、
  `OperationTimeout = 5s`（同时用作 `ConnectionTimeout` 与 `DefaultCommandTimeout`）、`MaxPoolSize = 100`。
- 表名：`{prefix}_state_{type}`（按状态类一张）、`{prefix}_partition`、`{prefix}_outbox`、`{prefix}_timers`、
  `{prefix}_audit`、`{prefix}_recordings`。
- `MySqlSchema.CreateSchemaAsync(...)` 是唯一的建表入口。MySQL 不会自动建表，表不存在时第一笔写就报
  `Table 'xxx' doesn't exist`。

## 不变量 / 约束

- **表名不能参数化，只能白名单**：`TablePrefix` 只允许 `[A-Za-z0-9_]`（`MySqlSchema.Identifier`），
  表名只由前缀 + `StateKey.Kind` + 状态类型名组成。
- **版本号是状态级而不是分区级**，写入条件是 `v <= @expected`：干净分区不推版本，所以「在版本 7 写过的分区」
  可以在版本 12 再写一次，而拿旧版本 7 去覆盖别人写的 12 会一行不改。
- **一次写入 = 一条语句/分区，没有跨行事务**。不用一个事务包整批：MySQL 的 `ON DUPLICATE KEY UPDATE`
  只能报整条语句的影响行数，多行合一句就分不出哪一行撞了冲突；逐行更直白，代价是每分区一次往返。
  更少往返的正确方向是「先查冲突再合并成多行 upsert + 探针列」，在 24 分区量级上不值得。
- **AOT 下可用，但有自己的雷**：实测 MySqlConnector 2.6.2 在 AOT 下建连、DDL、参数化读写、结果集映射全部正常
  （AOT 发布件带 `--mysql` 跑完整自测 723 条全绿）；真正会炸的是**状态快照的 JSON 序列化**——
  没有 `JsonTypeInfo` 时走反射重载，AOT 启动就把它关了，于是每次落库抛
  `InvalidOperationException: Reflection-based serialization has been disabled`，表现为
  「所有经济操作提交失败、Actor 逐个停机」。所以状态类型必须有源生成的 `JsonSerializerContext`。
- 与 Mongo 实现逐字段对应，方便互换；改一边的语义必须同步改另一边并更新 `SelfTestPartitionContract`。

## 验证

```bash
./scripts/verify_mysql.sh "Server=127.0.0.1;Port=3307;User ID=root;Database=apex_probe"
dotnet run --project samples/Server.Host -- --mysql "Server=127.0.0.1;Port=3307;User ID=root;Database=apex_probe"
dotnet run --project samples/Server.Host              # SelfTestPartitionContract 对两个实现跑同一组断言
```

`scripts/verify.sh` 第 6 步跑这套；CI 下不许 skip，除非显式 `APEX_MYSQL_ALLOW_SKIP=1`。
`scripts/verify_mysql.sh` 只使用 `apex_probe_` 表前缀，前后清理。
