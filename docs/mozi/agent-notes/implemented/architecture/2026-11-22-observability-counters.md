# 运维面：只读计数快照 + 每 10 秒一行统计

- Status: implemented
- Class: architecture
- Date: 2026-11-22

## 问题

上线之后，四个只有在线上才会发生的问题在现有代码里没有观测面：

1. 「现在几条连接」——只能翻日志数当前的连接行。
2. 「拒了多少次」——超限拒连只打一行 Notice 就没了，事后无法回答「今天被拒了多少」。
3. 「限流生效了吗」——429 有两条出口（令牌桶、handler 抛 `RateLimitedException`），
   两条都只回包不计数。
4. 「慢消费者掉过几个」——断开时有一行 Notice，但没有人会去日志里数。

加上客户端侧同样没有趋势：`NetSession` 只有累计的 `ReceivedFrameCount`，
而「卡住了」和「断了又连」在客户端看起来都是「没反应」，没有计数就无法区分。

## 决策

**只读快照 + 周期日志 + 只在样例宿主上开 HTTP 探针。**

1. `ServerHost.Snapshot()` 返回 `ServerCounters`（`record`）：连接数、接入、超限拒连、
   未认证拒连、限流（两处合计）、慢消费者掉线。只有这一个出口，没有任何写入口。
2. 计数在 `ServerMetrics` 里做：`TryOpen(maxConnections)` 把「+1 并判断是否超限」
   放进同一次原子操作 —— 分开写会让多条连接同时看到同一个空位（原实现用
   `Interlocked.Increment` + 比较，是同一类问题的变体）。
3. `/healthz` 只放 `samples/Server.Host`，不进 `NexTs.Core`：端口、路径、JSON 形状是宿主
   的决定，库不该替宿主选 HTTP 服务器。探针起不来只打一行日志，不让游戏服跟着起不来。
4. 客户端每 10 秒一行 `[Net] stats`，`Closed` 不打；`StatsIntervalSeconds = 0` 关掉。

## 曾考虑的替代方案

**把 `/healthz` 做成 `NexTs.Core` 的 `ServerOptions.HealthPort`。**
放弃了：库一旦自带 HTTP 监听，就要面对端口、TLS、认证、限流的一整套决定，
而样例宿主三行代码就够。等真的出现第二个宿主需要它，再抬进库。

**周期统计直接打日志、不暴露快照。**
只打日志等于把「当前值」也变成「历史」：告警与自动扩缩需要读当前值，
读日志是 O(行数) 的猜谜。
