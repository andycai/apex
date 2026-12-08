# Apex — 项目架构与稳定事实

> 本文件由目标项目拥有：`copy` 只写一次，之后归你改。记录源码无法推导的稳定事实。

## 写什么

一行一条 `- **主题：** 内容`，一条只讲一个事实：模块与包的所有权、依赖方向、不允许出现的边；长期不变的约束（协议语义、持久化格式、安全不变式、部署拓扑）；只有长期维护者才知道的「为什么长这样」。引用代码写符号名不写行号（行号会漂移）；引用数字带时间锚（`截至 2026-10`），否则改写成取数命令。

## 不写什么

源码、测试或 `git log` 能直接读出的调用链与函数签名；会随时间漂移的计数、耗时与文件清单；待办与方案权衡（归 Agent Note）；沟通人格与偏好（归 [`USER.md`](USER.md)）、工具怪癖（归 [`MEMORY.md`](MEMORY.md)）。

## 验证入口

> 填具体命令与判定标准，不写结果与耗时。

- **一键入口：** `./scripts/verify.sh`。串起契约校验 → 架构边界 → `dotnet build Apex.sln`（全部工程）→ 端到端自测 → 仓储实测（第 5 步无 mongod 时打印 `skip:`），任一步失败即以 exit 1 退出。日常只说「验过了」时跑这条。
- **构建：** `dotnet build Apex.sln`。判定标准是 `Build succeeded` 且 0 error / 0 warning。
- **测试：** 本项目没有独立测试工程，端到端自测内嵌在宿主里；每条检查都经「改错期望值 → 必须红」验证过，因此「全绿」是有信号的结果。
- **实跑：** `dotnet run --project samples/Server.Host --no-build`。判定标准：进程 exit 0，输出含 `== Apex v3 自测 ==` 与 `== 自测通过 ==`，且没有任何一行 `FAIL`。行为类 `实测` 以它为准；进不去时降级为 `推断`，附日志。
- **单一断言出口：** 自测里只允许用 `Check(...)` / `CheckEq(...)`，禁止裸 `Console.WriteLine` 断言——它不会让进程失败。
- **契约校验（无 .NET SDK 时）：** `python3 tools/check_contract.py`。判定标准：输出 `=== 契约校验通过（msg_id.json 的编号/角色/号段 与 proto 的消息/namespace 一致） ===`。
- **架构边界：** `python3 tools/check_arch.py`。判定标准：输出 `=== 架构检查通过（… 项 / … 个源文件） ===`。它已接进 `verify.sh` 的第 2 步；下面「稳定事实」里能机械判定的那几条都在这里，改坏了会红而不是靠人记。扫描范围是 `src/` **加** `samples/`：宿主和探针才是新增代码最容易写下 `Assembly.GetTypes()` 的地方，只扫 `src/` 等于把最没纪律的那一半关在门外。两条规则明知地只管 `src/`，理由写在规则自己的 `why` 里。
- **仓储实测（需真 mongod）：** `./scripts/verify_mongo.sh`（连接串可用 `APEX_MONGO_URL` 或首个参数覆盖）。判定标准：输出 `== 仓储实测通过 ==` 且 exit 0。它只读写自己的 `apex_probe` 库，开跑前 drop、跑完再 drop，可以反复执行。自测里的 `--mongo` 跑的是整套内存用例换仓储，与它互补：那一条验证的是「用 Mongo 也能跑完」，这一条验证的是「乐观锁在真库上真的挡住了并发写」。
- **仓储实测（需真 mysqld）：** `./scripts/verify_mysql.sh`（连接串可用 `APEX_MYSQL_URL` 或首个参数覆盖，形如 `Server=127.0.0.1;Port=3306;User ID=root;Database=apex_probe`）。判定标准：输出 `== 仓储实测通过 ==` 且 exit 0。它只用 `apex_probe_` 表前缀，开跑前 DROP、跑完再 DROP，可以反复执行。**比 Mongo 那条多验两件事**：`UseAffectedRows=true`（少了它，一条无改动的 `UPDATE` 报 1 行受影响，冲突被当成成功 → 静默丢写）与 `utf8mb4_bin`（默认排序规则大小写不敏感，`room:ABC` 与 `room:abc` 会撞主键合并成一条身份）。没有本机实例时的起法：`docker run --rm -d -p 3306:3306 -e MYSQL_ROOT_PASSWORD=apex -e MYSQL_DATABASE=apex_probe mysql:8.0`。
- **生成器产物查看：** `dotnet build` 后读 `samples/Server.Host/obj/generated/`。不入库，`.gitignore` 已忽略。
- **浸泡（时间维度，不进 `verify.sh`）：** `./scripts/soak.sh [秒数] [连接数]`（默认 120s / 8）。判定标准：输出 `== soak 通过 ==` 且 exit 0。它量的是「连续跑几分钟之后」：邮箱/去重表/Session 表/Actor 容器会不会随请求数涨上去。判据（`Soak.cs` 顶部）比实测基线宽一个量级，只用来拦「变差了」，不是性能目标。内存判据是**强制回收后的托管堆**（`GC.GetTotalMemory(true)`），不是工作集：后者包含未归还给 OS 的段，同一份代码不同时长能差出几十 MB。别把它接进 `verify.sh`：提交门要几秒钟，浸泡是分钟级。延迟用固定大小直方图统计——把每个样本都存在 `List<double>` 里会让「测量工具」自己的 33MB 算到被测服务头上。

