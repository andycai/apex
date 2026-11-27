# Agent Note: 「这个玩家不归我」要说清去哪儿

Status: implemented

## 问题

归属闸（`ServerHost` 的 uid 路由闸）判出「这个 uid 归 node-a」之后，能给出的只有一句话：
`该玩家归节点 node-a，请重连`。客户端拿到这句话做不了任何事——它不知道 node-a 在哪个地址，
甚至不知道那是另一个进程还是另一个机房。于是所有「被判给别人的请求」在客户端侧都退化成一个行为：
回登录页重新走一遍 DNS，并且**有相当概率又连回同一台机器**（DNS 轮询不保证换目标），再被拒一次。

缺的不是错误码（`421 WrongNode` 一直是对的），是「去哪儿」这个信息没有出口。

## 决策

框架在 `ServerOptions` 上给两个宿主钩子，示例宿主用 `--node-address` 配地址表：

- `ResolveRedirect`：`Func<string, RedirectTarget?>?`，节点名 → `RedirectTarget(Node, Host?, Port)`
  （`src/Apex.Core/Routing/RedirectTarget.cs`）。没配、或返回 null，退化成「只知道节点名」。
- `RedirectNotice`：`Func<RedirectTarget, Frame>?`，把目标变成一帧。**null = 不发这一帧**，
  但**不等于与改动前逐字节一致**：421 的文本用的是 `RedirectTarget.ToString()`，只要配了
  `ResolveRedirect` 且解析出地址，文本就会带地址。逐字节一致的条件是「两个钩子都不配」或「解析不出地址」。

拒绝路径的顺序固定为：**先推重定向帧，再回 421**。

五条理由，都写进了代码注释与 README：

- **地址是部署事实，不进拓扑表。** 节点名是算出来的（拓扑 + uid 环，编译期可知），地址是哪台机器哪个端口，
  只有运维知道。把地址塞进 `proto/topology.json` 意味着「换台机器要重新生成拓扑代码」，
  而这正是最容易出错的时刻。
- **不塞进 `ErrorPayload` 的文本里，而是新开一帧推送。** 错误载荷布局是 `[Code][UTF8 文本]`，
  第 4 字节之后整段都被当成文本读。往中间插结构化字段 = 让旧客户端把二进制当人话显示。
  新增一条号表里的 `notify`（`G2C_RedirectPush`，18023）则天然向后兼容：旧客户端不认识这个号，
  丢掉就是了，`421` 照样到达。代价必须被钉住——**只回文本时的文案与改动前一字不差**，
  由自测 `[114]` 的第一组断言钉。
- **不带租约任期。** `ClusterLeaseKeeper.Term` 是服务端 fencing 用的（「拿到更大任期才有权写」），
  客户端拿它没有任何用处；而且本节点并不知道**别人**的任期——任期是本机租约记录里的字段。
  塞进重定向消息只会给后来的人一个错误暗示：以为客户端能据此判断谁是正统。
- **推送失败不拦 421，解析失败也不拦。** 发不出去只记一句 `Notice`；`ResolveRedirect` 抛异常
  （查配置、查服务发现都可能抛）退回「只知道节点名」。客户端的兜底路径（回登录页重来）还在，
  为了一条通知把拒绝本身换成 500 是更坏的结果——`421` 是它唯一能据此重连的信号。
- **只有 RPC 才推。** 单向帧没有应答通道，推了客户端也无法据此换节点；而停在错误节点上的连接
  每发一条单向帧就多收一帧推送，出站缓冲会被自己的错误放大。要拿到目标得发一条 RPC。

## 曾考虑的替代方案

- **把地址拼进 `421` 的文本**（`"node-a 10.0.0.1:7101"`）：零协议改动，但客户端要解析人话。
  和「码是机器可读的稳定部分，文本只用来说人话」这条既有约定冲突，且一旦文案改一个字就是隐性协议变更。
- **扩展 `ErrorPayload` 加可选字段**：见上，会让旧客户端把二进制当文本显示。
- **在登录响应里下发整张地址表**：只解决登录那一刻；玩家的归属会随节点变化，
  而重定向恰恰发生在那之后。
- **让拓扑表自带地址**：把部署事实混进编译期数据，换机器要重新生成代码。

## 号表与游戏仓的关系（实测）

`G2C_RedirectPush = 18023` 在本仓是 Demo 段（18000–18999）的下一个空号，契约校验器能过
（`kind: notify` 在 `VALID_KINDS` 内、无 `resp`、不在 `GAME_OWNED_IDS` 里）。

