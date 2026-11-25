# MySQL 适配器：与 Mongo 同构，但两处语义靠连接串与列类型才成立

- 日期：2026-11-25
- 状态：implemented

## 决定

新增 `src/Apex.Persistence.MySql/`（驱动 `MySqlConnector` 2.6.2），与 `src/Apex.Persistence.Mongo/`
**同构地**实现同一组契约：`IStateRepository<TState>`、`IPartitionedStateBatchWriter<TState>`、
`IOutboxStore`、`ITimerStore`、`IAuditSink`、`NextBattle.IBattleRecordingSink`。
两个适配器互不引用、不共享代码，只共享 `Apex.Core` 里的接口——「换库不动业务」的全部含义就在这里。

宿主编译期开关：`--mysql "<connstring>"`（对应 `--mongo`），探针 `--mysql-probe`（对应 `--mongo-probe`）。

## 为什么不是「照抄 Mongo，改个 API 调用」

有四件事在 MySQL 上是**新的正确性前提**，抄不过来，写错了也编译通过、单线程测试也通过：

1. **`UseAffectedRows=true` 是乐观锁的前提。** MySqlConnector 默认是 MySQL 的 CLIENT_FOUND_ROWS
   语义：一条什么都没改的 `UPDATE` 也报「1 行受影响」。而「版本对不上就一个字段都不改」正是冲突时
   发生的事——found-rows 下它会报 1，冲突被当成成功，**静默丢写**。改成 changed-rows 之后：
   插入 1、真更新 2、无改动 0，冲突检测才有落点。
2. **`ON DUPLICATE KEY UPDATE` 的赋值顺序不能调换。** MySQL 从左到右求值，**后面引用的列已经是新值**。
   所以分区 upsert 里 `body` / `updated_at` 必须在 `v` 之前赋值；反过来写会让 `v` 的判断看到刚被推进的
   版本，条件恒假 → 版本推进了而 `updated_at` 永远停在第一次写入。
3. **排序规则必须是 `utf8mb4_bin`。** 默认的 `utf8mb4_0900_ai_ci` 大小写不敏感，`player:ABC` 与
   `player:abc` 会撞主键——两条身份静默合并成一条，没有任何报错。`verify_mysql.sh` 用两个只差大小写的
   键钉住这条。
4. **状态快照存 `MEDIUMBLOB` 的 UTF-8 JSON，不存 `JSON` 列。** `JSON` 列会被服务端规范化
   （重排键、去空白、合并重复键），写进去的字节与读出来的不同，破坏「同一份状态两次序列化摘要一致」
   这条自测前提；`BLOB` 与内存仓储存 `byte[]` 的语义一致，16MB 上限也与 Mongo 单文档上限对齐。

## 放弃了什么

| 备选 | 为什么不用 |
| --- | --- |
| Oracle `MySql.Data` / Connector/NET | 依赖树更重（Oracle 自家组件），且许可与纯托管性都不如 MySqlConnector |
| 状态存 `JSON` 列、按路径查询 | 规范化破坏字节级一致性；本框架的状态读写都是整份快照，从不需要服务端按路径查询 |
| 分区写入合成一条多行 upsert | `ON DUPLICATE KEY UPDATE` 只报整条语句的影响行数，多行合一句分不出哪一行冲突；要分辨得加探针列。24 分区量级不值得，逐行语句更直白 |
| 分区写入包一个事务 | 会把「一个分区冲突」放大成「整批回滚」，而 Mongo 侧语义是允许部分成功；且事务不减少往返，只增加锁持有时间 |
| 录像表用「库自己帮你删」的机制 | MySQL 没有 TTL 索引。改为显式 `PruneAsync(cutoff, batch)`，并在宿主日志里明说**必须有人定期调**——配了就以为会自动清是这类功能最典型的失败方式 |
| 按 kind 拆多张分区表（照 Mongo 分集合） | InnoDB 按主键聚簇，跨 kind 的批量写会退化成多条语句；`kind` 存一列即可 |

## 判据

- `./scripts/verify_mysql.sh`：真 mysqld 上的仓储契约（插入/条件更新两条分支、20 并发恰好一个成功、
  大小写敏感、outbox 重试幂等、定时器同名重排覆盖），判定输出 `== 仓储实测通过 ==` 且 exit 0。
  只用 `apex_probe_` 表前缀，可反复执行。
