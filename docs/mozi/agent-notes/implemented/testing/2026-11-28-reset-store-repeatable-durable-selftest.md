# Agent Note: 真库上的整套自测要能重复跑（`--reset-store <库名>`）

Status: implemented

## 问题

「整套自测跑在真库上」这条链路只能验一次。自测用的 uid 是固定常量（`[4] 3 连接并发 10 次 +1`
之类），而 MySQL/Mongo 是持久的：第二遍跑就读到上一遍留下的余额，表现成
`预期 10，实际 20`——代码没动，红的却是它。内存仓储没有这个问题，所以六轮独立验收里
没有任何一轮踩到它；B 在 Mongo 上先踩到（「自测在脏 `apex` 库上不可重复」），
我在 MySQL 上又踩到一次（连跑两遍，第二遍 3 条 FAIL）。

更糟的是**跳过不显形**：`usingDurableStore` 为真时 `[9]` 的三条快照断言被跳过，
而输出里原先没有任何一行说明为什么少三条——`PASS` 少了几条，读的人只会当成噪音。

## 决策

1. **`--reset-store <库名>`**：显式开关**且必须复述库名**，运行前清空目标库；MySQL 逐张表 `DROP TABLE`，Mongo `DropDatabase`。三道闸同时成立才动手：
   (a) 复述的库名与连接串里解析出的库名**逐字相等**；
   (b) 库名里带 `probe`；
   (c) 动手前把 `server:port` 与 `database` 打出来（出事时日志里得有「它以为清的是谁」）。
   最初只做了 (b) 的「子串包含 `probe`」——审阅指出 `prod_probe`、`probe_prod`、团队共享的
   `apex_probe` 全都过闸，文档却写着「守卫写在库名上」。所以改成「复述库名」，让开关自己带上目标。
   拒绝一律 `[args] …` + 退出码 2。
   清库排在 `SchemaMigrations` **之前**：清掉账本表之后迁移必须重新登记一遍。代价写进代码注释与
   `[reset]` 输出——这一次运行里「库比代码新」的检查必然失效（账本被删，看起来永远比代码旧）。
2. **跳过要可见**：durable store 模式下把 `[9]` 的三条打成一行 `[skip] …（由仓储实测覆盖）`。
   这三条本来就有真库版本的等价物（`verify_mysql.sh` / `verify_mongo.sh` 直接读 version 与落库内容）。
3. **`verify.sh` 增加 `6b/8 自测（MySQL 仓储）`**：设了 `APEX_MYSQL_URL` 就跑整套自测（从连接串里
   抠出库名传给 `--reset-store`），并把 `PASS + [skip]` 与 tcp 的条数对比——真库模式会跳 3 条内存快照
   断言，只印一个 PASS 数字的话「少了 3 条」会被当成噪音。没设就明确打一行 `[skip]`；
   **CI 里没设按失败算**（与第 5/6 步同口径，确要放过设 `APEX_MYSQL_ALLOW_SKIP=1`）——
   否则「整套自测从没在 MySQL 上跑过」会重新静默为绿。
   第 6 步验的是仓储契约，6b 验的是「定时器/outbox/审计/围栏一起换实现」，两件事不能互相替代。

## 曾考虑的替代方案

- **让自测自己清理它写过的键**：uid 是常量但键的种类多（状态/定时器/outbox/审计/录像/迁移账本），
  要维护一张「我用过哪些键」的清单；清单漂了就会变成新的假红来源。
- **每次跑换一个表前缀**：能隔离，但探针库里会堆前缀各异的垃圾表，而且 `MysqlProbe` 的表名断言
  （`表名按状态类型名推导`）就失去意义了。
- **只写进 README 说「自测需要空库」**：这就是当前状态——它已经失败了两次，说明靠人记住不行。
- **把守卫收紧成 `^apex_probe(_|$)` 正则**：能挡住 `prod_probe`，但挡不住「团队共享的那台就叫
  `apex_probe`」。让开关必须复述库名，才把「我以为我在清探针库」这件事变成一个必须显式表达的动作。

## 后果

