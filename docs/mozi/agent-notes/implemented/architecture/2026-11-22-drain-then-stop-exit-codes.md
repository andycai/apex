# Agent Note: 摘流与停传输是两个时刻，退出码必须区分排空成败

Status: implemented

> 相关：[停机失败保留原消费链与最终落库重试](2026-11-22-retry-host-shutdown-until-persisted.md) — 那份定的是「排空失败怎么报」；这份定的是「停机分几段、信号怎么接、退出码说什么」。

## 问题

滚动重启里最容易假成的一件事是「支持优雅停机」：进程收到 SIGTERM 后确实退出了，退出码还是 0，而排空被拦腰截断——在途写入丢了，编排系统却认为这次重启干净。两个具体成因：

1. SIGTERM 只挂在 `AppDomain.ProcessExit` 上。运行时给退出处理器的窗口很短，`await server.StopAsync()` 还没等到消费链跑完，进程就被终止；退出码仍是 0。
2. 摘流与停传输是同一时刻。传输一停，负载均衡还没把本节点从池里去掉（探针轮询有间隔），新连接照样打进来，落在一个正在关闭的进程上。

## 决策

- **摘流是独立的一段。** 新增 `ServerHost.BeginDraining()`：只置 `_stopping` 标志，不停传输、不排空。效果是 `/healthz` 立刻回 **503**（body `ok:false`、`draining:true`）且 `OnConnected` 当场关新连接；**已连上的会话照常收发**，业务不中断。
- **停传输与排空是下一段。** `StopAsync()` 语义不变（停监听 → `Complete()` 会话 → 等在途消费链 → 关 Actor 容器），失败仍按上一份 Note 传播。
- **中间留观察窗。** 宿主读 `DRAIN_GRACE_MS`（默认 0，本地调试；生产 5000 左右），先摘流、等窗口、再 `StopAsync()`。窗口存在的唯一理由是探针轮询有间隔。
- **退出码表达排空结果。** 0 = 排空完成，2 = 排空超时（`StopAsync` 抛 `TimeoutException`，即仍有在途写入未落库）。宿主不回 0 掩盖超时。
- **SIGTERM 显式注册**（`PosixSignalRegistration` + `context.Cancel = true`），SIGINT 仍走 `Console.CancelKeyPress`。

## 曾考虑的替代方案

**SIGTERM 继续走 `ProcessExit`，把排空缩短到运行时窗口之内。** 那等于用「handler 必须很快」这个隐含约束换实现简单，而慢 handler 恰恰是排空要保护的对象。

**把 `DRAIN_GRACE_MS` 的等待塞进 `ServerHost.StopAsync()`。** 框架不该知道部署拓扑：单机调试根本不需要窗口，硬等 5 秒会让每次 Ctrl-C 都变慢。窗口属于宿主的选择。

**摘流同时断开已有连接。** 实现上更「干净」（停服就是停服），但那会把正在玩的人踢下线——那不是停机，是事故。

**同时注册 SIGINT 的 `PosixSignalRegistration`。** 实测被 .NET 的 Console 吞掉：注册后不再回调，进程收到 `kill -INT` 后原地不动。保留 `Console.CancelKeyPress` 一条路径。

## 后果

- `/healthz` 多两个字段、状态码从「永远 200」变成 200/503：探针配置必须把 503 当成「摘下去」而不是「服务坏了」，两者对负载均衡的效果相反。
- 宿主必须处理 `StopAsync` 的 `TimeoutException` 并映射成非零退出码，否则这份区分等于没做。
- 停机总时长上限 = `DRAIN_GRACE_MS` + `ShutdownDrainTimeout`（默认 5s），编排的 kill 宽限期要覆盖这两段之和。
- 未取证：退出码 2 没有端到端证据（需要一个超过排空预算的在途 handler）；灰度语义本身（LB 参与、两实例滚动重启、玩家不掉线）也没有验证，见 `.mozi/handoff/production-gaps.md` 的 (g)。
