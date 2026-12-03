# S1-G1：幂等窗口外重复 = 拒绝（D1=①）——盘点、缺口、过线证据

分支 `feat/apex-g1`，基点 `1f24b35`（feat/apex-s0）。本文件只记三件事：**基线已经有什么**、
**这次补了什么缺口**、**每条结论的原文证据**。

一条底线先说清楚：**D1 的语义在基线里就已经落地了**（S0-6，commit `572e2b8`）。本次没有把
「拒绝窗口外重发」再写一遍，补的是三样它缺的东西：

1. **跨节点那条路（Redis）根本没有 D1**——TTL 一到键就消失，同一令牌变回「第一次见」，被再执行一次。
   这是真正的语义缺口，本次补上（墓碑期）。
2. **过线证据**：连接级（`Key.OfRequest`）的拒绝分支一条用例都没走到真 TCP；满表放弃登记只有 stderr，
   没有用例断言过日志形态。本次补用例。
3. **读书数**：`Expired` 计数在 `RequestDeduplicator` 里有，但没进 `MetricsReport`/Prometheus/探针；
   本次补三个只读出口。

第 4 节是本任务主体：真副本集上切主 / 写关注不足 / 网络分区，各一段原文，断言「回错误不回成功」
与「重启后库里自洽」。第 3 节是「失败先红」的三段原文（红 → 还原 → 绿）。

---

## 1. 盘点：基线里到底有什么

逐条给 `file:line` 与用例名。「存在」= 语义与拒绝路径都在；「一半」= 有语义但缺出口/缺证据/只覆盖一条路；
「不存在」= 完全没有。

| # | 项 | 结论 | 位置 / 用例 |
| --- | --- | --- | --- |
| 1 | `RequestDeduplicator` 的 `DedupeOutcome.Expired`、`TryBegin` 过期分支、`Expired` 计数 | **存在** | `src/Apex.Core/Sessions/RequestDeduplicator.cs:223-227`（注释 + `Interlocked.Increment(ref shard.Expired)` + `expired = true`）；`DedupeOutcome` 定义在同文件；`Expired` 只读属性在其后。语义、注释、计数三样在同一处。 |
| 2a | `ServerHost` 玩家级（幂等令牌）拒绝 | **存在** | `src/Apex.Core/Server/ServerHost.cs:1952-1968`：`if (slot.ExpiredOutcome)` → `Notify(...已出窗口，拒绝重发（请用新幂等键重试）)` + `ReplyErrorAsync(ErrorCodes.Unavailable, "这次操作已经出了幂等窗口，不能再重发；请用新的幂等键重试")`。 |
| 2b | `ServerHost` 连接级（`OfRequest`）拒绝 | **存在，但无过线证据** | `src/Apex.Core/Server/ServerHost.cs:1980-1995`：`outcome == DedupeOutcome.Expired` → `Notify(连接 … 已出幂等窗口，拒绝重发)` + `ReplyErrorAsync(ErrorCodes.Unavailable, …请重新发起一次请求)`。基线用例里**没有任何一条**走这条分支到真 TCP（`SelfTestDedupeShards.cs` 只有表内断言，见第 5 行）。 |
| 3 | 跨节点 `LocalPlayerDedupeStore` / `CrossNodeStores` 的 `Expired` 语义 | **一半**（接口对，实现缺） | 接口与单机映射都对：`src/Apex.Core/Sessions/LocalPlayerDedupeStore.cs:28`（`DedupeOutcome.Expired => DedupeSlot.Expired`）、`src/Apex.Core/Sessions/CrossNodeStores.cs:18,23,32`（`DedupeSlot.ExpiredOutcome`、`static readonly Expired`）。但**当时唯一的跨节点实现** `src/Apex.Persistence.Redis/RedisCrossNodeStores.cs` 只有 `HSETNX + PEXPIRE`：TTL 一到键消失 → 同令牌重新 `First` → **再执行一次**。`DedupeSlot.Expired` 在 Redis 路径上从来没被构造过。这正是「最容易只做一半」的地方，也确实只做了一半。 |
| 4 | 满表静默放弃登记（`Dropped`/`ShardDropped`/`FullShardCount`/每分片一行 stderr） | **存在，缺读数与用例** | `src/Apex.Core/Sessions/RequestDeduplicator.cs:172`（`Dropped` 汇总）、`:184` 起（`FullShardCount`、`ShardDropped(int)`）、`:260`（stderr 原文：`[dedupe] 分片 {i}/{n} 已满（在飞 {live} 条 ≥ {cap}），新请求放弃登记：…重发会再执行一次`）。`Dropped` 已进 `MetricsReport`/Prometheus/探针（基线就有），**但没有用例断言过日志「每分片只一行」与原文形态**，`Expired` 则根本没进读数。 |
| 5 | 既有用例 `ExpiredIdemTokenIsRejectedAsync`（任务书说约 `:758`） | **存在，验的是真 TCP 错误帧** | 定义在 `tests/Apex.SelfTest/SelfTestDedupeShards.cs:117`（任务书说的 `:758`/`:739` 是 `SelfTestSuite.cs` 里的**调用点** `:740`）。它开真 `TcpServerTransport` + `FrameClient`、`ManualClock` 推 31s、令牌 8801，断言 `rejected.IsError` 且 `ErrorPayload...Code == ErrorCodes.Unavailable`，最后 coins 仍为 1——**过线到客户端收到的错误帧**，不是只验去重表返回值。但它只覆盖**玩家令牌**这条；连接级、跨节点、满表日志都没覆盖。 |

