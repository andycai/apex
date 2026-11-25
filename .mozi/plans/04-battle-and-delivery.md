# Plan 04 — 战斗内核与交付边界

> 覆盖：#12(P1) 确定性战斗内核 · #8 跨仓版本边界 · #19 安全补强 · #18 IL2CPP 验证
> 波次：**可立即并行**（不依赖 Plan 01/02/03，但结论喂给 Plan 03 的容量估算）｜规模 4–6 周

---

## 1. 目标

三件事，都不是"框架内部"的活，但决定这套东西能不能真的上生产：

1. **战斗确定性**——你确认的方案是"前后端同一套，前端算完，后端再算一遍做校验"。这个方案能不能成立，唯一取决于**同一输入是否逐帧同结果**。这一点现在零基础设施。
2. **跨仓版本边界**——`next/Server/Host/Next.Server.Host.csproj` 现在用 **8 个 `ProjectReference`** 直连 nexts（`NexTs.Core`/`Protobuf`/`Transport.{Tcp,WebSocket,Kcp,Composite}`/`Persistence.Mongo`），nexts 一改业务仓编译就红。
3. **交付前的三件小事**——安全补强、IL2CPP 验证、过期文档修正。

---

## 2. 完成判据（全部可跑）

| # | 判据 | 进度 |
| --- | --- | --- |
| 1 | **同一战斗输入跑 100 次，结果哈希逐字节相同** | ✅ `[78]` 29 条 + `--battle-bench` 每轮比对 |
| 2 | **arm64(macOS) / x86_64(Linux) / IL2CPP(iOS 模拟器) 三平台结果哈希一致** | ⬜ |
| 3 | 单场战斗重算耗时测出（p50/p99），写进容量表 | ✅ 12 单位 p99 0.036ms / 60 单位 0.183ms |
| 4 | 客户端上报的是**输入流 + 种子 + 摘要**（不是只报摘要），服务端重算后比对，不一致率可观测 | ✅ 契约 + 票表 + 端到端 `[79]` 30 条 |
| 5 | 业务仓升级框架**只改版本号**，不改一行代码即可编译通过 | 🟡 框架侧 ✅（`scripts/pack.sh` 打包+消费冒烟 13 包）；业务仓未换 |
| 6 | 密钥支持 `kid` 轮换；同一账号可踢指定设备（jti 级）；GM 操作有审计记录 | ✅ `[82]` 19 条 + `[83]` 20 条（管理消息带 `admin` 权限闸与配额） |
| 7 | Unity IL2CPP 构建下客户端自测全绿（现在 README 自认未验） | ⬜ |

---

## 3. 范围与步骤

### 3.1 #12(P1) 确定性战斗内核（L，2–3 周）

**新工程 `src/NextBattle.Core`** —— 硬约束（这是整份计划的地基，破一条整个方案失效）：

- **纯 C#**：零 Unity API、零服务端 API、零 NuGet。同一份源码被 Unity `Game.HotUpdate` 与 nexts 双向编译。
- **定点数 Q32.32**，不用 `float`/`double`。浮点在 IL2CPP 与 JIT 之间、在不同 arm 芯片之间都可能不一致（FMA 合并、x87 80 位中间精度）。
- **自研 seeded PRNG**（xorshift128+ 或 PCG），禁 `System.Random`（实现随运行时版本变）、禁 `Guid.NewGuid`、禁 `DateTime.Now`。
- **禁依赖 `Dictionary`/`HashSet` 迭代顺序**——用有序容器或显式排序后再遍历。
- **三角函数查表**，不调 `Math.Sin`（各平台 libm 末位不同）。

**协议设计（关键）**：

```
C2G_BattleStart  → 服务端生成 seed + 战斗版本号，回给客户端
C2G_BattleReport → { battleId, seed, 输入流(压缩), 结果摘要 }
G2C_BattleResult → { ok | mismatch, 权威奖励 }
```

**必须遵守**：种子由**服务端**发，不能让客户端带种子——否则客户端可以刷种子找有利开局，"前端算完后端校验"就变成了"前端挑结果"。

**校验策略与容量闸**：

