---
name: mozi-apex
description: 在 Apex v3（本仓库）用框架做游戏服务端：加协议/推送/号段、写 MessageHandler 与 Actor 状态、接传输与仓储、改确定性战斗内核、补自测并跑 verify.sh。提到 Apex、msg_id.json、ActorBase、NextBattle、--ws/--kcp 或要在本仓库加玩法、修缺陷时使用。
---

# mozi-apex

在 Apex 里「代码落在哪、按什么顺序落、用什么证明落对了」。流程纪律走 `mozi-mode`；本技能只管框架内的落点与判据。

## 权威分工（冲突时按此顺序）

1. `docs/mozi/local/LESSONS.md` —— 本项目真实踩过的错，开工前先读。
2. `docs/mozi/local/ARCHITECTURE.md`、`docs/mozi/local/MEMORY.md` —— 稳定事实与环境事实。
3. `README.md` —— 分层、装配、传输安全边界、验收脚本。
4. `tools/check_arch.py`、`tools/check_contract.py` —— 判据，不是建议。
5. 模板：`samples/Demo.Server/`（handler / Actor / 状态）、`tests/Apex.SelfTest/`（用例）。

README 的目录树与用例编号会过期（自测用例已落在 `tests/Apex.SelfTest`，宿主仍从 `samples/Server.Host` 启动）：以 `ls src`、`ls tests/Apex.SelfTest`、`scripts/verify.sh` 为准。

## 三层唯一源

| 层 | 唯一源 | 改完必须跑 |
| --- | --- | --- |
| 契约 | `proto/messages.proto`（形状）+ `proto/msg_id.json`（编号 / 角色 / 号段）+ `proto/topology.json`（归属） | `python3 tools/check_contract.py` |
| 生成 | `src/Apex.SourceGenerator/`；`CodeEmitter` 出 7 个 `.g.cs` 到 `obj/generated`（不入库） | `dotnet build Apex.sln` |
| 业务 | `src/Apex.*`（原语）、`samples/Demo.Server`（演示业务）、`tests/Apex.SelfTest`（判据） | `./scripts/verify.sh` |

## 开工顺序

1. **定位**：这条改动属于哪一层。不确定就先 `ls src` 和 `grep -rn "class .*Handler"`，别从最像的地方下手。
2. **先契约后代码**：新消息改 proto + `msg_id.json`（`ids` 加号、`kinds` 声明角色，`rpc_req` 必填 `resp` 且指向 `rpc_resp`），跨节点再改 `topology.json`；先跑 `check_contract.py`。
3. **handler**：`[MessageHandler(MsgIds.X)] public sealed class XHandler : MessageHandlerBase<Req, Resp>`；依赖走构造参数，由 `server.RegisterGenerated()` 按类型注入。MsgId / 泛型 / 配对写错即 APX006–APX008，编译不过。
4. **状态**：`ActorBase<TState>` 子类 + `ServerOptions.ActorFactory` 装配；handler 调 `server.Actors.AskAsync<TDto>(ActorId.Player(uid), new Msg(...), ct: ct)`。`TState` 是普通 POCO（`samples/Demo.Server/Domain.cs`），绝不复用 proto 生成类。
5. **用例**：`tests/Apex.SelfTest/SelfTestXxx.cs` 写 `public static partial class SelfTestSuite`，用 `Check` / `CheckEq` 打印 `  PASS/FAIL`，再到 `SelfTestSuite.RunAsync` 末尾按编号挂一行 `await XxxAsync()`。
6. **判据**：`./scripts/verify.sh >/tmp/v.log 2>&1; echo $?` 得 0，再 `grep -E '^==|^  FAIL' /tmp/v.log`。验证时不要用管道取退出码——那会变成 grep 的 0。

## 十条不可让步

1. **编号只增不改、不回收**；新号必须落在 `ranges` 段内（APX014 / APX015）；段名与语义是否一致只能靠 review。
2. **一个 kind 只能归属一处**（APX013）；走 uid 环的 kind 只过 zone 层再整段交给环，不要在节点层判（LESSONS 2026-11-26）。
3. **零反射**：`Assembly.GetTypes()` / `Activator.CreateInstance` 会被 `check_arch.py` 拦；注册表只有生成器一条路。
4. **时间只走 `IClock`**：`DateTime.UtcNow` / `Stopwatch` / `TimeProvider` 在 `src/` 被规则拦；时钟参数必填，不给 `null` 回落。
5. **State 必须能落 BSON**：`Dictionary<int,T>` 在 Mongo 写盘时抛 `BsonSerializationException`；改形状前先 `state.ToBson()` 量一次。
6. **回包前已落库**：经济 / 库存类改完 `MarkDirty()` 并 `await CommitAsync(ct)`，失败让异常穿到 handler；新建状态由框架标脏。
7. **内部维护消息不算活跃**：新加的定时 / 自动投递要归到维护项，否则空闲回收永不触发。
8. **`PersistError` 必须有宿主侧汇总出口**，否则大批量落库失败可以在日志里零字。
9. **战斗内核零 `float` / 零 `System.Random` / 零包引用**（`src/NextBattle.Core`）；规则变 = 升 `BattleSetup.Version`；黄金向量只追加不修改。
10. **生成物不入库**：`obj/generated`、`bin/` 不提交；改契约或生成器后由 build 重出。

## 判据表

| 要证的事 | 命令 | 失败形状 |
| --- | --- | --- |
| 契约自洽 | `python3 tools/check_contract.py` | `APX0xx`、越段 / 重叠号段 |
| 边界没越线 | `python3 tools/check_arch.py` | 规则名 + 文件:行 |
| 全链路 | `./scripts/verify.sh >/tmp/v.log 2>&1; echo $?` | 非 0；tcp / ws / kcp 的 PASS 条数不一致 |
| 单条传输 | `dotnet run --project samples/Server.Host -- --ws`（或 `--kcp`） | 与 tcp 的 PASS 条数不同 |
| 战斗确定性 | `samples/Bench.CardSlg/bin/Debug/net10.0/Bench.CardSlg --battle-bench 20000 --battle-units 12` | `mismatches != 0` |
| 黄金向量 | 同一程序 `--battle-vectors` 与 `src/NextBattle.Core/battle-vectors.gold.txt` 逐字节 diff | 有 diff |
| 真仓储 | `scripts/verify_mongo.sh` / `scripts/verify_mysql.sh` | 连接失败、并发丢写 |

`verify.sh` 共 8 步：契约 → 边界 → build → 三传输自测 → Mongo → MySQL → 战斗基准 → 黄金向量。两个 verify 并发会撞 3s 等待假红（LESSONS 2026-11-26），判回归前先确认没有并发的自测在跑。

## 边界

- 流程、切片、提交、复审 → `mozi-mode`；本技能不重复它。
- nextmvp 双端（Unity / Fantasy / skynet）→ `next-dev`。Apex 只借了「零反射 + 源生成 + 契约即路由」，没有 ECS / FTask / Roaming / Control Center。
- Unity 侧不在本仓库：`MsgIds.cs` / `MsgMeta.cs` 由游戏仓的 `tools/proto/gen.sh` 生成，本仓只出 TS / Go 常量与 proto 描述符。
- 上线、容量、备份门禁不归本技能；README 里的容量数字是观测，不是承诺。