**盘点结论**：D1 的表内语义、玩家级拒绝、单机映射、满表计数与 stderr 都已存在；缺的是
（a）跨节点实现里的 `Expired`（Redis 墓碑），（b）连接级与满表日志的过线用例，
（c）`Expired` 的可查询读数，（d）副本集故障下的实测证据。第 2 节的改动只针对这四个缺口。

---

## 2. 改法（只补缺口）

### 2.1 跨节点：Redis 去重表加墓碑期（`src/Apex.Persistence.Redis/RedisCrossNodeStores.cs:65-140`）

原来：`HSETNX lease` + `PEXPIRE ttl`，完成后写 `state=done/frame` 并**再** `PEXPIRE ttl`。
键一消失，同令牌就是「第一次见」。

现在：条目分两段生命。

- **活期**（`DedupeTtl`，默认 2min）：可重放已完成帧；执行中回 `InFlight`。
- **墓碑期**（新选项 `DedupeExpiryRetention`，默认 10min）：`expires` 字段（`redis.call('TIME')` 取服务端时钟，
  不受节点钟差影响）已经过去 → `HDEL frame` 并返回 `{3}` → `DedupeSlot.Expired`
  （`RedisCrossNodeStores.cs:79,128`）。既不重放旧帧（结果可能已被后续请求改变），也不重新执行（那是双扣）。
- **只有墓碑也过期**（键被 TTL 丢掉）才允许重新登记。

`RedisOptions.DedupeExpiryRetention`（`src/Apex.Persistence.Redis/RedisOptions.cs:37-57`）在 `Validate()`
里拒绝 ≤0：0 等于「窗口一过就允许重新执行」，正是 D1 明确拒绝的。

### 2.2 读数：`Expired` 三个只读出口

- `src/Apex.Diagnostics/MetricsCollector.cs:107`：监听 `ApexTelemetry.DedupeExpired` 聚合成
  `_dedupeExpired`；`:239` 进 `MetricsReport`（带默认值，不破坏既有构造点）。
- `src/Apex.Diagnostics/PrometheusText.cs:93-95`：`apex_dedupe_expired_total`。
- `src/Apex.Hosting/ProbeEndpoints.cs:385,500`：JSON `"dedupeExpired"` 与健康行 ` dedupeExpired=…`。

满表那条路的读数基线已有（`Dropped`/`ShardDropped`/`FullShardCount` + 每分片一行 stderr），本次只补用例。

**真实日志原文**（`SelfTestDedupeShardsAsync` 捕获 stderr 得到，分片号随哈希而定）：

```
[dedupe] 分片 13/16 已满（在飞 64 条 ≥ 64），新请求放弃登记：这些请求没有重放保护，重发会再执行一次
```

用例同时断言：**每个分片只打一行**（连续丢弃 2 条只有 1 行）、`ShardDropped == 2`、`FullShardCount == 1`。

