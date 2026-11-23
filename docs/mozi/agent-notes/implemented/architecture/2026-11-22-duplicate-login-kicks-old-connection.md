# 顶号：先推 G2C_LoginPush(Kicked) 再断旧连接

- Status: implemented
- Class: architecture
- Date: 2026-11-22

## 问题

同账号第二次登录时，`ServerHost.CompleteLogin` 只做两件事：`session.MarkAuthenticated(uid)`
与 `Players.Bind(uid, session)`。`Bind` 是覆盖式的，于是旧连接**并没有被断开**：
它仍然带着 `UserId`、仍然能通过鉴权闸门、仍然能发请求，只是 `Players` 里指向了新连接。

结果是两条连接都「活着」，各写一半状态：旧连接读到的是「已登录」，写下去的业务
落到同一个 `PlayerActor`，而服务端主动推送只找得到新连接。玩家换设备登录之后，
旧设备仍然在跑，收入、任务进度、聊天两边各一份——这类问题在日志里几乎看不出来，
因为两条连接各自都是合法的。

## 决策

**顶号是一次两段式动作：先推通知，再断连接。**

1. `ServerOptions.KickDuplicateLogins`（默认关）：打开后同账号再次登录会踢掉旧连接。
2. `ServerOptions.DuplicateLoginNotice`（`Func<long, Frame>`）：顶号时先推给旧连接的那一帧。
   由宿主提供，因为 `G2C_LoginPush` 属于契约层（proto），`NexTs.Core` 不认识业务消息。
   样例宿主接成 `G2C_LoginPush { Error = ERROR_CODE_KICKED }`；留空则只断不推。
3. 次序在 `KickDuplicateLoginAsync` 里被固定：推送（失败只记 `Error`）→ `Detach`（摘出会话表、
   解绑 uid、归还名额）→ `Connection.Close()`。

次序是这条契约的全部。直接关连接，客户端只会看到一次断线——它把断线当成网络抖动，
按退避自动重连；两台设备于是来回互踢，玩家看到的现象只是「一直在重连」。
先推后断，客户端才能区分「这次断线是让我别连了」。

## 曾考虑的替代方案

**默认打开 `KickDuplicateLogins`。**
第一版就是无条件的，结果主自测当场崩：`[4]` 那几条故意用同一个账号在多条连接上并发压
同一个 `PlayerActor`，被新逻辑互相踢掉（`Connection reset by peer`）。
这些用例测的是「同一玩家的并发请求串行化」，换成不同账号就不再测那件事。
所以踢不踢必须是显式的宿主决定，默认保持「多连接共存」的既有语义。

**让 core 自己编码 G2C_LoginPush。**
`NexTs.Core` 不引用 proto（消息类由样例工程的 Grpc.Tools 生成），
在 core 里手写 `0x08 0xEB 0x07` 这类字节等于把契约塞进框架层。
注入一帧（而不是注入一个回调去调 `SendFrameAsync`）还有个附带好处：
推送失败的处理留在 core 一处，宿主不需要关心「推不出去还要不要踢」。

**等旧连接自己断（靠客户端的会话票过期）。**
不可行：票的有效期是分钟级，而两条连接并存造成的数据分裂是秒级的。

## 后果

**收益**：换设备登录后旧连接一定被摘掉，`Players` 的覆盖式 `Bind` 不再留下幽灵会话；
客户端有明确信号去停止自动重连（那一半在游戏端，本仓库没有登录消息）。

**代价**：

- 顶号是异步的（`_ = KickDuplicateLoginAsync(...)`）：推送要等一次写完成，
  最坏情况下旧连接还能活到 `SendTimeout`（默认 10 秒）。这段时间里它仍能发请求。
  要彻底杜绝得在 `CompleteLogin` 里同步摘出会话表——但那样推送就发不出去，
  与「先推后断」冲突，取舍选了推送。
- 客户端那一半（收到 `Kicked` 不自动重连）不在本仓库：`nexts` 里没有登录消息，
  Unity 客户端只认字节。这项契约只能靠文档与游戏端验收，属**推断**未实测。

**证据**（实测）：自测 `[54]`（`samples/Server.Host/SelfTestDuplicateLogin.cs`）——
两条连接同账号登录后，旧连接先收到 `G2C_LoginPush(Kicked)`、随后读到 EOF、`Players.Count` 回到 1、
新连接业务照常；未配 `DuplicateLoginNotice` 的宿主同样会断旧连接。
变异核对：把断开移到推送之前 → 「旧连接先收到 G2C_LoginPush」变红（推送永远到不了）。
