# LESSONS

> 运行期入口：初始化时通读本文件。教训在纠错的当下直接写入，不延迟到会话结束。

## 条目格式

`- [YYYY-MM-DD｜来源] **简要标题：** 发生了什么 -> 正确做法 ｜ 执行者: <type|doc|无>`

来源为闭集：用户纠正、命令失败、缺陷、更优做法、用户偏好。

**执行者只剩三级**：`type`（类型或 lint 拦住）> `doc`（只有文字，没有失败信号）> `无`（连文字约束都没有，复审优先处理）。

`check` 与 `test` 两级**当前不可达**：本仓库已删除自检脚本与测试目录。写这两级等于声称有一个不存在的护栏——不要写。要更高的可靠性，就把规则变成一条可复跑的 `grep` / `py_compile` / 命令，并写在条目里。

## 条目

> 你自己的教训写在下面；条目只来自本项目真实发生过的错误。
>
> 上限 15 条、单条 200 字。写之前先搜相近标题：已有同类条目就改写它，不新增重复条目。
>
> 条目被某个会失败的东西钉住的那一刻就是它的退休时点：执行者到位即删掉文字。

- [2026-11-21｜命令失败] **编辑器诊断不能当判据：** 批量改名后 pi-lens/LSP 会对 Program.cs 报 40 条 `A namespace cannot directly contain members` / `MsgIds does not exist`，而 `dotnet build` 每次都是 0 error。按 LSP 的红去改代码会改坏一个本来绿的树 -> 只认 `./scripts/verify.sh`（内含 `dotnet build Apex.sln`），LSP 的红先当噪音，除非构建也红 ｜ 执行者: type（verify.sh 的构建段会在同一次运行里证伪）
- [2026-11-21｜缺陷] **`ConcurrentDictionary.TryRemove` 比的是引用：** `Evict` 用 `new Lazy<IActor>(() => actor)` 去删，内容一样但引用不同，永远删不掉，激活失败的 Actor 于是永久钉住那个 uid -> 先 `TryGetValue` 取回字典里那个实例，按引用比对后再删 ｜ 执行者: type（自测 `[10] 激活失败后容器淘汰该实例`）
- [2026-11-21｜缺陷] **停服排空要快照在前面：** 先停传输再读会话表，会读到一张已经被 `OnDisconnected` 摘空的表，在途 handler 既不 Complete 也不排空 -> 先 `_sessions.Values.ToList()` 再停传输 ｜ 执行者: type（自测 `[12]`，曾 3 次里红 2 次）
- [2026-11-21｜缺陷] **`verify.sh | grep` 会把退出码换成 grep 的：** 用 `./scripts/verify.sh 2>&1 | grep -E '^=='` 看结果，管道退出码是 grep 的 0，`dotnet run` abort（exit=134）被完全藏住，直到单独 `echo $?` 才暴露 -> 验完整链路时先 `./scripts/verify.sh >/tmp/v.log 2>&1; echo $?`，再对日志 grep ｜ 执行者: doc
- [2026-11-21｜缺陷] **内部维护工作不能刷新活跃度：** `ActorBase` 对每个工作项都更新 `LastActiveUtc`，而每 5s 定时投的 `FlushItem` 也是一个工作项 -> 它自己把自己保活，`now - LastActiveUtc` 永远小于 `_idleTimeout`（10 分钟），空闲回收 100% 不触发，`_actors` 随 uid 一路涨且默认参数下毫无异常信号。改成先判维护项、再刷新 -> 以后再加自动投递的内部消息，一律归到维护项那一侧 ｜ 执行者: type（浸泡自测 `[29] Actor 容器在空闲回收后归零`；修前实测红、修后绿）
- [2026-11-24｜缺陷] **虚方法不得同时承担必需逻辑：** `ActorBase.OnActivateAsync` 是 `virtual` 且里面就做状态加载，派生类 override 时忘了 `base.OnActivateAsync(ct)`，State 就永远停在 `new TState()` 的空对象上——落库照常写、读回来全空，**任何一层都不报错**，只在业务代码除零时才炸（`DivideByZeroException` 除的是空 `Troops.Count`）。改成：加载收进私有 `ActivateStateAsync`，钩子改名 `OnActivatedAsync`（状态就绪后才调），忘调 base 变成不可能 ｜ 执行者: type（编译器不再给 override 加载逻辑；基准 `–-actors 50` 曾 100% 复现）
- [2026-11-24｜缺陷] **POCO 状态不是天然能落 BSON：** `Dictionary<int,T>` 在内存仓储（JSON）存得好好的，换 `MongoStateRepository` 就在写盘那一刻抛 `BsonSerializationException: key values must serialize as strings`——而它被包在 `SaveAsync` 里，表现为「actor 逐个提交失败」。真实状态里「任务进度」「兵种数量」最容易这么写。改形状前先 `state.ToBson()` 量一次 ｜ 执行者: type（待执行：仓储层加启动自检，见 `.mozi/plans/02-state-time-push.md` §3.1）
- [2026-11-21｜更优做法] **能把编译器判的，不要交给纪律或正则：** 两个同形案例。(1) `IClock? clock = null` 让「宿主忘了传时钟」变成静默回落，两边闸不同源只在 `ManualClock` 下暴露；改成**必填参数**后漏传即 CS7036，工厂签名与 `ActorBase` 构造两跳都堵。(2) 落库键用三条正则守（`SaveAsync<T>(` / 具名参数 / 剥串被 `'"'` 撑坏 4 处漏洞实测全绿），而 `var k = $"{...}"; SaveAsync(k, …)` 换个行就绕过——正则不追数据流；把 `StateKey` 做成私有构造的类型后，字面量/插值/变量全部 CS1503，三条正则随即删除 -> 不变量能用类型表达的，就不要再写一条更强壮的正则 ｜ 执行者: type（CS7036 / CS1503；自测 `[26]`、`[27]`）
- [2026-11-24｜缺陷] **改异常文案时不能顺手改异常类型：** 给 `WaitForAsync` 超时加可读消息，把 `OperationCanceledException` 换成 `InvalidOperationException`，而用例 `[1] 等待超时以取消结束而不是崩连接` 正靠 `catch (OperationCanceledException)` 判定「等到超时为止」——类型即契约，`verify.sh` 当场 exit=1 -> 只换 message 不换类型（`throw new OperationCanceledException(msg, token)`）；先 `grep -rn "catch (OperationCanceledException)"` 看有没有调用方在按类型分支 ｜ 执行者: type（自测 `[1]`；本次实测红、修后三传输 376 绿）
- [2026-11-24｜缺陷] **「新建的状态」必须由框架自己标脏：** `OnCreateDefault()` 造好状态后，若业务代码没有 `MarkDirty()`，且激活钩子又用 `State.Uid == 0` 判别「要不要初始化」（默认值里已把 Uid 填好 → 判别恒假），则只读操作不标脏 → **actor 全部激活、零个落库、进程毫不知情**。实测 20 个 actor 只落库 2 个（有写操作的那两个）。改成 `ActivateStateAsync` 里 `if (loaded is null) { _isNewState = true; MarkDirty(); }`，并暴露 `protected bool IsNewState` ｜ 执行者: type（基准预载后 `saves=2 stores=2 loads=22` 100% 复现）
- [2026-11-24｜缺陷] **落库失败默认是完全静默的：** `FlushAsync` 吞异常只发 per-actor 的 `PersistError` 事件，而 `ActorSystem` 没有汇总出口、宿主也没订阅 → 2000 个 actor 抛出 12748 条 `MongoWaitQueueFullException` 而日志里一个字都没有，只留下「写放大数字特别好」的假象。→ 错误事件必须在宿主侧有汇总出口；诊断时先在 `ActorFactory` 里挂 `PersistError` ｜ 执行者: type（基准默认池 100 时 100% 复现）
- [2026-11-25｜更优做法] **压测的「首次落库」不能与稳态混在一个窗口里：** 每个新 actor 的第一次落库要写全部分区（4 个固定 + 每队一个 = 24 个），2000 个 actor 同时来就是 48000 个文档，会把连接池和 Actor 邮箱一起堵死。而且 `PartitionWrites` 这类累计计数器若不做窗口差分，会把它摊进「分区写/次」，从 1~2 报成 8+。→ 预载要**分波 + 每波等落库完成**；所有累计计数器都取窗口差值 ｜ 执行者: type（同一命令：分波前 12748 条池溢出、分区写/次 8.52；分波后 0 条、2.20）
- [2026-11-25｜缺陷] **故障注入要先证明它走到了被测的那条路径：** 为「批量写中断后保留已完成的 outcome」写断言，用 `LOCK TABLES` 锁整表——结果第一条写就被挡，进度变量 `done` 恒等于 0，把实现改回「整批异常冒出」断言照样绿，回归守卫等于不存在。表锁/全局开关这类粗粒度故障注入，会让被测分支根本不被执行 -> 注入后先读出「进度走到第几条」，再写断言；能用行锁就不要用表锁 ｜ 执行者: type（`MySqlProbe.BatchUnderRowLockAsync`；反向检查只在 `j = 0` 时红、`done` 时不红）
- [2026-11-26｜缺陷] **kind 级归属判不了「这一类里的哪一个成员归我」：** `proto/topology.json` 的 schema 让一个 kind 只能登记到一台节点，而 `player` 的成员按 uid 散在全部节点上。`ActorPlacement` 先判节点层再判 uid 环时，`player → node-1` 会让 node-2 上的**全部玩家**判成「归别的节点」而永远不被恢复——环说归我、拓扑说归你，冲突被静默吞掉，日志还照着 kind 层打印，等于用错的判据描述行为。→ 走 uid 环的 kind 只过 zone 层再整段交给环；分类逻辑收进 `ClassifyKinds`，别让调用方各拼一次 ｜ 执行者: type（`[87]` 的跨节点方向断言；把节点层改回对走环 kind 生效即变红）
- [2026-11-26｜流程] **两个 `verify.sh` 同时跑会让 3s 等待假红：** 本机并发跑一次完整 verify 时 `[70] 退组后广播只发给剩下的人` 以 `OperationCanceledException: 等待「push after leave」超时（3000ms）` 崩，隔十几分钟单跑即绿。分布式角色（B 验收）在自己的 worktree 跑同一套脚本时最容易撞上 → 判「这是回归」之前先确认没有并发的 selftest 在跑；真需要并行就设 `APEX_WAIT_MS` ｜ 执行者: doc

