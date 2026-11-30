# Apex.Transport.WebSocket

最小 WebSocket 传输：`HttpListener` 握手 + 每连接一个读循环。一条 WS 二进制消息 = **一个** `FrameCodec` 帧，
与 TCP 上的字节流逐字节相同。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`（零包：`System.Net.HttpListener`）
- 规模：1 个 `.cs` / 约 239 行

## 为什么存在

客户端（Unity）在 WebGL / 浏览器里没有裸 TCP 可用，而同一份客户端代码在编辑器和真机上都要能连。
换的只是字节的搬运方式，帧格式不变——所以服务端的 `Session`/`Router`/`Actor` 一行都不用改。

**不用 ASP.NET Core / Kestrel**：为了一个传输把整个 Web 服务器拖进基底，会让「零外部依赖」这条约束当场失效。

## 对外契约

- `new WebSocketServerTransport(IPAddress address, int port, string path = "/ws/")` → `Attach(sink)` → `StartAsync()`。
  客户端端点形如 `ws://127.0.0.1:PORT/ws/`；`port = 0` 时启动后读 `BoundPort`。
- `AcceptError`：单次握手/接受失败时上抛，供宿主记录；不影响继续接受连接。

## 不变量 / 约束

- **发送侧一条 WS 消息 = 一个完整帧**（`SendAsync(data, Binary, endOfMessage: true)`）：分片会让对端多做一次拼接，
  还丢掉「消息边界」这个 WebSocket 唯一比 TCP 多出来的东西。写侧用 `_writeGate` 串行化，避免两帧交错写进同一连接。
- **读侧不拼分片**：`FrameAssembler` 本来就按字节流处理（帧自带长度），所以对端即使分片发送也能正确装帧。
- 读循环每连接一个，同步消费——`Session.OnData` 会把字节拷进自己的装帧器，所以这里能让缓冲区复用。
- 非法帧长度等异常统一断连，不保留半死连接；断开之后才排到的写入只记一次（预期内事件，不进错误通道）。
- **没有 TLS**：`wss://` 需要 https 前缀 + 系统证书绑定，尚未实现（见根 `README.md` 缺口清单）。
  因此 `samples/Server.Host -- --tls` 只对裸 TCP 生效，对 `--ws` 会明确打印「只支持裸 TCP」而不是静默忽略。

## 验证

```bash
dotnet run --project samples/Server.Host -- --ws          # 全套自测跑在 WebSocket 上
./scripts/verify.sh                                       # 第 4 步：tcp / ws / kcp 三通道断言条数必须一致
```

三传输一致是这里最关键的回归：同一个 `SelfTestSuite` 换通道跑，条数不同就说明帧语义在某个通道上漏了。
