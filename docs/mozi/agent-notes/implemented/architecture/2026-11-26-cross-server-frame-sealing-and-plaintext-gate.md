# Agent Note: 跨服通道逐帧认证；明文监听必须显式声明

Status: implemented

## 问题

跨服通道（`src/Apex.CrossServer`）只在握手那一条消息上做了鉴权：`Hello` 带 nonce 与 HMAC，
握手通过后连接即被认定可信，之后所有 `Call` 帧（uid + 幂等键 + 载荷）在链路上是裸的。两处可利用：

- 中间人改掉 `uid`，对端会替**另一个玩家**结算，而幂等键与业务校验都以这个 uid 为前提；
- 抓到一条合法 `Hello` 可以原样重放——nonce 由发起方自选，服务端不记账也不回自己的 nonce，
  连接端的应答载荷是空的，所以「对端真的持有密钥」这件事从来没被证明过。
  本次修好后重放仍然能做（服务端不为 nonce 记账），但**换不到冒充**：帧密钥需要服务端新出的
  `serverNonce`，攻击者没有 `Secret` 就算不出来；残留只剩「在握手超时窗口内多占几个连接槽」，
  因此「已认证」的定义也一并改成「发过一条 MAC 合法的帧」。

同时，三种面向玩家的传输在绑地址上是一致的：全部硬编码 `IPAddress.Loopback`。自测宿主、联调装置、
压测脚本都跑环回，于是「把地址改成 `0.0.0.0`」这个部署时最省事的动作，在所有检查里都是绿的：
编译通过、自测照过、流量全裸。WS 与 KCP 这两条通道本来就没有进程内加密（WS 的 `https://` 前缀要
HTTP.sys + 系统证书绑定、跨平台不成立；KCP 是 UDP，TLS 套不上去），所以一次地址改动就等于明文暴露通信。

## 决策

**跨服通道**：握手应答改为 `serverNonce(8) + HMAC(32)`，MAC 覆盖双方 nonce（`apex-cross/helloack/v1`），
用 `FixedTimeEquals` 比对。逐帧密钥 = `HMAC(secret, "apex-cross/kdf/v1" ‖ clientNonce ‖ serverNonce)`，
每条连接一把；之后每帧载荷前置 `seq(8) + MAC(32)`（合计 `CrossServerSeal.Overhead = 40`），
MAC 覆盖 `seq / msgId / flags / requestId / body`——只覆盖 body 会让改 `requestId` 把应答错配到别的在飞调用上。
接收侧的 `seq` 必须**严格等于**期望值，不设滑动窗口：TCP 有序，乱序、重复、跳号只可能来自篡改或重放，
一律断链并计入 `CrossServerNode.FrameRejects`（正常恒为 0）。

**明文入口**：`PlaintextBinding.EnsureAllowed(endPoint, encrypted, declared, transport, remedy)` 是唯一判据——
本端有加密、部署方书面声明、或目标是环回，三者之一才放行；否则在 `StartAsync` 最前面抛
`InvalidOperationException`，拒绝消息必须附带补救办法。四项都在启动时过闸：TCP（`encrypted = tls is not null`）、
WebSocket、KCP、`CrossServerNode`（走逐帧 HMAC 但无机密性，同样要声明）。
声明的入口是构造函数末位可选参 `allowPlaintextPublicBind`，默认 `false`；示例宿主对应 `--behind-encryption`，
与 `--tls` 互斥（一个是本端加密，一个是承认本端明文、由外面那一跳加密）。

WS 与 KCP 不做进程内加密：WS 的生产形态是「终止 TLS 的代理 → 本机 `http://127.0.0.1:N/ws/`」，
KCP 的生产形态是受控内网或隧道。`--tls` 配 `--ws/--kcp` 仍然拒绝启动，但打印的是这两条可执行的部署办法。

## 曾考虑的替代方案

