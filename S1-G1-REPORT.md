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

#### 2.1.1 两个时间的关系（按代码实际写，不按设想）

读 `BeginScript`（`RedisCrossNodeStores.cs:66-86`）与 `CompleteScript`（`:88-96`）：

- 注册（`HSETNX` 成功）：`HSET expires = now + ttl`，`PEXPIRE ttl + retain`。
- 完成（`CompleteScript`，只认持有 lease 的那次）：**重设** `expires = now + ttl`，**重设** `PEXPIRE ttl + retain`。
- 判定：`HGET expires`，`now >= expires` → `HDEL frame` 并返回 `{3}`（`Expired`）。

所以对**已完成**的键，两个时间从**完成时刻**起算：

| 距完成的时间 | 同键重发的结果 | 机制 |
| --- | --- | --- |
| `[0, DedupeTtl)` | 重放已完成帧（`Replay`）；若仍执行中则 `InFlight` | `state=done` + `frame` |
| `[DedupeTtl, DedupeTtl + DedupeExpiryRetention)` | `Expired`，回可重试错误 | `expires` 已过，键还在（墓碑） |
| `>= DedupeTtl + DedupeExpiryRetention` | 重新登记为 `First`，允许执行 | Redis TTL 把键删掉 |
| shed（在途满了放弃登记） | 窗口内：删条目，同键重试可执行；窗口外：保留墓碑，同键重试 `Expired`、必须换键 | `ForgetScript` 的 `expires` 守卫：窗口内 `DEL`，窗口外 `return 0` |

> 任何 `Forget`（shed / error / exception）在窗口外都不删墓碑，同键重试一律 `Expired`；窗口内才删、才允许同键重试。

shed 是唯一「从未执行过也可能被要求换键」的情形，所以它在表里单列。
理由：加 `expires` 守卫后，shed 在窗口外不再删除条目，所以「从没执行过的请求」也会被判 `Expired`——这是 D1 的自然结果，
必须显式告诉客户端，不能让它悄悄发生。

硬保证：**同一个幂等键在「完成 + `DedupeTtl` + `DedupeExpiryRetention`」之内绝不会被重新执行**——
要么重放，要么被拒。超过这个界才允许重新登记（有界存储的代价；这条边界由 `RedisProbe.cs:136-144` 的用例钉住）。

键留存公式（按实现）：`key lifetime = DedupeTtl + DedupeExpiryRetention`（从完成/注册那一刻起算；
对一次执行耗时 `d` 的请求，从**首次登记**算则是 `d + DedupeTtl + DedupeExpiryRetention`）。
实现方式是「活期到点不删键，只 `HDEL frame`，键的 TTL 走到 `ttl + retain`」，**不是**「到期删键再补一个墓碑键」。

单机那条路（`RequestDeduplicator`）用**同一个时间界**：`Entry.ExpiresAtTicks`（注册/完成时 `now + window`）
加 `RequestDeduplicator.DefaultExpiryRetention`（默认 10 分钟）；`RedisOptions.DedupeExpiryRetention` 直接引用
这同一个常量（`src/Apex.Core/Sessions/RequestDeduplicator.cs:77` 与 `src/Apex.Persistence.Redis/RedisOptions.cs:48`，
两处必须一起改），与 Redis 的 `PEXPIRE(ttl + retain)` 是同一条界。

- **in-flight 过期**：执行中过了窗口（`ExpiresAtTicks <= now`）不删条目，条目变墓碑（`Frame == null` 也照样保留），
  查表命中直接 `Expired`；`Sweep` 只在 `now >= ExpiresAtTicks + retain` 时才回收/允许重新登记
  （`RequestDeduplicator.cs:438-450`），与 Redis `PEXPIRE(ttl + retain)` 同界。
- **迟到完成/迟到释放**：`Complete` / `CompleteWithoutReply` / `Forget` 都带 `TryBegin` 产出的代号（lease）；
  代号不符或条目已过期一律 no-op——不复活墓碑、不删墓碑、不改帧（`RequestDeduplicator.cs:325-402`）。
  代号由 `TryBegin` 登记时生成并经 `DedupeHandle` 传到三个写入口，调用方不能自己拼。

单机的容量淘汰也只挑**真过期**（`now >= ExpiresAtTicks + retain`）的条目；一个都挑不出来就放弃登记
（`Unregistered` + `ShardDropped` + 每分片一条 stderr），绝不挤掉未过 retain 的墓碑或活条目。

两边的**默认值相同**：`RequestDeduplicator.DefaultExpiryRetention`（10 分钟），所以默认配置下单机与 Redis
在「窗口 + retain」这条界上给出同一个保证，**各自都满足 D1（窗口外既不重放也不重新执行）**。
差别在可配置性：Redis 侧 `RedisOptions.DedupeExpiryRetention` 可以调大，单机侧目前没有配置入口
（`src/Apex.Core/Server/ServerHost.cs:854-857` 构造 `RequestDeduplicator` 时不传 `expiryRetention`，生产恒用默认值），
于是配大之后两边「窗口外被拒」的时长会不同——那是**配置差异，不是语义差异**。要改就两处一起改
（见上段 `RequestDeduplicator.cs:77` 与 `RedisOptions.cs:48` 那半句）。本轮不加新旋钮。

