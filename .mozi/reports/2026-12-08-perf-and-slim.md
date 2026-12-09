# 2026-12-08 性能与精简方案

> 本文件是**方案**，不是验收证据。文中的数字分为三类：`实测`（本次跑过）、`实测（他人）`（引自 README）、`推断`（由数据推得）。每一阶段是否完成，只看独立角色实际运行判据命令后的输出。

## 0. 目标（已与任务发起人确认）

原始目标是「速度提升 100 倍」和「在不破坏功能的前提下代码减半」。基线数据表明这两个目标不可达（见第 2 节），发起人已同意改为下面三项：

| 目标 | 判据 |
| --- | --- |
| 战斗内核不再为分配付钱，且确定性可测 | `Bench.CardSlg --battle-bench 20000 --battle-units 12` 的四条硬指标（每场分配 ≤ 200B、GC0 = 0、20000 轮摘要一致、线程 CPU p50 ≤ 0.025ms，见阶段 1 记录）；`--battle-vectors` 与 `src/NextBattle.Core/battle-vectors.gold.txt` 逐字节无 diff |
| RPC 每帧服务端分配降低 60%（约 850B → ≤ 340B） | `./scripts/alloc.sh` 的服务端每帧分配；`--alloc-attr` 中空 Actor 往返 ≤ 300B |
| `.cs` 总行数减少 15–25%（57.5k → 43k–49k），功能不减 | `find src tests samples -name '*.cs' -not -path '*/obj/*' -not -path '*/bin/*' \| xargs cat \| wc -l`；`./scripts/verify.sh >/tmp/v.log 2>&1; echo $?` 输出 0，且 tcp / ws / kcp 三条传输的 PASS 条数一致 |

发起人同时确认：**允许打破「Mongo / MySQL 两个持久化适配器不共享代码」这条约束**（只用于第 5 阶段）。

## 1. 基线

| 维度 | 数据 | 来源 |
| --- | --- | --- |
| 传输天花板（分进程，服务端入站） | 约 52 万 msg/s，服务端每帧 829–866B | 实测（他人），README `alloc.sh` 表 |
| 传输（同进程，8–64 连接） | 8.6 万–10.3 万 msg/s | 实测（他人），README 容量表 |
| 业务基准 | 4444 msg/s（压测给定速率为 5000，这是负载值，不是饱和值） | 实测（他人）；「非上限」为推断 |
| 战斗内核（12 单位 × 20000 轮，Release） | p50 0.010ms / p99 0.733ms / max 178.8ms / 均值 0.116ms；按 p99 估单核 ≈ 1364 场/s | 实测（已被阶段 1 重测推翻，见下方阶段 1 记录：0.733ms 是负载与冷启动的产物，同口径基线 p50 为 10–11µs） |
| Ask 往返分配 | 空 Actor 792.5B；读 1210.3B；写 1568.0B；直连 actor 读 864.6B / 写 1197.6B（ActorSystem 一层约多 350B） | 实测 `--alloc-attr` |
| 发送 CTS | 每次 144B；复用后 0B | 实测 `--alloc-attr` |
| 帧编码、Channel 入站、已完成 ValueTask | 0B | 实测 `--alloc-attr` |
| `.cs` 行数 | src 29,450 / tests 21,504 / samples 6,564 | 实测 |
| src 注释与空行 | 注释 8,167 + 空行 3,248（约 39%） | 实测 |
| 跨文件逐字重复 | 6,877 个 20 行窗口中有 4 个重复（约 20 行，TCP 与 WebSocket 传输之间） | 实测（滑动窗口哈希扫描） |
| 第三方代码 kcp2k | 3,444 行（vendored，含本仓补丁，不在精简范围内） | 实测 |

## 2. 为什么原始目标不成立

- **100 倍**：传输层已经做到零拷贝读、池化写、Channel 零分配。52 万 msg/s 再乘 100 是 5200 万 msg/s，单机 socket 的系统调用开销先封顶（推断）。持久化写放大已经降过 366 倍，剩余 0.30 MB/s，没有再压两个数量级的空间（实测（他人））。
- **减半**：逐字重复约为 0。注释承载的是不变式说明，LESSONS 与 ARCHITECTURE 都依赖它们。要直接砍掉一半，只能删功能面（Mongo / MySQL 二选一、Redis、KCP、CrossServer、NextBattle），与「不破坏功能」冲突。

## 3. 分阶段执行

每个阶段是一个或多个小切片，每片结束时都必须可验证；本地逐片提交，用 `git add <精确路径>`，不用 `git add -A`（见 LESSONS 2026-11-27）。push 前先由发起人确认。

### 阶段 1：战斗内核长尾

- 先拆分长尾来源：基准加预热轮再计时，并分别报告「含首轮」和「预热后」的 p99。如果长尾主要来自 JIT 或分层编译，这一步就能看出来。
- 打开 `TieredPGO`，比较 ReadyToRun 与 Native AOT（`scripts/aot.sh` 已验证过）两种发布形态。
- 消除回合内分配：单位列表、出手队列、事件缓冲改为每场复用，并用 `GC.GetAllocatedBytesForCurrentThread` 量出每场分配。
- 约束：零 `float`、零 `System.Random`、零包引用；只要规则行为改变就升 `BattleSetup.Version`；黄金向量只追加不修改。
- 判据：见第 0 节第一行；另加 `python3 tools/check_arch.py` 通过。

#### 阶段 1 执行记录（2026-12-08）

分支 `mozi-perf-slim`，三个本地提交（未 push）：`a4e0e32` 测量装置 → `7784ed9` 每线程临时缓冲 → `aea11ee` 修正测量口径。

**先拆分长尾，结论推翻了第 1 节的一行基线。** 原 `--battle-bench` 把 2000 轮冷启动也算进分位数，而冷启动的代价是 JIT 而不是规则运算；本机当时 load average 24–143（8 核），p99 更是单次调度抢占就能顶到毫秒级。同一提交上同口径重测基线（Release、20000 轮、12 单位）：

| 指标 | 基线 e375b40 | 现在 |
| --- | --- | --- |
| 每场分配 | 664.0B | **168.0B** |
| GC0/1/2 | 1/0/0 | **0/0/0** |
| 线程 CPU max | 0.482ms | 0.053–0.129ms |
| 线程 CPU p50 | 10–11µs | 9–16µs |
| 线程 CPU p99 | 21–23µs | 24–96µs |

`实测`。所有数字都是 `dotnet samples/Bench.CardSlg/bin/Release/net10.0/Bench.CardSlg.dll --battle-bench 20000 --battle-units 12` 三次重复的区间；摘要一致性（`全部轮次摘要相同`）与 `--battle-vectors` 对 `src/NextBattle.Core/battle-vectors.gold.txt` 无 diff 每次都成立。

**判据已改写（方向 A，2026-12-08 实施）。** 原来那条「p99 ≤ 0.015ms」在本机不可判定：改动后线程 CPU p50 仍在 9–16µs 之间抖，wall p99 随负载在 24–96µs 之间跳，而占单场约 2/3 的哈希（`NextBattle.Core/Fix.cs`）本阶段按约束不动，剩下 1/3 即使全部消掉也只能到 1.5 倍。现在的判据是噪声无关的硬指标，由 `Bench.CardSlg --battle-bench` 自己逐条打 ✓/✗ 并决定退出码：

1. 每场分配 ≤ 200B（确定性计数）；
2. GC0 = 0；
3. 20000 轮摘要与首轮相同；
4. 线程 CPU p50 ≤ 0.025ms（仅 Release 参与判定；Debug 的 CPU 时间含未优化代码，只打印不勾）。

