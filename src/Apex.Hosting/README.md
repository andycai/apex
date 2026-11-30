# Apex.Hosting

进程级外壳：等停机信号 → 摘流 → 观察窗 → 停传输排空 → 给出退出码，外加只读探针与 TLS 证书装配。
**它不知道有哪些业务**：actor 工厂、handler、中间件、仓储都由调用方装配。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`、`Apex.Diagnostics`、`Apex.Transport.Tcp`
- 规模：4 个 `.cs` / 约 537 行

## 目录

| 文件 | 职责 |
| --- | --- |
| `GameHost.cs` | 生命周期：`RunUntilShutdownAsync()`、`RequestShutdown(reason)`、`IsDraining` |
| `HostOptions.cs` | 宿主旋钮 + `HostExitCodes` |
| `ProbeEndpoints.cs` | `HealthProbe.Start`（`/healthz`）、`HealthOptions`、`StatsReporter`（周期统计行） |
| `ServerTls.cs` | `FromPfx(path, password)`、`Development(clock, commonName, dnsName)`、`Fingerprint(cert)` |

## 对外契约

- `new GameHost(server, HostOptions?)`：`Server` 暴露被托管的 `ServerHost`（装配阶段还要用它注册 handler）。
  顺序不能反：先 `server.StartAsync()`（端口打印出去）再 `RunUntilShutdownAsync()`，否则运维手里的端口号是错的。
- `HostOptions`：`GracePeriod`（默认 `Zero`，生产建议 5000ms）、`StatsInterval`（默认 10s，`Zero` 关掉）、
  `HandleSignals`（默认 `true`；测试里关掉，否则一次 Ctrl-C 会把同进程的自测宿主也摘流）、
  `Log`（默认 `Console.WriteLine`）。
- `HostExitCodes`：`Ok = 0`、`DrainTimeout = 2`、`LeaseLost = 3`（失去归属租约：排空完了，但这次退出不是「滚动重启成功」）。
- `HealthProbe.Start(host, gamePort, HealthOptions?)`：`/healthz` 常态 200、摘流后 503、未知路径 404；
  给了 `Metrics` 才额外开 `/metrics`。两个路径分开是因为消费者不同：`/healthz` 给负载均衡（每秒数十次），
  `/metrics` 给人（偶尔 curl 一次），后者的计算量不该压在前者身上。
- `StatsReporter.FormatLine(ServerCounters, MetricsReport?)`：一行周期统计。存在的理由很实际——
  出事时没人会想到去 curl `/healthz`。
- `ServerTls.Development` 只为自测造自签名证书；`Fingerprint` 用来在握手失败时把「到底连的是哪张证书」打进日志。

## 不变量 / 约束

- **这里没有环境变量读取**。读环境变量是部署形态（systemd / K8s / 裸跑）的事；框架一旦自己读，
  换部署方式就得改框架。
- **不走 `ProcessExit`**。那里运行时只给很短的窗口就终止进程，排空被拦腰截断而退出码还是 0——
  「看起来支持优雅停机」与「真的把在途写入排完了」差的正是这段代码。
- **排空超时必须报失败**（`DrainTimeout = 2`）：否则「丢数据」和「重启成功」在编排眼里是同一件事。
- 摘流只发生一次：连按两次 Ctrl-C、信号与健康检查同时触发都很常见。
- 框架不引日志库，`Log` 是一个 `Action<string>`；结构化通道另见 `Apex.Diagnostics` 的 `ILogSink`。

## 验证

```bash
dotnet run --project samples/Server.Host                    # SelfTestHostStop / SelfTestDrain
./scripts/drain.sh                                          # 发 SIGTERM，断言摘流→排空→退出码
curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1:<healthz端口>/healthz
```

`tests/Apex.SelfTest/SelfTestDrain.cs`、`SelfTestHostStop.cs`、`SelfTestSendTimeout.cs` 覆盖停机路径；
`SelfTestTelemetry.cs`、`SelfTestMetrics.cs` 覆盖探针与统计行。
