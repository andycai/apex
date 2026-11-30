# Apex.Transport.Composite

把多个传输挂到**同一个** `ServerHost` 上：一条连接来自 TCP、WebSocket 还是 KCP，对上层都是同一个 `IConnection`，
于是 `PlayerSessionRegistry` / `MessageRouter` / `ActorSystem` 只有一份。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`（不引用具体传输，只认 `ITransport`）
- 规模：1 个 `.cs` / 约 158 行

## 为什么不能「起两个 host 各挂一个传输」

`ServerHost` 的构造是「一个 host 一个 `ITransport`」，而客户端是按端点 scheme 选传输的
（`ws://` 给 WebGL，`tcp://`、`kcp://` 给原生端）。起两个 host 也能跑，但 `Players` / `Router` / `Actors`
都在 `ServerHost` 构造里 `new` 出来，等于两套在线表——跨传输推送找不到人。

## 对外契约

- `new CompositeTransport(params ITransport[] transports)`：子传输各自绑定端口，互不感知。
- `Transports`：子传输本身。自测靠它读各传输的 `BoundPort`。
- 对上只暴露 `ITransport` / `IConnection`，不泄漏「这条连接来自哪条通道」。

## 不变量 / 约束

- **连接 id 必须重映射**。三个传输各自的计数器都从 0 涨（`Interlocked.Increment(ref _nextId)`），
  而 `ServerHost` 用 `_sessions[connection.Id]` 做键。不重映射的话 TCP 的 `#1` 会把 WS 的 `#1` 覆盖掉，
  症状是「先连上的人收不到应答」，且**没有任何异常**——这是这个工程存在的唯一理由里最贵的一条。
- 子传输的启停由 Composite 统一编排；任一子传输启动失败必须整体失败，不允许「部分通道悄悄没起来」。
- 断开事件按重映射后的 id 转发，否则上层会摘错会话。

## 验证

```bash
dotnet run --project samples/Server.Host                 # SelfTestCompositeTransport
python3 tools/check_arch.py
```

`tests/Apex.SelfTest/SelfTestCompositeTransport.cs` 断言：TCP 与 WS 同时连上时两会话 id 不冲突、
两个通道的应答互不串线、断开一条不影响另一条。