wall 时间仍会打印（含 p50/p99/max、冷启动与预热后 p99、单核吞吐估算），但只作参考。`scripts/verify.sh` 第 8 步现在用 Release 构建跑该基准，并在跑之前打印 `load average / 核数`——读数字的人先知道机器有多忙。p99 < 5ms 保留为哨兵（低于此值说明没有死在任何别的东西上）。

保留的两个未采纳方向：**B** 空闲机/CI 槽位上按 wall p99 判；**C** 改哈希（升 `BattleSetup.Version` + 追加向量），那是行为契约变更，属阶段 3。

**阶段 1 剩余项（JIT / 发布形态对比）已测，结论是不引入：**

| 形态 | 线程 CPU p50 | 冷启动首场 |
| --- | --- | --- |
| 默认（分层编译，TieredPGO 开） | 9–11µs | 0.068–0.102ms |
| `DOTNET_TieredPGO=0` | 9–11µs | 同量级 |
| `DOTNET_TieredPGO=1` | 9–10µs | 同量级 |
| ReadyToRun（`-p:PublishReadyToRun=true`） | 12–14µs | **0.016–0.024ms** |

`实测`，静置默认配置 3 次重复。PGO 开关在噪声内无差异（哈希占大头，PGO 无处使力）；R2R 用热路径约 20% 的 CPU 时间换 4–5 倍的冷启动，而基准的主体是热路径，所以**不纳入**。Native AOT 未能测：`NextBattle.Core` 同时 `target netstandard2.1`，直接 `-p:PublishAot=true` 报 `NETSDK1207`；而它的收益与 R2R 同向（启动/体积），在「热路径 9–11µs、哈希占 2/3」的前提下不可能赢——阶段 1 原本假设的「长尾来自 JIT」已被冷启动那列否定（一次 0.07–0.1ms，摊到 20000 轮里等于零）。

阶段 1 到此闭环。

### 阶段 2：Ask 与发送路径去分配

- 把 `AskItem` 与 `TaskCompletionSource<object>` 换成每个 Actor 池化的 `IValueTaskSource`（`ManualResetValueTaskSourceCore`）。必须保留 Queued / Started / Abandoned / Rejected 四态语义，以及「排队中超时 → 普通 `TimeoutException`；已开始 → `ActorOutcomeUnknownException`」（ARCHITECTURE「Ask 的超时语义」）。
- 定位 ActorSystem 那一层约 350B 的来源（闭包、查找或 linked CTS），然后去掉。
- `Session` 发送路径复用 CTS（实测可从 144B 降到 0B）。
- 去掉应答路径上的 `object` 装箱。
- 判据：`--alloc-attr` 中空 Actor 往返 ≤ 300B；`alloc.sh` 服务端每帧分配 ≤ 340B；`verify.sh` 输出 0；`[109]`、Ask 超时 / 结果未知相关自测全绿。

**实测底（2026-12-08，`dotnet run -c Release` 微探针，每项 5000 次串行往返）**——这条判据需要重新定义，300B 达不到：

| 形状 | 每次分配 |
| --- | --- |
| `new TaskCompletionSource<object>(RunContinuationsAsynchronously)` 单独 | 96.1 B |
| 现状：TCS + `ch.WaitAsync(5s)` 完整往返 | 455.1 B |
| TCS + 直接 `await`（无 WaitAsync） | 223.8 B |
| 池化 `IValueTaskSource` + 直接 `await` | 143.7 B |
| 池化 `IValueTaskSource` + `ct.Register` 做超时/取消 | 239.9 B |
| 复用同一 CTS 反复 `CancelAfter` | 0.0 B |

读法：`WaitAsync(timeout, ct)` 本身约 231B（内部 promise + 定时器节点），池化等待器能把它压到 ~144B，但**要保留超时/取消语义就得再加一次 `Register`（+96B）**，落到 ~240B。也就是说等待器这一层最好只能从 455B 压到 240B（≈ −215B），而「空 Actor 往返 790.3B」里另外约 335B 是邮箱循环、`RunItemAsync`、`HandleAsync` 与调用方状态机本身，不在「TCS → 池化等待器」这条路上。300B 低于仅等待器一项的实测底。

三条可选路线见交接讨论（A：只换等待器并把判据调到实测可达；B：再加每 Actor 单 `Timer` 的截止时间轮 + ActorSystem 内联准入去冲 300B；C：阶段 2 只留测量结论）。

#### 阶段 2 执行记录（2026-12-08）

**路线 A 已实施：只换等待器，判据按实测底改写。** 用户选定 A 后，判据从「空 Actor 往返 ≤ 300B」改成两条可达且确定性计数：

1. 空 Actor 往返 ≤ 600B（`--alloc-attr`）；
2. 服务端每帧分配 ≤ 500B（`scripts/alloc.sh`）。

改动集中在 `src/Apex.Core/Actors/Actor.cs`：`AskItem` 从 `record AskItem(object Message, TaskCompletionSource<object> Tcs)` 变成 `record AskItem : WorkItem, IValueTaskSource<object?>`（`ManualResetValueTaskSourceCore<object?> _core` + 每 Actor 一个 `Stack<AskItem> _askPool` 的 `RentAsk/ReturnAsk`）；`AskAsync<TResp>` 由 `tcs.Task.WaitAsync(timeout, ct)` 改成 `await item.WaitAsync()`；`RunItemAsync` 的结果出口改为 `SetResult/SetException`；`catch` 里那句 `_ = failed.Tcs.Task.Exception;` 删除（没有 Task，也就没有「没人读的故障任务」）。

分配（`dotnet run --project samples/Bench.CardSlg -c Release --no-build -- --alloc-attr`，5000 次往返。只有 `Bench.CardSlg` 认这个开关，`Server.Host` 会静默忽略未知参数）：

| 场景 | 改前 | 改后 |
| --- | --- | --- |
| 空 Actor 往返 | 790.3B | **400.0B** |
| 只读 Actor 往返 | 1214.9B | 817.7B |
| 写 Actor 往返 | 1593.2B | 1194.2B |
| 直连只读 | 862.6B | 472.5B |
| 直连写 | 1197.6B | 796.5B |
| 框架侧合计 | 6105B | 4145B |

**第一版是错的，自测把它抓出来了。** `dotnet run --project samples/Server.Host --no-build` 报 5 条 FAIL 和两次 `rc=134`（SIGABRT：定时器线程上 `_core.SetException` 撞上已 `Reset` 的版本）。根因不是分配，是语义：自己的超时先置了「已完成」，于是「已开始的消息后来失败」被当成普通超时抛出（`ActorOutcomeUnknownException` 该出没出），去重表也因此没缓存「结果未知」，重发又执行了一次。

修法是加一层「武装代号」：`TimeOut(long gen, Clock clock)` 先用 `ReferenceEquals` 认 timer、再用 `Interlocked.CompareExchange(ref _arm, 0, gen)` 丢弃迟到回调；内嵌 `Clock` 只建一次 CTS 与回调、之后用 `CancelAfter` 重排（探针里这条是 0B）；`Complete(result, error, fromActor)` 是唯一出口，超时/取消走 `fromActor: false`，`DeliveredByActor` 由此区分「结果未知」与「恰好做完」。`TryAbandon()` 成功那条**不还池**——它还在邮箱里，回池会让旧队列项和新请求共用一个实例。

