# Plan 01 — 可信地基与真实基准

> 覆盖：#1 提交门与截止语义 · #2 真实业务基准 · #3 抽 `NexTs.Hosting` · #4 观测面
> 波次 Wave 0–1｜规模 3–4 周｜前置：无｜下游：Plan 02/03/04 全部依赖本计划的出口判据

---

## 0. 四份计划共用的已确认前提

| 项 | 取值 |
| --- | --- |
| 单服在线峰值 | 5000 |
| 全区 CCU | 20 万（≈ 40 个逻辑服） |
| 单玩家状态体积 | 100 KB |
| 跨服 | 需要（走 Plan 03 的"预留 + 结果回源"，不是现在拆进程） |
| 战斗 | 前后端同一套，前端算完，后端重算校验（Plan 04） |
| 范围 | A 组 8 项 + B 组 11 项全做 |
| 定时器量级 | 见下表（由本计划给出） |

**定时器三层（推荐值，Plan 02 落地）**：

| 层 | 单节点量级 | 存哪 | 精度 | 内容 |
| --- | --- | --- | --- | --- |
| A 玩家业务 | 稳态 15 万，容量 50 万 | Actor 状态内，随状态落库 | ±100ms | 建造完成、行军到达、体力恢复、科技完成、护盾到期 |
| B 系统 | < 200 条 | 独立集合 + 5 字段 cron | ±1s | 每日 5 点重置、活动开关、赛季结算、商店刷新 |
| C 瞬时延迟 | 峰值 5 万在飞 | 纯内存时间轮，不落库 | ms | 战斗结算、战报推送、重连宽限 |

50 万 = 稳态 15 万 × 3 余量，对应 SLG 大地图（每人 5–10 队行军 × 每队 2–3 个节点事件）。
A 必须持久化（崩溃恢复）；B 必须可运维改（改活动不发版）；C 不能落库（量大寿命短）。

**依赖图**：

```
Plan 01 ──> Plan 02 ──> Plan 03
   │            └──────────┘
   └──> Plan 04（战斗内核可立即并行，但结论喂给 Plan 03 的容量）
```

两条跨计划硬约束：
1. Plan 02 的状态分片与 Plan 03 的 outbox **必须同一设计轮**——拆子文档就是改事务边界，不同时做必然出现半成功。
2. Plan 04 的单场重算耗时是 Plan 03 容量估算的输入——40 个逻辑服是按"纯转发"估的，若每场重算 200ms，节点数要重算。

---

## 1. 目标

让这个仓库具备**可测量的能力**，在此之前任何"性能拔高"都是手感：

1. 提交门可信——现在是 flaky，"我验证过了"这句话没有意义。
2. 有贴近卡牌+SLG 形状的基准——现在基线是空 handler + 内存仓储 + 小包。
3. 宿主语义从示例里搬进框架——现在业务仓只能重写一遍。
4. 有观测面——现在 `src` 内 `ILogger` 命中 0、零 Meter、零 ActivitySource。

---

## 2. 完成判据（全部可跑）

| # | 判据 | 命令 | 状态 |
| --- | --- | --- | --- |
| 1 | 自测连跑 30 次全绿；`verify.sh` 连跑 10 次全绿 | `for i in $(seq 30); do ./samples/Server.Host/bin/Debug/net8.0/Server.Host >/dev/null 2>&1 \|\| echo FAIL; done` | ✅ 30/30（`/tmp/run30.log`）、`verify.sh` 10/10 exit=0 |
| 2 | 三传输断言条数一致 | `./scripts/verify.sh` | ✅ 389 / 389 / 389 |
| 3 | `samples/Server.Host` 降到 < 1500 行 | `find samples/Server.Host -name '*.cs' -not -path '*/obj/*' \| xargs cat \| wc -l` | ✅ **291 行** |
| 4 | 基准表产出 5 次 median 的 p50/p99、GC gen0/1/2、Mongo 写放大、Actor 实例数与常驻内存 | `./scripts/bench-cardslg.sh --runs 5` | ✅ 见 §3.2 实测结果 |
| 5 | `/metrics` 能回答三问：最慢 handler、最深 Actor 队列、Mongo 写延迟分位 | 打 `/metrics` 比对基准表 | ✅ `handlers[]` 按 p99 降序 / `maxMailboxDepth` / `persists[]` |
| 6 | 零新增 NuGet（`src/` 全部工程） | `grep -r PackageReference src/` | ✅ 第 9 条架构规则守着 |

架构规则共 9 项（原 6 + `Core 不得引用 Hosting` + `Core 零外部引用` + `src/ 不得新增 NuGet`），扫 `src/` `samples/` `tests/` 共 113 个源文件。

---

## 3. 范围与步骤

### 3.1 #1 提交门与未认证截止语义（P0，先做，1–2 天）

**实测症状**（3 次连跑，2 次失败）：

```text
run1 exit=134  PASS 61  Unhandled exception. System.IO.EndOfStreamException: 连接已关闭
run2 exit=0    PASS 367
run3 exit=134  PASS 61
```

