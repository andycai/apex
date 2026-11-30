# Apex.CrossServer

节点之间的内网通道：逻辑服 → 跨服服（或任意两个节点）的 TCP 长连 + 握手鉴权 + 带幂等窗口的调用。
它只搬消息，不懂业务；「这条消息该发到哪个节点」由 `Apex.Core` 的 `IActorOwnership` 判定。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`、`Apex.Transport.Tcp`
- 规模：3 个 `.cs` / 约 826 行

## 目录

| 文件 | 职责 |
| --- | --- |
| `CrossServerWire.cs` | 号段与线上格式：`EncodeHello`/`TryDecodeHello`、`EncodeCall`/`TryDecodeCall` 的编解码，内部号段判定 |
| `CrossServerNode.cs` | 服务端：监听、握手、按规定路由重投、调用去重、应答回传 |
| `CrossServerClient.cs` | 客户端：`ConnectAsync` 建立长连，`ICrossServerCall` 发调用 |

## 对外契约

- `CrossServerOptions`：`NodeId`、`Secret`、`Port`、`ListenAddress`、`MaxFrameSize`、`HandshakeTimeout = 5s`、
  `CallTimeout = 2s`、`ConnectTimeout = 2s`、`Clock`、`InboxCapacity = 1024`、
  `DedupeWindow = 2min`、`DedupeCapacity = 8192`、`MaxConnections = 256`。
- `CrossServerNode : IAsyncDisposable` —— 起停一个内网监听。
- `CrossServerClient : ICrossServerCall, IAsyncDisposable` —— 对端没起来时给出 `UnavailableCrossServerCall` 的语义，不静默降级。
- `CrossServerWire.IsInternalMsgId(int)` / `IsControlMsgId(int)`：判断这条 MsgId 是否属于内网保留区。

## 号段

| 常量 | 值 |
| --- | --- |
| `HelloMsgId` | `0x2000_0001` |
| `HelloAckMsgId` | `0x2000_0002` |
| `CallMsgId` | `0x2000_0003` |
| `CallReplyMsgId` | `0x2000_0004` |
| `InternalMsgIdBase`–`InternalMsgIdEnd` | `0x2000_0000`–`0x2FFF_FFFF` |
| `BusinessMsgIdBase` | `0x3000_0000` |

业务号表不得落进内网保留区：跨服层要靠号段区分「这条帧是我的控制帧」与「这条帧要重投给业务」。

## 不变量 / 约束

- **`Secret` 为空就拒绝启动**。一个没有鉴权的内网端口等于给所有人开了写别人玩家状态的后门，
  而「上线前再配」这种计划从来没兑现过。
- **握手未完成前不接受任何调用**，`HandshakeTimeout` 到点即断；`ConnectTimeout` 默认 2s，
  因为 TCP 默认连接超时是分钟级，跨服最怕「不知道对端死了」。
- **入站积压有界**：`InboxCapacity` 满了断链，而不是让内存跟着对端发送速度涨。
- **重发靠幂等窗口**（`DedupeWindow`，默认 2 分钟）：跨服调用重试不会重复执行。
- **监听地址默认 `IPAddress.Loopback`**：跨服端口默认不出本机，要跨机器必须显式配置。
- `Clock` 必须注入：连接年龄与握手超时都要能被测试推进，否则超时逻辑只能靠 `sleep` 验。

## 验证

```bash
dotnet run --project samples/Server.Host                                  # SelfTestCrossServer / SelfTestCrossBattle
dotnet run --project samples/Server.Host -- --actor-lifecycle-only        # 只跑 Actor 生命周期子集
python3 tools/check_arch.py
```

`tests/Apex.SelfTest/SelfTestCrossServer.cs` 覆盖握手/鉴权失败/超时/幂等重发；`SelfTestCrossBattle.cs` 覆盖跨节点战斗结算；
`SelfTestDistribution.cs` 覆盖归属判定与「解不出端点必须报错、不退回本机」。