但**本仓的 Demo 号表和游戏仓 `next` 的表本来就重叠**：`next/UnityProject/Assets/Proto/msg_id.json`
的 18001–18004 与 18101 是 Setting 系列，而本仓 18001–18004 是 `ChatPush`/`GetProfile*`/`AddCoins*`
（实测 `号码撞车: [18001, 18002, 18003, 18004]`）。`tools/check_contract.py` 只对
`GAME_OWNED_IDS` 里的三个号做跨仓比对，所以这类整体重叠它**看不见**——模板 Demo 表与游戏号表
各归各的约定，不是本次引入的问题。

游戏仓 180xx 实测只有 18001–18004 与 18101，**没有 18023**，所以 18023 在那边目前也是空的
（但这属于巧合，不是保证）。

号表里出站消息一律不标 `since`：`G2C_LoginPush`、`ChatPush`、`BroadcastNotify` 三条都没有，
`MsgMeta.MinProtocols` 只管入站版本闸。`G2C_RedirectPush` 跟它们保持一致。

落地提醒：游戏项目要发这条推送时，号要从**游戏自己的**号表里挑空号，别照抄 18023。

## 后果

- 新增一条客户端可见的推送号（`G2C_RedirectPush` = 18023，`kind: notify`），`proto/msg_id.json`
  与 `proto/messages.proto` 同改，契约校验器管辖。
- 拒绝路径多一次推送（只在配了 `RedirectNotice` 且命中归属闸时发生）；
  单机部署、未配钩子的部署行为完全不变。
- `--node-address 节点名=主机:端口` 可重复；格式错是 `[args]` + exit 2，不是栈。
- 只有 RPC 分支会推；单向帧仍然只记一行 `Notice`（与改动前一致）。这一条由 `[114]`
  `NonRpcDoesNotPushAsync` 用**计数**钉住（连发三条单向帧后推送数必须仍是 1）。
- **转发失败的 503 也推**（`_forwarder` 非空时的失败分支）：那条 503 的文本里带 owner 节点名，
  和 421 一样是在说「这台不管你的号」。**租约丢失的 503 有意不推**（`ServerHost` 里那条
  `本节点已失去归属租约，请重连到其它节点`）：owner 自己可能也刚失去租约。
- 只有配了 `RedirectNotice` 的宿主才推；示例宿主无条件配了，所以「有没有 `--node-address`」只影响
  `host` 是否为空，不影响推不推。
- 仍然没做的：客户端侧接线（本仓库只负责推出去）；客户端拿到目标后「带着会话续连」的握手（当前是重新登录）；
  环不随节点增减变化（`PlayerRouter.SetNodes` 至今没有调用者）；写入 fencing。

## 映射为什么不写在宿主的 `Program.cs` 里

最初的重定向映射是 `samples/Server.Host/Program.cs` 里的两个 lambda，自测又各写一份同样的 lambda——
那种断言测的是自测自己：**宿主把 `port` 丢了，`[114]` 照样全绿**（独立验收 B 指出）。现在映射在
`samples/Demo.Server/RedirectWiring.cs`（`Resolve` / `Notice`），宿主与自测共用一份；`[114]` 的
`WiringAsync` 直接断言它（含 `port` 越界按「没有地址」下发、`null` 节点名不抛、IPv6 补方括号）。
反向检查：把 `Notice` 的 `Port` 写死成 0 → `FAIL [114] 重定向里带可直接连接的地址 (10.0.0.1:0)`
与 `FAIL [114] 推送帧里的 host/port 原样过一遍 protobuf`。

## 回归入口

- `tests/Apex.SelfTest/SelfTestRedirect.cs`（`[114]`）：没配钩子时第一帧就是 `421` 本身且文案一字不差；
  配了钩子时先收到可解析的 `G2C_RedirectPush`（node/host/port 三项）、随后仍收到 `421`，文案带地址。
- 反向检查：把 `SendRedirectAsync` 的开头短路成 `return`，`[114]` 的「拒绝之前先推一帧可解析的重定向」变红；
  把 `Target` 里的 catch 短路掉，`[114]` 的「解析钩子抛异常时不把 421 换成 500」等三条变红。
- 手工：`./Server.Host --serve --tcp --node node-2 --node-address node-1=10.0.0.1:7101 --mongo "$APEX_MONGO"`
  后用一个归 node-1 的 uid 登录并发一条 RPC，应看到先推后拒。