崩溃链固定：`samples/Server.Host/FrameClient.cs:85` ← `FrameClient.cs:97` ← `SelfTestConnectionDeadlines.cs:77` ← `:91` ← `Program.cs:776`。
`[42]` 的前两条 ASSERT 都 PASS，挂在**名额归还后的重新登录**——`real` 连接的登录请求发出、响应回来前被服务端关掉。

**两处改动**：

① 测试侧（`samples/Server.Host/SelfTestConnectionDeadlines.cs:30-33,76,80-86`）
- `UnauthenticatedTimeout = 400ms` + `Task.Delay(1500)` 是"用真等待测时序"。
- 仓库已有 `IClock` 注入与 `internal SweepDeadlines(DateTimeOffset now)`（`src/NexTs.Core/Server/ServerHost.cs:342-344`），**这个用例漏用了现成工具**。改成直接推进时钟，删掉全部 `Task.Delay`。
- `Cred("slot-back")` 走真实 PBKDF2（`samples/Server.Host/DemoAccounts.cs:22` `Iterations = 210_000`，`Derive` 每次新盐约 33ms，一次登录约 2 次 ≈ 66ms）。测试复用预建账号，别在计时窗口里算哈希。

② 服务端侧（`src/NexTs.Core/Server/ServerHost.cs:352-356`）——**这条比修测试值钱**
- 现判据：`now.UtcDateTime - session.CreatedUtc >= UnauthenticatedTimeout`，只看**连接年龄**。
- 改判据：**无进展时长**。`Session` 增 `InFlightSince`，handler 进入置位、出口清除（含异常路径），扫描器看到"有在飞请求"就不杀。
- 理由：生产上把 `UnauthenticatedTimeout` 调到 3–5s 只是把概率降低。真实语义是"这条连接在等认证"——如果它的首包**正在处理**（PBKDF2 抖动、DB 慢查询），杀它就是玩家看到登录无响应，这是最难查的一类线上问题。

**风险**：② 改的是语义，`[42]` 的判据要同步改；`InFlightSince` 必须覆盖所有 handler 出口，漏一条就是新的泄漏点。

**先做一个判定实验**：把 `UnauthenticatedTimeout` 临时调到 5s 跑 30 次。若 flaky 消失，则根因确认为此（当前为 `推断`）；若仍 flaky，说明还有第二个竞争源，继续查再改语义。

### 3.2 #2 真实业务基准（P1，3–5 天）

新工程 `samples/Bench.CardSlg`：
- Luban 真表（背包/道具/任务）走 `Next.Server.Config` 同款加载路径，不 mock。
- `PlayerState` 调到 **100 KB**（100 个道具条目 + 20 队部队 + 30 个定时器）。
- **真 Mongo**，不是 `InMemoryStateRepository`——写放大是这个基准的核心指标。
- 真实 handler 组合：登录 → 拉主城 → 行军下达 → 结算 → 邮件拉取。
- 负载：**5000 msg/s × 2 万 actor 稳态**，可配。

输出进 `README` 性能表，替换现有"8.6 万 msg/s / 829B 每帧"那组空负载数字（保留作为"传输天花板"参照，标注清楚两组的差别）。

**这条是 Plan 02/03 的决策输入**——没有它就不该动架构。

#### 已落地（实测，与计划原文的两处偏差）

工程已建并跑通：`samples/Bench.CardSlg`（8 个源文件 + `scripts/bench-cardslg.sh`），契约新增 8 条消息（`CitySnapshotReq/Res`、`MarchOrderReq/Res`、`MarchSettleReq/Res`、`MailPullReq/Res`，Demo 号段 18007–18014）。

**偏差 1：真表走条件编译而不是硬引用。** `BenchCatalog.ItemIds` 在 `-p:BenchRealConfig=true` 时读 `Next.Server.Config.ConfigTables`，默认用合成目录并在报告里**打印数据源**。理由：跨仓 `ProjectReference` 会让本仓 `verify.sh` 依赖 `../next` 存在，等于把「框架仓可独立验证」换成「必须同时检出两个仓」。下面这组数字因此是**合成道具 id + 真实状态形状**。

**偏差 2：100 KB 目标按 JSON 估算，实测 BSON 143 KB。** BSON 会存字段名，同形状下比 JSON 大 40%。报告里的「状态文档均 143.3 KB」是实测值，判据应按它算。

#### 实测结果（5 轮中位数，`./scripts/bench-cardslg.sh --runs 5 --actors 2000 --rate 5000 --seconds 30`）

| 指标 | 中位数 | 范围 |
| --- | --- | --- |
| 吞吐 | 4444 msg/s | 4310–4531 |
| 延迟 p50 / p99 | 0.58 / 11.85 ms | p99 11.2–15.4 |
| 落库吞吐 | **109.12 MB/s** | 107.1–109.2 |
| 落库 / actor / 5s | **270.69 KB** | 265.7–270.9 |
| 服务端分配 / 帧 | 28136 B | 27890–28517 |
| 常驻内存 | 739 MB | 736–760 |
| GC gen2 | 1 | 1–3 |