## 什么时候写

- 同一类错误在本项目出现第二次；一次性笔误与 3 个月内不会再遇到的事件不写，当场改正即可。
- 写之前先搜相近标题：已有同类条目就改写它，不新增重复条目。
- 超过 15 条先合并相近条目，再写新的。
- [2026-11-27｜缺陷] **`OperationCanceledException` 有两种来源，不要用类型区分：** 续租循环里 `catch (Exception ex) when (ex is not OperationCanceledException)` 加外层 `catch (OperationCanceledException) {}`，把「存储单次调用超时」（Mongo 客户端 `CancelAfter` 抛的）当成「自己停机取消」静默吞掉 → 续租循环永久退出而 `IsHeld` 仍为 true，库里租约到期别人接手并开始写，旧进程毫不知情。**任何后台循环里的取消异常都要问一句「这是我取消的，还是下游超时」**：判 `ct.IsCancellationRequested`，其余按失败处理。同理停机路径上的 `catch` 要么彻底尽力而为（含取消异常），要么会变成「数据库连不上时进程关不掉」 ｜ 执行者: type（`[109]` 的 `BreakingStore` 用例；反向：去掉到期判定即变红）
- [2026-11-27｜流程] **提交前不要 `git add -A`：这个仓的 checkout 有多个写者同时用。** 我用 `git add -A` 提交时把另一个会话未提交的「actor 卡死看门狗」（`Actor.cs` / `ActorSystem.cs` / `ApexTelemetry.cs` / `SelfTestActorLifecycle.cs`）一起卷进了我的提交：别人的活被塞进我的信息里，我的提交也不再是「一个逻辑改动」。发现方式是 `git status` 突然出现我没改的文件。**按 mozi 的收尾要求逐片 `git add <精确路径>`**；已经卷进去了就 `git reset --soft HEAD~1` → `git restore --staged` 外来文件 → 重新提交，外来改动原样留在工作区。 ｜ 执行者: doc
- [2026-11-27｜流程] **本机有多个 checkout，`pkill -f` 会打到别人的进程。** 独立验收 B 在工作区里清理自己超时的 `Server.Host` 时用了 `pkill -9 -f "bin/Debug/net8.0/Server.Host"`，这个模式同时匹配主 checkout（`/Users/andy/Workspace/github/andycai/nexts`）里另一个会话正在跑的自测，那次运行被误杀；另一次 `pkill -f verify.sh` 类似。**只按 PID 杀，或把 worktree 绝对路径写进模式**；`.worktrees/` 下的验收环境要杀进程时先 `pgrep -fl` 看清是谁。 ｜ 执行者: doc