先测出单场重算耗时，再定策略：
- 若 p99 < 20ms → **全量重算**（最安全）
- 若 20–50ms → 全量重算 + 重算放到独立 lane（不占连接主循环，配合 Plan 02 的 #13）
- 若 > 50ms → **抽样重算（比例可配）+ 异常必重算**（客户端摘要异常、奖励超阈值、玩家被举报）

这个数字直接决定 Plan 03 的节点数：40 个逻辑服是按"纯转发"估的，每服 5000 在线若每秒 10 场战斗、每场 200ms，就需要 2 核专职。

**录像**：输入流 + 种子 + 战斗版本号 ≈ **几 KB**（不是 100KB 状态），保留 N 天，用于复盘与举报仲裁。

**风险**：
- 确定性是最容易被"顺手优化"破坏的性质。必须有一条 CI：每次提交跑 100 次同输入比对哈希。没有这条，三周后一定漂移。
- 数值策划改表 = 改战斗行为 → **战斗版本号必须跟配置表版本绑定**，老录像要用老版本回放。

#### 实施记录（核心 + 上报协议 + 录像与回放已落地 2026-11-25；三平台未做）

新工程 `src/NextBattle.Core`（6 文件 / 约 1050 行，已 `dotnet sln add`）：`Fix.cs`、`FixMath.cs`、`BattleRandom.cs`、`BattleModel.cs`、`BattleEngine.cs`、`BattleCommandCodec.cs`。

**四处偏离计划原文，都是实施中被 netstandard2.1 逼出来的**：

| 计划原文 | 实际做法 | 为什么改 |
| --- | --- | --- |
| Q32.32 定点 | **Q16.16**（`FractionBits = 16`） | Q32.32 的乘除要 128 位中间量，netstandard2.1 既无 `Int128` 也无 `Math.BigMul`，只能手写移位减法（上百行，每行写错都静默破坏确定性）。Q16.16 用 `long` 中间量就能精确算完乘除，值域 ±32767 覆盖血量/攻击/距离/百分比。真需要大数应给战斗一个缩放系数——那是业务选择、可见、能写进版本号；加宽定点类型是基础设施选择、出错时静默 |
| 三角函数查表 | **整数归约 + 7 阶泰勒** | 误差 ≈1.6e-4，比 Q16.16 精度 1.5e-5 大一个数量级，命中/扇形判定够用；要精确弹道应加表而不是加阶数。关键是**不调 `Math.Sin`**（libm 末位随芯片/运行时变） |
| `TargetFramework` 未指定 | **`netstandard2.1`** | Unity 2021.3+ 能直接吃的最低公共面。一旦有人在这里用 `Int128`/`Math.BigMul`/`ArgumentOutOfRangeException.ThrowIfNegative` 这类 net6+ API，服务端编译通过而 Unity 侧失败——把约束交给编译器而不是纪律 |
| 「用有序容器」 | 线性查找 + 插入排序 | 用 `Dictionary` 等于把迭代顺序交给运行时实现细节；`Array.Sort` 不稳定，同一 tick 内两条指令先后会随实现变，而先后会改变伤害结算顺序。上限 1024 单位，线性不是瓶颈 |

**设计要点**：
- 溢出**饱和而非回绕**：回绕会把 30000 点血变成 -30000（单位满血复活），这是可利用的；饱和的代价是一次比较。
- `Fix.ToString()` 纯整数格式化、不碰 `CultureInfo.CurrentCulture`。
- `BattleRandom` 是 **struct**（每场战斗各自一份状态，不存在「多线程共用一个随机源」这种不可重放写法），xorshift128+ 配 splitmix64 播种（全零是 xorshift 不动点，种子 0 时替换成常数）。`NextInt` 用 Lemire 乘移取高位而非取模。
- `BattleSetup` **构造期复制两个数组**：让调用方能在模拟中途改数组而录像没变，是确定性最难查的一类破坏。
- 每 tick 两轮：先执行本 tick 指令（tick 升序 + 输入顺序），再让未出手的存活单位按速度顺序自动普攻。同一回合多条指令只认第一条——**否则「下了指令」等于「攻击两次」，而这个 bug 在对称阵容下完全看不出来**（第一版就是这个 bug）。
- 胜负先比存活数，双方都有活人时**比剩余血量比例不比绝对值**（比绝对值会让「3 个残血小兵」输给「1 个残血大 boss」）。
- `Strike` 里**掷骰必须在任何提前返回之前完成**：若「目标已死就不掷」，随机序列会随战斗进程分叉，两端只要有一处判定顺序不同就再也追不回来。
- 摘要混入版本号、种子、每次出手的 (attacker, target, damage, crit)、全部血量、存活位、回合数、出手数、胜方。哈希用 FNV-1a 8 字节版，**逐字节移位循环而不是 `BitConverter`**（后者按机器字节序，大小端机器必须得同一个哈希）。