判据 `<5KB 每 actor 每 5s` → 实测 **270 KB，超 54 倍**。按 5000 在线线性外推 = **约 273 MB/s** 落库吞吐，是 Plan 02 目标（`<10 MB/s`）的 27 倍。这张表就是 Plan 02 的立项依据。

参照组（同条件、内存仓储）：落库 89 MB/s、每帧分配 48.9 KB、吞吐 3746 msg/s——说明慢的不是 Mongo，是「每次落库搬整个文档」这个形状本身。

#### 跑基准时踩到的两个真缺陷（已修）

1. **`ActorBase.OnActivateAsync` 是虚方法且里面就做状态加载**。派生类 override 时忘了 `base.OnActivateAsync(ct)` → State 永远停在 `new TState()` 的空对象，落库照常写、读回来是全空，而且**任何一层都不报错**。基准首跑就是这么挂的（`DivideByZeroException` 除的是空 Troops.Count）。已改成：加载逻辑收进私有 `ActivateStateAsync`，派生类钩子改名 `OnActivatedAsync`（状态就绪后才调）。这样忘调 base 不再可能——编译器直接不给 override。
2. **`Dictionary<int,T>` 写不进 BSON**。内存仓储（JSON）能存，换 `MongoStateRepository` 就在写盘那一刻抛 `BsonSerializationException: When using DictionaryRepresentation.Document key values must serialize as strings`。真实状态里「任务进度」「兵种数量」最容易这么写。**留给 Plan 02 #5**：状态形状约束要落在仓储契约上（编译期或至少启动自检），不能等运行期第一笔写才炸。

基准侧还修了两个测量错误：`ServerCounters.BytesPerFrame` 是「进程启动至今 ÷ 帧数」，直接读会把启动期开销摊进来，必须取稳态窗口差分；压测客户端与被测服务同进程，GC 统计要把两边分开（服务端每帧分配改取计数器差分）。

### 3.3 #3 抽 `NexTs.Hosting`（P1，5–8 天）

现状：`samples/Server.Host` **39 文件 / 7323 行**，其中 `Program.cs` 1172 行，启动、三段停机、摘流、`/healthz`、TLS、自测全在里面。业务仓 `next/Server/Host` 只能重写一遍。

新 `src/NexTs.Hosting`（只做装配 + 生命周期 + 端点，**零业务**）：
- 启动/停机编排：把 `ServerHost` 的三段停机（`BeginDraining()` → 观察窗 → `StopAsync()`）与 `PosixSignalRegistration`/`Console.CancelKeyPress` 收进来。
- `/healthz`（就绪/存活）与 `/metrics`：现在 `samples/Server.Host/HealthProbe.cs` 里，框架读不到。
- TLS 装配：`TlsServerOptions` 已在框架里，注入逻辑在 `Program.cs:189-203`，搬上来。
- 配置读取：改成"宿主给一份 `ServerOptions`，框架不读环境变量"。

`samples/Server.Host` 瘦身到 < 1500 行，自测按切片移到 `tests/`（仍用 console + 退出码，**仍不引入 xUnit**——理由见 `next/Server/Tests/Next.Server.Tests.csproj` 的注释，根因不是框架）。

`tools/check_arch.py` 加一条：`NexTs.Core` 不得引用 `NexTs.Hosting`（现在 6 条规则，加第 7 条）。

### 3.4 #4 观测面（P1，4–6 天，依赖 3.3）

新 `src/NexTs.Diagnostics`，**只用 BCL**（`System.Diagnostics.DiagnosticSource` 在 BCL 内）：
- `ActivitySource "NexTs"`：frame 收包 → 路由 → handler → actor 投递 → 落库，一条链。
- `Meter "NexTs"`：handler 耗时直方图（按 MsgId 维度）、Actor 邮箱深度、落库延迟、在飞 RPC 数、限速/踢人/慢消费者计数。
- 日志：`ILogSink` 接口，宿主决定接 Console/OTLP。**不推翻** `ServerHost` 已有的 `Error`/`Notice` 双通道语义（`Error`=程序缺陷、`Notice`=预期内拒绝），只加"谁消费"。

对标：MagicOnion 有 Meter 4 个 instrument 但**无 ActivitySource**；GeekServer 只有 NLog。这块做完 NexTs 在这条轴上是领先的。

---

## 4. 规模与风险

| 项 | 规模 | 主要风险 |
| --- | --- | --- |
| #1 | S / 1–2 天 | 语义改动波及 `[42]` 判据；`InFlightSince` 漏出口 |
| #2 | M / 3–5 天 | 基准写得太像 demo 又失真；Mongo 单机成为瓶颈而误判服务端 |
| #3 | M / 5–8 天 | 停产逻辑搬家时改坏退出码语义（0=排空完成、2=排空超时） |
| #4 | M / 4–6 天 | 为了指标把热路径搞慢；`Meter` 在 AOT 下的可用性要验 |

**出口判断**：判据 1–6 全绿才进入 Plan 02。带上"基准数字表"和"示例 < 1500 行"两个证据，否则 Plan 02 的容量目标无从校验。