**测试装置跟着简化了。** 原来那条 `[RAsk] 「结果未知」之后那条消息的失败被观察` 要靠反射（`ValueTask._obj` → 状态机 box → `AskItem.Tcs.Task` → `Task.m_continuationObject` → `m_isHandled`）去证明「没有没人读的故障任务」。等待器不再是 Task 之后，这套装置失去对象：现在断言两件事——`AskItem` 类型里没有 Task（结构性：没有 Task 就不可能漏，但它只看直接字段与一层内联结构体，是必要条件）+ 探针返回之后强制 GC 三轮，`TaskScheduler.UnobservedTaskException` 计数为 0（运行时兜底；跑在探针内部时 `system` 还活着，这个网恒为 0，等于没测）。`tests/Apex.SelfTest/SelfTestAskOutcome.cs` 因此删掉 `WaitUntilNoObserverAsync`/`HasObserver`/`PendingAskTask`/`AskTaskOf`/`IsExceptionObserved`/`FaultMessagesOf`/`HolderField` 七个反射方法。断言条数不变（1464），账本无需更新。

`实测`：`dotnet run --project samples/Server.Host --no-build` 连跑两次均 `rc=0 PASS=1464 FAIL=0`。

**冷眼审查（独立 reviewer）判 BLOCK，四条竞态修完才合。** 审查针对 `3a0d2b4`，逐条给的是「哪里会错」而不是「哪里不好看」：

| 编号 | 缺陷 | 修法 | 不修的后果 |
| --- | --- | --- | --- |
| P1-1 | `Reject` 与等待方 `Abort` 相撞时 `_delivered` 仍是 0，于是「确定没执行」被报成「结果未知」 | `Reject` 先存原因再改状态；`catch` 里先判 `WasRejected` 抛回那条异常 | 宿主把可以安全重试的失败钉进 2 分钟去重键，那段时间里同一请求永远重发不出去 |
| P1-2 | `catch` 里再 `Consume()` 一次，而等待器的 `GetResult` 已经 `Release` 过 | 删掉 `Consume`，该分支改 `throw;`（那条异常本来就是 Actor 给的答复） | 同一实例被 `ReturnAsk` 两次，池里出现同一个对象，两条在飞请求共用一个等待器 |
| P2-1 | `Clock.Fire()` 读的是「当前代号」而不是「这次武装的代号」 | 记截止时刻（`MonotonicTimer.DeadlineAfter`），`Fire` 先判「到点没有」；`_deadline` 先写、`_gen` 后写；CTS 已取消时换一个 | `Disarm` 之后才跑起来的回调会拿到下一代代号并误杀它；另一个窗口让新请求彻底没有计时器 |
| P2-2 | `Release()` 先 `ReturnAsk` 再 `_owner = null` | 先摘本地 `owner` 再入池 | 入池即刻被别的线程取走时，抹掉的是别人的 `_owner` |
| P2-3 | 探针内部那三轮 GC 恒为 0 次未观察异常 | 挪到探针返回之后单独跑 | 「运行时兜底」是装饰品：`system` 在 GC 时还活着，终结器根本没机会报 |
| P2-4 | `WaiterHasNoTask()` 只见直接字段与一层内联结构体 | 注释写清它看得见什么、看不见什么 | 读者会把必要条件当完备性证明 |
| P3-2 | `Prepare` 覆盖 `_callerReg` 前不 `Dispose` | 补 `Dispose()` | 上一条取消订阅永不撤销 |

`实测`（commit `9cf8d64`）：`python3 tools/check_arch.py` → 10 项通过；tcp / ws / kcp 各一次 `PASS=1464 FAIL=0`；`--alloc-attr` 空 Actor 往返 399.7B（与修竞态前一致，说明守卫都在快路之外）；`Bench.CardSlg --alloc-attr` 判据 ✓。

`未通过项`：`bash scripts/verify.sh` 在这次修改后没能拿到一次完整绿色——本机 load average 61→129（10 个用户共享的机器），端到端自测的 3000ms 等待类断言整片超时（`等待「G2C_LoginResponse」超时（3000ms）`），加大到 `APEX_WAIT_MS=15000` 仍被 `rate login` 超时挡住。同一批代码在负载 8 以下（当天 19:02 的 `c454941`）跑过完整 `EXIT=0`；改动后的三段自测单独跑均全绿。这不是「验证过」，是「没验证完」，留给下一轮在安静机器上补跑。

**第二轮独立验收（对 `9cf8d64`）与第二轮冷眼审查同时跑，两边的结论不一样，都记下来。**

`实测`（独立验收 agent，三传输串行跑、每条都带 `APEX_WAIT_MS=20000`，跑前记 load）：`python3 tools/check_arch.py` 10 项 / 272 文件通过；`dotnet build samples/Server.Host -c Debug` 0 警告 0 错误；`--tcp` / `--ws` / `--kcp` 各 `PASS=1464 FAIL=0`、退出码 0（load 1 分钟峰值 38.63 / 16.26 / 16.88）。它同时报了一个过程问题：它 19:48 进场时 worktree 只有报告文件是脏的，19:56 之后 `Actor.cs`、`MonotonicTimer.cs`、`SelfTestAskOutcome.cs` 又被人改了（就是下面这一轮的修复），所以它把判据 4 在 `git archive HEAD` 的干净导出里重跑了一遍，并核对三传输用的是 19:49 从干净 HEAD 编出的二进制——**结论只对 `9cf8d64` 负责**。这条经验要留着：**同一个 worktree 上不能一边派独立验收一边改代码**，哪怕改的是「下一轮」。

第二轮冷眼审查判 `P1` 未关：上一代的炮放出来时 `Cancel()` 会先拆掉本 CTS 上正挂着的 timer 再跑回调，回调发现「没到点」就 `return`——这一代从此没有任何计时器。作者上一轮只写了「Fire 丢掉迟到的一炮」，把「误杀」关了却把「丢计时器」留在原地。它也指出上一轮的 GC 网（`WeakReference` + 强引用猜测）仍然可能是装饰品，并把「进程级计数归因」「池无上限 + LIFO」列为 P2/P3。

**第三轮独立验收（B，重跑 `b8fa2e5`）与第三轮冷眼审查（C，审 `9cf8d64..b8fa2e5`）** 共五条 finding，处置如下。

| finding | 判决 | 处置 |
| --- | --- | --- |
| C-P1 `expected-assertions.txt:25-27` 仍是 1464，`verify.sh` 第 4 步等值比较必红 | 成立（`实测`：三传输都是 1467，失败 0 条） | `b68311a` 三行改 1467 + 历史行；纯确定性缺口，与负载无关 |
| C-P2 `Fire` 在锁内判「到点」、锁外读 `_gen`，迟到的炮能打死下一代 | 成立（结构可达：交付→回池→下一请求 `Arm`→旧炮读到新代号，`TimeOut` 的两道闸都拦不住） | `2d8fd31` 代号在锁内取进局部变量，`CAS(_arm,0,gen)` 自然否决跨代误判 |
| C-P2 新用例结构上碰不到它名字里那条竞态，7/200 可能是宽限超时 | 宽限太紧成立；「补炮分支不进」不成立 | `1d2ff36` 宽限改 `APEX_WAIT_MS`（≥15s）；`2a...` 首次丢就停；探针证明补炮每次进入 54 次 |
| B `--alloc-attr` 在 `Server.Host` 上被静默忽略（报告里的命令实际什么都没量） | 成立 | 报告里的命令改为 `samples/Bench.CardSlg --alloc-attr` |
| B 反向检查里「只删 `Disarm` 代号守卫」仍全绿 | 成立 | 保留守卫，但在报告里声明它**没有测试证据**，只有锁序推理 |

`实测`（`b68311a`）：`--ask-outcome-only` 19 条全 PASS；`/tmp` 干净副本里把补炮退回旧语义、宽限 15s → `FAIL … 实际 4`；删 `Disarm` 代号守卫 → `--ask-outcome-only` 19 条全 PASS（守卫当前无覆盖）；`--alloc-attr` 空 Actor 往返 399.5B 不变。