**完成发生在窗口过期之后**（`RedisCrossNodeStores.cs:95-99` 的 `CompleteScript`）：

```lua
if redis.call('HGET', KEYS[1], 'lease') ~= ARGV[1] then return 0 end
local expires = tonumber(redis.call('HGET', KEYS[1], 'expires'))
if expires and now >= expires then return 0 end      -- 迟到完成：只读不写
```

新行为 = **返回 0、不写 `state/frame`、不续 `PEXPIRE`**（`CompleteAsync` 本来就丢弃返回值）。
为什么这是对的：这个键早在窗口到点时就变成墓碑，客户端那一次**已经被 503 告知「换新幂等键」**。
如果现在把旧帧写回去，墓碑就复活成「可重放」——下一个人在下一个窗口里拿同一个令牌，会收到
一个属于别人、且可能早已被后续请求改过语义的响应帧。`expires` 是窗口的终点，不是「可以再续一段」
的软提示；越过它的写入只能产生幻觉，所以只许读。

#### 2.1.2 最坏键量（[估算]，未实测容量）

`key lifetime = DedupeTtl + DedupeExpiryRetention = 12min = 720s`（默认值）。稳态键数 ≈ 带幂等令牌的请求速率 × 720。

| 带令牌请求 qps | 稳态键数 | 内存量级（250–450 B/键） |
| --- | --- | --- |
| 100 | 72,000 | 18–32 MB |
| 1,000 | 720,000 | 180–324 MB |
| 3,000 | 2,160,000 | 540–972 MB |

每键一条 Redis key（一个 hash：`lease`/`state`/`frame`/`expires`）。250–450 B 是估算：键名
`{prefix}:dedupe:{uid}:{msgId}:{token}` 40–60 B + hash/listpack 与 dict 开销 100–150 B + frame
（`AddCoinsRes` 这种十几字节；错误帧 ~80 B 另算）。只算**带幂等令牌**的请求——连接级去重是进程内的，不占 Redis。
**[估算]**，未做真实容量压测；真机上还要加上 AOF/RDB 的写放大（12 分钟内的每次写入都会进 AOF）。

#### 2.1.3 三处 `redis.call('TIME')` 的分工（逐处核过）

| 位置 | 干什么 | 用的是谁的钟 |
| --- | --- | --- |
| `RedisCrossNodeStores.cs:66-68`（`BeginScript` 开头） | 取一次 `now`，同脚本内两用：注册时写 `expires = now + ttl`；判定时比较 `now >= expires` | Redis 服务器 |
| `RedisCrossNodeStores.cs:88-90`（`CompleteScript` 开头） | 取 `now` 重设 `expires = now + ttl`（完成即重新起算窗口），随后 `PEXPIRE ttl + retain` | Redis 服务器 |
| `RedisCrossNodeStores.cs:233`（`ConsumeScript`，额度桶） | 取 `now` 算令牌补充，并做时钟回拨保护（`if now < ts then ts = now`），与 D1 无关 | Redis 服务器 |

C# 侧只往脚本里传 `ttl` / `retain`（`RedisCrossNodeStores.cs:120-137`），**没有一处把 `DateTimeOffset.UtcNow`
传进去做去重判定**——所以节点间钟差只影响日志时间戳，不影响「窗口 / 墓碑」的判定。
唯一的例外是绑定表 `RedisPlayerBindingStore`（`:183-186`）：它用调用方给的**绝对**过期时间 `PEXPIREAT`，
那是「这个 uid 现在挂在哪个节点」的观测数据，与 D1 无关；这里如实标出来，免得读成「全仓没有一个本地钟」。

### 2.2 读数：`Expired` 三个只读出口

- `src/Apex.Diagnostics/MetricsCollector.cs:107`：监听 `ApexTelemetry.DedupeExpired` 聚合成
  `_dedupeExpired`；`:239` 进 `MetricsReport`（带默认值，不破坏既有构造点）。
- `src/Apex.Diagnostics/PrometheusText.cs:93-95`：`apex_dedupe_expired_total`。
- `src/Apex.Hosting/ProbeEndpoints.cs:385,500`：JSON `"dedupeExpired"` 与健康行 ` dedupeExpired=…`。

**本次修掉的一个真 bug（新用例抓出来的）**：G1-1 给 `MetricsReport` 加了 `DedupeExpired` 并让三个出口都读它，
但 `MetricsCollector.Snapshot()` 构造 report 时**漏传** `_dedupeExpired`（字段有默认值 `0`），于是快照 / JSON /
Prometheus / 统计行**全部恒为 0**，而构建、既有用例全绿——「接线了 ≠ 验过了」的活标本。
现已补上（`src/Apex.Diagnostics/MetricsCollector.cs:146`），由 §3.2 的红证明这三条断言真的会咬住接线。