### 2.3 用例（新增，不改老用例断言）

| 用例 | 位置 | 验什么 |
| --- | --- | --- |
| `ExpiredRequestIdIsRejectedAsync` | `tests/Apex.SelfTest/SelfTestDedupeShards.cs:174` | **连接级**：真 TCP + `ManualClock` 推 31s，同 `RequestId` 重发 → `ErrorCodes.Unavailable` 错误帧；换新 `RequestId` 成功；最终 coins == 2。 |
| 满表日志块 | 同上，`SelfTestDedupeShards.cs:150-198` | stderr 恰好 1 行、原文含分片号与在飞条数、`ShardDropped==2`、`FullShardCount==1`。 |
| `SharedDedupeExpiredRejectsAsync` | `tests/Apex.SelfTest/SelfTestRedisStores.cs` | 跨节点：两个宿主共享去重表，第二个宿主拿同令牌 → 错误帧 503、`handlerB.Calls == 0`、`Notice` 含「已出窗口」。 |
| Redis 实测 5 条 | `tests/Apex.SelfTest/RedisProbe.cs:36-140` | 墓碑仍在、窗口外是 `Expired`、反复重发一直拒、换新键照常执行、墓碑也过期后才可重新登记。 |

错误码沿用基线已有的 `ErrorCodes.Unavailable`（503），**没有新增错误码，没有改公开 API 签名**。

---

## 3. 失败先红（红 → 还原 → 绿，三段原文）

### 3.1 红：把 `RequestDeduplicator.TryBegin` 的过期分支改回「照旧执行」

改动只有那一个分支（`src/Apex.Core/Sessions/RequestDeduplicator.cs:223-227` 的拒绝三行换成
「删条目 + 重新登记为 First」），其余不动。

```
$ dotnet run --project samples/Server.Host -c Release --no-build -- --dedupe-shards-only
  FAIL [S0-6] 窗口外的同键重发被拒（不重放、也不重新执行） (started=True, outcome=First)
  FAIL [S0-6] 窗口外拒绝有独立计数 (预期 1，实际 0)
  FAIL [S0-6] 窗口外的重发回的是错误帧（不重新执行） (msg=18005, flags=RpcResponse)
  FAIL [S0-6] 错误码是可重试的那一档（503，客户端该退避后换键重试） (预期 503，实际 500)
  FAIL [S0-6] 被拒的那次没有加币（账目没变） (预期 1，实际 2)
  FAIL [S0-6] 连接级：窗口外的同号重发回错误帧（不重新执行） (msg=18005, flags=RpcResponse)
  FAIL [S0-6] 连接级：错误码同样是可重试的 503 (预期 503，实际 500)
  FAIL [S0-6] 连接级：换个新键重提成功（只成功这一次） (预期 2，实际 3)
  FAIL [S0-6] 连接级：被拒的那次没有加币（1 + 新键的 1） (预期 2，实际 3)
```

注意 `预期 1，实际 2`：这就是双扣本身——红不是「用例写得脆」，是钱真的多了一笔。
老用例（`[S0-6]` 前 5 条）与新用例（「连接级」4 条）**同时**变红，说明红点落在语义那一行。

### 3.2 红：把 Redis 墓碑判断删掉（等价于基线行为）

```
$ dotnet run --project samples/Server.Host -c Release --no-build -- --redis-probe 127.0.0.1:6379
  FAIL 窗口外的同键重发是 Expired（既不重放、也不重新执行） (first=False, expired=False, frame=)
  FAIL 墓碑期间反复重发一直被拒（不会退化成重新执行）
```

### 3.3 还原 → 绿

```
$ git checkout src/Apex.Core/Sessions/RequestDeduplicator.cs      → Updated 1 path from the index
$ git checkout src/Apex.Persistence.Redis/RedisCrossNodeStores.cs  → Updated 1 path from the index
$ dotnet build Apex.sln -c Release    → Build succeeded. 0 Warning(s) 0 Error(s)
$ dotnet run … -- --dedupe-shards-only   → 28 PASS, 0 FAIL, exit=0
$ dotnet run … -- --redis-probe 127.0.0.1:6379 → 25 PASS, 0 FAIL, "== 仓储实测通过 ==", exit=0
$ git status --short   → （空）
```