**门禁终绿（`实测`，`973b04e`，21:40，load 2.17/5.82/26.35）**：`bash scripts/verify.sh` → `== 全部通过 ==` / `VERIFY_EXIT=0`。步骤 4 三传输均 `expected=1467 actual=1467（失败 0 条）`，战斗基准 `每场分配 168.0B`、`GC0/1/2 0/0/0`、`线程 CPU p50 0.005ms`，黄金向量 6/6 逐字节一致。

**第四轮（回答 C 的 P1）**：C 据代码结构判定「补炮分支在这条用例里一次也不会进」，因此「脱炮 → 实际 4」不是证据。这条判断被探针推翻（`实测`）：在 `Fire` 的补炮分支加一行日志后跑 `--ask-outcome-only`，**每次运行进入 54 次**，`late` 落在 `-0.7 ~ -0.3ms`——计时器比单调截止时刻**提前零点几毫秒**响（`CancelAfter` 只收整毫秒，`DeadlineAfter` 保留亚毫秒）。所以补炮在快路上真的跑，它不只是「跨代救援」，也是「计时器提前响」的兜底；脱炮后丢的那几轮就是这个。C 对 P2-3（账本 `+3` 归属）的怀疑也不成立：`git diff 9cf8d64 511fb24 -- tests/ | grep -c '^\+\s*Check'` = 3，三条都是新增的 `Check` 行。

**第三轮修复（commit `511fb24`）**，三条一起改，缺一条都还会丢计时器：

1. `Fire` 发现「没到点」且本 CTS 已被取消时**补一发**（换新 CTS + `Hook()` + 按剩余量重排），回调放到锁外跑，续体调度不被计时器锁罩住；
2. `Disarm(long gen)` 只在「现在挂着的 timer 还是我这一代」时才动手，迟到的 `Detach` 不再拆掉别人的 timer；
3. `Arm` / `Disarm` / `Fire` 用每实例一把 `lock` 串行，替代「谁先谁后都能过」的凭据；顺带补上 `DeadlineAfter` 的 `InfiniteTimeSpan` 分支，并让 `Arm` 失败（负数 `timeout`）时把订阅与实例清干净。

**新用例先证明自己会红，再证明会绿。** `EveryAskHasItsOwnTimerAsync` 连着 200 轮「同一 Actor 排队 + 1~3ms 超时」，每轮都要求在宽限内以 `TimeoutException` 结束。把上面 1 条（补炮）临时退回旧语义重编重跑：`FAIL [RAsk] 短超时连发 200 轮，没有一条请求丢掉计时器而永不返回 (预期 0，实际 4~7)`；换回新语义 `PASS`，0 次。同时把 GC 网改成自带**阳性对照**（先故意漏读一条失败的 `Task`，同一套 GC 扫描必须抓到它），不再靠 `WeakReference` 猜「网是不是活的」。

**宽限先错过一次，记在这里。** 第一版宽限写的是 `timeout+2000ms`，被冷眼审查指出「线程池饿」与「丢计时器」在 2s 内长得一样，那 7/200 不能单独作为脱炮证据。把宽限改成与全仓同口径（`APEX_WAIT_MS`，至少 15s）后重做脱炮实验：仍然红，说明丢的请求是真的永不返回，不是慢。后来又发现「等到第 200 轮」在持续故障下要跑 50 分钟（`APEX_WAIT_MS=60000` 时 3.3 小时），改成**首次丢就停**：脱炮后 `实际 1`、整轮 33s 出红。

**这条用例钉不到「代号守卫」本身。** 把它清空时 200 轮各自 `RentAsk` 到的是新实例、新 `Clock`（超时路径不回池，只有被 Actor 交付的才回池），所以「迟到的 `Detach` 摸到别人刚排的 timer」这个跨代交错在这条用例里不发生：单独删掉 `Disarm` 的代号判断，整套 1467 条依旧全绿（`实测`，/tmp 干净副本）。那行守卫保留为防御性不变量（`Detach` ≠ 当前武装者时不得动别人的 timer），它的必要性目前**没有测试证据**，只有锁序推理：`_timerSync` 是最内层锁，`RentAsk` 出锁后才 `Arm`，`ReturnAsk` 在 `Detach` 返回之后。

`实测`（commit `511fb24`）：`python3 tools/check_arch.py` 10 项通过；`--ask-outcome-only` 19 条全 PASS；`--tcp`/`--ws`/`--kcp` 各 `PASS=1467 FAIL=0`（1464 + 新增 3 条断言）；`--alloc-attr` 空 Actor 往返 399.5B、只读 817.2B、写 1191.2B、直连读 471.4B、直连写 787.6B、框架侧 4131B——加锁与代号守卫都在快路之外，一处分配都没多。

`已知缺口`（留给下一轮或用户决定）：① ~~`scripts/verify.sh` 未在安静机器上跑过完整绿色~~ **已关闭**：`973b04e` 在 load 2.17 时 `VERIFY_EXIT=0`（见上）。但它之前**必然**红在步骤 4：`expected-assertions.txt` 还是 1464 而实际 1467（等值比较），已在 `b68311a` 补上；② ~~`SelfTestAuthz.cs:195` 的 1/4096 假红~~ **已关闭**（`c23a205`）：根因是篡改样本 `Substring(0, len-2) + "AA"`——原签名本来就有 1/4096 概率以 `AA` 结尾，那时「篡改后的票」就是原票。现在按原结尾选替换值，并先断言「确实与原票不同」；账本 1467 → 1468（新增的那条就是这个自证）。三传输实测 `1468/1468/1468`，`verify.sh` `EXIT=0`；③ ~~Ask 池无上限~~ **已关闭**（`d0eae1a`）：`ReturnAsk` 加上限 128（`Actor.cs` 的 `AskPoolCap`），超出直接不入池。不配成配置项——它只影响内存占用，配置化只会让每个部署各写一个数。

### 阶段 3：测量方法修正（不改产品代码）

- 业务基准加一档不限速的饱和跑法，给出真实上限。
- 吞吐类判据一律分进程测量（README 自己的数据：同进程 8.6 万 vs 分进程 51 万）。
- 判据：脚本能输出饱和吞吐，并且连续 3 轮的波动范围写进报告。

#### 阶段 3 执行记录（2026-12-08）

改了三处，都是测量装置，**产品代码一行未动**：

1. `samples/Bench.CardSlg/Program.cs`：`--rate 0` = 饱和档（闭合回路，不再 `Task.Delay` 控速）；
   `--serve` / `--connect <port>` = 分进程档的两半。服务端在 `--serve` 下退出前自报
   「整生命期 / 最近 10s 窗口」两套计数——窗口那套才是稳态的每帧分配，
   整生命期那套把 JIT、BSON 注册、首笔落库一起算进去了（实测 131KB/帧 vs 130KB/帧：
   Mongo 档两者几乎相同，说明启动期在这份负载里不是主要项，但口径必须写清）。
2. `scripts/bench-cardslg.sh`：`--saturate` / `--split`，汇总表加「摆动 %」列，
   并把 `server.log` 交给汇总脚本（否则分进程档的「服务端分配/帧」在表里是「—」，看起来像没量到）。
3. `README.md` / `USAGE.md`：三档口径表 + 分进程实测表。

**踩到的坑（写进代码注释了）**：`--serve` 最初把「stdin 关闭」也当停止信号，
结果 CI/管道下标准输入天然是 `/dev/null`，服务端在客户端连上来之前就退掉，
客户端报 `Connection refused`。停服务端只能靠 SIGTERM/SIGINT。

**判据达成（`实测`）**。`bash scripts/bench-cardslg.sh --in-memory --actors 1000 --connections 32 \
--seconds 20 --warmup 15 --runs 3 --saturate --split`，跑时 load 17.9→20.9（8 核，机器同时跑着别的东西）：