**判据实测**：
- 判据 1 ✅ `tests/NexTs.SelfTest/SelfTestBattle.cs` 的 `[78]` 29 条全 PASS，其中核心一条是「同一输入跑 100 次，摘要逐字节相同」；另有换种子/换版本号/改单位血量/改指令流各自必须改变摘要，以及「构造后改原数组不影响已构造的 setup」。
- 判据 3 ✅ `samples/Bench.CardSlg/BattleBench.cs`（`--battle-bench N --battle-units M`）：

| 阵容 | 回合 / 出手 | p50 | p99 | max | 单核吞吐 |
| --- | --- | --- | --- | --- | --- |
| 6v6（12 单位） | 17 / 101 | **0.026ms** | **0.036ms** | 14.5ms（首次 JIT） | ≈27,800 场/s |
| 30v30（60 单位） | 24 / 460 | 0.163ms | 0.183ms | 0.394ms | ≈5,500 场/s |

  → **比计划假设的 200ms/场 快三个数量级**。Plan 03 里「每服每秒 10 场、每场 200ms 需 2 核专职」的估算可以作废：12 单位一场占 0.036ms，**单核就能仲裁近 3 万场/s**，跨服服不需要为战斗单独开机器。判据从「p99 < 20ms 就全量重算」收紧为 **p99 < 5ms 且结果摘要 100% 一致**，两条都过，故策略定为**全量重算**（不抽样）。
- 判据 2 / 5 / 6 / 7 未开始：三平台哈希（需 Unity/IL2CPP）、跨仓打包、`kid` 轮换、IL2CPP 验证。

#### 实施记录（判据 4 上报协议，已完成 2026-11-25）

**契约**（`proto/messages.proto` 尾部 4 条 + `proto/msg_id.json` 号段 18015–18018）：`BattleStartReq{stage_id}` / `BattleStartRes{code, battle_id, seed, rule_version}` / `BattleReportReq{battle_id, command_stream, result_hash, ticks, actions, winner_side}` / `BattleReportRes{code, accepted, server_hash, coins}`。`BattleStartReq` 配了 `quota {perSecond: 1, burst: 2}`——开战是低频动作，被刷说明客户端在循环重开以抽种子。

**三条不写在计划里但比计划更要紧的约束**（写进 proto 注释）：

| 约束 | 做错会怎样 | 落点 |
| --- | --- | --- |
| 种子必须**服务端**签发，且密码学随机 | 客户端自带种子 = 自带开局；用时间戳/`Random` 则可由 battle_id 反推 | `BattleStartHandler`（`RandomNumberGenerator.Fill`），种子由 `session.UserId` 持有 |
| 票**兑换一次即作废** | 同一场战斗能交两份结果，挑有利的那份领奖 | `src/NexTs.Core/Battle/BattleTicketStore.cs` 的 `TryRedeem`（`TryRemove` 语义） |
| 比的必须是**摘要**而不是胜负 | 「改了伤害公式但恰好还赢」会被放行，而那正是最需要发现的一类改动 | `DemoBattleVerifier.Verify` 比 `outcome.Hash64 != req.ResultHash` |

**新增文件**：`src/NexTs.Core/Battle/BattleTicketStore.cs`（`BattleTicket` record + `Issue`/`TryRedeem`/`Issued`/`Redeemed`/`Rejected`；容量满时抛而不是静默丢票——「丢票 = 玩家白打一场」）；`src/NextBattle.Core/BattleCommandCodec.cs`（每条 12 字节定长，手写移位而非 `BitConverter`，长度不是 12 的整数倍直接抛）；`samples/Demo.Server/BattleVerifier.cs`（`DemoBattleRules` + `DemoBattleVerifier`）；`samples/Demo.Server/BattleHandlers.cs`（`BattleStartHandler`/`BattleReportHandler`）。

