# Agent Note: 跨服与多节点——现在钉哪三处、哪些是死代码

Status: implemented

## 问题

`idea` 里讨论了「支持跨服 + 拆分多节点」要不要现在预留接口。单进程、单 zone 的代码今天跑得完全正确；拆分一旦开始，有些写法会变成重写，有些则十分钟就能改完。难点不是「要不要为分布式做准备」，而是**把「预留」缩小到真正有延期成本的那几处**——其余预留点写下去当天就是死代码，还会让人误以为已经支持了。

判断标准定成一句可算的话：**延期成本 = 改动点数量 × 是否已经产生数据或破坏契约。** 后者是乘数：一旦有玩家的数据按某个键落库，改键就不再是重构而是迁移。

## 决策

**现在不拆进程，只钉三处延期成本高的，其余全部推迟到触发条件出现。**

1. **时间源收敛到 `IClock`**（`src/NexTs.Core/Time/IClock.cs`）。墙钟 `UtcNow` 与单调间隔 `TimestampMs` 是两个成员，一处配置（`ServerOptions.Clock`）。理由：12 处散落调用且随 handler 增长；跨节点时钟对齐、令牌宽限、去重窗口、空闲回收全依赖它，不注入就只能靠真实等待或手搓时间戳测。
2. **落库键收敛到 `StateKey.Of`**（`src/NexTs.Core/Persistence/StateKey.cs`）。这是全仓唯一一处「改晚了必须迁数据」的地方，格式由自测 `[27]` 钉住。
3. **所有权表 + 会变红的检查**（`docs/mozi/local/ARCHITECTURE.md` 的「数据所有权」+ `tools/check_arch.py`）。边界原来只是文字，`PlayerSessionRegistry` 这种全进程共享字典没有任何机制阻止第二个模块直接写。7 条检查里 6 条是所有权与稳定性事实的机械形式。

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

**单区就先上 `topology.json` + 服务发现 / Redis / K8s。** 否决（部分采纳，见下）。单 zone 的配置面是死配置，5 人团队的后端运维税大于收益；但**格式**现在就定死：`zone → owner node → 负责的 kind`，等第二个 zone 出现时生成器直接吃这个格式出常量。

## 后果

收益：三处钉子都是零行为变化（`SystemClock` 与原调用点逐一同源、键格式与 `ActorId.ToString()` 相等），却把「跨节点时钟」「键格式」「谁能写共享状态」从隐式约定变成可注入、可断言、可失败的契约。`[26]` 让「过了两分钟」变成一次 `ManualClock.Advance`。

代价：`ActorBase` / `SignedToken` 的构造函数多了一个可选参数，`ServerOptions` 多一个 `Clock` 属性——这是对外可见的签名变化，第三方实现 `ActorBase` 的派生类需要重新编译（源码兼容，二进制不兼容，本仓库没有发布包所以无实际代价）。`check_arch.py` 的 7 条规则有维护成本：规则太松就没信号，太紧就会有人加白名单——所以每条都用「当前离线 0 处命中」校准过，且规则本身剥掉了注释与字符串字面量，避免被自己的说明文字判红。

`ManualClock` 的 `Advance` 只向前推进（单调时间不能倒流），所以「NTP 回拨」这个场景目前**没有**测试覆盖——它是收益的动机之一，但验证它需要能伪造回拨的时钟，属于后续切片。

## 落点

- `src/NexTs.Core/Time/IClock.cs`：`IClock` / `SystemClock` / `ManualClock`。
- `src/NexTs.Core/Server/ServerHost.cs`：`ServerOptions.Clock`，传给 `Session`、`RequestDeduplicator`、`ActorSystem`。
- `src/NexTs.Core/Actors/Actor.cs`、`src/NexTs.Core/Security/SignedToken.cs`：构造接受可选 `IClock`。
- `src/NexTs.Core/Persistence/StateKey.cs`：唯一落库键生成点。
- `tools/check_arch.py` + `scripts/verify.sh` 第 2 步：7 条架构检查。
- `docs/mozi/local/ARCHITECTURE.md`：「数据所有权」表（6 行可变状态）与两条稳定事实（时间源唯一入口、落库键是契约）。
- 自测：`samples/Server.Host/Program.cs` 的 `[26]`（去重窗口到期 / 令牌宽限 / Actor 时间戳）、`[27]`（键格式）。