- `./scripts/verify.sh` 第 6 步（CI 里跳过按失败算，与 Mongo 同口径）。
- `tools/check_arch.py`：包白名单加 `src/Apex.Persistence.MySql/Apex.Persistence.MySql.csproj`；
  时间源规则的豁免前缀加 `src/Apex.Persistence.MySql/`（适配器要写 `updated_at` / `due_at`，
  那是对外可见的数据而非框架判定）。

## 批量写被中断时的契约（本适配器收紧的那一条）

`IPartitionedStateBatchWriter` 允许部分成功，但没说「写到一半连不上库」算什么。
Mongo 侧 unordered bulk 在传输中断时整批抛，已经写进去的那几条随之丢失；调用方看到
「整批失败」会重放，而已落库的那笔重放就是二次扣款。MySQL 侧因此**先记进度再抛**：

- 已完成的 outcome **原样返回**（成功的那几条就是成功）；
- 当前失败的那条与没跑到的显式标 `Failure`——**绝不留 `default(StateWriteOutcome)`**，
  它的 `Error` 是 `null`，也就是「成功、版本 0」，留着等于谎报成功；
- 只有两类中断走这条通道：驱动的 `MySqlException`（连接被踢、socket 关掉）与本适配器
  自己的操作超时（`LinkedTimeout` 到点抛 `OperationCanceledException`）。**调用方的取消
  原样冒出**，它不是「这批写不下去」，降级成 `Failure` 会让调用方以为这是可重试的竞争。
- 为让「我方超时」与「调用方取消」分得清，连接串的命令超时比 `OperationTimeout` 多 1 秒，
  保证 `LinkedTimeout` 的 CTS 稳定先到；否则两条计时同时到点，抛哪个类型的异常是随机的。

判据是 `MySqlProbe.BatchUnderRowLockAsync`：行锁挡住第二条、第一条必须真的落库。
**故障注入用行锁不用表锁**——表锁会让第一条就写不进去、进度恒为 0，断言在坏实现下也绿。

## 已知边界

- ~~**AOT 与 MySQL 同样互斥**~~ **这条已被实测推翻（2026-11-25 晚）**。原文写的是「MySQL 侧的连接串解析与
  结果映射同样是反射式的」——把 Mongo 的结论按类比套了过来，没有量过。实测结论：`MySqlConnector` 2.6.2
  只带 `IsTrimmable` / `RequiresUnreferencedCode`，**没有 `RequiresDynamicCode`**；AOT 发布件带
  `--mysql <连接串>` 跑完整自测 723 条全绿，带 `--mysql-probe` 跑 92 条全绿。

  AOT 下真正会炸的是**我们自己的快照 JSON**：第一次实验（临时放行守卫）时 `--mysql-probe` 在 2 条断言后
  抛 `InvalidOperationException: Reflection-based serialization has been disabled`——那两条断言是
  「表名按状态类型名推导」与「未写入的键读回 null」，也就是说连接、建表 DDL、参数化查询全部正常。
  补救办法是交一次序列化元数据（`MySqlStateRepository<T>.DefaultTypeInfo` /
  `MySqlPartitionedStateRepository<T>.DefaultJsonOptions`），交了就没有反射依赖。

  所以 `MySqlAotGuard` 的判定条件从「AOT」改成「AOT **且**没交元数据」，只保留两个调用点
  （单份仓储、分区仓储），`MySqlOutboxStore` / `MySqlTimerStore` / `MySqlAuditSink` /
  `MySqlBattleRecordingSink` 上那四处 `Ensure()` 全部删掉——它们根本不序列化 JSON
  （payload 是 `byte[]`、审计是列、定时器是字符串、录像 setup/cmds 是 `byte[]`），守卫对它们没有保护作用。

  与 MongoDB 的差异因此是结构性的，不是程度差异：Mongo 的反射在**驱动内部**（`BsonClassMap.AutoMap()`
  映射到 0 个成员，没有元数据可交），失效形态是**静默丢数据**；MySQL 的反射只在**我们的 JSON**，
  有元数据可交，失效形态是构造期 **`PlatformNotSupportedException` 并指名缺哪个类型**。
- 录像保留期需要外部定时任务；宿主只打印提示，不代跑。