**接线**：`ServerHost` 的构造把 `BattleTickets = new BattleTicketStore(_options.Clock, _options.BattleTicketCapacity)` 直接登记进 `Services`（`ServerOptions.BattleTicketCapacity` 默认 `BattleTicketStore.DefaultCapacity = 8192`）——放框架而不是逐个宿主 `Services.Add`，因为 `RegisterGenerated()` 的调用点有十多处，漏一处就是 `Require` 在启动时抛「未注册服务」。`NexTsTelemetry` 新增第 10 个仪器 `nexts.battle.mismatch`。

**四个「看起来在防、其实没防」的坑，都被 `[79]` 钉住**：
- 票能兑换两次；
- 冒领失败后票还留在表里（应该一并删掉：那串 id 无论如何都不该再被兑换）；
- 只比胜负；
- 「奖励写死 100」——这套演示数值下 1 号阵营更强，奖励实际是 20；断言改成「按客户端自己算出的胜方对账」，否则改数值就要改测试。

**判据 4 实测**：`tests/NexTs.SelfTest/SelfTestBattleVerify.cs` 的 `[79]` **30 条全 PASS**，含端到端「开战 → 客户端用服务端种子重算 → 上报 → 领奖」「同一战斗号重报 409」「篡改摘要 422 且服务端哈希原样返回」「畸形指令流 400」「凭空造战斗号 409」。`./scripts/verify.sh` → `== 全部通过 ==`、exit=0，其中第 6 步 `20000 轮同输入、摘要逐轮相同`、p99 0.031ms、单核 3.2 万场/s。

#### 录像与回放（已完成 2026-11-25）

**为什么「已经重算过一遍」还要存一份**：重算回答的是「这一次对不对」；录像回答的是「当时到底打了什么」。三个月后玩家申诉、或者怀疑某次数值改动有问题时，没有录像，这两个问题的唯一答案都是「不知道」。

**存在哪、存在哪个工程**：

| 类型 | 位置 | 理由 |
|---|---|---|
| `BattleRecording` / `IBattleRecordingSink` / `InMemoryBattleRecordingSink` / `BattleReplay` | `src/NextBattle.Core/BattleRecording.cs` | 客户端也要读同一份格式（战报回放）。放服务端框架里会迫使 Core 反向依赖战斗内核；放内核里两端共读 |
| `MongoBattleRecordingSink` | `src/NexTs.Persistence.Mongo/` | 与其它适配器在一起。代价是本工程多一个 `NextBattle.Core` 引用，收益是「录像只有一个实现」 |

**三个刻意的选择**：

1. **存输入不存过程**：种子 + 规则版本 + 单位表 + 指令流。过程随时能重算，输入不变。这也是战斗做成定点的全部意义——换掉定点，录像就退化成只能看不能验的日志。
2. **种子与摘要存 16 进制字符串**：MongoDB 没有无符号 64 位整型，`ulong` 超过 `long.MaxValue` 时驱动直接抛——而那正好是一半的种子。
3. **`_id` 就是 battleId + `ReplaceOne{IsUpsert}`**：先删后插中途崩会永久丢一条；覆盖写让「重放同一份上报」变成无操作，而不会撞 `_id` 把一次正常重试变成一次写失败。

**回放只能算，不能发奖**：任何让回放能改玩家状态的设计，最后都会变成「重放一次录像刷一次奖励」。

**录像端是可选依赖**（`BattleReportHandler(..., IBattleRecordingSink? recordings)`）：框架不认识战斗模型，所以它只能由宿主登记。生产宿主在 `samples/Server.Host/Program.cs` 里显式登记并在启动时打印落地端（`[battle] 录像落地端 = MongoDB battle_recordings（TTL 30 天）` 或 `内存（重启即丢，仅开发环境可接受）`）——「以为有录像、申诉时发现什么都没有」是这类功能最典型的失败方式。

**录像写失败必须可见**：`nexts.battle.recording_failed` 计数器（正常恒 0）。录像丢失是**延迟暴露**的失败，今天丢了没人知道，三个月后申诉才发现那场战斗查不清。不埋一个当场能报警的指标，这个功能会一直「看起来在工作」。

