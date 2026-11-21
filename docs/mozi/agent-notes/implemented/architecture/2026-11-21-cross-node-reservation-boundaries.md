# Agent Note: 跨服与多节点——现在钉哪三处、哪些是死代码

Status: implemented

## 问题

`idea` 里讨论了「支持跨服 + 拆分多节点」要不要现在预留接口。单进程、单 zone 的代码今天跑得完全正确；拆分一旦开始，有些写法会变成重写，有些则十分钟就能改完。难点不是「要不要为分布式做准备」，而是**把「预留」缩小到真正有延期成本的那几处**——其余预留点写下去当天就是死代码，还会让人误以为已经支持了。

判断标准定成一句可算的话：**延期成本 = 改动点数量 × 是否已经产生数据或破坏契约。** 后者是乘数：一旦有玩家的数据按某个键落库，改键就不再是重构而是迁移。

## 决策

**现在不拆进程，只钉三处延期成本高的，其余全部推迟到触发条件出现。**

1. **时间源收敛到 `IClock`**（`src/NexTs.Core/Time/IClock.cs`）。墙钟 `UtcNow` 与单调间隔 `TimestampMs` 是两个成员，一处配置（`ServerOptions.Clock`）。理由：12 处散落调用且随 handler 增长；跨节点时钟对齐、令牌宽限、去重窗口、空闲回收全依赖它，不注入就只能靠真实等待或手搓时间戳测。
2. **落库键收敛到 `StateKey`**（`src/NexTs.Core/Persistence/StateKey.cs`）。这是全仓唯一一处「改晚了必须迁数据」的地方，格式由自测 `[27]` 钉住。**它后来从 `static class` 变成了独立类型**：`IStateRepository` 三个方法收 `StateKey` 而不再是 `string`，构造函数私有，唯一生成途径是 `StateKey.Of(ActorId)`。起因是 `check_arch.py` 里那三条落库键正则实测拦不住「先拼到变量再传」——正则不追数据流，继续打补丁只是假的安全感。改成类型后，字面量 / 插值 / `Convert.ToString(...)` / 变量全都编译不过（实测 CS1503），那三条正则也随之删除（检查项 10 → 7）。这是 `IClock` 用必填参数堵静默降级的同一手法：能让编译器判的，不要交给纪律。
3. **所有权表 + 会变红的检查**（`docs/mozi/local/ARCHITECTURE.md` 的「数据所有权」+ `tools/check_arch.py`）。边界原来只是文字，`PlayerSessionRegistry` 这种全进程共享字典没有任何机制阻止第二个模块直接写。9 条检查里 7 条是所有权与稳定性事实的机械形式（现已扩到 10 条，并把 `samples/` 纳入扫描——宿主才是最容易不守纪律的那半边）。**注：落库键那三条正则后来被 `StateKey` 类型取代并删除，现为 7 项。**
4. **拓扑固化到编译期常量**（`proto/topology.json` → 生成的 `Topology`）。定下的是**格式**不是**集群**：`kind → zone/node` 的扁平归属表 + `local {zone,node}`，生成 `ZoneOfKind` / `NodeOfKind` / `IsLocalKind`。这样「新加一个 ActorKind 却忘了让它可路由」在自测 `[28]` 与 NXT013 里变红，而不是等到第一个跨服调用才发现。

推迟的三项与它们的触发条件：

| 推迟项 | 触发条件 | 为什么现在不加 |
| --- | --- | --- |
| `IActorBus` / 路由层 `ActorAddress` | 第一次真的把某类 Actor 拆到另一个进程 | 只有 4 个调用点（`samples/Server.Host/Handlers.cs`），届时 5 分钟 |
| 节点间信封（traceId / deadline / 幂等键） | 第一条跨进程 internal 调用 | 内部消息已能复用 `msg_ids.json` 与 `@kind internal`，加内部信封是新增一条 protobuf 消息，不动客户端帧 |
| 持久任务池（跨进程结算、跨天重置） | 出现跨进程结算 | 当前 `PeriodicTimer` 只负责刷盘，不承担正确性；先让它变成结算依据才是错的 |

## 曾考虑的替代方案

**把 zone 拼进 `ActorId`（即 `(Zone, Kind, Key)`）。** 否决。`ActorId` 同时是领域身份和数据库主键，拼进去等于把所有已落库的 `_id` 从 `player:123` 改成 `z1:player:123`——全量数据迁移，而且把「这个玩家在哪台机器上」泄漏进领域模型。真做路由时加只在路由层用的 `ActorAddress(ZoneId, ActorId)`；「迁服」是搬库，不是改 id。这条决策已写进 `ARCHITECTURE.md` 的稳定事实与 `StateKey` 的注释。

**给客户端 `Frame` 加 `traceId` / `deadline` / `idempotencyKey`。** 否决。`Frame` 是客户端每帧都走的布局（13 字节头），加三个字段等于每帧多 16–24 字节，而客户端永远用不上它们；「内部不搞第二套协议」的实质是复用同一张 `msg_ids.json`、同一个序列化器与 `@kind internal`，不是复用字节布局。内部信封真要加时，另起一条 protobuf 消息即可。