三条断言（`tests/Apex.SelfTest/SelfTestDedupeShards.cs:226-238`，真 TCP，连接级窗口外拒绝）都读**读数出口**：
`metrics.Snapshot().DedupeExpired`、`HealthProbe.MetricsJson(...)`、`PrometheusText.Write(...)`，不碰内部字段名；
断言值是绝对值 `1`（一次窗口外拒绝只记一次），不是「与谁相等」的同义反复。

满表那条路的读数基线已有（`Dropped`/`ShardDropped`/`FullShardCount` + 每分片一行 stderr），本次只补用例。

**真实日志原文**（`SelfTestDedupeShardsAsync` 捕获 stderr 得到，分片号随哈希而定）：

```text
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
| `DedupeLateCompletionAsync`（红过，见 §3.6） | `tests/Apex.SelfTest/RedisProbe.cs:146-195` | 迟到 `Complete` 不复活墓碑：`Begin A→First`、过窗口 `Begin B→Expired`、原 lease `Complete`、`Begin C` 仍 `Expired` 且读不到旧帧标记串；迟到 `Forget` 同链（脏 lease 释放后仍 `Expired`，若被删则变 `First`）。 |
| `[111]` 计数断言 | `tests/Apex.SelfTest/SelfTestRedisStores.cs:127-129` | 跨节点路径 `Expired` 后，**读数出口** `MetricsCollector.Snapshot().DedupeExpired == 1`（不读内部字段、不读 Redis）。 |
| 本地表 Forget 对称 2 条 | `tests/Apex.SelfTest/SelfTestDedupeShards.cs:85-99` | 窗口外迟到 `Forget` 不删墓碑（再发仍 `Expired`）；窗口内 `Forget` 照旧释放（只拦窗口外那一段）。 |

错误码沿用基线已有的 `ErrorCodes.Unavailable`（503），**没有新增错误码，没有改公开 API 签名**。

---

## 3. 失败先红（红 → 还原 → 绿）

三次红都是「把语义或接线改回旧样子，跑同一批用例」，原文如下。红点落在被改的那一行，不是落在断言写法上。

### 3.1 红：把 `RequestDeduplicator.TryBegin` 的过期分支改回「照旧执行」

改动只有那一个分支（`src/Apex.Core/Sessions/RequestDeduplicator.cs:222-233` 的拒绝三行换成
「删条目 + 重新登记为 First」），其余不动。

```text
$ dotnet run --project samples/Server.Host -c Release --no-build -- --dedupe-shards-only
  FAIL [S0-6] 窗口外的同键重发被拒（不重放、也不重新执行） (started=True, outcome=First)
  FAIL [S0-6] 窗口外拒绝有独立计数 (预期 1，实际 0)
  FAIL [S0-6] 窗口外的重发回的是错误帧（不重新执行） (msg=18005, flags=RpcResponse)
  FAIL [S0-6] 错误码是可重试的那一档（503，客户端该退避后换键重试） (预期 503，实际 500)
  FAIL [S0-6] 被拒的那次没有加币（账目没变） (预期 1，实际 2)
  FAIL [S0-6] 连接级：窗口外的同号重发回错误帧（不重新执行） (msg=18005, flags=RpcResponse)
  FAIL [S0-6] 连接级：错误码同样是可重试的 503 (预期 503，实际 500)
  FAIL [S0-6] 窗口外被拒让 dedupeExpired 计数 +1（由读数出口读到，不看内部字段） (预期 1，实际 0)
  FAIL [S0-6] /metrics 的 JSON 里 dedupeExpired 是 1（一次窗口外拒绝只记一次，编码也通了） (读数=0, {"maxMailboxDepth":0,"avgMailboxDepth":0.0,"inFlightRpc":0,"rateLimited":0,"kicked":0,"slowConsumerDropped":0,"dedupeDropped":0,"dedupeEvicted":0,"dedupeExpired":0,"maxDedupeEntries":1,"handlers":[{"msgId":11001,"count":1,"p50ms":211.64,"p99ms":211.64,"maxMs":211.64,"errors":0},{"msgId":18004,"count":2,"p50ms":0.59,"p99ms":0.73,"maxMs":0.73,"errors":0}],"persists":[{"kind":"PlayerState","count":2,"p50ms":0.08,"p99ms":0.21,"conflicts":0}]})
  FAIL [S0-6] Prometheus 文本里的 apex_dedupe_expired_total 是 1 (读数=0, apex_dedupe_expired_total 0)
  FAIL [S0-6] 连接级：换个新键重提成功（只成功这一次） (预期 2，实际 3)
  FAIL [S0-6] 连接级：被拒的那次没有加币（1 + 新键的 1） (预期 2，实际 3)