**`[79]` 新增 7 条断言**（现 37 条）：通过的战斗留下录像 / 记的是「摘要一致」/ 存的是服务端种子 / 带着当时的规则版本 / **录像重算出的摘要与当时一致（回放链路可用）** / **摘要不一致的战斗同样留下录像（申诉时唯一能看的证据）** / 不一致的录像重算后仍然对不上（能复现当时的争议）。

**仍未做**：跨服战里「A 服玩家 vs B 服玩家」由哪个节点仲裁（依赖 Plan 03 判据 3 的双进程验证）；判据 2 三平台哈希。

**判据 1 的 CI 缺口（必须补）**：现在第 1 条只在 `[78]` 里跑 100 次，是自测的一部分而非独立 CI 门。计划原文要求的是「每次提交跑」——`tools/check_arch.py` 第 9 条已经能拦住新增 NuGet，但拦不住「把 `Round()` 换成 `(int)`」这类改动。补法：`BattleBench` 已经每轮比对摘要（`--battle-bench` 里 `mismatches != 0` 直接 FAIL），把它挂进 `verify.sh` 即可，比另起一个测试工程省一层脚手架。

### 3.2 #8 跨仓版本边界（S，3–5 天）

现状：`next/Server/Host` 8 个 `ProjectReference`。两个方案：

- **A（推荐）：本地 NuGet 源**。`NexTs.Core`/`Protobuf`/`Transports`/`Generator` 打包成 `NexTs.*` 版本化包，业务仓用 `PackageReference`。源生成器以 Analyzer 形式打包（`OutputItemType="Analyzer"` 已在新仓 `Next.Server.Host.csproj` 用过）。
- **B：submodule 固定 SHA** + 一组兼容性用例。更省事，但升级仍需人工 diff。

**A 的额外好处**：强制把"框架不该知道业务"这条边界变成物理边界——包一旦发出去，业务仓就不可能 `internal` 穿透。

**风险**：源生成器的 Analyzer 打包 + `AdditionalFiles`（`msg_id.json`/`topology.json`/Unity proto）跨包传递有坑，需要一次 spike 验证。

#### 实施记录（框架侧已完成 2026-11-25；业务仓未改）

走了 A 方案，但**只动框架仓**。不动 `../next` 的理由：那是另一个仓、另一套发布节奏，改它要让它的作者知道；这里把改法写成可执行的步骤，谁执行谁负责验。

**1. 单一版本号源**（新 `Directory.Build.props`，仓库根）

```xml
<NexTsVersion>1.0.0</NexTsVersion>
<Version>$(NexTsVersion)</Version>
<AssemblyVersion>$(NexTsVersion).0</AssemblyVersion>
```

混版本是这类拆分最典型的坑：Core 是 1.2 而 Transport 还是 1.1，编译能过，运行时在某个泛型实例化上炸，而且只在特定包组合下炸。所以版本号只能有一个来源。

同时把「谁是交付物」写死：路径不含 `/src/` 的工程（`samples`/`tests`/`bench`）一律 `IsPackable=false`。

**2. 分析器包必须落在 `analyzers/`**

`src/NexTs.SourceGenerator` 加：

```xml
<SuppressDependenciesWhenPacking>true</SuppressDependenciesWhenPacking>
<DevelopmentDependency>true</DevelopmentDependency>
<None Include="$(OutputPath)$(AssemblyName).dll" Pack="true"
      PackagePath="analyzers/dotnet/cs" Visible="false" />
```

这正是计划里点名的那个坑，实测表现是：包造出来了、也装上了，但编译报「没有 `Generated` 命名空间」——因为 dll 落在 `lib/` 时 NuGet 把它当运行时引用，Roslyn 根本不会加载它。

**3. `scripts/pack.sh`：打包 + 消费冒烟**

`dotnet pack` 成功只说明包造出来了。真正要证的是「只引 nupkg 就能编译、源生成器还在产出代码」，所以脚本第二步用 `mktemp` 建一个临时工程，只靠 `artifacts/nuget` 这个本地源编译并运行：

```
13 个包
== 冒烟：用这些包编译一个临时工程 ==
  AddCoinsReq 号 = 18004（生成器产物）
  本服 = z1/node-1（拓扑生成物）
  帧头 = 13 字节
  战斗摘要 = 87f47814a6fa99f5
== 打包与消费冒烟通过 ==
```

它还硬断言分析器 dll 在 `analyzers/dotnet/cs` 下——布局错了就直接红，而不是等到业务仓编译时才发现。