**顺手加 `IBattleResolver` 纯函数接口。** 否决。仓库里没有任何战斗代码，现在写接口等于凭空发明领域；规则先写（`(Snapshot, Seed) → Report`，禁止注入 Actors/Persistence），等真写战斗时再抽接口。

**单区就先上 `topology.json` + 服务发现 / Redis / K8s。** 拆开看：服务发现、Redis、K8s 一律否决——单 zone 下它们是运维税，而收益（自动发现）要等多节点才存在；**只采纳配置格式本身**：`zone → owner node → 负责的 kind` 现在就定死并生成常量，因为延迟成本在「格式晚定」而不是「集群晚上」——格式定错了，已写进 handler 与部署脚本的假设就要跟着改。选扁平列表而不是 `zone → nodes → kinds` 嵌套树，是因为路由要回答的问题只有一个（给定 kind，谁负责），嵌套除了让 analyzer 里的正则解析变脆（analyzer 不能引 `System.Text.Json`）没有提供额外信息。

## 后果

收益：三处钉子都是零行为变化（`SystemClock` 与原调用点逐一同源、键格式与 `ActorId.ToString()` 相等），却把「跨节点时钟」「键格式」「谁能写共享状态」从隐式约定变成可注入、可断言、可失败的契约。`[26]` 让「过了两分钟」变成一次 `ManualClock.Advance`。

代价：`ActorBase` 的构造函数多了一个**必填**参数 `IClock`（第三个位置，没有回落）、`SignedToken` 多了一个可选参数，`ServerOptions` 多一个 `Clock` 属性，`ServerOptions.ActorFactory` 从 `Func<ActorId, IActor>` 变成 `Func<ActorId, IClock, IActor>`——这是对外可见的签名变化，第三方实现 `ActorBase` 的派生类需要重新编译，第三方工厂需要多接一个参数（源码兼容性破坏，二进制不兼容，本仓库没有发布包所以无实际代价）。工厂带 `IClock` 而不是让 Actor 自己回落到 `SystemClock`，是因为可选参数把「忘了传」变成静默降级：`ActorSystem` 用注入钟读「现在」，Actor 却用系统钟盖戳，`ManualClock` 下会被当成「一直活跃」而永不回收（默认 `SystemClock` 下永远看不出来）。必填参数把这个错变成编译错误；`[26]` 的第四条断言走一遍容器，把这条缝钉住。`check_arch.py` 的规则有维护成本：规则太松就没信号，太紧就会有人加白名单——所以每条都用「当前离线 0 处命中」校准过，且规则本身剥掉了行注释、块注释与字符串字面量，避免被自己的说明文字判红。

`ManualClock` 的 `Advance` 只向前推进（单调时间不能倒流），所以「NTP 回拨」这个场景目前**没有**测试覆盖——它是收益的动机之一，但验证它需要能伪造回拨的时钟，属于后续切片。

## 落点

- `src/NexTs.Core/Time/IClock.cs`：`IClock` / `SystemClock` / `ManualClock`。
- `src/NexTs.Core/Server/ServerHost.cs`：`ServerOptions.Clock`，传给 `Session`、`RequestDeduplicator`、`ActorSystem`；`ServerOptions.ActorFactory` 是 `Func<ActorId, IClock, IActor>`。
- `src/NexTs.Core/Actors/ActorSystem.cs`：`GetOrCreate` 把 `_clock` 递给工厂——时钟从容器到 Actor 的最后一跳也是显式参数。
- `src/NexTs.Core/Actors/Actor.cs`、`src/NexTs.Core/Security/SignedToken.cs`：构造接受可选 `IClock`。
- `src/NexTs.Core/Persistence/StateKey.cs`：唯一落库键生成点；同时是**类型**而非常量工厂，仓储接口收它而不是 `string`。
- `proto/topology.json` + `src/NexTs.SourceGenerator/TopologySpec.cs` + `CodeEmitter.EmitTopology`：归属表 → `Topology.g.cs`；歧义 / 缺 `local` / `local.zone` 不存在报 NXT013。
- `samples/Server.Host/Server.Host.csproj`：`topology.json` 作为 `AdditionalFiles` 喂给生成器。
- `tools/check_arch.py` + `scripts/verify.sh` 第 2 步：7 条架构检查，扫 `src/` 与 `samples/`。
- `docs/mozi/local/ARCHITECTURE.md`：「数据所有权」表（6 行可变状态）与三条稳定事实（时间源唯一入口、落库键是契约、拓扑是编译期常量）。
- 自测：`samples/Server.Host/Program.cs` 的 `[26]`（去重窗口到期 / 令牌宽限 / Actor 时间戳）、`[27]`（键格式）、`[28]`（拓扑归属：已用 kind 全部有归属、未登记 kind 返回 null 而非「当本地」）。