---

## 4. 真副本集上的三次故障（原文）

装置：单节点副本集 `apex-rs0`（`mongo:7`，`127.0.0.1:27018`，`--replSet rs0`，`--setParameter enableTestCommands=1`
用于 `failCommand`），应用连 `mongodb://127.0.0.1:27018/?replicaSet=rs0`（`directConnection=false`）；
本机既有的 `127.0.0.1:27017` 单机 mongod **没碰**。

每次故障都让写**在飞**：先用 `configureFailPoint failCommand {blockConnection:true, blockTimeMS:4000}`
把下一次 update 卡 4s，再注入故障。三个阶段：`fault`（注入 + 一笔请求）→ `retry`（进程重启，同令牌/窗口外/新令牌）
→ `verify`（进程再重启，直接读库对账，不读内存）。

### A. 切主（stepdown）

```
  PASS failpoint 已布好（下一次 update/insert 卡 4s，故障才能落在写在途时）
  [server.Error] ActorOutcomeUnknownException: Actor player:78796 的 CommitAsync 没能确认结果：可能已经生效，结果未知
  [故障 A] db.adminCommand({replSetStepDown:20, secondaryCatchUpPeriodSecs:5, force:true}) → {   ok: 1, … }
  [故障 A] 切主后 hello().isWritablePrimary=false
  [应答] isError=True code=500 …
  PASS ① 故障中的请求回错误、不回成功 (isError=True, code=500)
  [故障后库状态] coins=0 applied=0 tokens=[]
```

（单节点副本集不带 `force` 的 `rs.stepDown` 会被拒——`No electable secondaries caught up`，
那样测到的就不是切主，所以用 `adminCommand` + `force:true`，20s 后自己重新当选。）

### B. 写关注不足（`w:2`）

```
  [server.Error] ActorOutcomeUnknownException: Actor player:78797 的 CommitAsync 没能确认结果：可能已经生效，结果未知
  [故障 B] 不注入：写关注本身是 w:2（单节点副本集上不可满足）
  [应答] isError=True code=500 …
  PASS ① 故障中的请求回错误、不回成功 (isError=True, code=500)
  [故障后库状态] coins=1 applied=1 tokens=[770001]
```

这一段是**真正含糊**的那一种：客户端拿到 500，钱其实已经在库里了。下一阶段证明了这不可怕——
同令牌重试拿到重放结果，余额停在 1，不会变 2。

### C. 网络分区（`docker pause`）

```
  [故障 C] docker pause apex-rs0 → apex-rs0
  [server.Error] ActorOutcomeUnknownException: Actor player:78798 的 CommitAsync 没能确认结果：可能已经生效，结果未知
  [应答] isError=True code=500 …
  PASS ① 故障中的请求回错误、不回成功 (isError=True, code=500)
  [故障后库状态] coins=1 applied=1 tokens=[770001]
```

（`pause` 期间驱动把写判成未知；`unpause` 后没有「补写」这种事后动作，所以结果只能靠对账。）

### 三次故障共用的重试/对账段（以 A 为例，B/C 同形）

```
  [重试前库状态] coins=0 applied=0 旧令牌已应用=False
  PASS ① 窗口内同令牌两次重发是同一个结果（重放，不是又执行一次） (isError=False/False, payload相同=True)
  PASS ① 同令牌重试没有二次扣/二次发（余额只可能因那一笔变化一次） 实际=1 期望=1
  PASS ① 同令牌重试的余额变化不超过 1
  [notice] uid=78796 msg=18004 的幂等键 770001 已出窗口，拒绝重发（请用新幂等键重试）
  PASS ② 窗口外同一令牌被拒（错误帧，不是重放成功帧） (code=503)
  PASS ② 拒绝码是可重试的 503（客户端换新键可成功） 实际=503 期望=503
  PASS ② 窗口外被拒后余额不变 实际=1 期望=1
  PASS ③ 墓碑期间反复重发一直被拒 (code=503)
  PASS ③ 反复被拒后余额不变 实际=1 期望=1
  PASS ④ 换新令牌只成功这一次 (coins=2, expected=2)
  PASS ④ 新令牌在窗口内重发是重放（余额不再增加） (coins=2)
  [retry 后库状态] coins=2 applied=2 tokens=[770001,770002]
  PASS ⑤ 最终余额 = 重试阶段的余额 + 新令牌那一笔 实际=2 期望=2
  PASS ⑤ 账本里恰好是旧令牌与新令牌各一条（没有第三次执行） (2: 770001,770002)
  PASS ⑤ 余额 == 账本条数（每笔 +1） 实际=2 期望=2
== 本 phase 通过 ==
```