**4. 业务仓改法（未执行，写在这里供执行者用）**

```xml
<!-- next/Server/Host/Next.Server.Host.csproj -->
<ItemGroup>
  <PackageReference Include="NexTs.Core" Version="1.0.0" />
  <PackageReference Include="NexTs.Protobuf" Version="1.0.0" />
  <PackageReference Include="NexTs.Transport.Tcp" Version="1.0.0" />
  <PackageReference Include="NexTs.Transport.WebSocket" Version="1.0.0" />
  <PackageReference Include="NexTs.Transport.Kcp" Version="1.0.0" />
  <PackageReference Include="NexTs.Transport.Composite" Version="1.0.0" />
  <PackageReference Include="NexTs.Persistence.Mongo" Version="1.0.0" />
  <PackageReference Include="NexTs.SourceGenerator" Version="1.0.0" />
</ItemGroup>
```

加一个 `nuget.config` 指向框架仓的 `artifacts/nuget`（或私有源）。**`AdditionalFiles` 三条必须留在业务仓自己的 csproj 里**：`msg_id.json` / `topology.json` / Unity proto 是业务资产的指针，不能让框架包替它决定（决定了的后果是「换个 Unity 目录就得重发框架包」）。

**风险与代价（实测）**：

| 项 | 说明 |
|---|---|
| 源码调试 | 换成 `PackageReference` 之后 F11 进不去框架源码，要 `SourceLink` + 符号包，或保留一个「开发用」的 `Directory.Build.props` 分支 |
| 发包历史 | 包一旦发出去就不能删（同级版本可覆盖，已缓存的人拿不到新版）。规则：**版本号只加不减，坏包换号** |
| 验什么 | 升级框架后必须跑的业务侧验证：登录闭环、`MsgIds` 编译通过（证明生成器吃的 `AdditionalFiles` 还是那份）、一个战斗上报能过校验（证明两边 `NextBattle.Core` 同版本） |

**没有做**：私有 NuGet 源（现在是本地目录）、CI 里自动发包（现在手动 `./scripts/pack.sh`）、版本兼容性用例（判据 5 要求「业务仓升级框架不需要改代码」——这条要等业务仓真换过去之后才能验）。

### 3.3 #19 安全补强（S，3–5 天）

**先修文档**：README 里"令牌没有 nonce/吊销表"是**过期描述**——`src/NexTs.Core/Security/TokenRevocations.cs` 已实现按账号签发时刻截止线吊销（`ConcurrentDictionary<long, Entry>`，`_retention` 默认 7 天，含"为什么不逐票记 jti"的三条理由注释）。这条要改，否则后来的人会重复实现。

缺的三项：
- **密钥轮换**：令牌头带 `kid`，同时接受新旧两把（宽限期可配），到期下线旧钥。
- **设备级踢人**：账号级吊销已有（`IssuedBeforeUnix`），缺"只踢 iPhone 不踢 iPad"→ 需要 jti 级或 `(uid, deviceId)` 级。
- **GM 审计**：谁在什么时候改了什么，落库不可删。

现有安全基线已经不弱，别推翻：PBKDF2-SHA256 210k + `FixedTimeEquals` 定长比较（`DemoAccounts.cs`）、HMAC 令牌换代（重登即作废旧票、不用撤销表）、TLS 选项 + 握手超时 + 可选 mTLS（`TlsServerOptions.cs`）。

#### 实施记录（三项已落地，管理消息已完成 2026-11-25）