| 指标 | 中位数 | 范围 | 摆动 |
| --- | --- | --- | --- |
| 吞吐（客户端闭合回路） | 14386 msg/s | 12708–17239 | 31.5% |
| 延迟 p50 / p99 | 1.61 / 15.42 ms | p99 13.83–15.91 | 22.9% |
| 服务端入站（10s 窗口） | 15376 msg/s | 单次 | — |
| 服务端分配 / 帧（10s 窗口） | 36.3 KB | 单次 | — |

同参数换真 Mongo（`--actors 1000 --connections 32 --seconds 20 --warmup 15 --runs 3`）：
吞吐中位数 **2214 msg/s**（2203–2672，摆动 21.2%）、p99 87.97ms（67.3–88.6）、
服务端分配/帧 130 KB。**瓶颈仍在落库**，与阶段 0 的基线结论一致；换成内存仓储吞吐涨 6.5 倍。

**一个与直觉相反的发现**：分进程并不总是更快。500 actor / 8 连接时同进程 13714 msg/s、
分进程 11631 msg/s（同一时段）。原因很直接：业务档的瓶颈在「每 5s 整份落库」，
不在「客户端与服务端抢核」；而 README 里那组「同进程 8.6 万 vs 分进程 51 万」是空 handler、
小包的传输型 soak——两者的结论不能互相借用。分进程档买到的是**归因能力**（知道 p99 里
多少是服务端排队），不是更大的数字。

未做：`scripts/capacity.sh` 仍走同进程 `Server.Host --soak`（它已有配套的 `soak-split.sh`，
而业务基准的分进程口径现在由 `bench-cardslg.sh --split` 覆盖）。

### 阶段 4：自测表驱动化（预计 −5k 至 −8k 行）

- 把「起服 → 连接 → 登录 → 发送 → `Check`」样板抽成 fixture 或 DSL，单条用例只保留差异部分。
- 硬约束：每条迁移过的用例都必须保留「改错期望值就会变红」的性质。每迁移一批就抽样做一次反向检查，把命令和变红输出记进提交信息。
- 用例编号与 `SelfTestSuite.RunAsync` 的挂载顺序保持不变；三条传输的 PASS 条数前后必须一致（基线：每条传输 1207 条，以 README 为准；动手前实跑一次，用实测值替换这个数）。
- 判据：`verify.sh` 输出 0；PASS 条数不变；行数下降。

#### 阶段 4 执行记录（2026-12-08，第一片）

`7ef71ac`：`SelfTestSuite.Rows` 三个重载（`(Name,bool)`、`(Name,bool,Detail)`、`(Name,long,long)`），
把 3 个断言密集文件里成簇的断言收进 22 处表。助手内部仍调原有 `Check`/`CheckEq`，
所以 tag、失败明细、PASS 打印顺序全部原样。

`实测`（父级独立复跑，不是转述子 agent）：`dotnet run --project samples/Server.Host -c Debug --no-build --transport tcp`
→ `rc=0`、`PASS=1467 FAIL=0`；`git diff --name-only 25e0a38..7ef71ac -- src/` 为空；
`python3 tools/check_arch.py` 10 项通过。行数：`SelfTestRedirect.cs` 551→528、
`SelfTestLease.cs` 532→509、`SelfTestDedupeShards.cs` 461→457、`SelfTestSuite.cs` 1086→1108，
合计 **2630 → 2602（−28）**。

**这一片推翻了我写在阶段计划里的估算**（必须记下来，不能悄悄改口）：
阶段计划写的是「−5k~−8k 行」，实测 3 个最密的文件只掉 28 行。原因是结构性的——
表驱动只在「一条断言占 ≥2 行」时省行；而这些自测里大量断言本来就已经写成单行
`CheckEq(...)`，转成表反而 +1~2 行（表头 + 元组）。按这个比率外推全部 95 个文件
（21619 行）大约只掉 **几百行**，不是几千。

所以行数这块的真需求不是「表驱动」，而是**把重复的场景脚手架收掉**：
每个 `*Probe.cs` 都自己写一遍「起 Host、建连接、等第一个快照、收尾关服务」，
这才是几万行里的大头。这一项需要先摸清 95 个文件的脚手架重复度，属于下一轮的事，
本轮只交付了表驱动这一片（它本身仍有价值：簇状断言的可读性、增删一行用例的成本）。

### 阶段 5：持久化适配器公共骨架（预计 −600 至 −1k 行）

- Outbox / Timer / Audit / SchemaVersion / BattleRecording 五组同构 Store，抽出 `Apex.Core` 内的公共骨架，只保留方言层。
- 动手前先写 Agent Note，记录这次架构决策（打破「两个适配器互不共享代码」），并在同一变更里更新 `docs/mozi/local/ARCHITECTURE.md` 的「依赖方向」条目。
- 不可破坏：Mongo 乐观锁的两条分支（`InsertOne` 撞 `_id`、`ReplaceOne` 带 `Version`）；MySQL 的 `UseAffectedRows=true` 与 `utf8mb4_bin` 前提；围栏字段的 `$set` 语义；分区写的赋值顺序。
- 判据：`verify.sh` 输出 0；`./scripts/verify_mongo.sh`、`./scripts/verify_mysql.sh` 都输出 `== 仓储实测通过 ==`。

#### 阶段 5 执行记录（2026-12-08，第一片：只读调查）

调查只跑 `grep`/`sed`/`wc`，未改 `src/`。先把「五组同构 Store 各写一遍什么」逐段量出来。

**1. 键集分页壳 `LoadAllChunkedAsync`（重复 2 份，最大的一块）**

| 位置 | 行数 |
| --- | --- |
| `src/Apex.Persistence.Mongo/MongoTimerStore.cs:161-205` | 45 |
| `src/Apex.Persistence.MySql/MySqlTimerStore.cs:173-243` | 71 |

`实测`：两份的控制流逐句对应——`chunkSize <= 0` 抛、游标状态、`page.Count == 0` 终止、逐条 `seen > limit` 抛**同一句话**、`page.Count < chunkSize` 终止、推进游标。真正的方言只有「按游标取一页」（Mongo：`(due_at, _id)` 复合过滤；MySql：`(due_at, owner_kind, owner_key, timer_id)` 行比较）与文档/行→`TimerOwner` 的映射。共同骨架约 25 行 × 2 份 = **50 行**。

**2. 超时壳（`CreateLinkedTokenSource` + `CancelAfter`）：同一语义 8 份实现、38 个调用点**

| 位置 | 形态 |
| --- | --- |
| `MongoTimerStore.cs:242-246`、`MongoStateRepository.cs:410-414`、`MongoPartitionedStateRepository.cs:461-465` | 私有 `LinkedTimeout` 各 5 行（3 份，15 行），调用点 8+5+4 |
| `MongoAuditSink.cs:81-82`、`MongoOutboxStore.cs:124-125`、`131-132`、`142-143` | 内联 4 处（8 行） |
| `MySqlOptions.cs:107-112`（`MySqlSession.LinkedTimeout`） | 已集中 1 份，21 个调用点 |

`推断`：Mongo 侧 7 份是「同一个 3 行函数被抄了 7 次」；MySql 侧早已收成一份，说明这条收敛在项目里本来就成立，只是没跨工程落。

**3. 容量守卫（取 `limit + 1` → 超限抛而不是截断）**

