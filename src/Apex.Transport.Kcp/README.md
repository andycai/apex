# Apex.Transport.Kcp

UDP 上的可靠传输（KCP 算法），给移动网络用：丢包时不像 TCP 那样整条连接停等。
`kcp2k/` 是 vendored 的第三方实现，本工程只做「KCP peer ↔ `IConnection` 泵」这一层。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`
- 规模：手写 1 个 `.cs` / 约 315 行；`kcp2k/` 为第三方源码（不改、按目录隔离）

## 目录

| 路径 | 职责 |
| --- | --- |
| `KcpServerTransport.cs` | `ITransport` 实现：UDP 监听、每连接一个 `KcpPeer`、定时 pump、发送队列 |
| `kcp2k/` | vendored kcp2k 源码 + `kcp2k/VERSION.kcp2k.txt` + `kcp2k/LICENSE.kcp2k.txt` |

## 对外契约

- `new KcpServerTransport(IPEndPoint, KcpConfig? config = null)`；`KcpServerTransport.DefaultConfig`：

  | 项 | 值 |
  | --- | --- |
  | `DualMode` | `false` |
  | `Mtu` | `1200` |
  | `NoDelay` | `true` |
  | `Interval` | `10`（ms） |
  | `FastResend` | `0` |
  | `CongestionWindow` | `false` |
  | `SendWindowSize` / `ReceiveWindowSize` | `128` / `128` |

- `BoundPort`（`port = 0` 时启动后才有值，供自测读数）、`ConnectionCount`（自测断言断开后连接表要回落）、
  `TransportError`（单次收发失败上抛，不掀翻其它连接）。

## 不变量 / 约束

- **监听地址族必须与 `DualMode` 一致**，否则构造期抛 `ArgumentException`——运行时才发现「UDP 包收不到」
  的排查成本远高于一次显式失败。
- `Mtu = 1200` 是为 IPv6 最小 MTU 让路：超过它会在真实链路上被分片，而分片丢失会让 KCP 的
  「丢了就重传一个包」变成「丢了就重传一整串」。
- **pump 归传输所有**：KCP 需要定时驱动（`Interval`），这一步在传输线程里做，不占 Actor 邮箱。
  见 `docs/mozi/agent-notes/implemented/architecture/2026-11-22-kcp-pump-ownership.md`。
- `kcp2k/` 是第三方代码：不在其中改逻辑，需要补丁打在 `KcpServerTransport` 这一层，
  这样 `kcp2k/VERSION.kcp2k.txt` 才继续有意义。
- 帧格式与 TCP/WS 完全一致（`FrameCodec`），因此三通道能跑同一套自测。

## 验证

```bash
dotnet run --project samples/Server.Host -- --kcp             # 全套自测跑在 KCP 上
dotnet run --project samples/Server.Host -- --kcp-lifecycle-only
./scripts/verify.sh                                           # 第 4 步三通道断言条数必须一致
```

`tests/Apex.SelfTest/SelfTestKcp.cs` 覆盖握手/断连/重连与连接表回落；`SelfTestKcpCap.cs` 覆盖积压上限与慢消费者。