## 数据所有权

跨服/多节点拆分的前提不是「代码能跑在多个进程」，而是「每份可变状态只有一处真相」。
下表是当前唯一的所有权声明；新增共享状态必须先在这里加一行，否则它默认属于「没人负责」。

| 可变状态 | 唯一所有者 | 唯一写入口 | 其它模块的访问方式 |
| --- | --- | --- | --- |
| `PlayerState`（金币/昵称/等级…） | 该玩家的 `ActorBase<PlayerState>` 实例 | 邮箱内 `HandleAsync`（单 reader） | `ActorSystem.AskAsync/TellAsync`，禁止直接持有 State |
| 落库的任期（`fence` 字段） | 该状态所属节点的 `ClusterLeaseKeeper.Term`（单节点部署 = `null`，即不设围栏） | `IStateRepository.SaveAsync(..., long? fence, ct)` 内部的条件写 | 没有其它写入口，且「无任期写入不动这个字段」是硬约束：Mongo 侧必须是 `$set` 而不是整份 `replace`（整份替换会把它写成 0，等于用一次单节点启动把围栏关掉）。读侧按 `long?` 处理（`null`/缺失当 0），严格 `long` 会让一条脏数据让整份状态读不出来。判据是「本任期 ≥ 库里任期」而不是大于——同一任期要能反复写 |
| 连接身份（`Session.UserId`） | `Session` 实例 | `ServerHost.CompleteLogin` → `Session.MarkAuthenticated` | handler 只读 |
| uid → 连接绑定 | `PlayerSessionRegistry` | `ServerHost.CompleteLogin` / `Detach` | handler 只读 `TryGet`；`check_arch.py` 禁止其它文件调用 `Bind`/`Unbind` |
| 重发去重表（带幂等键的那一半） | 进程内默认 `RequestDeduplicator`；配了 `--redis` 后是 `RedisCrossNodeStores.Dedupe` | `ServerHost.ProcessAsync`（`IPlayerDedupeStore.TryBeginAsync` / `CompleteAsync` / `ForgetAsync`）；没配共享表时 `LocalPlayerDedupeStore` 把同一组调用转给本地表 | 不存在其它访问者。占了位的人才有权完成/释放（凭据）；共享表不可用时**拒绝执行**，不退回本地 |
| 玩家分布表（uid → 节点/连接） | `RedisCrossNodeStores.Bindings`（仅配 `--redis` 时存在） | `ServerHost.CompleteLogin` / `Detach` | 只读 `ServerHost.LookupPlayerNodeAsync`。它是**观测**，不是归属权威：归属仍看共享库里的 `LoginClaim` |
| 消息配额（跨实例共享令牌桶） | 进程内每会话桶；配了 `--redis` 后是 `RedisCrossNodeStores.Quotas` | `ServerHost.QuotaAllowsAsync` | 不存在其它访问者。配额表不可用时**放行**（fail-open）：把限流组件故障升级成全站 429 是更坏的可用性；uid=0 不走共享表 |
| 落库键（`kind:key`） | `StateKey` 类型本身（构造私有，只能 `StateKey.Of(ActorId)`） | 该类型本身 | 仓储接口收 `StateKey` 而不是 `string`：字面量、插值、`Convert.ToString(...)`、先拼到变量再传，全部编译不过（实测 CS1503）。这里没有正则规则——编译器已经接替了它。`default(StateKey)` 是结构体唯一绕得过私有构造的口子，所以 `Value` 对 default 抛错而不是返回空串（自测 `[27]`） |
| 时间（墙钟 / 单调间隔） | `IClock`（`ServerOptions.Clock` 一处配置） | `SystemClock` / 测试用 `ManualClock` | `ActorBase` 的 `IClock` 是必填参数，工厂无从丢弃；`check_arch.py` 禁止在 `Time/` 与 `Persistence.Mongo` / `Persistence.MySql` 之外读墙钟/`Stopwatch`/`TimeProvider` |