- 定时器：4 处（`MongoTimerStore.cs:139-146`、`MongoTimerStore.cs:186-193`、`MySqlTimerStore.cs:136-161`、`MySqlTimerStore.cs:173-219`），四处用**同一句** `定时器总数超过上限 {limit}：…（调大 TimerOptions.RecoveryLimit 或分批迁移）`。
- outbox：2 处（`MongoOutboxStore.cs:140-149`、`MySqlOutboxStore.cs:101-127`），另一句同一文案。
- 参数校验 `limit/chunkSize/batch <= 0`：10 处，两种文案（`上限必须为正数` ×8、`分页大小必须为正数` ×2、`批量必须为正数` ×1 中的前两类落入两侧适配器）。

**4. 序列化：不可合并（格式不同，不是壳）**

Mongo 走驱动 `ToBsonDocument/ToBson`（`MongoStateRepository.cs:215`、`MongoPartitionedStateRepository.cs:203/225/275/375`），MySql 走 `JsonSerializer`（`MySqlPartitionedStateRepository.cs:97-111`、`MySqlStateRepository.cs:109-116`）。两边落库字节完全不同，抽公共层只会把「两种格式」变成「一种格式 + 一层 if」——直接排除。

**5. 重试与指标：已经统一，本阶段无事可做**

`Apex.Core/Persistence/ResilientStateRepository.cs`（`ResilienceKernel`，`Interlocked` 计数在 `:84`、`:103`）与 `ResilientStores.cs`（批写 / outbox / 定时器三个装饰器）已经是唯一实现，适配器里没有任何重试或计数代码。计划里「重试、指标」这两项在动手前就已经是零重复（`实测`：`grep -rn "Interlocked.Increment|Metric|Counter" src/Apex.Persistence.*` 无命中）。

**6. 其余实现盘点**

内存实现四处（`InMemoryTimerStore`、`Outbox.cs:95` 的 `InMemoryOutboxStore`、`AuditLog.cs:96` 的 `InMemoryAuditSink`、`IStateRepository.cs:146` 的 `InMemoryStateRepository`）不含超时与分页，只有 `Outbox.cs:120` 一处 `limit <= 0`；`Apex.Persistence.Redis/RedisCrossNodeStores.cs` 的三个 store（去重/绑定/配额）不在这五组同构 Store 里。两者都不进入骨架。

结论先行：这一阶段的真实可抽量比计划小一个数量级。 可抽的重复 = 分页壳 50 行 + 超时壳 8 份实现 23 行 + 容量守卫 6 处约 18 行 ≈ **90 行**，扣掉骨架自身约 50 行，净省 **−40 至 −60 行**，而计划写的是 **−600 至 −1k 行**。差额不是没找对地方，是「五组同构」里只有三组真的同构：SchemaVersion 两侧只共享 2 行参数校验，BattleRecording 两侧的差异在表结构/文档形状而不在壳。这条和阶段 4 一样，属于计划里的估算被实测推翻——记下来，不悄悄改口。

下一步（顺序即提交顺序）：①骨架落 `Apex.Core/Persistence/`（`internal` + `InternalsVisibleTo`，见 Agent Note）；②Mongo/MySql 各自改为调骨架，方言层只留查询文本与映射。

#### 阶段 5 执行记录（2026-12-08，第二片：骨架抽取与迁移，实测）

三个 commit：`b411df5`（调查 + Agent Note + ARCHITECTURE，3 文件 +83/−1）、`09b7f63`（骨架，4 文件 +119）、本片（迁移，8 文件 +113/−168）。

**改造前后逐项量化（`实测`，行数由 `git show` / `awk` 现算）**

| 重复点 | 改前 | 改后 |
| --- | --- | --- |
| 超时壳实现份数 | 8（`git grep -c CreateLinkedTokenSource`：AuditSink 1、OutboxStore 3、PartitionedState 1、StateRepository 1、TimerStore 1、MySqlOptions 1） | 1（`PersistenceSkeleton.LinkedTimeout`；`MySqlSession.LinkedTimeout` 只留 1 行转调） |
| 超时壳调用点 | 38（Mongo 17 / MySql 21） | 38（不变，签名同形） |
| 定时器超限文案副本 | 4（Mongo 2 + MySql 2） | 1（`TimerRecoveryLimits.OverLimit`） |
| outbox 超限文案副本 | 2 | 1（`OutboxLimits.OverLimit`） |
| 容量守卫抛出点 | 6（定时器 4 + outbox 2） | 6 个调用点 / 1 份判定（`EnsureCapacity`） |
| 分页壳方法体 | Mongo 51 行 + MySql 75 行 = 126 | Mongo 43 + MySql 58 = 101，另加 `PersistenceSkeleton.ReadByKeysetAsync` 1 份 |
| 适配器总行数（8 文件） | — | +113 / −168 = **净 −55 行** |
| Core 侧新增 | 0 | +119 行（骨架 91 + 两个文案助手 21 + csproj IVT 7） |

**这里要纠正第一片自己的估算**（和阶段 4 同一种偏差）：第一片估「净省 −40 至 −60 行」，实测是**净增 +64 行**（−55 适配器 / +119 Core）。原因写清楚，不留模糊：骨架的 91 行里有 40 行是文档注释与泛型签名（`ReadByKeysetAsync<TItem, TCursor>` 的形状比两份具体实现更长），而「省行数」本来就不是这次的目的——目的是把「超时取先到者」「超限拒绝而不是截断」「分页不重不漏」三条不变式从 8 份 / 6 处 / 2 份手抄副本收成 1 份。净增 64 行换掉 16 处不变式副本，这个交换成立，但**不能拿它当精简战绩记**。

**真库实测（MongoDB，`实测`）**

`verify.sh` 的 5/9 步跑的是真库（本机 `mongod` 在跑），`dotnet build` 用新代码构建后全绿；但探针**不覆盖** `LoadAllChunkedAsync`（`grep -rn LoadAllChunkedAsync` 全仓只有内存实现的自测与 `TimerService.cs:164` 一个调用点）。迁移后的键集壳因此另外用一次性探针在 `mongodb://127.0.0.1:27017` 的临时库 `apex_skelprobe` 上验过（跑完即 drop，探针未入库）：

- 7 条定时器（两条 `owner`，**全部同一 `due`**：只比 `due` 的游标必然重读或漏读），`chunkSize ∈ {1,2,3,6,7,8}` 六种取法，每种都读到 7 条、去重后 7 条、全中；`chunkSize=7`（正好满页）与 `chunkSize=8`（大于总数）都覆盖到了「满页 → 再查一次 → 空页」这条路径。
- `chunkSize=2, limit=5` → `InvalidOperationException: 定时器总数超过上限 5：拒绝启动而不是静默丢弃（调大 TimerOptions.RecoveryLimit 或分批迁移）`，文案与迁移前逐字相同。
- `chunkSize=0` → `ArgumentOutOfRangeException: 分页大小必须为正数 (Parameter 'chunkSize')`。
- `LoadAllAsync(6)` → 同一句超限文案；`LoadAllAsync(7)` 读回 7 条。

**MySQL 侧的实测缺口（`实测`/`推断`）**：本机没有 `mysqld`，`verify.sh` 第 6 步 skip，`MySqlTimerStore.FetchPageAsync` 的键集 SQL 只经过编译没经过执行。SQL 文本与迁移前逐字相同（只是把四个 `lastXxx` 变量换成 `after.Xxx`），风险在「参数绑定顺序 / 行比较仍未变」这层；这一点和迁移前一样没有任何自动化覆盖（自测只测内存实现），不是这次新增的缺口，但现在它是新代码。

### 阶段 6：低风险精简（预计 −2.7k 至 −4.5k 行）

- 拆分 `ServerHost.cs`（2119 行）、`Actor.cs`（1124 行）、`Session.cs`（841 行），同时找出并删除死分支。
- 代码里重复出现的长篇注释叙事收敛到 ARCHITECTURE，代码里只留一行引用。约束：**承载不变式的注释必须保留到能找到的位置**，不得直接删除。
- 合并 samples 与 Bench 里的重复探针。
- 判据：`verify.sh` 输出 0；`check_arch.py`、`check_contract.py` 通过。