**跨服通道上游 TLS（`TcpServerTransport` 已支持）。** 内部节点间要分发与轮换证书，还得有可用的信任锚或 CA；
换来的机密性对「仲裁请求」这种低敏感载荷收益有限。选择 HMAC：只需一条共享 `Secret`，
拿到的是完整性、来源认证与防重放——但明确**不假装有机密性**：载荷与 uid 仍可读，且帧密钥与 `Secret` 同源，
拿到密钥就能同时冒充任意节点。

**seq 用滑动窗口容忍乱序。** 窗口越大、重放面越大，而它要容忍的乱序在 TCP 上不存在。选择严格等值。

**WS 走 `https://` 前缀。** 需要 HTTP.sys 与系统级证书绑定，非 Windows 不成立；把 Kestrel 拖进来违背
`Apex.Transport.WebSocket` 「不引 ASP.NET」的边界。选择由代理终止 TLS。

**绑 `Any` 时只打一行警告。** 警告在容器日志里活不过一次滚动重启，而地址写错的后果是静默裸奔；
选择拒绝启动，并让默认值留在安全的那一侧（不写 `--addr` 就只听环回）。

## 后果

- 跨服 wire 契约破坏性变更：`HelloAck` 从空载荷变为 `serverNonce + MAC`，两端必须同时升级；
  混合版本下旧端会因摘要校验失败直接断链（错误信息写明「对端不持有密钥，或中间人改写了应答」）。
- 每帧多 40 字节与一次 HMAC；写侧序号靠 `SemaphoreSlim` 串行化（序号必须与写出顺序一致），读侧单读者。
- 「已认证」的定义从「握手应答发出」改为「收到过一条 MAC 校验通过的帧」：重放的 `Hello` 仍能拿到合法应答，
  但连接不入 `LiveConnections`、且一直受握手超时约束——否则重放一条抓来的 `Hello` 就能永久占住连接槽。
- 幂等记账顺序固定为「handler 跑完 → 判尺寸 → `Complete` → 回包」：回包抛出不能把已执行过的副作用记成「没执行过」，
  那正是 `idemToken` 要防的「算完、结果在回程丢了 → 重试又发一次奖」。只有 handler 本体抛异常才 `Forget`。
- 应答超帧上限时改为「`Forget` + 回一条可读错误」，不是抛回 `PumpAsync`：后者会把缓存留成
  「一份永远发不出去的应答」，对端每次重试都撞同一堵墙而看不到任何错误。处理器此时已经执行完，
  所以错误信息必须说清「重试没有意义，改应答大小或 `MaxFrameSize`」。
- `CrossServerNode.ConnectionClosed` 事件：`ConnectionState.Close` 丢掉的原因现在能出去。
  这一层没有 `ILogSink`，但没有出口就等于「对端说连不上、本端一点动静都没有」。
  握手超时的原因也分成「连 Hello 都没发」与「Hello 之后零封帧」两句——两者的排查方向不同。
  `FrameRejects` 一并覆盖拆帧层（非法长度走不到验签层），否则「恒为 0」不再等于「没人发脏东西」。
- 非环回部署必须显式传 `allowPlaintextPublicBind` / `--behind-encryption`，否则启动即失败。
  这条拒绝会打到每一个「直接把地址改成 0.0.0.0」的部署脚本上——这是它存在的理由。
- 回归入口：`SelfTestCrossServer` 的 `HandshakeAsync`、`TamperedFramesAreRejectedAsync`
  （裸帧被拒且 handler 零执行、重放同一帧被拒、`CrossServerSealRoundTrip`）、`FakeNodeAckRejectedAsync`、
  `HelloReplayOccupiesNothingAsync`（重放拿得到应答但不算已连接、零封帧则被握手超时收走、
  断连原因能走出跨服层）、`OversizedReplyAsync`（超限应答回错误、链路存活、不被记成已完成）；
  以及 `SelfTestTransportSecurity` 的 `PlaintextBindingAsync`（策略四象限、三个传输真的拒绝启动、
  拒绝消息含 `allowPlaintextPublicBind`、跨服节点绑 `Any` 被拒）。