```

注意 `预期 1，实际 2` / `预期 2，实际 3`：这就是双扣本身——红不是「用例写得脆」，是钱真的多了一笔。
老用例（前 5 条）、连接级新用例（4 条）、以及 §2.2 的 dedupeExpired 三条**同时**变红，说明红点落在语义那一行。

### 3.2 红：把 `dedupeExpired` 的接线断开（`Snapshot()` 不传 `_dedupeExpired`）

只删 `src/Apex.Diagnostics/MetricsCollector.cs:146` 那一个实参：拒绝、503、余额全对，读数却全为 0——
这正是本次修复前仓库里的**真实状态**。

```text
  FAIL [S0-6] 窗口外被拒让 dedupeExpired 计数 +1（由读数出口读到，不看内部字段） (预期 1，实际 0)
  FAIL [S0-6] /metrics 的 JSON 里 dedupeExpired 是 1（一次窗口外拒绝只记一次，编码也通了） (读数=0, {"maxMailboxDepth":0,"avgMailboxDepth":0.0,"inFlightRpc":0,"rateLimited":0,"kicked":0,"slowConsumerDropped":0,"dedupeDropped":0,"dedupeEvicted":0,"dedupeExpired":0,"maxDedupeEntries":1,"handlers":[{"msgId":11001,"count":1,"p50ms":183.12,"p99ms":183.12,"maxMs":183.12,"errors":0},{"msgId":18004,"count":1,"p50ms":0.45,"p99ms":0.45,"maxMs":0.45,"errors":0}],"persists":[{"kind":"PlayerState","count":1,"p50ms":0.20,"p99ms":0.20,"conflicts":0}]})
  FAIL [S0-6] Prometheus 文本里的 apex_dedupe_expired_total 是 1 (读数=0, apex_dedupe_expired_total 0)
```

`maxDedupeEntries:1` 说明 `MeterListener` 本身在收数据（同一次 `Emit` 里的 `Record` 到了），
只有 `dedupeExpired` 是 0：坏的确实只是那一个实参，不是整条指标线没接上。

### 3.3 红：把 Redis 墓碑判断删掉（等价于基线行为）

```text
$ dotnet run --project samples/Server.Host -c Release --no-build -- --redis-probe 127.0.0.1:6379
  FAIL 窗口外的同键重发是 Expired（既不重放、也不重新执行） (first=False, expired=False, frame=)
  FAIL 墓碑期间反复重发一直被拒（不会退化成重新执行）
