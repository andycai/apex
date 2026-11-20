# NexTs — 项目架构与稳定事实

> 本文件由目标项目拥有：`copy` 只写一次，之后归你改。记录源码无法推导的稳定事实。

## 写什么

一行一条 `- **主题：** 内容`，一条只讲一个事实：模块与包的所有权、依赖方向、不允许出现的边；长期不变的约束（协议语义、持久化格式、安全不变式、部署拓扑）；只有长期维护者才知道的「为什么长这样」。引用代码写符号名不写行号（行号会漂移）；引用数字带时间锚（`截至 2026-10`），否则改写成取数命令。

## 不写什么

源码、测试或 `git log` 能直接读出的调用链与函数签名；会随时间漂移的计数、耗时与文件清单；待办与方案权衡（归 Agent Note）；沟通人格与偏好（归 [`USER.md`](USER.md)）、工具怪癖（归 [`MEMORY.md`](MEMORY.md)）。

## 验证入口

> 填具体命令与判定标准，不写结果与耗时。

- **一键入口：** `./scripts/verify.sh`。串起契约校验 → `dotnet build NexTs.sln`（六工程）→ 端到端自测，任一步失败即以 exit 1 退出。日常只说「验过了」时跑这条。
- **构建：** `dotnet build NexTs.sln`。判定标准是 `Build succeeded` 且 0 error / 0 warning。
- **测试：** 本项目没有独立测试工程，端到端自测内嵌在宿主里；每条检查都经「改错期望值 → 必须红」验证过，因此「全绿」是有信号的结果。
- **实跑：** `dotnet run --project samples/Server.Host --no-build`。判定标准：进程 exit 0，输出含 `== NexTs v3 自测 ==` 与 `== 自测通过 ==`，且 `[0]`–`[14]` 每条检查都是 `PASS`。行为类 `实测` 以它为准；进不去时降级为 `推断`，附日志。
- **单一断言出口：** 自测里只允许用 `Check(...)` / `CheckEq(...)`，禁止裸 `Console.WriteLine` 断言——它不会让进程失败。
- **契约校验（无 .NET SDK 时）：** `python3 tools/check_contract.py`。判定标准：输出 `=== 契约校验通过（proto 注释 / MsgId / @resp 三者一致） ===`。
- **生成器产物查看：** `dotnet build` 后读 `samples/Server.Host/obj/generated/`。不入库，`.gitignore` 已忽略。

## 稳定事实

- **协议单一数据源：** `proto/messages.proto` 承载路由语义（`@kind rpc_req|rpc_resp|notify|push|internal`、`@resp`），`proto/msg_ids.json` 承载消息名→MsgId 编号。两者 + Handler 上的 `[MessageHandler(MsgIds.X)]` 由生成器交叉校验，不一致直接编译失败（NXT000–NXT012），不存在运行期才发现配错的可能。
- **命名空间约定：** 所有库项目前缀 `NexTs.`，程序集名与目录名一致（`src/NexTs.<Area>`）；示例宿主是 `samples/Server.Host`，其代码命名空间为 `NexTs.Demo`，生成代码落在 `NexTs.Demo.Generated`。改名前缀时必须连带改 `proto/msg_ids.json` 的 `csharp_namespace` / `constants_namespace`，否则生成器与 protoc 产物的命名空间会分叉。
- **依赖方向：** `Core` 零 NuGet 依赖，是唯一被所有其它项目引用的基底；`Protobuf`、`Persistence.Mongo`、`Transport.Tcp` 各自单向依赖 `Core`，彼此之间不互相引用。生成器以 `OutputItemType="Analyzer" ReferenceOutputAssembly="false"` 接入宿主，不把 Roslyn 依赖带进运行时。
- **生成器产物不入库：** `EmitCompilerGeneratedFiles=true` 让产物落在 `obj/generated/` 仅供查看；`.gitignore` 忽略 `generated/`、`bin/`、`obj/`。
- **过载边界：** 三条队列都有界（连接入站 `ServerOptions.InboundQueueCapacity`、Actor 邮箱 `ActorBase.DefaultMailboxCapacity`、在线连接数 `ServerOptions.MaxConnections`），满了让生产者等而不是丢消息；入站队列写满判定为慢消费者并断链。停服先排空在途消息（`ServerOptions.ShutdownDrainTimeout`）再拆 Actor。这些是内存上界的唯一来源，不要再引入 `Channel.CreateUnbounded`。
- **重发去重的边界：** 框架只保证「同 uid + 同 MsgId + 同 RequestId」执行一次（`ServerOptions.RequestDeduplicationWindow`，默认 2 分钟，`TimeSpan.Zero` 关闭）。客户端换 RequestId 重发，框架无从判断那是重试还是新请求——那是业务幂等键，属于 handler。只缓存成功响应：失败可能是瞬时的，缓存两分钟等于让玩家反复撞同一堵墙。
- **令牌边界：** `SignedToken` 默认宽限 10 秒（只覆盖时钟漂移，别开大——宽限期就是「已过期令牌仍可用」的时长）、最长有效期 7 天、密钥至少 32 字节。签名比对用 `FixedTimeEquals`，失败统一返回 0（不区分签名错/过期，对端不需要知道）。
- **零反射约束：** 启动期不使用 `Assembly.GetTypes()` / `Activator`；Handler 与热更模块都由生成器产出显式 `new`，这是 Native AOT 安全的前提，不要为了少写注册代码而恢复反射扫描。
- **契约里新增消息的顺序：** 先在 `messages.proto` 写 message + `@kind` 注释，再在 `msg_ids.json` 分配编号，最后才写 Handler。反序会先撞 NXT006（MsgId 不在契约里）。