| 计划写的 | 实际做的 | 为什么 |
|---|---|---|
| 令牌头带 `kid`，同时接受新旧两把 | 令牌格式五段→**六段** `uid.expires.sid.iat.kid.mac`，`TokenKeyRing` 多把钥共存，`Issue` 用 `IssuingKid` | 没有 `kid` 时验签方只能把所有钥试一遍，而且「旧钥什么时候能删」永远没有依据。六段不向后兼容是故意的：五段票没有编号，留着它等于所有钥永远删不掉 |
| 设备级踢人需要 jti 级或 `(uid, deviceId)` 级 | 走 `(uid, deviceId)` 坐标的**独立截止线**（`TokenRevocations.RevokeDevice`），**没有**引入 jti | 每张票记一条 jti 会把「一张内存表」变成「每个在线玩家每张票一条」，而需求只是「某台设备的旧票作废」。jti 是另一个需求（单票作废），要单独设计 |
| GM 审计「落库不可删」 | `AuditLog` + `IAuditSink` + `MongoAuditSink`（**类里没有 Update/Delete 代码路径**，集合 `audit_log` 只 Insert） | 只靠代码自律不够：配套要求数据库账号只给这条集合 `insert` 权限，已写进类注释 |
| （未写）审计失败怎么办 | **不把运维动作打回去**，只计数（`AuditLog.Failed` + `nexts.audit.failed`） | 审计库短暂不可用就拒绝封号，等于让「库出问题」升级成「出事时没法止血」。代价是可能缺一条，所以失败必须可见 |
| （未写）两个动作是两件事 | `KickDeviceAsync` 断连接 + `RevokeDevice` 作废票，**调用方必须都做** | 只断连接，客户端拿没过期的票立刻重连又回来；只作废票，那条已连上的会话会活到它自己断为止 |

**新增/改动文件**：
- `src/NexTs.Core/Security/SignedToken.cs`：`TokenKey`（`MaxKidLength=32`、字符集 `[A-Za-z0-9_-]`、材料 ≥ 32 字节）、`TokenKeyRing`（重复 kid 抛、签发 kid 不在环里抛、`Single(material)` 兼容旧构造）；`VerifyClaims` 段数必须 6、`kid` 不在环里先 `TokenUnknownKid.Add(1)` 再拒；全部检查过后才 `TokenKidUsed.Add(1, tag kid)`——**伪造票也顶旧编号计数会让轮换收尾判断反方向**。
- `src/NexTs.Core/Security/TokenRevocations.cs`：`_deviceCuts`（`ConcurrentDictionary<(long Uid, string Device), Entry>`）、`RevokeDevice`/`IsDeviceRevoked`/`DeviceCount`、`SweepIfCrowded` 两张表一起清；类注释写明「设备级只能在**登录时**判（令牌里没设备字段），已连着的必须靠 `KickDeviceAsync` 主动断，两件事必须同时做」。
- `src/NexTs.Core/Security/AuditLog.cs`（新 158 行）：`AuditEntry(AtUtc, OperatorUid, Action, TargetUid, DeviceId, Detail)`、`IAuditSink`、`AuditLog`（时间取注入的 `IClock`，写失败吞但计数）、`InMemoryAuditSink`（有界环形，仅开发/测试）。
- `src/NexTs.Persistence.Mongo/MongoAuditSink.cs`（新 116 行）：只 `InsertOneAsync`，索引 `at_desc` + `tgt_at`。
- `src/NexTs.Core/Sessions/Session.cs`：`DeviceId`（`MarkAuthenticated(uid, deviceId)` **先落设备再早退**，否则重连后「踢这台设备」找不到它）、64 字符 + 无控制字符校验。
- `src/NexTs.Core/Server/ServerHost.cs`：`KickDeviceAsync(uid, deviceId, operatorUid, ct)`（返回断开条数、写审计且**断了 0 条也记账**）、`KickSessionAsync`（顶号与踢设备共用出口）、`ServerOptions.AuditSink`、`Audit` 属性。
- 仪器：`nexts.token.kid_used` / `nexts.token.unknown_kid` / `nexts.audit.failed`。

**`[82]` 19 条全 PASS**：吊销表语义 12 条（未踢不算 / 截止前作废 / 同秒 fail closed / 截止后可用 / 另一台设备不受影响 / 另一账号同名设备不受影响 / 没报设备不判 / 条目计数 / 不后退 / 再踢推进 / uid=0 拒 / 空白拒）+ 端到端 7 条（设备标识落到会话 / 踢断活会话 / 审计记下操作者与目标 / 连断开都留痕 / 同账号另一台设备照常登录 / 再踢是空操作 / 踢另一台只影响它）。

**一个不能回避的事实**：这个框架**一个账号同时只有一条会话**（`PlayerSessionRegistry` 是 uid → 一条连接，再登就是顶号）。所以「踢 iPhone 不踢 iPad」不是「两条里挑一条」，而是「这台设备的存量票作废 + 如果正连着就断掉，它必须重登；另一台设备的票不受影响」。多端同时在线的产品要改的是会话模型本身（uid → 多个 session），不是这条 API。

