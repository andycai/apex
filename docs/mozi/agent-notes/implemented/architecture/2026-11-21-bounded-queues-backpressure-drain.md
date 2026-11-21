# Agent Note: 过载与停服——队列有界、写满即背压、停服先排空

Status: implemented

> 被取代：[停机失败保留原消费链与最终落库重试](2026-11-22-retry-host-shutdown-until-persisted.md) — 停服超时后的处置由此记录持有；队列有界、背压和连接上限仍有效。

## 问题

三条队列全是 `Channel.CreateUnbounded`：连接入站队列、Actor 邮箱、以及 `Session.OnData` 到 handler 之间的缓冲。刷包的客户端能被容忍到把进程内存吃光，而框架本身没有任何旋钮。同时 `ServerHost.StopAsync` 只 `session.Complete()` 就 `DisposeAsync` 掉 `ActorSystem`：handler 正在 `Ask` Actor 或正在落库时停服，写入直接丢，服务端还把随后的 `ObjectDisposedException` 当成普通 handler 错误报出来。

每条队列在「满了」时都有三条出路，需要各定一条：丢消息、无限缓冲、还是让生产者等。

## 决策

**满了让生产者等（`BoundedChannelFullMode.Wait` + 异步写），不丢消息。**

- 连接入站队列：`ServerOptions.InboundQueueCapacity`（默认 1024）。写入点是传输层的同步读循环，`TryWrite` 失败即判定慢消费者，经新的 `Session.Overflow` 事件报错并断链——背压停在连接边界，不传染给其他连接。
- Actor 邮箱：`ActorBase.DefaultMailboxCapacity`（默认 4096）+ 构造参数；`TellAsync` / `AskAsync` 改用 `WriteAsync`，写满时调用方（session 的消费链）等待，背压因此从 Actor 回压到该连接。
- 同时在线连接上限：`ServerOptions.MaxConnections`（默认 1024），超限在 `ITransportSink.OnConnected` 当场关连接，不建 session、不进字典。

**停服先排空再拆。** `StopAsync` 保留首次停止时全部未结束的 `Consumption`，停止 transport 后等待原消费链，上限由 `ServerOptions.ShutdownDrainTimeout`（默认 5s）约束；超时抛错并保留 Actor，重试继续等待原消费链。排空完成后才执行 Actor 的最终落库，完整停止与重试语义见上方关联记录。

## 曾考虑的替代方案

**为什么不丢消息（`DropWrite`）？** 丢一帧会让后续请求永远等不到响应——客户端看到一个静默挂起的 RPC，而服务端认为已经处理完。对按 `RequestId` 配对请求/响应的协议，丢包比断链难排查得多。

**为什么不让 Actor 邮箱阻塞住连接（即让 `TellAsync` 同步阻塞）？** 阻塞的是 session 的消费链而不是传输读循环，本来就是异步的，`WriteAsync` 的等待天然只影响这一条连接；同步阻塞会占住线程池线程，在邮箱写满时把线程池拖干。

**为什么不在 `OnData` 里也 `await WriteAsync`？** 那会阻塞传输层的单读循环，一个慢连接能卡住所有连接的收包。连接边界是唯一能安全吸收背压的地方，所以那里选择断链。

**为什么连接上限不放在传输层？** 传输层只负责 accept/读写，拒连是策略；放在 `ServerHost.OnConnected` 才能同时拿到 session 字典与错误上报通道，且换传输实现（KCP/WebSocket）时策略不用重写。

**为什么排空要有超时？** 没有上限的话，一个卡在外部 IO 的 handler 会让调用方一直无法获知停止结果。带上限让调用方得到明确失败，并决定重试或终止进程；超时本身不截断原消费链。

## 后果

收益：内存占用有上界，且上界是可配置的显式契约；过载时的失败是「这一条连接被断开并报错」而不是「整机 OOM」；停服不再丢已收到的写入。

代价：`IActor.TellAsync` / `AskAsync` 的语义从「立即返回」变成「可能等待」——调用方若在关键路径上 `Tell` 一个被压满的 Actor，会感受到延迟而不是立刻失败；这是有意的（`Tell` 只是没有返回值，不等于可以丢）。慢消费者判定为断链后没有重试或限速机制，客户端重连后如果继续刷包会重复这个过程；`MaxConnections` 的默认值 1024 未经压测标定。三条队列的容量默认值都只是防护性上限，不是调优结果。

## 落点

- `src/NexTs.Core/Sessions/Session.cs`：有界 `_inbound`、`Overflow` 事件、`InboundCapacity`。
- `src/NexTs.Core/Actors/Actor.cs`：`DefaultMailboxCapacity`、`WriteAsync` 的 `TellAsync`/`AskAsync`、定时落库也走 `WriteAsync`（原来 `TryWrite` 失败会静默停掉周期落库）。
- `src/NexTs.Core/Server/ServerHost.cs`：`InboundQueueCapacity` / `MaxConnections` / `ShutdownDrainTimeout`、排空循环、`OnConnected` 的拒连分支。
- 自测：`samples/Server.Host/Program.cs` 的 `[12]`（停服排空）、`[13]`（邮箱容量 2 + 8 并发，负向对照 `TryWrite` 会丢到 3）、`[14]`（连接上限拒连、已有连接不受影响）。