---

## 5. 对账判据与实测

判据（全部从库里读，且 `verify` 在**新进程**里读，证明是落库不是内存）：

1. 余额 == 账本里所有已应用请求的金额之和；
2. 幂等账本里同一 `(uid,msgId,token)` 最多一条，且没有「标记为已应用但钱没到」；
3. 故障后：同令牌窗口内 → 同一结果且余额不变；窗口外 → 拒绝且余额不变；新令牌 → 只成功一次。

`verify` 段打印的库原文（A；B/C 同形，只是 uid/时间戳不同）：

```
{ "_id" : "player:78796", "state" : { … "Coins" : 2, … "AppliedOps" : { "770001" : { "Result" : 1, … },
  "770002" : { "Result" : 2, … } } }, "version" : 3, … }
  PASS ① 每个玩家只有一份状态文档（幂等账本不会被写成多份） 实际=1 期望=1
  PASS ① 余额 == 账本里所有已应用请求的金额之和 实际=2 期望=2 (coins=2, applied=2)
  PASS ② 账本里每个 (uid,msgId,token) 最多一条（键唯一，且没有重复令牌） (770001,770002)
  PASS ② 没有「标记为已应用但钱没到」：最后一条已应用结果 == 余额 实际=2 期望=2
  PASS ② 没有一条已应用结果的金额超过余额 (1,2)
```

三次故障的差别（这是本节的结论，不是复述）：

| 故障 | 故障时余额/账本 | 同令牌重试 | 最终 |
| --- | --- | --- | --- |
| A 切主 | 0 / 0（写在确认前被切走，**没落库**） | 真执行，coins 0→1 | 2 / 2 |
| B w:2 | 1 / 1（**已落库但没确认**） | 重放，coins 停在 1 | 2 / 2 |
| C 分区 | 1 / 1（同 B） | 重放，coins 停在 1 | 2 / 2 |

也就是说：**「回错误不回成功」在两半都成立**（没落库的不会假装落库，落库的不会假装没落库），
而「同令牌重试只执行一次」在「已落库」那一半靠重放兑现。这就是 D1 想要的性质。

### 门禁

```
$ bash scripts/verify.sh
=== 契约校验通过 ===
=== 架构检查通过（10 项 / 271 个源文件） ===
[tcp] 断言 expected=1445 actual=1445（失败 0 条）
[ws]  断言 expected=1445 actual=1445（失败 0 条）
[kcp] 断言 expected=1445 actual=1445（失败 0 条）
== 全部通过 ==   （exit=0）

$ dotnet run --project samples/Server.Host -- --ask-outcome-only   → 16 PASS
$ dotnet build Apex.sln -c Release                                  → 0 Warning(s) 0 Error(s)
```

`expected-assertions.txt` 三条传输 1432 → 1445（+13），原因写在行尾与 commit message 里。

---

## 6. 复现命令

### 6.1 副本集

```bash
docker run -d --name apex-rs0 -p 127.0.0.1:27018:27018 \
  public.ecr.aws/docker/library/mongo:7 \
  --replSet rs0 --port 27018 --bind_ip_all --setParameter enableTestCommands=1
docker exec apex-rs0 mongosh --port 27018 --eval \
  'rs.initiate({_id:"rs0",members:[{_id:0,host:"127.0.0.1:27018"}]})'
# 等它变主（isWritablePrimary=true）再跑
```

`enableTestCommands=1` 是 `configureFailPoint failCommand` 的前提（要让写在飞，故障才落在写的途中）。

### 6.2 跑三次故障 / 清库 / 收工

