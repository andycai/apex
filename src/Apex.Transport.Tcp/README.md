# Apex.Transport.Tcp

裸 TCP 传输（可选 TLS）。字节流上跑 `FrameCodec` 帧：长度前缀 + 头 + 载荷，与 WebSocket 通道上的字节逐字节相同。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`（零包：`System.Net.Sockets` + `System.Net.Security`）
- 规模：3 个 `.cs` / 约 513 行

## 目录

| 文件 | 职责 |
| --- | --- |
| `TcpServerTransport.cs` | `ITransport` 实现：监听、每连接读循环、发送队列、`BoundPort` |
| `TcpLink.cs` | 客户端侧连接（自测与压测用）：`ConnectAsync`、收发 |
| `TlsServerOptions.cs` | TLS 配置：证书、协议版本、握手超时、是否要求客户端证书 |

## 对外契约

- `new TcpServerTransport(IPAddress, int port, TlsServerOptions? tls = null)` → `Attach(sink)` → `StartAsync()`；
  `port = 0` 由系统分配，启动后读 `BoundPort`。
- `TcpLink.ConnectAsync(...)` 是**框架内部的客户端连接**（`Apex.CrossServer` 用它建跨服长连，自测与压测也用），
  业务代码不许自己开 socket（check_arch 规则 6 只放行 `Transport.*` 与 `CrossServer`）。
- `TlsServerOptions`：`Certificate`（required）、`Protocols = Tls12 | Tls13`、`HandshakeTimeout = 10s`、
  `RequireClientCertificate = false`。

## 不变量 / 约束

- **TLS 默认关**：唯一的理由是跨仓兼容——已发出去的客户端还没有 TLS 能力，默认打开会让它们全部连不上。
  **对外暴露的部署必须先打开**（见根 `README.md` 的生产化缺口清单）。
- **TLS 握手是攻击面**，所以 `HandshakeTimeout` 必须有：连上就发垃圾字节可以让服务端一直等握手，
  而这段等待发生在业务层「未认证超时」之前，那里管不到。
- 只允许 TLS 1.2+：1.0/1.1 已被主流浏览器与合规要求淘汰。
- 发送是「拷贝后入队」：调用方 `SendAsync` 返回后即可复用缓冲区（`IConnection.SendAsync` 的契约）。
- 单次握手/收发失败不掀翻传输：错误上抛到 `ITransportSink`/事件，其它连接继续服务。

## 验证

```bash
dotnet run --project samples/Server.Host                 # 默认就是裸 TCP
dotnet run --project samples/Server.Host -- --tls        # 自签名证书 + TLS
./scripts/verify.sh                                      # 第 4 步：三传输端到端断言条数一致
```

`tests/Apex.SelfTest/SelfTestTls.cs`（握手、指纹、协议版本）、`SelfTestFrameSizeLimit.cs`（超限帧处理）、
`SelfTestConnectionDeadlines.cs`（未认证/半帧/空闲超时）都跑在这条传输上。
