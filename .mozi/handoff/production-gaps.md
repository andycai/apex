# NexTs 生产化缺口清单（本轮未取证项）

本轮交付的三片（经济幂等、入站字节预算、权限/密钥轮换）只覆盖了「逻辑正确」。下面两项是
把它们放到真实流量与真实故障下仍然会漏的地方，**本轮没有取得证据**，因此不能当作已具备
生产条件。

每项都写成可判定的完成条件：能跑出一条命令、能看到一个数字或一次断连，才算完成。

## (d) 未认证连接、半包与慢发送的截止时间治理

现状（读代码得出，未跑压测）：

- 连接一建立就占一个名额：`src/NexTs.Core/Server/ServerHost.cs:230` 在 `OnConnected` 里
  `Interlocked.Increment(ref _connectionCount) > MaxConnections` 就拒连，而认证发生在之后
  （`ServerHost.cs:308` 的认证闸门）。也就是说 1024 个「连上就沉默」的 socket 就能把在线
  玩家挡在门外，且不违反任何一条现有断言。
- 没有「未认证连接存活上限」：`Session` 只在收到帧时判断是否已认证，从未按时间判断。
  握手完成后一直不发登录的连接可以永久占位（KCP 层同理，见下条）。
- KCP 层连上限都没有：`src/NexTs.Transport.Kcp/KcpServerTransport.cs:43` 的
  `ConcurrentDictionary<int, KcpConnection> _connections` 只增不减，`MaxConnections` 在
  `ServerHost` 那层才拦，而 KCP 的对端状态、发送窗口、`PumpLoop`（每 2ms 遍历全部连接，
  见 `KcpServerTransport.cs:119-125`）是按连接计的。握手前（CONNECT 到达、还没发任何业务帧）
  的资源开销没有闸门。
- 半包：`src/NexTs.Core/Protocol/Frame.cs` 的 `FrameAssembler` 有 `MaxBufferBytes` 上限
  （超限即抛，由传输层断连，见 `src/NexTs.Transport.Tcp/TcpServerTransport.cs:130`），所以
  单连接半包不会无限吃内存；但没有「半包停留时长」概念——一个每 30 秒发 1 字节的连接可以
  永远停在半个帧上而不触发任何上限。
- 慢发送：出站侧有字节预算（`KcpServerTransport.cs:48` `MaxQueuedBytes = 8MB`、
  :247 的 `_sends.Count >= MaxQueuedSends || data.Length > MaxQueuedBytes - _queuedBytes`
  直接抛 `IOException`）；TCP/WebSocket 侧只有 `Session.SendFrameAsync` 的
  `SemaphoreSlim _sendGate` 串行化。慢客户端把内核发送缓冲塞满后，`WriteAsync` 会一直挂着，
  而它的挂起不会让任何计数器变红——只有间接的入站队列溢出会把它踢掉。

完成条件（缺一不可）：

1. `ServerOptions` 增加 `AuthenticationTimeout`（默认 10s）与 `IdleTimeout`（默认 5min）：
   超时未认证 / 长时间既无入站帧也无出站吞吐的连接，服务端主动关闭，并留下
   `Notice`（沿用 `Detach` + 可观测文案的既有做法）。
2. 未认证连接的**独立**名额上限（例如 `MaxUnauthenticatedConnections`，默认 ≤
   `MaxConnections` 的 10%），使沉默连接无法挤掉在线玩家。判定方式：建 N 个只连不发的
   连接，第 N+1 个官方客户端仍能登录成功——一条自测即可证明。
3. KCP 传输层的连接闸门（握手前后都要有），以及 `_connections` 在异常路径上的回收证明。
4. 慢发送的显式判据：出站积压超阈值即判定慢消费者并断连（与入站 `SessionOverflowReason`
   对称），而不是靠对端内核缓冲慢慢消化。
5. 上面的每一条都要有可复跑的压测：`scripts/soak.sh` 增加「沉默连接」「半包连接」
   「只收不发」三类客户端，跑 10 分钟输出：连接数曲线、被踢次数与原因分布、进程 RSS。

风险（为什么不能跳过）：这些都是**零成本**的攻击面——不需要登录、不需要构造合法帧，
只要会连 socket。现有 [37] 只证明了「已认证的慢消费者会被踢」，它无法覆盖认证之前的资源。

## (e) 真实环境验证、容量与运维闭环

现状：

- 真 Mongo 只证明了单进程、单库、无故障的读写与幂等（`samples/Server.Host/MongoProbe.cs`，
  库名 `nexts_probe`，跑法 `scripts/verify_mongo.sh`）。**没有**验证：主从切换、写关注等级
  （WriteConcern/ReadConcern 与 `CommitAsync` 的语义是否匹配）、网络分区下的
  `StateConflictException` 重试、`SaveAsync` 部分成功（写入成功但客户端超时）时的行为。
  经济幂等账本 `PlayerState.AppliedOps`（上限 64，`samples/Server.Host/Domain.cs`）在
  「同一键在淘汰之后被重放」时会**再执行一次**——这是有意的容量上限，但需要一条明确的
  业务规则（按时间窗拒绝旧请求）才能上线，否则 64 条之后的重放就是重复扣款。