#### 阶段 6 执行记录之一：`ServerHost.cs` 按职责拆成 partial 文件（2026-12-09）

**范围与提交**（`实测`）：分支 `mozi-perf-slim`，基线 `165709d`，源码提交 `438bcf5`（`refactor(host): ServerHost 按职责拆成 7 个 partial 文件 + ServerOptions 独立成文件`）。只动 `src/Apex.Core/Server/ServerHost.cs` 一个文件的内容；`Actor.cs`、`Session.cs` 未触碰（见本节末尾「未拆部分」）。任务文字里写的路径 `src/Apex.Core/Hosting/ServerHost.cs` 不存在，实际路径是 `src/Apex.Core/Server/ServerHost.cs`，按实际路径执行。

**拆分依据**：按「字段被谁读、方法在什么时机被调用」切，不按行数切。同一份状态只被一组方法使用，就把状态和这组方法一起搬走；跨组共享的字段（`_sessions`、`_metrics`、`_options`、`_stopping`、`_pipeline`、`_claims`、`_ownership` 等）全部留在主文件，所以没有任何字段被提升可见性或改成静态。

| 新文件 | 行数 | 搬走的方法（原文件行号） | 切分依据 |
| --- | --- | --- | --- |
| `ServerOptions.cs` | 396 | `ServerOptions` 类型整体（原 19–402） | 独立类型，不是 `ServerHost` 的成员；留在主文件会让主文件 384+527=911 行，判据 7 不可达 |
| `ServerHost.Cluster.cs` | 173 | 原 480–645：`UpdateCluster` / 归属判定 / `Forwarder` / `MeshObservability` / `AttachMesh` / `OnMeshLinkClosed` / `MeshLinkClosed` / `_meshClosesObserved` / `MeshClosesObserved` | 全部只服务 `_ownership` / `_forwarder` / `_mesh` / `_meshGate` 四个字段——运行期换环与网格观测是同一件事（环变了才有「谁负责谁」） |
| `ServerHost.Diagnostics.cs` | 71 | 原 647–712：`IsDraining` / `BeginDraining` / `Error` / `Notice` / 三个通知计数 / `Notify` | `_stopping` 的只读出口 + `Error`/`Notice` 事件与「通知抛异常不许外溢」的计数，是宿主对编排系统的唯一观测面 |
| `ServerHost.Fencing.cs` | 101 | 原 714–806：`FencedWrite` / `FencedWrites` / `_fencedWrites` / `_fencedHandling` / `FencedSettleTimeout` / `OnFencedWriteAsync` / `RaiseFencedWrite` | 围栏拒绝是一组自洽的事件 + 去重 + 结算，与登录/踢人无关 |
| `ServerHost.LoginClaims.cs` | 135 | 原 1207–1334：`RecordClaimAsync` / `RecordClaimCoreAsync` / `IsCurrent` / `RepairClaimAsync` / `ClaimSweepLoopAsync` / `SweepClaimsAsync` | 只碰 `_claims` / `_claimChain` / `_myClaims`，且只有登录与扫描两个入口 |
| `ServerHost.Kick.cs` | 170 | 原 1336–1495：`KickDeviceAsync` / `KickUserAsync` / `KickSessionAsync` / `Target` / `SendRedirectAsync` / `KickDuplicateLoginAsync` | 踢人是对外动作面（三个入口一个实现 + 重定向），与入站处理链正交 |
| `ServerHost.Rpc.cs` | 200 | 原 1532–1719：`ProcessRpcResponse` / `CodeOf` / `Describe` / `RewriteRequestId` / `TerminalAsync` / `DedupeHandle` / `CompleteDedupeAsync` / `ForgetDedupeAsync` / `QuotaAllowsAsync` / `RecordBindingAsync` / `DropBindingAsync` / `LookupPlayerNodeAsync` | 全是入站处理链的叶子：应答解包、去重收尾、配额、绑定/分布表读写，彼此共享 `_dedupe` / `_quotaStore` / `_bindings` |
| `ServerHost.Process.cs` | 411 | 原 1721–2118：`ProcessAsync` | 单方法 397 行，是整条入站管线的编排；它读上面所有组的状态，放在自己的文件里才不至于把主文件重新撑大 |
| `ServerHost.cs`（主文件） | 527 | 保留：字段 19–56、属性 58–92、构造 94–229、`RebuildPipeline` 230、`StartAsync` 232、`SweepLoopAsync` 245、`SweepDeadlines` 260–306、`StopAsync` 307、`StopCoreAsync` 325、`DisposeAsync` 352、`DisposeCoreAsync` 361、`CountUnauthenticated` 383、`OnConnected` 391、`OnDisconnected` 462、`CompleteLogin` 472–498、`Detach` 499–522、`OnData` 523 | 「字段 + 构造 + 生命周期编排」这一层：启动/停止/摘流的顺序、以及未认证名额的两端 |

**被迫留在主文件的两个方法（硬约束，不是口味）**（`实测`）：`tools/check_arch.py:73-77` 的「注册表唯一写者」规则把 `\bPlayers\.(Bind|Unbind)\(` 的白名单钉死为 `Server/ServerHost.cs`。全仓 `Players.Bind` 只出现在 `CompleteLogin`（现主文件 486 行）、`Players.Unbind` 只出现在 `Detach`（现主文件 511 行）。要把它们搬走，只有改 `check_arch.py` 白名单一条路——那是**放宽一条架构门禁来迁就文件切分**，违反「零行为变化」的口径，所以选择把这两个生命周期入口留在主文件，并在提交信息里写明原因。

**结构等价性证明**（`实测`）：拆分用脚本按显式行范围整块搬运，搬完对原始 2119 行与新的 9 个文件做行级多重集比对——`only-original = 1`（只有旧类声明那一行：`public sealed class ServerHost : ...`），`only-new = 66`（8 份文件头的 `using`/`namespace`/类声明/括号）。**没有任何一行方法体、注释、字段被改写**：总行数 2119 → 2184，净增 65 行全部是文件头。

判据实测原文（`实测`，全部在 `438bcf5` 的工作树上跑，工作区干净；`uptime` 为 8 核 Mac，同机另有他人在跑 Unity 批量构建与一台虚拟机，load 因此偏高——这是本机常态，按任务要求只记录、不改断言）：

1. `bash scripts/verify.sh` → `== 全部通过 ==`（第二次运行；load averages: 11.27 13.74 8.63）。**第一次运行有 1 条红**，原文与处置：
   - 第一次（load 9.90 8.25 5.06）：`FAIL [42] 只连不发的连接被服务端断开 (ServerCounters { Connections = 1, Accepted = 1, ... })`，`[tcp] 断言 expected=1467 actual=1460（失败 1 条）`。
   - 该用例在 `tests/Apex.SelfTest/SelfTestConnectionDeadlines.cs:62-90` 用 `ManualClock` + 显式 `SweepDeadlines()`，判据只看时钟，理论上与负载无关；`SweepDeadlines`（主文件 260–306）逐字未动，`Detach` 未动，行级多重集比对也证明没有改写到这些行。
   - 处置：**没有改任何断言**。先单独重跑 tcp 全量自测（load 20.93 14.31 8.09）：`[42]` 的 14 条断言全部 `PASS`；再跑完整 `verify.sh`（load 11.27）：三传输全绿。两次重跑都没有复现，因此把它记为**一次未复现的环境性假红**，不是本次拆分引入的回归（同时也承认：未能定位到确切成因）。
