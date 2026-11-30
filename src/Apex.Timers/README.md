# Apex.Timers

持久定时器：**时间轮负责「到点」**（`TimingWheel`），**存储负责「不丢」**（`ITimerStore`，契约在 `Apex.Core/Timers/`）。
进程重启后从存储扫一遍重建时间轮，所以时间轮丢了不丢事件——那才是「持久」的含义。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`（零包）
- 规模：2 个 `.cs` / 约 577 行

## 目录

| 文件 | 职责 |
| --- | --- |
| `TimingWheel.cs` | 三层时间轮（ms / s / min）+ overflow 区；纯内存加速结构 |
| `TimerService.cs` | `ITimerScheduler` 实现：恢复、推进、投递、重排；`TimerOptions` |

## 对外契约

- `new TimerService(DeliverHandler, ITimerStore, IClock, TimerOptions?)` → 实现 `ITimerScheduler`：
  `ScheduleAsync(owner, timerId, dueAt, payload, ct)` / `CancelAsync(owner, timerId, ct)`，外加启动恢复扫描。
  `ScheduleAsync` **返回即已持久化**——「我说了会到」这句话必须撑得住一次 `kill -9`。
- `TimerOptions`：`TickInterval = 20ms`、`MaxDeliverPerTick = 2000`、
  `RecoveryLimit = 1_000_000`（超限直接拒绝启动，不截断）、`RetryDelay = 1s`。
- `DeliverHandler` 是**同步非阻塞**的 `bool (ActorId, object)`：`true` = 已入队，
  `false` = 现在送不进去（邮箱满 / Actor 忙），投递方按 `RetryDelay` 重排重试。
  宿主通常直接传 `(id, msg) => actors.TryTell(id, msg)`。
  投递不在 tick 里等待——卡住的 Actor 拖不住时间轮，`DeferredCount` 是这条重试路径的计数器。
- 存储实现：`InMemoryTimerStore`（`Apex.Core/Timers/`）、`Apex.Persistence.Mongo/MongoTimerStore`、
  `Apex.Persistence.MySql/MySqlTimerStore`。

## 时间轮的形状

| 层 | 槽数 | 量程 | 精度 |
| --- | --- | --- | --- |
| ms | `MillisecondSlots = 1024` | ≈ 1s | tick 粒度 |
| s | `SecondSlots = 64` | 64s | 1s |
| min | `MinuteSlots = 64` | 64min | 1min |
| overflow | — | 更远 | 每轮 min 层转一圈重扫 |

单层做不到：要么粒度太粗（秒层做不了 ms 级延迟），要么 tick 太密（ms 层在 15 万定时器时空转成本全花在
「这一毫秒没有事」上）。

## 不变量 / 约束

- **投递语义是 at-least-once，不是 exactly-once**。到点后框架把事件投进 Actor 邮箱，但**不会**从库里删这条定时器；
  删除由业务在结算成功后调 `CancelAsync`。选它的理由：定时器库与状态库是两次写，「删定时器」与「结算入账」
  不可能同事务；丢失要靠兜底查询才发现（兵永远不回来），重复在一次幂等结算后就是空操作——失败成本不对称。
- 因此业务侧两条硬要求：**结算必须幂等**；**结算成功后必须 `CancelAsync`**。不 Cancel 的后果是每次重启都重投。
- **同一个 owner 的定时器按到期时刻有序投递**：让「同一秒到期的十条定时器」不会因为字典顺序而顺序不定。
- `Add`/`Remove` 可从任意线程调（内部加锁）；`Advance` 只允许一个调度线程调。**投递在锁外做**，
  避免慢 Actor 的背压堵住业务排定时器。
- **`RecoveryLimit` 是防爆闸**：超过就停并报错，不让一个坏库把内存吃光。
- `TickInterval` 默认 20ms 是权衡：ms 层精度目标 ±100ms，20ms tick 有 5 次命中机会，抖动不漏窗，也不会像 1ms 那样空转。
- `MaxDeliverPerTick = 2000` 是摊平：赛季结算可能让 50 万条同时到期，一次全投会把所有 Actor 邮箱同时打满，
  于是人人都因为「别人也到了」而超时。2000 条 / 20ms = 10 万条/秒的摊平能力，远超常态。

## 验证

```bash
dotnet run --project samples/Server.Host                 # SelfTestTimers / SelfTestTicketSweep
./scripts/verify.sh                                      # 第 5、6 步顺带跑 Mongo/MySQL 的 timer store
```

`tests/Apex.SelfTest/SelfTestTimers.cs` 覆盖「到点投递 → 业务 Cancel → 重启后不再重投」与跨层晋升；
`SelfTestTicketSweep.cs` 覆盖清理型定时器的回收路径。