```bash
bash scripts/g1_fault_matrix.sh A     # 切主
bash scripts/g1_fault_matrix.sh B     # w:2
bash scripts/g1_fault_matrix.sh C     # docker pause
# 脚本自己会 drop 对应的库（apex_g1_a/b/c）再跑；日志在 /tmp/g1-logs/{A,B,C}-{fault,retry,verify}.log

# 清理
docker rm -f apex-rs0
```

单跑某一段（调试用）：

```bash
APEX_WAIT_MS=60000 dotnet run --project samples/Server.Host -c Release --no-build -- \
  --g1-fault A --g1-phase verify --g1-db apex_g1_a \
  --g1-mongo 'mongodb://127.0.0.1:27018/?replicaSet=rs0' --g1-account g1-fault-a
```

### 6.3 其余门禁与点到点的窗口外用例

```bash
bash scripts/verify.sh                                         # 9 步全绿（含三传输 1445）
dotnet run --project samples/Server.Host -- --ask-outcome-only # 16 条
dotnet run --project samples/Server.Host -- --dedupe-shards-only
dotnet run --project samples/Server.Host -- --redis-probe 127.0.0.1:6379   # 需要本地 Redis
```

---

## 7. 未覆盖项、残余风险、客户端契约

### 7.1 未覆盖 / 弱证据（如实说）

- **切主用的是「单节点副本集 + `force:true`」**：它确实让节点下台（`isWritablePrimary=false`）并打断在飞写，
  但没有真正的第二节点参与选举。三节点集群上的切主失败模式（多数派不可达、新旧主脑裂）没测。
- **B 用的是「配置 w:2」而不是「w:majority 时打断确认」**：前者在单节点上永远不可满足，落在写关注错误这条路径上；
  后者会让写「本地成功、多数派未确认」，是另一种含糊。两者都该有，本次只做了前者。
- **C 用 `pause` 而不是 `docker network disconnect`**：`pause` 连 TCP 连接一起冻住，驱动侧表现为超时/未知；
  `disconnect` 会走到连接重置，错误分类可能不同（走 `ActorOutcomeUnknownException` 还是 `Unavailable`）。
- **故障矩阵只在单进程、单连接上跑**：多客户端并发、同一 uid 两个连接同时重发没有覆盖。
- **`DedupeExpiryRetention` 默认 10min 是拍的**：它决定了「墓碑期」的内存/键空间上限（键留存 = ttl + retain），
  1000 QPS × 12min 量级的键数量级没有实测过容量。
- **满表放弃登记这条路的语义**（请求照常执行、只是没有重放保护）本次没动，也没在故障场景里测。
  它和 D1 是两件事：`Dropped` 意味着「重发会再执行」，这本质上是一个已知的、可观测的让步。
- **`Expired` 计数与非 0 的告警**：读数有了，但没有接告警阈值（多少算异常需要线上数据）。

### 7.2 客户端契约（本刀不实现）

**硬规则**：同一个幂等键**在窗口外永远不可能**成为一次成功的重试。客户端收到
`Unavailable` + 「已出窗口」语义时，**必须先查这次操作的结果**（余额/账本/订单状态），再决定用新键重提；
**禁止用同一个键重试**（会无限循环拿到同一个 503）。

可判定的两条：

- **窗口内**（距首次发送 < 窗口，服务端回「重放」或「执行中」）：原样重发**同一个**键，接受重放结果。
- **窗口外**（服务端回 503 且消息含「已出幂等窗口」）：**先对账**——读权威状态，若已生效则按成功收尾；
  未生效才用**新键**重提。

### 7.3 下一刀：换专用错误码要改的三处（预告，本次不做）

现在窗口外拒绝复用的是 `ErrorCodes.Unavailable`（503）——可重试，但客户端没法把「窗口外」和
「服务端暂时不可用」区分开，只能靠消息文本。上专用错误码时要改：

1. `ErrorCodes` 定义处（新增一个码，并确认 `msg_id`/契约校验不因此变红）；
2. `src/Apex.Core/Server/ServerHost.cs:1952`（玩家级）与 `:1980`（连接级）两处 `ReplyErrorAsync` 的码；
3. 客户端错误分支（把「窗口外」与「暂时不可用」分开：前者要先对账，后者退避重试）。