2. 三传输：`[tcp] 断言 expected=1467 actual=1467（失败 0 条）`、`[ws] 断言 expected=1467 actual=1467（失败 0 条）`、`[kcp] 断言 expected=1467 actual=1467（失败 0 条）`。
3. `dotnet build samples/Bench.CardSlg -c Release` 后跑 `--battle-bench 20000 --battle-units 12`（load 110.85 42.48 21.74）：`每场分配 168.0B（20000 轮共 3281.3KB…）`、`GC0/1/2 0/0/0`、`20000 轮摘要与首轮相同`（摘要 `d8f11a8694b22897`）、`线程 CPU p50 0.010ms ≤ 0.025ms`，四条判据全 ✓，`== 战斗重算基准通过 ==`。
4. `dotnet run --project samples/Server.Host -c Debug --no-build -- --ask-outcome-only`（load 126.38 50.34 25.04）：退出码 0，`^  PASS` 19 行、`^  FAIL` 0 行（阶段 2 的等待器池回归面原样通过）。
5. `python3 tools/check_arch.py` → `=== 架构检查通过（10 项 / 281 个源文件） ===`。文件数 281 相对基线 273 的 +8 **就是本次新增的 8 个文件**（`git ls-tree -r 165709d --name-only src/ | grep -c '\.cs$'` = 146 → `HEAD` = 154，+8）；规则条数不变（7 条文本 RULES + 1 条 PROJECT_RULES + 依赖方向/零依赖 2 项 = 10）。
6. `git diff -U0 165709d..HEAD -- src/ | grep -E "^[+-].*public (interface|record|class|sealed|abstract)"` 原文（10 行，全部是移动/加 `partial`，没有一行是新增或删除的公开成员）：
   ```text
   +public sealed partial class ServerHost            （×8：8 份 partial 文件头）
   -public sealed class ServerOptions
   -public sealed class ServerHost : ITransportSink, IAsyncDisposable, ISessionAuthenticator
   +public sealed partial class ServerHost : ITransportSink, IAsyncDisposable, ISessionAuthenticator
   +public sealed class ServerOptions
   ```
   两对 `-`/`+` 是「同一个类型换了个文件 / 加了个 `partial`」的字面配对：`ServerOptions` 的成员逐个都留在 `ServerOptions.cs` 里、`ServerHost` 的接口实现列表逐字未变。公开 API 的净变化为 0。
7. `wc -l`：主文件 `527`（目标 ≤700 ✓）；新文件 173 / 71 / 101 / 170 / 135 / 200 / 411 / 396。

**Agent Note 判定**（`实测`，按 `docs/mozi/agent-notes/README.md:70-89` 的闭集逐条判）：`skip: 不在闭集`。四条命中条件逐条不成立——没有改对外契约（判据 6）；没有放弃真实备选（本片真正的取舍只有一条：`Players.Bind`/`Unbind` 搬走并放宽 `check_arch.py` 白名单，还是留在主文件；选后者的理由在提交信息与本节，而「改门禁」才是需要记录的决策级变更，本片没有改）；没有移除或取代既有决策（文件位置不是决策）；没有形成新的归属/依赖约束（切分不新增跨包引用，`check_arch.py` 的既有约束反而决定了切法）。另外按 README「明确不写的三类」，纯文件搬运也正属于「无取舍的跨文件修改」。

未拆的部分及位置（`实测`）：
- `src/Apex.Core/Actors/Actor.cs` 1396 行、`src/Apex.Core/Sessions/Session.cs` 841 行——方案第 3 节列的三文件拆分只做了 `ServerHost.cs` 一个。任务给定的硬约束是「一个文件一个切片」：它们更热（`Actor.cs` 承载 Actor 生命周期与邮箱、`Session.cs` 承载拆包与串行队列），混在同一片里一旦判据变红就无法归因。**这两个文件的行数与内容本轮零改动**。
- `ServerHost.cs` 内没有再往上抽的职责：剩余 527 行里 136 行是构造（94–229，字段赋值的顺序本身是契约），其余是生命周期编排与未认证名额的两端，再拆就得把「先摘流再排空」的顺序拆到两个文件里——那会让顺序不可读，收益为负。
- 方案第 3 节阶段 6 的另外三项（注释叙事收敛到 ARCHITECTURE、合并 samples/Bench 重复探针、删死分支）本轮未动，留给后续切片。

风险与口径：
- 净行数是 **+65 行**，不是减少。这与阶段 5 同一种偏差：文件切分的目的是可读性与归因面，不是行数；别把它记进「精简战绩」。
- 拆分的可维护性代价：`partial` 之间的字段可见性对读者是隐式的（读 `Process.cs` 时要回主文件看 `_dedupe` 的定义）。缓解是文件名即职责 + 主文件保留全部字段，字段没有散落。

## 4. 预期合计

| 项 | 预期 |
| --- | --- |
| 战斗内核 p99 | 50–70 倍（推断，前提是长尾主要来自 JIT / GC） |
| 每帧服务端分配 | −60% 左右；吞吐提升 1.2–1.5 倍（推断） |
| 端到端 RPC 吞吐 | 1.3–2 倍（推断） |
| `.cs` 行数 | −8k 至 −13k 行，约 15–23%（推断） |

## 5. 风险与前置条件

- 两个 `verify.sh` 并发运行会因 3s 等待而假红（LESSONS 2026-11-26）。判定回归之前，先确认没有并发的自测在跑。
- 本机有多个 checkout：杀进程只按 PID，不用 `pkill -f`（LESSONS 2026-11-27）。
- 沙箱环境的怪癖（本次实测）：沙箱内解析不到用户主目录，`project.assets.json` 的包路径退化成相对的 `.nuget/packages/`，解决方案级 restore / build 会静默失败，还会在各工程目录里生成 `.nuget/`、`Library/`、`.local/` 垃圾目录。restore 与 build 需要在沙箱外运行。是否写进 `docs/mozi/local/MEMORY.md` 待发起人决定。
- 吞吐数字受机器负载影响很大（README 记录过同条件 6.1 万 vs 8.6 万）。基准测试前要先确认机器上没有别的构建在跑。

## 6. 执行顺序

1 → 2 → 3 → 4 → 5 → 6。阶段 1、2 收益最大且有判据兜底；阶段 5 必须先写 Agent Note 再动代码。

#### 两条既有缺口关闭后发现的跨仓漂移（2026-12-09）

补齐上面 ②③ 后跑 `verify.sh`，**第 1 步契约校验红了**，与这两个改动无关：

```
 - C2G_LoginRequest: 与游戏端字段形状不一致
   本地 …(6, 'recovery_code'…)              游戏端 …(7, 'platform'), (8, 'platform_code')
 - G2C_LoginResponse: 与游戏端字段形状不一致
   本地 …(5, 'config_fingerprint')          游戏端 …(6, 'zone'), (7, 'endpoint')
```

`tools/check_contract.py:40-46` 默认拿 `../next/Proto` 做跨仓比对；`../next` 当前在
`feat/zone-server` 分支（`9a8056bf`，2026-12-08 23:17），那边已经加了 `platform` /
`platform_code` / `zone` / `endpoint` 四个字段，本仓还没同步。**这是真实的契约漂移，不是测试问题**，
补字段等于改对外协议（客户端也得同步），所以本轮没有动它。

用 `NEXT_PROTO_ROOT=/nonexistent bash scripts/verify.sh`（让跨仓比对按「单独检出 apex」跳过）
复验其余八步：`EXIT=0`、`== 全部通过 ==`、三传输 `1468/1468/1468`、Mongo/MySQL/Redis 实测与备份演练通过、黄金向量 6/6。
**跨仓比对那一项是被跳过的，不算通过。**