- 真库自测可重复：库被清空后整套自测能连跑，第二条命令不会再读到上一遍的余额。
- `verify.sh` 一条命令覆盖：契约 → 边界 → 构建 → 三传输自测 → Mongo 仓储 + 备份演练 →
  MySQL 仓储 → **MySQL 上的整套自测** → 战斗确定性 → 黄金向量。
- 新增的 `--reset-store` 是这个仓第一条「会删数据」的开关，所以守卫写在库名上而不是写在文档里。
- `verify.sh` 第 6 步仍只探 `127.0.0.1:3306`：本机容器映射在 `13306`，所以那一步会 skip、
  6b 才是真跑。「MySQL 验过了」这句话现在只可能来自 6b，且 CI 里没配 `APEX_MYSQL_URL` 会红。
- 代价：清库会删掉版本账本表，这一次运行里「库比代码新」的检查必然失效（已写在 `[reset]` 输出里）。

## 验证

截至 2026-11-28，本机（MySQL 8 容器映射 `127.0.0.1:13306`）：

- 连跑两遍 `--mysql <apex_probe> --reset-store apex_probe` 都是 `PASS 1204 / FAIL 0`，
  且都有 `[reset] MySQL 库 apex_probe 已清空（可见 6 张基表）`。
- 三传输自测各 `PASS 1207`；6b 打 `[mysql] PASS 1204（另有 3 条 [skip]）`。
- 删到一半时印一行 `[reset] 中止：…库处于**半清空**状态…` 并 exit 2（不再带栈）。
- 两条闸都在删除前过完的实证：先让库变脏，再用「合法 MySQL + 不合法 Mongo」的组合跑一次，
  得到一行 `[args]` 与 **0 条 `[reset]` 行**；紧接着不带 `--reset-store` 单跑，
  那三条「预期 10，实际 20」的脏库 FAIL 原样出现——库没被删。

## 回归入口

```bash
# 可重复性：连跑两遍，两遍都必须 PASS 1204 / FAIL 0，且第二遍也有 [reset]。
# 注意别用 `| grep … | tail -1` 取结论：管道会把退出码换成 tail 的 0。
for i in 1 2; do
  out=$(mktemp)
  dotnet run --project samples/Server.Host --no-build -- \
    --mysql "Server=127.0.0.1;Port=13306;User ID=root;Database=apex_probe" \
    --reset-store apex_probe >"$out" 2>&1 || { tail -40 "$out"; exit 1; }
  fail=$(grep -c '^  FAIL' "$out")
  echo "第 $i 遍：PASS=$(grep -c '^  PASS' "$out") FAIL=$fail reset=$(grep -c '^\[reset\]' "$out")"
  [ "$fail" = 0 ] || { tail -40 "$out"; exit 1; }   # 只印不断言等于没有判据
done

# 守卫：四种错法都必须 EXIT=2 + 一行 [args]（端口按你的映射改）
MYSQL="Server=127.0.0.1;Port=13306;User ID=root;Password=root;Database=apex_probe"
dotnet run --project samples/Server.Host --no-build -- --mysql "$MYSQL" --reset-store              # 缺值
dotnet run --project samples/Server.Host --no-build -- --mysql "$MYSQL" --reset-store apex         # 复述不一致
dotnet run --project samples/Server.Host --no-build -- --mysql "$MYSQL" --reset-store apex_probe --soak 5   # 一次性入口上不生效
dotnet run --project samples/Server.Host --no-build -- --reset-store apex_probe                    # 没有仓储

# 整条链（含 6b）：必须 == 全部通过 ==，且 6b 打出 [mysql] PASS 1204（另有 3 条 [skip]）
env -u NEXT_PROTO_ROOT APEX_MYSQL_URL="Server=127.0.0.1;Port=13306;User ID=root;Database=apex_probe" ./scripts/verify.sh

# 闸门在删除之前：先让库变脏，再给「合法 MySQL + 不合法 Mongo」——必须一行 [args]、零条 [reset]
dotnet run --project samples/Server.Host --no-build -- \
  --mysql "$MYSQL" --mongo "mongodb://127.0.0.1:27017/nextmvp" --reset-store apex_probe
```
