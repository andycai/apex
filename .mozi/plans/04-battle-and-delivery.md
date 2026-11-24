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

| # | 判据 |
| --- | --- |
| 1 | **同一战斗输入跑 100 次，结果哈希逐字节相同** |
| 2 | **arm64(macOS) / x86_64(Linux) / IL2CPP(iOS 模拟器) 三平台结果哈希一致** |
| 3 | 单场战斗重算耗时测出（p50/p99），写进容量表 |
| 4 | 客户端上报的是**输入流 + 种子 + 摘要**（不是只报摘要），服务端重算后比对，不一致率可观测 |
| 5 | 业务仓升级框架**只改版本号**，不改一行代码即可编译通过 |
| 6 | 密钥支持 `kid` 轮换；同一账号可踢指定设备（jti 级）；GM 操作有审计记录 |
| 7 | Unity IL2CPP 构建下客户端自测全绿（现在 README 自认未验） |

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

### 3.2 #8 跨仓版本边界（S，3–5 天）

现状：`next/Server/Host` 8 个 `ProjectReference`。两个方案：

- **A（推荐）：本地 NuGet 源**。`NexTs.Core`/`Protobuf`/`Transports`/`Generator` 打包成 `NexTs.*` 版本化包，业务仓用 `PackageReference`。源生成器以 Analyzer 形式打包（`OutputItemType="Analyzer"` 已在新仓 `Next.Server.Host.csproj` 用过）。
- **B：submodule 固定 SHA** + 一组兼容性用例。更省事，但升级仍需人工 diff。

**A 的额外好处**：强制把"框架不该知道业务"这条边界变成物理边界——包一旦发出去，业务仓就不可能 `internal` 穿透。

**风险**：源生成器的 Analyzer 打包 + `AdditionalFiles`（`msg_id.json`/`topology.json`/Unity proto）跨包传递有坑，需要一次 spike 验证。

### 3.3 #19 安全补强（S，3–5 天）

**先修文档**：README 里"令牌没有 nonce/吊销表"是**过期描述**——`src/NexTs.Core/Security/TokenRevocations.cs` 已实现按账号签发时刻截止线吊销（`ConcurrentDictionary<long, Entry>`，`_retention` 默认 7 天，含"为什么不逐票记 jti"的三条理由注释）。这条要改，否则后来的人会重复实现。

缺的三项：
- **密钥轮换**：令牌头带 `kid`，同时接受新旧两把（宽限期可配），到期下线旧钥。
- **设备级踢人**：账号级吊销已有（`IssuedBeforeUnix`），缺"只踢 iPhone 不踢 iPad"→ 需要 jti 级或 `(uid, deviceId)` 级。
- **GM 审计**：谁在什么时候改了什么，落库不可删。

现有安全基线已经不弱，别推翻：PBKDF2-SHA256 210k + `FixedTimeEquals` 定长比较（`DemoAccounts.cs`）、HMAC 令牌换代（重登即作废旧票、不用撤销表）、TLS 选项 + 握手超时 + 可选 mTLS（`TlsServerOptions.cs`）。

### 3.4 #18 IL2CPP 验证（S，3–5 天）

README 自认未验。卡牌+SLG 必过。重点验三处：
- `NextBattle.Core` 的定点数在 IL2CPP 下与 JIT 一致（判据 2）。
- 客户端 FrameCodec / Protobuf 在 IL2CPP 下的 AOT 兼容（有没有反射路径漏网）。
- HybridCLR 热更后的类型在 AOT 侧的泛型实例化是否齐全（这是 HybridCLR 最常见的坑）。

---

## 4. 规模与风险

| 项 | 规模 | 主要风险 |
| --- | --- | --- |
| #12(P1) 战斗内核 | L / 2–3 周 | 确定性易被顺手优化破坏；容量数字可能推翻 Plan 03 的节点估算 |
| #8 版本边界 | S / 3–5 天 | Analyzer 打包 + AdditionalFiles 跨包传递 |
| #19 安全 | S / 3–5 天 | 密钥轮换的宽限期窗口内新旧钥并存，验签路径要能取到旧钥 |
| #18 IL2CPP | S / 3–5 天 | HybridCLR 泛型实例化缺 AOT 版本，是隐蔽的运行时崩溃 |

**出口判断**：判据 1–7 全绿。判据 2（三平台哈希一致）是这份计划唯一不能妥协的一条——它不过，整个"前端算完后端校验"的方案就不成立，得改回"服务端权威模拟 + 客户端预测"。
