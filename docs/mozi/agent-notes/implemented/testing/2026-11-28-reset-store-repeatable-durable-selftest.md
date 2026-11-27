# 真库上的整套自测要能重复跑（`--reset-store`）

2026-11-28。状态：已实现。

## 问题

「整套自测跑在真库上」这条链路只能验一次。自测用的 uid 是固定常量（`[4] 3 连接并发 10 次 +1`
之类），而 MySQL/Mongo 是持久的：第二遍跑就读到上一遍留下的余额，表现成
`预期 10，实际 20`——代码没动，红的却是它。内存仓储没有这个问题，所以六轮独立验收里
没有任何一轮踩到它；B 在 Mongo 上先踩到（「自测在脏 `apex` 库上不可重复」），
我在 MySQL 上又踩到一次（连跑两遍，第二遍 3 条 FAIL）。

更糟的是**跳过不显形**：`usingDurableStore` 为真时 `[9]` 的三条快照断言被跳过，
自测条数从 1207 掉到 1204，而输出里原先没有任何一行说明为什么少三条。

## 决策

1. **`--reset-store`**：显式开关，运行前清空目标库；MySQL 逐表 `DROP TABLE`，Mongo `DropDatabase`。
   两道闸同时成立才动手：传了开关，且**库名里带 `probe`**。指错库直接 `[args] … 只对库名里带
   「probe」的库生效` + 退出码 2。清库排在 `SchemaMigrations` **之前**——迁移会写版本账本，
   清库把它一起删掉，顺序反了就会留下「账本说 v2、表还是空的」。
2. **跳过要可见**：durable store 模式下把 `[9]` 的三条打成一行 `[skip] …（由仓储实测覆盖）`。
   这三条本来就有真库版本的等价物（`verify_mysql.sh` / `verify_mongo.sh` 直接读 version 与落库内容）。
3. **`verify.sh` 增加 `6b/8 自测（MySQL 仓储）`**：设了 `APEX_MYSQL_URL` 就跑整套自测（带
   `--reset-store`），没设就明确打一行 `[skip] 未设 APEX_MYSQL_URL：整套自测仍跑在内存仓储上`。
   第 6 步验的是仓储契约，6b 验的是「定时器/outbox/审计/围栏一起换实现」，两件事不能互相替代。

## 放弃的做法

- **让自测自己清理它写过的键**：uid 是常量但键的种类多（状态/定时器/outbox/审计/录像/迁移账本），
  要维护一张「我用过哪些键」的清单；清单漂了就会变成新的假红来源。
- **每次跑换一个表前缀**：能隔离，但探针库里会堆前缀各异的垃圾表，而且 `MysqlProbe` 的表名断言
  （`表名按状态类型名推导`）就失去意义了。
- **只写进 README 说「自测需要空库」**：这就是当前状态——它已经失败了两次，说明靠人记住不行。

## 后果

- 真库自测可重复：MySQL 连跑两遍都 `PASS 1204 / FAIL 0`（`[reset] MySQL 库 apex_probe 已清空（6 张表）`）。
- `env -u NEXT_PROTO_ROOT APEX_MYSQL_URL=… ./scripts/verify.sh` 一条命令覆盖：
  契约 → 边界 → 构建 → 三传输自测 → Mongo 仓储 + 备份演练 → MySQL 仓储 → **MySQL 上的整套自测** →
  战斗确定性 → 黄金向量，`== 全部通过 ==`。
- 新增的 `--reset-store` 是这个仓第一条「会删数据」的开关，所以守卫写在库名上而不是写在文档里。

## 回归入口

```bash
# 可重复性：连跑两遍，两遍都必须 PASS 1204 / FAIL 0
for i in 1 2; do
  dotnet run --project samples/Server.Host --no-build -- \
    --mysql "Server=127.0.0.1;Port=3306;User ID=root;Database=apex_probe" --reset-store | tail -1
done

# 守卫：指错库必须拒绝（退出码 2，一句话）
dotnet run --project samples/Server.Host --no-build -- \
  --mysql "Server=127.0.0.1;Port=3306;User ID=root;Database=apex" --reset-store; echo $?
```
