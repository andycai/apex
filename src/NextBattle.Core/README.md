# NextBattle.Core

战斗内核：定点数学、确定性模拟、输入/结果编解码、录像、黄金向量。
**这里没有 `float`、没有时钟、没有随机源、没有任何包引用**——它要同时被 Unity（`Game.HotUpdate`）和服务端编译，
两端算出逐位相同的结果，这是「前端算完、后端校验」方案能成立的地基。

- 目标框架：`netstandard2.1;net10.0`（`ImplicitUsings disable`、`TreatWarningsAsErrors true`、`Deterministic true`、`RootNamespace NextBattle`）
- 依赖：**零 PackageReference、零 ProjectReference**（硬约束，不是巧合）
- 规模：9 个 `.cs` / 约 1424 行 + `battle-vectors.gold.txt`

## 目录

| 文件 | 职责 |
| --- | --- |
| `Fix.cs` | `Fix`：Q16.16 定点数（`long` 中间量的乘除保持不变；溢出**饱和**不回绕） |
| `FixMath.cs` | 定点版数学函数（开方等），不经过 `double` |
| `BattleRandom.cs` | xorshift128+，两个 `ulong` 状态，splitmix64 播种 |
| `BattleModel.cs` | `BattleUnitDef`（全部数值都是 `Fix`）、阵营、`BattleSetup` |
| `BattleEngine.cs` | 纯函数式模拟：`BattleSetup` → `BattleOutcome` |
| `BattleCommandCodec.cs` | 指令流编解码：每条 12 字节（tick / unit_id / target_id 各 int32 小端） |
| `BattleSetupCodec.cs` | `BattleSetup` + `BattleOutcome` 的字节编码（录像 / 跨服载荷 / 客户端上报共用一份） |
| `BattleRecording.cs` | 一场战斗的可回放记录（存**输入**，不存过程） |
| `BattleVectors.cs` | 黄金向量集合与摘要计算 |

## 对外契约

- `Fix.FromInt` / `FromFraction(分子, 分母)` / `Raw`：值域 ±32767.99998，精度 1/65536。
- `new BattleEngine(...).Run(setup)` → `BattleOutcome`：同样输入必得同样输出，**永远从 tick 1 全量重放**。
- `BattleSetup.Version`：规则版本。改规则 = 升版本，不改已发布向量。
- `BattleCommand`：每条 12 字节；客户端编出来的字节要能被服务端解成同一串指令。

## 不变量 / 约束

- **不用 `float`**：IL2CPP 与 JIT、不同 arm 芯片之间浮点结果可能不一致（FMA 合并、x87 80 位中间精度、
  不同舍入模式）。差分在单机上测不出来，只在「玩家手机算出赢、服务器算出输」时出现。
- **不用 `System.Random`**：算法随运行时版本改过（.NET Framework / .NET Core / .NET 6 的 xoshiro 各不同），
  同一个种子在不同平台给出不同序列。战斗录像要一年后能重放，就不能赌运行时不升级。
- **种子只能由服务端生成**（经 `C2G_BattleStart` 下发）。让客户端带种子，客户端就能刷种子挑有利开局，
  「前端算完后端校验」会退化成「前端挑结果」。
- **Q16.16 而不是 Q32.32**：Q32.32 的乘除要 128 位中间量，而 .NET Standard 2.1 既没有 `Int128`
  也没有 `Math.BigMul(long,long)`，只能手写移位减法——那是上百行「每行写错都会变成静默确定性破坏」的代码，
  换来的只是更大的值域。值域不够时正确做法是给这场战斗一个缩放系数（业务选择，可见、可写进版本号）。
- **溢出饱和而不是回绕**：回绕会把 30000 点血变成 -30000（单位满血复活），这是可利用的；
  饱和的代价是一次比较。
- **引擎里不许出现** `DateTime.Now`、`System.Random`、`float`，也不许依赖 `Dictionary` 的迭代顺序。
- **静态状态只允许每线程临时缓冲**：`BattleEngine` 里唯一的静态可变量是 `[ThreadStatic]` 的
  `Scratch`。它只影响速度不影响结果（每次运行全量写满要读的位置），按线程隔离所以并发调用不共享——
  别把它改成全局单例，那会让两个线程同时算时互相踩。缓冲只增不减：`Units` 侧上限由 `MaxUnits`（1024）
  封死，`Commands` 侧不设上限（畸形输入会让该线程长期持有一份大缓冲，但不影响结果）。
- **黄金向量只许追加，不许改**：改一个已发布的向量等于改了战斗规则，那应该通过 `BattleSetup.Version` 升版本。
- 双端编译的两个理由：`netstandard2.1` 守「别写 net6+ 的 API」；`net10.0` 供 AOT——
  ILC 无法编 `netstandard2.1`，会报 `NETSDK1207`。

## 验证

```bash
./scripts/verify.sh                                           # 第 8、9 步
./samples/Bench.CardSlg/bin/Debug/net10.0/Bench.CardSlg --battle-bench 20000 --battle-units 12
./samples/Bench.CardSlg/bin/Debug/net10.0/Bench.CardSlg --battle-vectors | diff - src/NextBattle.Core/battle-vectors.gold.txt
```

第 8 步断言 `mismatches == 0`（2 万轮重算摘要一致）；第 9 步把黄金向量输出与
`battle-vectors.gold.txt` 逐字节 diff。向量集：

| 向量 | 覆盖点 |
| --- | --- |
| `v1-duel` | 最小一对一 |
| `v1-same-speed` | 同速时按 `Id` 升序的稳定次序 |
| `v1-crit` | 随机数与暴击路径 |
| `v1-fraction` | 小数伤害与截断 |
| `v1-saturate` | 溢出饱和 |
| `v1-commands` | 指令流编解码往返 |
