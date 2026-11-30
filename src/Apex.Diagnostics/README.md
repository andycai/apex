# Apex.Diagnostics

核心只**产生**指标与追踪（`Apex.Core/Diagnostics/ApexTelemetry.cs` 的 `ActivitySource` + `Meter`），
这个工程负责**消费**：把指标汇成一份能回答「最慢的 handler 是谁 / 邮箱有多深 / 落库 p99 多少」的快照，
并给日志一个结构化载体。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`（零包：指标侧只用 BCL 的 `MeterListener`）
- 规模：3 个 `.cs` / 约 386 行

## 目录

| 文件 | 职责 |
| --- | --- |
| `ILogSink.cs` | `ILogSink`、`LogLevel`（四档）、`LogEntry` |
| `MetricsCollector.cs` | `MeterListener` → `MetricsReport`；`HandlerLatency` / `PersistLatency` |
| `DiagnosticsBridge.cs` | 把 `ServerHost` 的 `Error`/`Notice` 接到 `ILogSink`；`ConsoleLogSink` 是默认出口 |

## 对外契约

- `ILogSink.Write(LogEntry)`：实现方必须线程安全——它会从多个连接的消费循环里被调用。
- `LogLevel`：`Info`（正常但值得记）/ `Notice`（预期内拒绝：限速、无权限、未认证）/
  `Warning`（要人看但还能跑：落库冲突、慢消费被断）/ `Error`（程序缺陷或数据不可信）。
- `LogEntry(LogLevel, string Category, string Message, Exception?, IReadOnlyList<KeyValuePair<string,object?>>?)`：
  `Fields` 只在真的附加了字段时非 null，避免每条分配。
- `MetricsCollector : IDisposable`，读出 `MetricsReport`：
  `HandlerLatency(MsgId, Count, P50Ms, P99Ms, MaxMs, Errors)`、
  `PersistLatency(Kind, Count, P50Ms, P99Ms, MaxMs, Conflicts)`。
- `DiagnosticsBridge.Attach(ServerHost, ILogSink)`：一条语句接上，不要求宿主改装配。

## 不变量 / 约束

- **聚合必须有界**：handler 按 MsgId 聚（数量 = 契约消息数）、Actor 按**种类**聚。
  若按 `ActorId` 聚合，一个 20 万在线的区就会在内存里长出同规模的表——那不是诊断，是第二个数据库。
- **刻意不引 OpenTelemetry**：宿主要的是三个数字，不是一条到后端的管道。OTLP 导出可以另接
  （同一个 `Meter`，监听者互不干扰）。
- **日志抽象只表达「属于哪一类、带哪些字段」，不表达「写到哪」**。刻意不提供：级别之外的分级、
  结构化字段嵌套、异常链递归格式化——那是日志管道的职责；真需要就接 OpenTelemetry，
  而不是在框架里长出半个日志库。
- `ServerHost.Error`（程序缺陷）与 `ServerHost.Notice`（预期内拒绝）是两条语义不同的通道，
  不许在宿主里各自拼字符串让运维用正则捞。

## 验证

```bash
dotnet run --project samples/Server.Host                 # SelfTestMetrics / SelfTestTelemetry
curl -s http://127.0.0.1:<healthz端口>/metrics | head    # 需要 Hosting 的 HealthOptions 给了 Metrics
```

`tests/Apex.SelfTest/SelfTestMetrics.cs` 断言延迟分位数与错误计数随流量变化；
`SelfTestTelemetry.cs` 断言 `Activity` 名称与标签、以及无监听者时零分配。