#### 管理消息（已完成 2026-11-25）

**为什么最后还是要给运维一条线上通路**：只留进程内 API 等于「线上出事只能停服改配置再起来」——那不是止血手段。但把这类消息放进客户端协议就是往攻击面上加东西，所以三条约束缺一不可：

| 约束 | 落点 |
|---|---|
| 显式权限 | `ServerOptions.MessagePermissions[MsgIds.AdminKickUserReq] = "admin"`，闸门在 `ServerHost` 统一判（handler 不再重复判，否则「哪条消息要什么权限」会有两份声明） |
| 单独配额 | `msg_id.json` 里 `perSecond: 1 / burst: 2`——运维不会有第二次连击，一条消息就能刷满运维通道才是风险 |
| 全量审计 | 每次动作一行，含操作者、目标、设备、原因、断开了几条 |

**两个契约消息**：`AdminKickUserReq/Res`（18019/18020）、`AdminKickDeviceReq/Res`（18021/18022）。

**`AdminOps` 把两件事绑成一个动作**：只断连接没用（票没过期，一秒后重连回来），只作废票也没用（已连着的那条继续玩到下次重连）。所以对外只暴露「踢」，内部保证两步都做，且**先作废票再断连接**——反过来会在断开与作废之间留一个走票路径的重连窗口。

**操作者取会话 uid，不取消息字段**：让客户端自报「我是谁」等于把审计记录交给被审计的人填写。

**`AdminOps` 是可选依赖**（`AdminKickUserHandler(AdminOps? admin)`）：三十多处不关心运维的测试宿主不必逐个登记。但真发这条消息时缺它必须回 `Unavailable` 而不是静默成功——静默成功会让运维以为人已经踢了。

**这条消息不是封号**：断掉之后客户端拿票或密码重登立刻就回来。真正的封禁要在登录路径上判一个账号级状态（且要落库），那是另一件事，不能靠踢人假装。

**`[83]` 20 条断言**：非管理员发踢人消息被 403 且 handler 从未执行 / 被拒时不产生审计 / 管理员踢人成功断 1 条 / 审计记下操作者、目标、动作 / 被踢连接随即读不到回包 / **同时作废了此前的票（否则一秒后重连回来）** / 不在线的人踢了不算错且照样记账 / `target_uid` 为 0 是参数错误且不产生审计 / 按设备踢成功 / 设备级审计记的是设备动作 / 设备标识空白不退化成「踢该账号全部连接」/ 两条管理消息在契约里都带配额。

**仍未做**：吊销表落 Mongo（重启仍遗忘）；WS/KCP 通道加密；账号级封禁状态。

### 3.4 #18 IL2CPP 验证（S，3–5 天）

README 自认未验。卡牌+SLG 必过。重点验三处：
- `NextBattle.Core` 的定点数在 IL2CPP 下与 JIT 一致（判据 2）。
- 客户端 FrameCodec / Protobuf 在 IL2CPP 下的 AOT 兼容（有没有反射路径漏网）。
- HybridCLR 热更后的类型在 AOT 侧的泛型实例化是否齐全（这是 HybridCLR 最常见的坑）。

---

## 4. 规模与风险

| 项 | 规模 | 主要风险 |
| --- | --- | --- |
| #12(P1) 战斗内核 | ~~L / 2–3 周~~ **核心已完成（1 天）**；剩协议 + 三平台验证 | 确定性易被顺手优化破坏（需挂进 `verify.sh`）；容量数字已从 200ms/场 收紧到 0.036ms/场，Plan 03 节点估算可下调 |
| #8 版本边界 | S / 3–5 天 | Analyzer 打包 + AdditionalFiles 跨包传递 |
| #19 安全 | S / 3–5 天 | 密钥轮换的宽限期窗口内新旧钥并存，验签路径要能取到旧钥 |
| #18 IL2CPP | S / 3–5 天 | HybridCLR 泛型实例化缺 AOT 版本，是隐蔽的运行时崩溃 |

**出口判断**：判据 1–7 全绿。判据 2（三平台哈希一致）是这份计划唯一不能妥协的一条——它不过，整个"前端算完后端校验"的方案就不成立，得改回"服务端权威模拟 + 客户端预测"。