```

（`first=False, expired=False, frame=` 是「还在窗口内、照旧重放」——正是基线那个「过期后重新执行」的通道。）

### 3.4 老断言「原文对照」：为什么改它不是顺手改绿

改前（基线 `1f24b35`，`tests/Apex.SelfTest/RedisProbe.cs`）：

```csharp
        // 窗口过期：键自己消失，重发变回 First（代价是这一段时间外的重试会再执行一次，
        // 所以 DedupeTtl 必须覆盖客户端重试的窗口，而不是随便设）。
        await Task.Delay(options.DedupeTtl + TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
        var expired = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("去重窗口过期后重新登记为 First", expired.IsFirst);
```

那段注释里的「代价是这一段时间外的重试会再执行一次」，就是 D1 要消掉的通道——旧用例把**代价写成了判据**。

改后（现在，`tests/Apex.SelfTest/RedisProbe.cs:115-144`）：

```csharp
        // ── D1：窗口外同键重发 = 拒绝，不是重新执行 ──
        // 这一段的旧断言是「过期后重新登记为 First」。那是 D1 之前的语义，也正是双扣通道：
        // 客户端拿旧幂等键重试，服务端又执行一次。现在窗口过后键变成墓碑（仍在、但已过期）。
        await Task.Delay(options.DedupeTtl + TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
        var tombstoneTtl = await db.KeyTimeToLiveAsync(DedupeKey(options, key)).ConfigureAwait(false);
        SelfTestSuite.Check("窗口过后条目还在（墓碑），不是被 TTL 直接丢掉",
            tombstoneTtl is not null && tombstoneTtl > TimeSpan.Zero, $"(ttl={tombstoneTtl?.TotalMilliseconds:F0}ms)");

        var expired = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("窗口外的同键重发是 Expired（既不重放、也不重新执行）",
            !expired.IsFirst && expired.ExpiredOutcome && expired.Frame is null,
            $"(first={expired.IsFirst}, expired={expired.ExpiredOutcome}, frame={expired.Frame?.Length})");

        var again = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("墓碑期间反复重发一直被拒（不会退化成重新执行）",
            again.ExpiredOutcome && !again.IsFirst);

        var rotated = new PlayerDedupeKey(key.Uid, key.MsgId, key.IdemToken + 1);
        var rotatedSlot = await stores.Dedupe.TryBeginAsync(rotated, ct).ConfigureAwait(false);
        SelfTestSuite.Check("换个新幂等键就照常执行（拒绝是可重试的，不是把玩家挡住）", rotatedSlot.IsFirst);
        await stores.Dedupe.CompleteAsync(rotated, rotatedSlot.Lease!, Array.Empty<byte>(), ct).ConfigureAwait(false);

        // 墓碑过期后旧键才会重新被当成第一次。这是有界存储的边界，不是「窗口外会执行」：
        // 窗口外拒绝的硬保证是 DedupeTtl + DedupeExpiryRetention。
        await Task.Delay(options.DedupeExpiryRetention + TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
        var gone = await stores.Dedupe.TryBeginAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("墓碑也过期后才允许重新登记（边界=窗口+保留期）", gone.IsFirst,
            $"(retention={options.DedupeExpiryRetention.TotalMilliseconds:F0}ms)");
```

逐维对照（可逐条核）：

| 维度 | 改前 | 改后 | 结论 |
| --- | --- | --- | --- |
| 被断言的谓词 | `expired.IsFirst` 为真（要求「重新登记」） | `!IsFirst && ExpiredOutcome && Frame is null` | **更强**：改前瞻的是正题（重新执行），改后是三合取，第一项就是「不重新登记」；旧断言在新代码上必然红 |
| 被断言的层 | 去重表返回值 | 同（`IPlayerDedupeStore.TryBeginAsync`） | 至少不更弱（另有一条真 TCP 的 503 用例在 `SelfTestDedupeShards.cs:174`） |
| 墓碑存在性 | 隐含要求「键已消失」（`First` 需要重新 `HSETNX`） | 新增 `PTTL > 0`（窗口过后条目仍在） | 新维度；旧维度依赖的「键消失」正是被 D1 否定的 |
| 窗口内语义（重放 / 执行中 / 重放不续期 / 空帧重放） | 4 条（`RedisProbe.cs:104-113`） | 原样保留，一字未改 | 不更弱 |
| 反复重发 | 无 | 墓碑期内连续两次都是 `Expired` | 新维度 |
| 拒绝是否可重试 | 无 | 换 `IdemToken + 1` → `IsFirst` 且能 `Complete` | 新维度（防「把玩家挡死」式假修复） |
| 有界存储的边界 | 无（旧语义「过期即执行」没有边界可言） | 墓碑过期后旧键才 `First`，断言 `retention` 边界 | 新维度 |
| 旧断言覆盖、被删掉的性质 | — | — | **无**。唯一被删的是「窗口外会重新执行」这条错判据本身（D1 已否决），其余原有断言没有任何一条被删或放宽 |

### 3.5 还原 → 绿

```text
$ git checkout src/Apex.Core/Sessions/RequestDeduplicator.cs      → Updated 1 path from the index
$ git checkout src/Apex.Persistence.Redis/RedisCrossNodeStores.cs  → Updated 1 path from the index
$ git checkout src/Apex.Diagnostics/MetricsCollector.cs            → Updated 1 path from the index
$ dotnet build Apex.sln -c Release    → Build succeeded. 0 Warning(s) 0 Error(s)
$ dotnet run … -- --dedupe-shards-only   → 31 PASS, 0 FAIL, exit=0
$ dotnet run … -- --redis-probe 127.0.0.1:6379 → 25 PASS, 0 FAIL, "== 仓储实测通过 ==", exit=0
$ git status --short   → （空）
```

### 3.6 第二轮红证据：迟到完成 / 迟到释放 / 跨节点计数
三条都是把守卫本身删掉，用同一个 build 跑用例（因此红的就是那条用例，不是别的东西）。

**① 迟到 `Complete` 复活墓碑**（删 `RedisCrossNodeStores.cs:96-97` 的 `expires` 守卫）

```text
$ dotnet run --project samples/Server.Host -c Release --no-build -- --redis-probe 127.0.0.1:6379
  PASS 迟到完成：窗口内 Begin A 是 First
  PASS 迟到完成：过窗口后 Begin B 是 Expired
  FAIL 迟到完成不复活墓碑：再 Begin 仍是 Expired，不是 Replay (first=False, expired=False)
  FAIL 迟到完成没有把旧帧写回去（读不到旧帧的标记串） (frame=47312D5354414C45)
→ 30 PASS, 2 FAIL
```

`frame=47312D5354414C45` 就是用例埋的标记串 `G1-STALE`：旧帧不但被写回，还变成可重放的——泄漏出去的东西看得见。

**② 迟到 `Forget` 删墓碑**（删 `RedisCrossNodeStores.cs:110-111` 的 `expires` 守卫）

```text
$ dotnet run … -- --redis-probe 127.0.0.1:6379
  PASS 迟到释放：窗口内 Begin A 是 First
  PASS 迟到释放：过窗口后 Begin B 是 Expired
  FAIL 迟到的 Forget 不删墓碑：再 Begin 仍是 Expired，不是 First (first=True, expired=False)
→ 31 PASS, 1 FAIL
```

`first=True` 就是双扣通道重新打开：墓碑被 `DEL` 掉，同一个令牌又变回「第一次见」。触发它的不是想象中的路径——
`ServerHost.cs:2023/:2076/:2104` 三处 `ForgetDedupeAsync` 带的都是**原 lease**，lease 守卫拦不住它们。

**③ 跨节点 `Expired` 不入账**（删 `ServerHost.cs:1959-1960` 的计数）

```text
$ dotnet run … -- --cross-node-stores-only
  FAIL [111] 跨节点窗口外拒绝在读数出口 dedupeExpired 记了 1 次 (预期 1，实际 0)
→ 13 PASS, 1 FAIL
```

#### 还原 → 绿

```text
$ git checkout src/Apex.Persistence.Redis/RedisCrossNodeStores.cs   → Updated 1 path from the index
$ git checkout src/Apex.Core/Server/ServerHost.cs                   → Updated 1 path from the index
$ dotnet build Apex.sln -c Release → Build succeeded. 0 Warning(s) 0 Error(s)
$ dotnet run … -- --dedupe-shards-only        → 33 PASS, 0 FAIL, exit=0
$ dotnet run … -- --cross-node-stores-only    → 14 PASS, 0 FAIL, exit=0
$ dotnet run … -- --redis-probe 127.0.0.1:6379 → 32 PASS, 0 FAIL, "== 仓储实测通过 ==", exit=0
$ dotnet run … -- --tcp                       → 1451 PASS, 0 FAIL, exit=0
$ git status --short → （空）
```

#### 3.6.1 一处与窄审给法不同的地方（请复核这一点）

窄审建议把计数加在 `ServerHost` 的 Expired 分支。照做会给**进程内表那条路记两遍**：
`LocalPlayerDedupeStore` 只是包了 `RequestDeduplicator`，而它在 `TryBegin` 的过期分支里已经 `Emit(expired:true)`；
宿主拿到的 `DedupeSlot` 又分不出背后是哪种存储。所以落点是「共享表那条路才记」：

```csharp
if (slot.ExpiredOutcome)
{
    if (_playerDedupe is not LocalPlayerDedupeStore)
        ApexTelemetry.DedupeExpired.Add(1);
```

单次、可验证：`[111]`（`FakeDedupe`，走共享表路径）读到 1；`ExpiredIdemTokenIsRejectedAsync`（进程内路径）
仍只由 `RequestDeduplicator` 记一次。没有新增接口成员、没有改公开 API。若宁可给 `IPlayerDedupeStore`
加一个 `CountsExpiredInternally` 之类的标志，那是更干净但更大的改动——本刀不做。

### 3.7 第三轮红证据：单机表的 ⑤ 项不符（代号 / 在飞墓碑 / 淘汰界）

五条用例在新文件 `tests/Apex.SelfTest/SelfTestDedupeShards.cs` 的 `DedupeExpiryAndGenerationAsync` 里，
全部用 `ManualClock` 控时；先对着旧实现跑红（`--dedupe-shards-only`，exit=1，6 条 FAIL）：

```text
[旧实现] dotnet run --project samples/Server.Host -c Release --no-build -- --dedupe-shards-only
  FAIL [G1-B3] ① 执行中过窗口：同键重试 Expired，执行次数恒 1 (started=True, outcome=First, executions=2)
  FAIL [G1-B3] ② 迟到完成不复活墓碑：仍是 Expired，且读不到旧帧 G1-STALE (started=False, outcome=Replay, frame=47312D5354414C45)
  FAIL [G1-B3] ③ 过窗口后的迟到 Forget 不删执行中的墓碑（再发仍是 Expired） (started=True, outcome=First)
  FAIL [G1-B3] ④ 旧执行迟到的帧冲不掉新执行的帧（重放仍是 FRAME-B） (bStarted=True, bOutcome=First, outcome=Replay, frame=FRAME-A-LATE)
  FAIL [G1-B3] ⑤ 满片全是未过 retain 的墓碑：新请求 Unregistered，墓碑不挤掉 (started=True, outcome=First, count=1, dropped=0)
  FAIL [G1-B3] ⑤ 放弃登记后墓碑仍在：同键仍是 Expired (replayed=True, outcome=First)
→ 33 PASS, 6 FAIL, exit=1
```

① 的 `executions=2` 就是双扣本身：旧 `Sweep` 把「执行中且已过窗口」的条目当垃圾删掉，同键重发于是变回 `First`。

**⑥ 的原文（④）**：B 先写 `FRAME-B`，A 再用**旧执行的代号**写 `FRAME-A-LATE`。旧实现没有代号，
`Complete(key, frame)` 谁都能写，于是 A 的迟到帧把 B 的新帧冲掉：

```text
FAIL [G1-B3] ④ 旧执行迟到的帧冲不掉新执行的帧（重放仍是 FRAME-B）
     (bStarted=True, bOutcome=First, outcome=Replay, frame=FRAME-A-LATE)
```

`frame=FRAME-A-LATE` 是重放读到的内容——新的执行结果已经被旧的执行者覆盖。修法是让 `TryBegin` 给每次登记
生成一个 GUID 代号，经 `DedupeHandle` 送到 `Complete`/`CompleteWithoutReply`/`Forget`；三个入口在
`RequestDeduplicator.cs:325-402` 先查「是否已过期」再查「代号是否相符」，任一不符直接 `return`：
不写帧、不续期、不删墓碑。所以旧代号写不回新条目，迟到完成也不会复活墓碑。

红→绿（同一个 build 口径，`--dedupe-shards-only`；以下为 `f5fec37` 当轮输出，⑥⑦ 补入前）：

```text
  PASS [G1-B3] ① 执行中过窗口：同键重试 Expired，执行次数恒 1
  PASS [G1-B3] ② 迟到完成不复活墓碑：仍是 Expired，且读不到旧帧 G1-STALE
  PASS [G1-B3] ③ 过窗口后的迟到 Forget 不删执行中的墓碑（再发仍是 Expired）
  PASS [G1-B3] ④ 旧执行迟到的帧冲不掉新执行的帧（重放仍是 FRAME-B）
  PASS [G1-B3] ⑤ 满片全是未过 retain 的墓碑：新请求 Unregistered，墓碑不挤掉
  PASS [G1-B3] ⑤ 放弃登记后墓碑仍在：同键仍是 Expired
→ 39 PASS, 0 FAIL, exit=0
```

⑤ 的代价是显式的：满片 + 全是未过 retain 的墓碑时，新请求照常执行但**不进表**（`Unregistered` / `ShardDropped`
上升，stderr 每个分片一行）——用可观测的保护降级换「不挤掉墓碑、不双扣」。高负载 + 小 `shardCapacity`
会更容易触发，这是取舍，不是 bug。

---

## 4. 真副本集上的三次故障（原文）

装置：单节点副本集 `apex-rs0`（`mongo:7`，`127.0.0.1:27018`，`--replSet rs0`，`--setParameter enableTestCommands=1`
用于 `failCommand`），应用连 `mongodb://127.0.0.1:27018/?replicaSet=rs0`（`directConnection=false`）；
本机既有的 `127.0.0.1:27017` 单机 mongod **没碰**。

每次故障都让写**在飞**：先用 `configureFailPoint failCommand {blockConnection:true, blockTimeMS:4000}`
把下一次 update 卡 4s，再注入故障。三个阶段：`fault`（注入 + 一笔请求）→ `retry`（进程重启，同令牌/窗口外/新令牌）
→ `verify`（进程再重启，直接读库对账，不读内存）。

### A. 切主（stepdown）

```text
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

```text
  [server.Error] ActorOutcomeUnknownException: Actor player:78797 的 CommitAsync 没能确认结果：可能已经生效，结果未知
  [故障 B] 不注入：写关注本身是 w:2（单节点副本集上不可满足）
  [应答] isError=True code=500 …
  PASS ① 故障中的请求回错误、不回成功 (isError=True, code=500)
  [故障后库状态] coins=1 applied=1 tokens=[770001]
```

这一段是**真正含糊**的那一种：客户端拿到 500，钱其实已经在库里了。下一阶段证明了这不可怕——
同令牌重试拿到重放结果，余额停在 1，不会变 2。

### C. 网络分区（`docker pause`）

```text
  [故障 C] docker pause apex-rs0 → apex-rs0
  [server.Error] ActorOutcomeUnknownException: Actor player:78798 的 CommitAsync 没能确认结果：可能已经生效，结果未知
  [应答] isError=True code=500 …
  PASS ① 故障中的请求回错误、不回成功 (isError=True, code=500)
  [故障后库状态] coins=1 applied=1 tokens=[770001]
```

（`pause` 期间驱动把写判成未知；`unpause` 后没有「补写」这种事后动作，所以结果只能靠对账。）

### 三次故障共用的重试/对账段（以 A 为例，B/C 同形）

```text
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

```text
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

```text
$ APEX_WAIT_MS=60000 bash scripts/verify.sh
=== 契约校验通过 ===
=== 架构检查通过（10 项 / 271 个源文件） ===
[tcp] 断言 expected=1459 actual=1459（失败 0 条）
[ws]  断言 expected=1459 actual=1459（失败 0 条）
[kcp] 断言 expected=1459 actual=1459（失败 0 条）
== 全部通过 ==   （exit=0）

$ dotnet run --project samples/Server.Host -- --ask-outcome-only   → 16 PASS
$ dotnet run … -- --dedupe-shards-only        → 41 PASS
$ dotnet run … -- --cross-node-stores-only    → 14 PASS
$ dotnet run … -- --redis-probe 127.0.0.1:6379 → 32 PASS
$ dotnet build Apex.sln -c Release                                  → 0 Warning(s) 0 Error(s)
```

`expected-assertions.txt` 三条传输 1432 → 1445（+13，G1 的过线证据/满表读数/Redis 墓碑）→ 1448（+3，G1-4 的 dedupeExpired 三出口）→ 1451（+3，G1-6 的迟到完成/迟到释放与跨节点入账）→ 1457（+6，G1-B3 的代号/在飞墓碑/淘汰界五条用例）→ 1459（+2，G1-B3 的 ⑥ CompleteWithoutReply / ⑦ Forget 旧代号用例）；1395 初值口径标成历史并写明每一刀的增量，原因写在行尾与 commit message 里。

> 本机实测时 load average 在 118–167（多 agent 并行）。默认 3000ms 等待会假红（`FAIL [56] 8 条连接同时登录全部成功 (7/8)`，甚至首条登录就 `等待「G2C_LoginResponse」超时（3000ms）`），所以门禁用 `APEX_WAIT_MS=60000 bash scripts/verify.sh` 跑；这是机器负载，不是代码。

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
bash scripts/verify.sh                                         # 9 步全绿（含三传输 1459）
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
- **`DedupeExpiryRetention` 默认 10min = §2.1.2 估算下的取舍，实测容量未做**：默认值把「窗口外拒绝」的硬保证抬到
  `ttl + retain = 12min`（键留存同值），代价是键空间按「带令牌请求速率 × 720s」增长；§2.1.2 给的是 **[估算]**，
  没有在真实 Redis 上做过容量压测，也没有评估 AOF 写放大。
- **满表放弃登记这条路的语义**（请求照常执行、只是没有重放保护）本次没动，也没在故障场景里测。
  它和 D1 是两件事：`Dropped` 意味着「重发会再执行」，这本质上是一个已知的、可观测的让步。
  高负载 + 小 `shardCapacity` 时 `Unregistered` / `ShardDropped` 必然上升：这是「用可观测的保护降级换不双扣」
  的显式取舍——容量淘汰现在只允许挑真过期（`now >= ExpiresAtTicks + retain`）的条目，挑不出来就放弃登记，
  绝不挤掉未过 retain 的墓碑或活条目。
- **`Expired` 计数与非 0 的告警**：读数有了，但没有接告警阈值（多少算异常需要线上数据）。

### 7.2 客户端契约（本刀不实现）

**硬规则**：同一个幂等键**在窗口外永远不可能**成为一次成功的重试。客户端收到
`Unavailable` + 「已出窗口」语义时，**必须先查这次操作的结果**（余额/账本/订单状态），再决定用新键重提；
**禁止用同一个键重试**（会无限循环拿到同一个 503）。

可判定的两条：

- **窗口内**（距首次发送 < 窗口，服务端回「重放」或「执行中」）：原样重发**同一个**键，接受重放结果。
- **窗口外**（服务端回 503 且消息含「已出幂等窗口」）：**先对账**——读权威状态，若已生效则按成功收尾；
  未生效才用**新键**重提。

> 无论这次是否执行过，只要出了 `DedupeTtl`，同键重试一律回 `Expired`，客户端必须换新的幂等键；想在失败后同键重试，只能在窗口内重试。

### 7.3 下一刀：换专用错误码要改的三处（预告，本次不做）

现在窗口外拒绝复用的是 `ErrorCodes.Unavailable`（503）——可重试，但客户端没法把「窗口外」和
「服务端暂时不可用」区分开，只能靠消息文本。上专用错误码时要改：

1. `ErrorCodes` 定义处（新增一个码，并确认 `msg_id`/契约校验不因此变红）；
2. `src/Apex.Core/Server/ServerHost.cs:1952`（玩家级）与 `:1980`（连接级）两处 `ReplyErrorAsync` 的码；
3. 客户端错误分支（把「窗口外」与「暂时不可用」分开：前者要先对账，后者退避重试）。

### 7.4 滚动升级窗口（发布说明用，原文照抄）

> **升级期内的窗口外拒绝不成立。** 本版之前的节点（`1f24b356` 及更早）的 `CompleteScript` 不写 `expires`
> 字段，`ForgetScript` 也没有过期守卫；本版的 Lua 只对「有 `expires` 的键」判过期（`if expires and now >= expires`），
> 因此**「窗口外的同键重发一定被拒」这条硬保证，要等全部节点升级完、再过一个 `DedupeTtl` 之后才成立**。
> 升级过程中：① 旧节点写下的条目没有 `expires`，新节点不会把它判成墓碑，同键重发仍可能被重新执行；
> ② 旧节点可以把新节点写的墓碑 `DEL` 掉（`Forget` 无守卫）。
> 需要「升级期也不双扣」的部署，请先做**一个 `DedupeTtl`（默认 2min）的排空/静默**，或按节点分批并确保
> 每一批之间至少隔一个 `DedupeTtl`，再开始把带幂等令牌的流量切过去。

为什么不等价成「新版本已经安全」：`expires` 是**新写入才有的字段**，Lua 读不到它就只能退回旧语义（按 `state` 判），
这不是保守不保守的问题，而是旧键里根本没有这个信息。所以保证的起点是「全部节点已升级 + 一个窗口」，
而不是「第一台升级完成」。