- 没有发布产物验证：只有 `dotnet run`，没有 `dotnet publish` + 目标运行时（Linux
  x64/arm64、AOT 与 trimming）下的启动、自测与压测证据。`NexTs.SourceGenerator` 的
  生成式注册（`RegisterGenerated`）在 AOT 下是必需的，但尚无 AOT 发布件跑通的记录。
- 没有长时间稳定性与容量数字：`scripts/soak.sh --soak SECONDS --soak-clients N` 存在，
  但没有基线（多少客户端、多少 msg/s、P99、内存增长斜率），所以「够不够」无从判断。
- 没有监控与告警出口：`NexTs.Core` 只暴露 `Notice`、`PersistError` 两个事件和
  `ConnectionCount`/`OrphanResponseCount` 之类的属性（`ServerHost`、`Session`、`NetSession`），
  没有指标快照结构、没有 /healthz、没有告警规则。经济提交失败（`IActor.CommitError`）、
  入站溢出（`SessionOverflowReason`）、权限拒绝（[38] 的 Notice）现在都只是日志文本。
- 没有恢复演练：`ActorSystem.StopAllAsync` 失败会保留实例（“Actor 最终落库失败，保留实例
  以便重试”），但没有「进程被杀 → 重启 → 经济状态与账本是否自洽」的演练脚本。

完成条件：

1. Mongo 故障注入矩阵：副本集切主、写关注不足、网络分区各一次，每次给出
   「提交失败的请求收到 500 而不是成功」+「重启后余额与账本自洽」两条实测结论。
2. 幂等键的时间窗规则落地并有测试：超出保留窗口的键必须被拒绝（而不是重放执行）。
3. `dotnet publish -c Release -r linux-x64`（以及一个 AOT 目标）跑通默认自测
   （不带 `--serve` 时 `samples/Server.Host` 就是自测），记录耗时与产物大小。
4. 长稳压测基线：≥1 小时、≥100 连接，输出 msg/s、P50/P99 延迟、RSS 斜率、0 未处理异常；
   数字写进 README，后续改动以「不得劣化」为判据。
5. 指标快照 + /healthz：`ServerHost` 暴露一个只读快照（连接数、入站溢出次数按原因分、
   RPC 错误按 code 分、Actor 提交失败数、在途请求数），并有一条自测断言「溢出一次，
   快照里对应计数 +1」。
6. 演练脚本：SIGKILL 一个正在提交经济操作的进程，重启后校验「账本命中或余额只生效一次」。

## (f) 冷眼审查发现、但本轮未修的问题

它们是「已知的行为选择或已知的窄缺口」，不是未知风险。每一条都附了判据，修的时候不必再推理。

1. **重登不踢掉仍在线的旧连接（`ServerHost` 的 resume 分支）**：会话票认回同一 uid 时，
   若该 uid 仍有一条活连接，新一轮登录会拿到新的 `SessionId`，旧连接的那张票因为 id 不匹配
   而失效——但**旧连接本身仍在**，它的 socket 继续收发，直到自己超时。对端「占着连接不干活」
   就是白拿一个名额。判据：登录成功后同一 uid 的旧连接必须被服务端主动关闭，并有一条
   `[38]` 风格的断言。
2. **`RpcResponse` 帧不进字节预算**（`Session.OnData` 的 response 分支）：它不排队、当场处理，
   所以不受 `InboundQueueBytes` 约束，只受 `MaxFrameSize` 约束。判据：一条连接持续发大体积
   响应帧时的 CPU 占用有上限证据，或在解析前也过一道字节闸。
3. **幂等账本的淘汰按时间戳、不是插入序**：同一毫秒内写入的键谁先淘汰不确定（键是客户端
   一次性键，不会重复，所以影响仅是「淘汰顺序不可预测」）。要按插入序淘汰就得在
   `AppliedOp` 上加序号字段（状态文档格式变更），本轮不做。
4. **自测里有几处假覆盖**：早期用例中「重放返回当初的结果」这类断言是拿同一个值跟自己比；
   `[38]` 的「越权广播只回 Notice」没有断言「对端确实没收到 ChatPush」。判据改成
   行为断言（对端收不到 push）而不是文本断言。

## 结论

在有 (d)(e)(f) 证据之前，本项目适合：**内部联调、单机小规模、非经济敏感玩法**。
不适合：**公开网络上的大型游戏生产业务**——理由不是功能缺失，而是「未认证资源」与
「故障下的经济一致性」这两处仍然只有推理，没有实测。