## 稳定事实

- **协议单一数据源：** `proto/msg_id.json` 承载四件事——编号（`ids`）、角色与应答号（`kinds`）、号段（`ranges`）、只在号表里存在的热更消息（`extra`）；`proto/*.proto` 只管消息形状与 `option csharp_namespace`。**注释不参与解析**：早先是 `.proto` 注释写 `@kind`/`@resp`，那等于同一件事有两个存放处，改一处忘一处不报错、只让请求超时。号表 + Handler 上的 `[MessageHandler(MsgIds.X)]` 由生成器交叉校验，不一致直接编译失败（APX000–APX018），不存在运行期才发现配错的可能。
- **编号只写十进制：** 业务号段是十进制语义（`11001` = Login 段的 1 号），`msg_id.json` 里的 `0x…` 仍然可读，但新号一律写十进制——强逼所有人把 `11001` 换算成 `0x2AF9` 只会让人用计算器改号表。`check_contract.py` 与生成器都校验三件事：编号落在 `ranges` 声明的某段内、段与段不重叠、每条编号都有 `kinds` 声明。**段内归属靠评论约定而不是机器判据**：`MsgId` 落在 Bag 段却语义是聊天，机器分不出（段只是数值区间），这只能由 code review 守。
- **登录契约的所有权在游戏端：** `C2G_LoginRequest` / `G2C_LoginResponse` / `G2C_LoginPush` / `ErrorCode` 是游戏（`next` 仓）的产品契约，本仓库是对端副本。两仓并列检出时 `check_contract.py` 逐字段比对形状与枚举值（`GAME_OWNED_MESSAGES` / `GAME_OWNED_ENUMS`）；单独检出 `apex` 时它打印 `[skip]` 并给原因。没这条比对，「字段错一个号」只会表现为请求超时。
- **会话票绑在「账号的第几次登录」上，不绑连接：** `SignedToken` 的票是 `uid.expires.sid.mac` 四段；`sid == 0` 是登录票（换一次登录），非 0 是会话票（重连时静默重登）。会话票只认 `PlayerSessionRegistry` 里这个 uid 当前那一代 sid（`ServerOptions.SessionTicketLifetime`，默认 7 天）——**撤销 = 换一代**，一个整数就够，不需要撤销表。绑连接 id 看起来更紧，但断线重连拿到的是新连接，那样会话票正好在最需要它的时候失效。三段老票一律不认：那是「一张没有会话 id 的长效票」，正是要堵的后门。
- **命名空间约定：** 所有库项目前缀 `Apex.`，程序集名与目录名一致（`src/Apex.<Area>`）；示例宿主是 `samples/Server.Host`，其代码命名空间为 `Apex.Demo`，生成代码落在 `Apex.Demo.Generated`。改名前缀时必须连带改 `proto/msg_id.json` 的 `csharp_namespace` / `constants_namespace`，否则生成器与 protoc 产物的命名空间会分叉。
- **依赖方向：** `Core` 零 NuGet 依赖，是唯一被所有其它项目引用的基底；`Protobuf`、`Persistence.Mongo`、`Persistence.MySql`、`Transport.Tcp`、`Transport.WebSocket`、`Transport.Kcp` 各自单向依赖 `Core`，彼此之间不互相引用。两个持久化适配器互不引用，共享的只有 `Apex.Core` 里的接口契约，这是「换库不动业务」的全部含义。接口契约之外还有一层**适配器公共骨架**（`Apex.Core/Persistence/PersistenceSkeleton.cs`：操作超时壳、容量守卫「超限拒绝而不是截断」、键集分页壳；文案助手 `TimerRecoveryLimits` / `OutboxLimits` 跟着各自接口放）；它是 `internal` + `Apex.Core.csproj` 的 `InternalsVisibleTo`（只列两个适配器工程），因此共享它不改变 Core 的公开面，也不改变「适配器之间不互相引用」这条边——新增适配器要用骨架必须显式加一条 IVT。方言层仍是各自的查询文本、文档/行映射、游标构造与序列化格式（Mongo 落 BSON、MySql 落 JSON，两者不合并）。决策与取舍见 `docs/mozi/agent-notes/implemented/architecture/2026-12-08-persistence-skeleton-in-core.md`。
- **传输可替换且不影响上层：** 三种传输（裸 TCP、WebSocket、KCP）搬的是同一份 `FrameCodec` 帧，逐字节相同。KCP 是唯一自带线程的传输（UDP 不能阻塞读；Tick、发送、断开和释放都由同一泵线程推进，发送命令与 KCP 积压均有上限），库为 vendored 的 kcp2k（`src/Apex.Transport.Kcp/kcp2k/`，与客户端 `next` 同源；服务端 `KcpServer.cs` 有指定地址绑定及每 Tick 接收/新 peer 预算补丁，升级时两边一起换并保留这些回归）。KCP 上一条消息就是一条帧，没有字节流可重同步，所以帧结构非法只会丢那一帧而不是断链。判据是跨仓联调用例在两种传输上都必须绿，而客户端代码一行不改。WebSocket 服务端用 `TcpListener` 接入、自己完成 RFC 6455 升级握手，再交给 `WebSocket.CreateFromStream`：不挑 Host 头（`HttpListener` 按 Host 头匹配前缀，客户端走域名或经过七层代理一律 404），绑定地址严格是配置的那个（通配前缀会绑到所有网卡）；握手并发、有超时与在途上限。不引 ASP.NET Core —— 零外部依赖的基底约束优先于「用现成 Web 服务器」。按消息收发的连接（KCP、WebSocket，`IConnection.PreservesMessageBoundaries`）不合批：客户端按一条消息一帧解。生成器以 `OutputItemType="Analyzer" ReferenceOutputAssembly="false"` 接入宿主，不把 Roslyn 依赖带进运行时。
- **版本与打包：** 版本号只有一个来源：`Directory.Build.props` 的 `ApexVersion`。`./scripts/pack.sh` 打 `src/` 下全部工程（包数必须等于工程数）并用 nupkg 编一个临时工程冒烟。业务仓 next 以钉版本的包消费（`next/Server/packages/apex` + 包源映射），升级框架 = 升版本号、打包、换包；版本号只加不减（NuGet 全局缓存按版本号缓存，同号重打会命中旧包）。
- **生成器产物不入库：** `EmitCompilerGeneratedFiles=true` 让产物落在 `obj/generated/` 仅供查看；`.gitignore` 忽略 `generated/`、`bin/`、`obj/`。
- **过载边界：** 三条队列都有界（连接入站 `ServerOptions.InboundQueueCapacity`、Actor 邮箱 `ActorBase.DefaultMailboxCapacity`、在线连接数 `ServerOptions.MaxConnections`），满了让生产者等而不是丢消息；入站队列写满判定为慢消费者并断链。停服先排空在途消息（`ServerOptions.ShutdownDrainTimeout`）再拆 Actor。这些是内存上界的唯一来源，不要再引入 `Channel.CreateUnbounded`。
- **停机有界：** `ServerOptions.ShutdownDrainTimeout` 同时是排空与最终落库的预算：`ActorSystem.StopAllAsync` 有界并发、整轮限时，超时的实例留在容器里交给重试（不释放、不报成功）；宿主 `GameHost` 按 `HostOptions.StopAttempts`（默认 3）有界重试，用尽以退出码 2 退出。一次永不返回的写不能让停机永远挂着。
- **重发去重的边界：** 框架只保证「同 uid + 同 MsgId + 同 RequestId」执行一次（`ServerOptions.RequestDeduplicationWindow`，默认 2 分钟，`TimeSpan.Zero` 关闭）。客户端换 RequestId 重发，框架无从判断那是重试还是新请求——那是业务幂等键，属于 handler。只缓存成功响应：失败可能是瞬时的，缓存两分钟等于让玩家反复撞同一堵墙。
- **Ask 的超时语义：** 消息还在邮箱里排队时超时 → 撤回，永远不执行，抛普通 `TimeoutException`（可安全重试）；已经开始执行 → `ActorOutcomeUnknownException`（`TimeoutException` 子类）。宿主遇到结果未知不放掉去重键，而是把这次的错误帧缓存进去重表：同一个 RequestId/幂等键的重发拿到同一句话，不再执行第二遍。Ask 应答类型不符抛 `InvalidCastException`，Actor 在处理消息时 Ask 自己当场拒绝。
- **「没执行」与「结果未知」要分清：** 停机清空邮箱、实例已封死（提交失败过）这两条路径用独立的「已拒绝」状态结束排队的 Ask，报的是确定的失败（可安全重试），不是结果未知；封死的实例不再执行任何排队的消息（它的改动落不了库）。落库失败只有在能断定「写没发生」时才算普通失败（版本冲突、围栏拒绝、熔断、参数/反射错误），其余按 `ActorOutcomeUnknownException` 上抛——超时、IO、认不出的驱动异常都可能发生在「请求已发出、响应没回来」之后。
- **令牌边界：** `SignedToken` 默认宽限 10 秒（只覆盖时钟漂移，别开大——宽限期就是「已过期令牌仍可用」的时长）、最长有效期 7 天、密钥至少 32 字节。签名比对用 `FixedTimeEquals`，失败统一返回 0（不区分签名错/过期，对端不需要知道）。
- **零反射约束：** 启动期不使用 `Assembly.GetTypes()` / `Activator`；Handler 与热更模块都由生成器产出显式 `new`，这是 Native AOT 安全的前提，不要为了少写注册代码而恢复反射扫描。
- **时间源唯一入口：** 框架内所有「现在几点 / 过了多久」都走 `IClock`（`ServerOptions.Clock`），墙上时间与单调间隔是两个成员，不要用 `UtcNow` 代替间隔——NTP 回拨会让去重窗口与限速额度倒流。时钟从容器向下的每一跳都是显式参数：`ServerOptions.ActorFactory` 的签名是 `Func<ActorId, IClock, IActor>`，`ActorSystem` 把同一个 `_clock` 递给工厂，而 `ActorBase` 的构造函数把 `IClock` 定为第三个**必填**参数（没有 `?? SystemClock.Instance` 的回落）。所以「Actor 盖的 `LastActiveUtc`」与「sweeper 读的现在」不可能异源：工厂想丢掉时钟就构造不出 Actor。手工钟下这一条尤其致命：两边差出几个小时会让空闲回收静默失效。唯一例外是持久化适配器（`MongoStateRepository.UpdatedAtUtc`、MySQL 侧的 `updated_at`）——它们是写库时自己盖的墙钟戳，只供运维观察，不参与任何判定；改成注入会强迫每次写库都多一次时区依赖，收益为零。
- **落库键是契约：** `StateKey.Of(ActorId)` = `kind:key`，是目前唯一的生成点，自测 `[27]` 钉住格式（含 `default` 取值必抛、`ToString` 对 default 宽容）。键有独立类型，`IStateRepository` 三个方法都收 `StateKey`：这不是风格偏好，而是让「手拼键」在编译期就失败——`check_arch.py` 曾经用三条正则守这条，实测 `var k = $"{...}"` 这类写法根本拦不住，正则不追数据流；改成类型之后那三条规则已删除。`ActorId` 是领域身份，不是拓扑地址：**zone/节点不进 `ActorId`、也不是持久化分片键**（否则已落库的 `_id` 要全量迁移）。真要做跨节点路由时加只在路由层用的 `ActorAddress(ZoneId, ActorId)`，「迁服」是搬库不是改 id。
- **乐观锁的两条分支在两套真库上都验过：** `expectedVersion == 0` 走 `InsertOne` 撞 `_id` 唯一索引，其它走 `ReplaceOne` 带 `Version` 过滤 + `MatchedCount == 0`。两条分支不共享代码路径，所以只测其中一条等于没测——`verify_mongo.sh` 各测一条，并用 20 个同版本并发写钉住「恰好一个成功」。改这两条分支中的任何一条（包括把 filter 去掉）都会让那条命令变红。MySQL 侧同一组断言在 `verify_mysql.sh` 里，但冲突的表达方式不同：Insert 撞主键（`MySqlException.Number == 1062`）与条件 `UPDATE` 的影响行数为 0。**后者依赖连接串的 `UseAffectedRows=true`**——MySqlConnector 默认是 CLIENT_FOUND_ROWS 语义（无改动的 `UPDATE` 也报 1 行），那样冲突会被当成成功，而除了并发断言之外任何地方都看不出来。分区仓储的分区级乐观锁用 `INSERT … ON DUPLICATE KEY UPDATE … IF(v <= @expected, …)`，同一个连接串开关是它的正确性前提，且赋值顺序必须是 `body`/`updated_at` 在 `v` 之前（MySQL 从左到右求值，后面引用的列已是新值）。
- **空闲回收的判据只认真实消息：** `ActorSystem.SweepLoopAsync` 用 `now - LastActiveUtc >= _idleTimeout` 决定回收，而 `ActorBase` 只在处理**非维护项**时刷新 `LastActiveUtc`。`FlushItem` 是 Actor 自己每 `_persistInterval`（默认 5s）投的定时落库，如果连它也算活跃，`LastActiveUtc` 就永远比 `_idleTimeout`（默认 10 分钟）新，回收 100% 不会触发——`_actors` 会随出现过的 `ActorId` 一路涨下去，而且默认参数下看不出任何异常。这条只能靠时间维度发现，自测 `[29]`（soak）钉的就是「结束后 Actor 数回到 0」。同理：以后再加任何自动投递的内部消息，都要归到 `FlushItem` 那一类，不要放在刷新之后。
- **契约里新增消息的顺序：** 先在 `msg_id.json` 的 `ids` 分配编号、`kinds` 声明角色，再在 `.proto` 写 message，最后才写 Handler。两步都写反会先撞 APX002/APX003（编号与 message 对不上）或 APX006（handler 的 MsgId 不在契约里）；消息只在号表里存在（热更模块自带）时，还要把名字写进 `extra`，否则 APX003 报「号表里的名字在 proto 里找不到」。
- **拓扑也是编译期常量：** `proto/topology.json` 是 kind 归属（`kind → zone/node`）与「本机是谁」（`local`）的唯一数据源，生成器产出 `Topology.ZoneOfKind/NodeOfKind/IsLocalKind` 与 `LocalZone/LocalNode`。字段顺序无关，但**块不能嵌套**；一个 kind 只能归属一处（重复即 APX013）——路由上的静默歧义比编译错误贵得多。未登记的 kind 一律 `null` / `false`，不要写成「没登记就当本地」。
