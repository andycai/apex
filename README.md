# Apex v3

C# / .NET 10 轻量游戏服务器骨架。**v3 的核心变化：把运行期反射全部搬到编译期。**

借鉴 Fantasy 框架的「零反射 + 源生成 + 契约即路由」思路，但不搬它的 ECS / FTask / Roaming / Control Center —— 那套是重型分布式范式，和轻量单进程路线不匹配。

> 上手怎么用（跑起来 / 加消息 / 加 Actor / 验证 / 部署 / 排障）：见 **[USAGE.md](USAGE.md)**。本文讲的是为什么这样设计。

```
协议契约  proto/msg_id.json（编号 + 角色 + 号段）+ proto/*.proto（消息形状）
              │  Roslyn Source Generator（编译期）
              ▼
生成 6 张表 ── MsgIds / MsgMeta / ProtoRegistry / HandlerRegistration
              SessionMessageExtensions / HotReloadModules
              │
运行期 ─── 显式 new、显式 Register、零 Assembly.GetTypes()、零 Activator
```

## 这一版改了什么（①②③）

| # | v2 | v3 |
|---|---|---|
| ① 零反射 | `GetTypes()` + `Activator` 扫程序集找 handler / 模块 | 生成器产出显式 `new XxxHandler()` / `new XxxModule()`；启动期零反射，Native AOT 安全。**反射入口已删除**，不是 `[Obsolete]` 保留 |
| ② Req/Resp 绑死 | attribute 上手写 `ResponseMsgId`（int），配错运行时才炸 | `MessageHandlerBase<TReq,TResp>` 返回强类型；响应 MsgId 只由 `msg_id.json` 的 `kinds[req].resp` 推导（`MsgMeta.ResponseOf`），attribute 只剩一个 `MsgId` 参数，想手写都没有位置 |
| ③ 契约即路由 | `msg_id.json` 只有 ID↔名字，FrameFlags 到处手写 | `msg_id.json` 的 `kinds` 声明 `rpc_req\|rpc_resp\|notify\|push\|internal` 与 `resp`，驱动生成 `MsgMeta.DefaultFlags`、`CallXxxAsync` / `SendXxxAsync` / `PushXxxAsync` |

**④ ArrayPool 消分配这次没动**：`Session.OnData` 的 `Payload.ToArray()` 要改成池化数组，就得在 Channel 消费后精确归还，生命周期横跨拆包器 / 中间件 / handler，在没有编译和压测验证的环境里引入它弊大于利。它属于性能优化，不属于「消反射」这条主线。

## 目录

```
proto/
  messages.proto                  网络契约的消息形状 + csharp_namespace（可拆多文件）
  msg_id.json                     编号 + 角色（kinds）+ 号段 + extra（唯一语义源）
  topology.json                   kind -> zone/node 归属 + 本地身份（唯一拓扑源）
tools/
  check_contract.py               离线严格校验 proto/msg_ids 一致性（无 .NET SDK 时的兜底）
  check_arch.py                   架构边界：依赖方向 / 队列 / 时间源 / 零反射 / 所有权（7 条，src + samples）
  gen_msgid.py                    给 TS / Go 出常量（客户端 C# 常量归游戏仓 tools/proto/gen.sh）
  gen_proto.sh                    多端 descriptor / csharp 生成
src/Apex.SourceGenerator/        ← v3 新增，Roslyn IIncrementalGenerator
  ApexGenerator.cs              符号采集 + 诊断编排
  ContractSpec.cs                proto 注释 / json 交叉校验
  TopologySpec.cs                topology.json 解析（归属歧义 -> APX013）
  CodeEmitter.cs                 7 个 g.cs 的文本产出
  Diagnostics.cs                 APX000~APX013
src/Apex.Core/                  零 NuGet 依赖
  Protocol/  Transport/  Routing/  Rpc/  Sessions/
  Server/  HotReload/  Actors/  Persistence/
src/Apex.Protobuf/              唯一引用 Google.Protobuf
src/Apex.Persistence.Mongo/     唯一引用 MongoDB.Driver
src/Apex.Persistence.MySql/     唯一引用 MySqlConnector（与 Mongo 适配器同构：状态/分区/outbox/定时器/审计/录像）
src/Apex.Persistence.Redis/     唯一引用 StackExchange.Redis（跨实例共享表：请求去重 / 玩家分布 / 消息配额）
src/Apex.Transport.Tcp/         最小 TCP 传输（裸字节流）
src/Apex.Transport.WebSocket/   最小 WebSocket 传输（HttpListener 握手，不引 ASP.NET）
src/Apex.Transport.Kcp/         KCP over UDP（kcp2k，浏览器与小游戏之外的弱网链路）
src/Apex.Transport.Composite/   把多条传输挂到同一个 host（一套会话表，跨传输推送）
samples/Server.Host/             完整装配 + 端到端自测
  Program.cs                     装配、断言出口与需要主服务器的用例（[0]–[17] [26]）
  SelfTestRateLimit.cs           过载与限速：[19] [22] [24]
  SelfTestIdempotency.cs         重发与重连：[20] [21] [23]
  SelfTestContract.cs            契约与落库：[18] [25] [27] [28]
  MongoProbe.cs                  仓储实测（--mongo-probe，需真 mongod）
  MySqlProbe.cs                  仓储实测（--mysql-probe，需真 mysqld）
```

生成器产物落在 `obj/generated`（`EmitCompilerGeneratedFiles=true`），**不提交进仓库**。想看实际产出：`dotnet build` 后打开 `samples/Server.Host/obj/generated/`。

## 契约写法

```proto
// messages.proto —— 只有形状，没有任何路由标记
message C2G_LoginRequest { string account = 1; string token = 2; string app_version = 3; int32 protocol_version = 4; }
message G2C_LoginResponse { string session = 1; int64 player_id = 2; ErrorCode error = 3; }
message ChatPush { string text = 1; }
```

```json
{
  "contract_version": 1,
  "constants_namespace": "Apex.Demo",
  "ranges": { "System": [10000, 10999], "Login": [11000, 11999], "Demo": [18000, 18999] },
  "ids": { "C2G_LoginRequest": 11001, "G2C_LoginResponse": 11002, "ChatPush": 18001 },
  "kinds": {
    "C2G_LoginRequest": { "kind": "rpc_req", "resp": "G2C_LoginResponse" },
    "G2C_LoginResponse": { "kind": "rpc_resp" },
    "ChatPush": { "kind": "push" }
  },
  "extra": []
}
```

json 管编号与语义（`ids` + `kinds` + `ranges`），`.proto` 只管形状与 `option csharp_namespace`，**两边都不重复对方的信息**。生成器会把它们交叉校验，任何一处漏改都会变成编译错误。

早先的写法是路由标记写在 proto 注释里（`// @kind rpc_req @resp ...`），生成器扫注释。那有两个毛病：同一件事有了两处写法，改一处忘一处只会让请求超时、不会让任何东西变红；而且 Unity 端的号表生成脚本读的是 json，两边对「角色」的认知迟早分叉。现在注释不参与解析。

### 号段与契约版本

编号按十进制写，且必须落在 `ranges` 声明的号段内——`check_contract.py` 会拒绝越段编号与重叠号段，「新消息随手用个没人用过的号」这种漂移当场变红。号段是**跨仓共用**的：`Login 11000-11999` 在游戏端与这里指同一批号，`Demo 18000-18999` 是服务端示范消息的私有段。

段只是数值区间，机器判不出「这条消息的语义该不该在这段」：`C2G_LoginRequest` 塞进 Quest 段不会撞重号，语义却已经错位。这条只能靠 code review 守——所以段名要写在 `ranges` 里取名，让 review 时一眼看出越界。

`contract_version` 进登录握手：客户端带上它，服务端版本不符就拒绝并说明双方版本，避免「连得上但字段全错」。

### 会话票绑在第几次登录上

`G2C_LoginResponse.session` 里那张票是 `uid.expires.sid.mac` 四段：`sid == 0` 是登录票（换一次登录），非 0 是会话票（断线重连拿它静默重登）。会话票只认这个账号**当前那一代** `sid`：重新登录会换一代，旧票当场作废。

所以撤销不需要撤销表——换一代一个整数就够了。绑连接 id 听起来更紧，但重连拿到的是新连接，那样会话票正好在最需要它的时候失效。三段老票（没有 `sid`）一律不认：那就是一张没有身份挂钩的长效票，正是要堵的那个口子。

有效期由 `ServerOptions.SessionTicketLifetime`（默认 7 天）控制，必须小于 `SignedToken` 的有效期上限，否则签发时直接抛错。

### 登录契约的所有权在游戏端

`C2G_LoginRequest` / `G2C_LoginResponse` / `ErrorCode` 是游戏（`next` 仓库）的产品契约，本仓库是对端副本。两仓并列检出时 `check_contract.py` 会逐项比对：消息字段形状、枚举值，以及号表里的号值、角色（`kind`）与应答号（`resp`）；单独检出 `apex` 时它明确打印 skip 并给原因。这是「配错不会让任何东西变红，只会让请求超时」的对策。

| 诊断 | 含义 |
|---|---|
| APX000 | csproj 没配 `<AdditionalFiles>`，契约文件没喂给生成器 |
| APX001 | 号表的 `ids` 里有这条消息，但 `kinds` 没声明（或 kind 取值不在 `rpc_req/rpc_resp/notify/push/internal` 内） |
| APX002 | proto 里有 message，但 `msg_id.json` 没分配编号 |
| APX003 | `msg_id.json` 里的名字在 proto 中不存在（热更消息要写进 `extra`） |
| APX004 | MsgId 重复 |
| APX005 | `rpc_req` 的 `resp` 缺填写、指向号表里不存在的消息，或指向的消息 kind 不是 `rpc_resp` |
| APX006 | handler 的 MsgId 未登记在契约里 |
| APX007 | handler 没继承 `MessageHandlerBase<...>` |
| **APX008** | **handler 的 `TReq`/`TResp` 与契约不符** ← ② 的核心 |
| APX010 | 同一 MsgId 被两个 handler 标注 |
| APX011 | handler 未 `sealed`（warning） |
| APX012 | 热更模块缺无参构造 |
| APX013 | `topology.json` 缺失或结构非法（无归属条目 / kind 重复归属 / `local.zone` 不存在） |
| APX014 | MsgId 不属于任何声明的号段（新号段要先去 `ranges` 里加） |
| APX015 | 号段之间重叠（同一编号会有两个归属） |
| APX016 | message 名在多个 `.proto` 里重复定义 |
| APX017 | `csharp_namespace` 不一致（号表与 proto option、或两个 proto 之间） |

只有 Python 的环境先跑契约校验（构建需要 .NET 10+ SDK）：

```bash
python3 tools/check_contract.py          # 严格校验 + 号段 + 跨仓登录契约比对
python3 tools/gen_msgid.py               # 生成 generated/msg_ids.ts / .go
# 客户端（Unity）的 MsgIds.cs / MsgMeta.cs 由游戏仓生成：next/tools/proto/gen.sh
```

## 装配（Program.cs）

```csharp
server.Serializers.RegisterAll();                    // 生成：全量 proto 解析器，AOT 侧
server.Services.Add<IClock>(new MyClock());           // 依赖先登记：键是构造参数的类型
server.RegisterGenerated();                          // 生成：显式 new handler（构造参数从服务表取），零反射
server.Middlewares.Add(new LoggingMiddleware());
server.HotReload.LoadModules(HotReloadModules.CreateAll(server.Services)); // 生成：同上，给模块

// handler 只需写 MsgId，响应类型与配对全自动
[MessageHandler(MsgIds.C2G_LoginRequest)]
public sealed class LoginHandler : MessageHandlerBase<C2G_LoginRequest, G2C_LoginResponse>
{
    public override async ValueTask<G2C_LoginResponse> HandleAsync(Session s, C2G_LoginRequest req, CancellationToken ct)
        => new G2C_LoginResponse { PlayerId = 42 };
}

// 发消息不再手写 MsgId + FrameFlags
var resp = await session.LoginAsync(new C2G_LoginRequest { Account = "tom" });
await session.PushChatPushAsync(new ChatPush { Text = "hi" });
// 客户端侧构造帧：MsgMeta.DefaultFlags(MsgIds.AddCoinsReq)
```

## 跑起来

```bash
cd samples/Server.Host
dotnet run                                  # 默认 InMemory 仓储，零外部服务
dotnet run -- --mongo mongodb://localhost:27017   # 切 MongoDB
dotnet run -- --mysql "Server=127.0.0.1;Port=3306;User ID=root;Database=apex"   # 切 MySQL
dotnet run -- --mysql "…Database=apex_probe" --reset-store apex_probe             # 先清库（自测可重复跑）
dotnet run -- --serve                             # 联调模式：不跑自测，打印端口与一张演示票后一直服务
dotnet run -- --serve --ws                        # 同上，但换 WebSocket 传输（端点 ws://127.0.0.1:PORT/ws/）
dotnet run -- --serve --kcp                       # 同上，但换 KCP 传输（端点 kcp://127.0.0.1:PORT）
```

`--serve` 是给游戏仓的 `tools/ci/interop.sh` 用的：端口让系统分配、票由进程内随机密钥签出，
客户端两样都造不出来，所以只能从这里的输出里读。

### 生产入口的加密边界

三种传输的加密能力不一样，代码不去假装它们一样：

| 传输 | 本端加密 | 生产形态 |
|---|---|---|
| TCP | 有（`--tls`；证书取 `APEX_TLS_PFX`，没给则运行时自签，只够联调） | 直接对公网监听 |
| WebSocket | 没有：`https://` 前缀要 HTTP.sys + 系统证书绑定，跨平台不成立 | 终止 TLS 的代理转发到本机 `http://127.0.0.1:N/ws/` |
| KCP | 没有，也没有能套 TLS 的流（UDP） | 受控内网或 WireGuard 一类隧道；公网直连用 TCP |

跨服内部通道（`src/Apex.CrossServer`）是第四种：握手 HMAC + 逐帧 HMAC + 严格递增序号
（改一个字节、重放一帧都断链），所以有完整性与来源认证，**没有机密性**——
载荷与 uid 在链路上可读，且帧密钥与共享 `Secret` 同源：拿到密钥就能同时冒充任意节点。

绑非环回地址时，传输层要求启动参数书面承认「前面那一跳由谁保密」，否则拒绝启动：

```bash
dotnet run -- --serve --ws  --addr 0.0.0.0 --port 9000 --behind-encryption   # 代理在前面终止 TLS
dotnet run -- --serve --addr 0.0.0.0 --port 9000 --tls                        # 裸 TCP + 本端 TLS，不用声明
dotnet run -- --serve --ws  --addr 0.0.0.0 --port 9000                       # 拒绝启动，退出码 2
```

默认值在安全的那一侧：不写 `--addr` 就只听回环，所以「忘了配」不会变成「裸奔在公网」。
`--tls` 与 `--behind-encryption` 互斥：一个是本端加密，一个是承认本端明文。

首次 `dotnet restore` 需要网络：`Google.Protobuf`、`Grpc.Tools`、`MongoDB.Driver`、`MySqlConnector`、`Microsoft.CodeAnalysis.CSharp`（生成器，仅编译期依赖）。`Grpc.Tools` 的 `<Protobuf>` 在 build 时自动跑 protoc。

自测 10 项：

| # | 验证点 |
|---|---|
| 0 | `MsgMeta.ResponseOf` / `KindOf` 由契约推导正确 |
| 1 | 粘包、自动 RpcResponse、心跳 pong |
| 2 | 半包 |
| 3 | `kind=notify` 推送触发 `kind=push` |
| 4 | **3 连接并发 10 次 +1 → coins 必为 10**（Actor 邮箱串行） |
| 5 | 断线重连后状态还在 |
| 6 | **强制回收 Actor → 从仓储重建 → coins 仍为 10**（落库生效） |
| 7 | 热更模块用 Json 序列化，与 proto 消息共存于同一路由表 |
| 8 | RPC 超时 |
| 9 | 仓储快照校验 |

## 分层与边界（未变）

```
业务层  Handler / HotReloadModule / Actor 子类
协议层  Router + Middleware + RpcManager
信封层  [Len:4][Flags:1][MsgId:4][RequestId:4][Payload:N]
传输层  ITransport (TCP / WS / KCP / UDP)
状态层  ActorSystem → ActorBase<TState>，脏标记 + 邮箱内串行 flush
持久化  IStateRepository<TState>（InMemory / MongoDB / MySQL）
序列化  IMessageSerializer（protobuf 只负责 Body）
```

Core 不引用 `Google.Protobuf`，不引用 `MongoDB.Driver` / `MySqlConnector`，也**不引用生成器**：analyzer 只按符号名识别 `[MessageHandler]` / `IHotReloadModule`，产出纯文本代码。这是 Roslyn 组件的标准约束——生成器不能带运行时依赖进宿主进程。

**两条别踩的坑**（沿用 v2）：
- proto 生成类不当 MongoDB 文档 / Actor 状态，网络 DTO 与领域状态 `PlayerState` 分开
- 信封层对序列化零感知：热更模块用 `System.Text.Json` 也能挂在同一张路由表上

## 接 HybridCLR 的约束（v3 更新）

1. **Core / 协议接口 / 生成器产物只在 AOT 主工程打一份**，热更 DLL 只引用不重复打包，否则 `IMessageHandler`、`Session` 是两个 Type。
2. **解析器注册、handler 注册、模块实例化全部是 AOT 侧显式代码**，`MessageParser<T>` 泛型实例化、handler 类型都在编译期可见，不会被裁剪。
3. **不能真卸载程序集**：热更语义仍是「反注册旧 handler / 序列化器 + 注册新版本」；新旧共存期 proto 契约必须双向兼容（字段编号只增不改，废弃字段 `reserved`）。
4. **没有反射装载入口**：`RegisterFromAssembly` / `LoadFrom` 已删除，只剩生成表一条路。第三方 DLL 若要参与路由，得在编译期让生成器看到它的 handler。
5. **Actor 状态与 `TState` 类型不要放进热更 DLL**，否则反序列化会拿到旧类型。

## 从 Fantasy 借了什么、没借什么

**借**：编译期源生成替代反射、`ResponseType` 式的编译期请求响应配对、`.proto` 注释驱动路由语义、消息对象池的思路、按用途区分序列化器（ProtoBuf 网络 / Bson 存储）。

**没借**：ECS + `FTask` + `AwakeSystem` 生命周期（会换掉对象模型）、`Roaming` / `Addressable` / `Control Center` / `SphereEvent`（分布式拓扑与 rendezvous hash，对卡牌/小游戏是净负担，且跨进程调用会让堆栈和日志失去定位能力）、`Fantasy.config` 四级拓扑（单进程用 `ServerOptions` 就够）。

Fantasy 的 `OpCode.Cache` 用来防编号漂移；这里直接把编号写死在 `msg_id.json`，由 `check_contract.py` + 生成器双重校验，等价且更直观。

## 上生产前要补的清单

- TLS：TCP 本端可开（`--tls`）；WS 由代理终止、KCP 靠隧道。非环回明文监听现在会拒绝启动，
  要 `--behind-encryption` 显式声明（`src/Apex.Core/Transport/PlaintextBinding.cs`）。
  缺的是部署侧的证书获取/轮换与代理配置模板——那些不在这个仓里
- 账号体系对接（当前 `SignedToken` 只验证签名与有效期，由外部认证服务签发令牌）
- 令牌吊销：**已实现**按账号 + 按 `(uid, 设备)` 的签发时刻截止线（`src/Apex.Core/Security/TokenRevocations.cs`），
  以及 `kid` 密钥环轮换（`TokenKeyRing`，六段票 `uid.expires.sid.iat.kid.mac`）。缺的是：
  吊销表仍是**进程内内存表**（重启即遗忘），且没有「带权限闸的管理消息」触发它——
  目前只有框架 API（`ServerHost.KickDeviceAsync` + `RevokeDevice`）和审计记录
- ~~`ArrayPool<byte>` 消 `Payload.ToArray()` 分配~~ **已做**（入站 `ReadOnlyMemory<byte>` + 池化，
  出站 `FrameCodec.Rent/WriteTo`；见 `.mozi/plans/02-state-time-push.md` 的实施记录）
- ~~`Compressed` 位落地、大包分片、`msg_id.json` 的按用途配额校验~~ **已做**：
  `Compressed` 从未实现遂删除（位留给幂等键），配额已进契约（`MsgMeta.Quotas` + `Session.TryConsumeQuota`）；
  大包分片仍未做（当前 `MaxFrameSize` 一帧到底）
- Mongo：乐观锁已实现（`ReplaceOne` 带 `Version` 过滤），分片状态已按 `Kind` 分集合 + 按变更频率分区
  （写放大 270 KB → 0.74 KB / actor / 5s）；写关注已是 `WMajority` + journal（`MongoStateRepository.cs`），
  仍需补的是跨 actor 合批 `bulkWrite`、归档
- Actor 迁移仍未做（`ActorSystem` 是进程内容器）；**跨服调用与跨服战仲裁已有**
  （`src/Apex.CrossServer`：HMAC 握手 + 幂等键 + 结果回源），但没有自动迁移与所有权转移
- 服务间内部 RPC：超时/失败语义已有（失败返回 `Error` 不抛、断链立即失败在飞请求），
  熔断与重试退避仍未做；OpenTelemetry 打点已有出口（`Meter` / `ActivitySource` / `/metrics`），接 exporter 需宿主自行装配
- 备份：装置已有（见[备份与恢复](#备份与恢复)），缺的是**排期与保留策略**——多久跑一次、留几份、
  恢复点目标（RPO）与恢复时间目标（RTO）写在哪。这几个数字由业务定，不该由这个仓猜
- MySQL 侧迁移与**回滚**都已落地（`SchemaMigrations` + `--schema-rollback-to`，
  见[表结构迁移与回滚](#表结构迁移与回滚)）：版本往前走是默认，往回退要显式点名目标版本；
  两条都没覆盖的是「回滚之后把数据也退回」——那需要恢复快照，不是表结构的事
- 契约版本协商、未知字段忽略策略、新旧客户端并存
- 去重：单实例内是内存表（键 `(Uid, ConnectionId, MsgId, RequestId)`，带幂等键时是 `(Uid, MsgId, IdemToken)`）；
  多实例部署时重发落到另一台机器仍会执行两次（详见[多实例部署（当前不支持）](#多实例部署当前不支持)）
- 观测面已有：`Meter "Apex"` 十余个仪器、`ActivitySource "Apex"`、`/metrics`、`ILogSink`，
  以及 `Error`（程序缺陷）/ `Notice`（预期拒绝）双通道；缺的是把指标接进监控与告警规则

## 表结构迁移与回滚

库比代码新时**拒绝启动**，比代码旧时按步补齐（`APEX_SCHEMA=check` 只校验不改）。
每一步都能重跑，版本逐条记账，两个节点同时启动只有一个能拿到迁移锁。

回滚是**一次性动作**，不进启动路径：

```bash
# 退到 v1。必须复述库名：这条命令会删列/删表，只写版本号挡不住手滑到生产库。
dotnet run -- --mysql "Server=db;Database=apex;User ID=apex;Password=..." \
  --schema-rollback-to 1 --schema-rollback-confirm apex
```

它做三件事：倒序执行每一步的 `Rollback`、每退一步把账本版本改小、最后打印停在哪一版。
动手之前会**先扫一遍**，只要有一步没声明回滚动作就整条拒绝并点名（连锁都不取、一行都不改）——
「退到一半发现退不动」比「一开始就说退不动」贵得多。

三条边界，写在代码与这里各一遍：

- **回滚不是恢复备份。** 被删掉的列/表里原来的数据没有回来（删列就是删数据）。
  要数据得恢复快照，那是[备份与恢复](#备份与恢复)的事。
- **退到 0 被拒绝**（`--schema-rollback-to 0`）。把所有表删掉是 `--reset-store` 的事，
  两件事混成一个开关，迟早有人在生产上按错。
- **库比代码新时回滚同样被拒**。代码不认识比自己新的版本，没法保证退干净。

它**还会核对账本真的落到了目标版本**（`SchemaLedgerException`）：版本号写入被静默吞掉时，
「回滚成功」是句假话，而下一次迁移会从错的起点开始。迁移锁只挡得住「同时进来的人」，
挡不住「写账本没生效」。

多库部署（MySQL + Mongo 都配了）先对**两边**各做一遍只读预检，全部通过才动手：否则会出现
「MySQL 已经退到 v1，Mongo 那边因为缺回滚动作拒绝了」的现场，而两个库之间没有事务能救它。

等不到迁移锁时抛 `SchemaLockTimeoutException`（`TimeoutException` 的子类），宿主打一行
`[schema] …` 并 `exit 2`：它既不是「库连不上」也不是「迁移失败」，处置完全不同。

**已知窗口（没做）**：DDL 自动提交，而账本的回退是下一条语句——两条之间崩溃会留下
「结构已退、账本没退」。此时启动看到的是「已是最新」，不会做结构自检，于是零星写入会撞
`Unknown column` 而不是明确报「表结构退化」。要堵住它得给每一步加 `Verify`（拿真实表结构反查），
那是另一次改动；在那之前，崩溃后请用备份快照恢复，别假设自动恢复。

版本账本默认单独一张 `{prefix}_schema` 表（业务表会被删、会被重建，账本不该跟着消失）。
只批了既有表 DDL 权限的部署可以用 `--mysql-state-version`，把账本记在状态表的
`id = "__schema"` 那一行上；代价是状态表被 DROP 重建时状态与版本一起丢。

## 备份与恢复

备份只有在「装得回去」时才存在，所以恢复不是一段 shell 历史，而是一条命令：

```bash
# 导出整库（Canonical Extended JSON，一行一条；末尾写 summary 行表示写完了）
dotnet run -- --mongo "mongodb://127.0.0.1:27017" --db apex --dump /backup/apex-$(date +%F).jsonl

# 装回一个空库。--restore-any-db 是必需的：文件头记着源库名，装去别的库名默认会被拒。
dotnet run -- --mongo "mongodb://127.0.0.1:27017" --db apex_restore --restore-any-db \
  --restore /backup/apex-2026-11-26.jsonl

# 覆盖已有数据要再显式加 --restore-replace：覆盖前它会把目标库先导出到
# <文件>.pre-restore.jsonl，那是拿错文件时唯一的回退点（两个默认值都是故意的）

# 不装、只读体检：结构与内容摘要都对得上才谈得上「这份备份能用」
dotnet run -- --inspect /backup/apex-2026-11-26.jsonl
```

`src/Apex.Persistence.Mongo/MongoBackup.cs` 做的是「整库 + 索引」的搬运：

- **没有 summary 行就拒绝恢复**。写完 summary 才算一份完整的备份，中途崩溃留下的是没有 summary 的文件——
  把半个备份装回生产库，比没有备份更糟。
- **summary 记着整份正文的 SHA-256**（`apex-mongo-dump/2`）。条数核对抓不到「一个集合整块消失」
  （文件里的数与 summary 里的数同源变化），摘要抓得到——它是从文件之外记下的第二个数字。
- **默认不覆盖非空库**，也不接受「文件来自另一个库名」。这两个默认值是针对最贵的两种误操作：
  误恢复把在线数据退回一周前、以及把 A 库的备份装进 B 库。
- **逐集合核对条数、重建索引**。少了索引的恢复不会立刻报错，只会在两周后表现为「归档查询突然变慢」。
- **版本号跟着走**（`Version` 在文档里），所以恢复后的第一次写入仍受乐观锁保护，不会静默覆盖。
  数值宽度也一起跟着走：导出用 Canonical Extended JSON 而不是驱动默认的宽松模式，
  否则 `long` 会被写成裸数字、读回来变成 `int`，而 MongoDB 的跨类型数值比较让这件事查不出来
  （`MongoBackupProbe` 里有一条专门断言 `version` 的 BSON 类型仍是 `Int64` 的用例）。
- **`--inspect` 是只读的**：它把同一个结构校验与摘要校验走一遍，但一行都不写目标库、也不建库。
  恢复是破坏性命令，如果「先验证一次」只能靠恢复本身，那验证就是一次破坏性操作的彩排。
- **恢复不是原子操作**：先逐集合 `drop`，再逐集合写回。中途失败（磁盘满、网络断、唯一索引冲突）
  留下的是「部分集合已删、部分写了一半」的库。重跑前请先清空目标库或换一个库名——
  这是单机 MongoDB 无事务下的固有取舍，不是可以靠重试绕过的。

演练不是可选项：`./scripts/verify_mongo.sh` 每次都会跑一遍
「导出 → 装到新库 → 逐文档逐字段（含数值宽度）比对 → 在恢复出来的数据上继续做一次乐观锁写入 → 反向验证截断/错库/未知格式都被拒」，
并把备份与恢复的条数、耗时打在输出里（RTO 应该是观测值，不是猜的数字）。

恢复之后必须让它真跑起来：起服务看 `[timers]` / `[outbox]` 两行恢复计数。
它们为 0 而库里不空，说明装错了库或集合名不对。

两个恢复上限（`--timer-recovery-limit` / `--outbox-recovery-limit`）**超限即拒绝启动，不截断**：
静默丢掉超出部分等于永久丢定时器和副作用，而返回值上看不出来。启动日志会先打出两个上限，
所以撞上限时的异常信息里那个数字不会陌生。

### 多节点：每台只备份自己那份，账要和得起来

多节点部署共用一个库，整库导一份在容量上没有分摊，而恢复时又必须整体恢复——
只恢复了某一台的份额时，缺的那部分不会有任何信号。所以按**归属**切分：

```bash
APEX_MONGO='mongodb://127.0.0.1:27017' ./scripts/backup-cluster.sh /backup/2026-11-28
# [cluster-backup] node-1 → /backup/2026-11-28/node-node-1.jsonl（18 条 / 8432 字节）
# [cluster-backup] 核对通过：1 份备份之和等于全库（8 个集合）
```

- **切分规则与运行时归属同源**（`samples/Demo.Server/ClusterBackupPlan.cs`）：`player:{uid}`
  按 uid 环（与请求路由同一个 `PlayerRouter`），其它 kind 按 `proto/topology.json` 的 `NodeOfKind`，
  **未登记的 kind 归第一台**（lease/login/audit 这类基础设施表不是「谁的份额」，但总得有人导；
  `room` 是登记在拓扑里的，按登记走）。
  不另立一套「备份归属」——否则路由改了、备份没改，缺数据只会发生在恢复那天。
- **编排先导文件，再对数**（`MongoClusterBackup.RunAsync`）：逐集合核对「各份之和 = 库里条数」，
  少了会指出差多少。**对得上的含义要读准**：它证明的是「每个集合的条数都对上了」，不是
  「每个 id 恰好一份」——「两个节点都认领了 A」同时「谁都没认领 B」这种互补误差在条数上完全自洽。
  运行中的写也会让账在两次读之间变化，所以这本账适合在维护窗口跑，在线时出现 `3` 先看是不是流量。
  每 id 恰好一份这条更强的判据由自测 `[116]` 直接钉在切分函数上（1000 个 uid × 3 节点）。
- **每份文件本身是完整备份**：带自己的 header/summary/SHA-256，可以单独 `--inspect` 验收。
  但**不能单独恢复**——它是全库的一部分，恢复进一个空库只得到「这个节点名下的那些玩家」。
- 退出码 `3` = 账对不上（与租约丢失同为 `3`，**与 `drain` 超时的 `2` 不同**），`2` = 参数、连接串或拓扑
  没法切分。空目录、已存在的目录都会被复用（文件名固定，重复跑是覆盖）——**复用一个旧目录要当心**：
  历史分片不会被清理，而核对只比「各份之和 vs 库里条数」，看不见目录里多出来的旧文件。

**没做的**：编排不发起跨机调度（它只按当前拓扑算份数，在一台机器上把所有份导出）；
没有「备份期间不许写」的一致性快照——导出是逐集合读游标，跨集合的时序不一致仍然存在，
要真一致得先排空流量或对副本集用 `--oplog`。

### 日志的速率上界

`DiagnosticsBridge.Attach(server, sink, noticesPerSecond: N)` 给 `Notice` 通道一个上界
（示例宿主取 `100`）。`Notice` 走的是热路径——归属拒绝、限速拒绝、断连都按请求量产生，
一个被刷的连接就能每秒写几千行，而 sink 里那把锁会把整台机器的日志一起拖慢
（症状是「服务变慢了但 CPU 不高」）。超出的部分不静默丢弃：下一秒补一行「已省略 N 行」。
`Error` 通道**不设上界**：程序缺陷本来就该叫醒人。

### 跨服通道的健康：框架自己盯着

`CrossServerNode` 一直暴露 `ConnectionClosed` / `FrameRejects` / `LiveConnections`，
但过去宿主一条都没订阅——「对端说连不上，本端一点动静都没有」是跨服排障里最常见的僵局。
现在把**节点**（实现 `IMeshObservability` 的那个对象）装到宿主上，框架自己做这件事：

```csharp
server.Forwarder = new CrossServerForwarder(meshClient, self);   // 出站转发
server.MeshObservability = meshNode;                             // 入站观测（断连/验签拒绝/连接数）
```

两者**必须分开装**：`CrossServerForwarder` 只包着出站客户端，而断连、验签拒绝、已认证连接数在
节点对象上。早先把「装转发表」当成「装观测源」，结果是自测里那个「既转发又观测」的假对象永远通过、
生产里一个数都看不到。

| 数 | 在哪看 | 什么时候该紧张 |
| --- | --- | --- |
| `meshLinks` | `/healthz` 的 `meshHealth.links`、`[stats]` 行、`apex_mesh_links` | 期望的连接数掉了 |
| `meshCloses` | 同上 | 与 `meshLinks` 对照才知道是不是一直在闪断 |
| `meshFrameRejects` | `meshHealth.frameRejects`、`[stats]` 行、`apex_mesh_frame_rejects_total` | **非 0 就是安全信号**：有人能往这条链路写字节，或两端密钥已经不一致 |
| `meshConnectionRejects` | `meshHealth.connectionRejects`、`apex_mesh_connection_rejects_total` | 非 0 说明连接数撞上 `MaxConnections`、本端在**静默拒连**：扩容，或查对端为什么一直重连 |
| `meshCloseFaults` | `meshHealth.closeHandlerFaults`、`apex_mesh_close_handler_faults_total` | 非 0 说明日志链路自己有 bug |

口径要说全，否则会误判成「观测坏了」：

- 这四个数**只统计入站那一半**（对端发进来的连接与帧）。出站调用失败在
  `apex_request_forward_failed_total` / `ForwardFailed` 上；没有任何对端连过来时，它们**确实是 0**。
- `meshFrameRejects`（对端发的东西不对）与 `meshConnectionRejects`（本端坐满了）刻意分开：
  前者怀疑攻击或密钥不一致，后者该扩容。
- `/healthz` 的 `meshHealth` 段、`[stats]` 行的 mesh 字段、以及 `apex_mesh_*` 里除 `apex_mesh_installed`
  以外的家族，**只在装了观测源时出现**——印一排 0 只会让人去查「这些数是不是坏了」。
  `apex_mesh_installed` 恒在（0/1），它就是「装没装」这件事本身。
- `/healthz` 的四个数与其它计数来自两个不同时刻（先读 `ServerMetrics`，再问观测源）：
  不要拿它们的比例做判断。
- 宿主 `MeshClosesObserved` 与节点的 `MeshStats.Closes` **不是同一个口径**：观测源装配之前/卸下之后
  发生的关闭，宿主数不到、节点数得到。装配好之后两者应当同步增长，不同步才是信号。

链路关闭还会以 `[mesh] 与节点「{对端}」的链路关闭：{原因}` 进日志，并触发 `ServerHost.MeshLinkClosed`
让宿主挂业务反应。单服部署（没装观测源）时这几处一个字节都不变。

`meshHealth` 段出现与否由「装没装观测源」决定，不看四个数是不是非零：装了而四个数全零（刚启动、
对端还没连上来）与没装是两种相反的处境。同样地 `/metrics` 里有 `apex_mesh_installed 0|1` 这一位。

两个计数不是同一个口径：`ServerHost.MeshClosesObserved` 只数「装上之后框架看到的关闭」，对端的
`meshCloses` 连装上之前那段也数得到。所以两者之差是装配盲区，不是错误；装上之后不同步增长才是信号。

## 多实例部署（当前不支持）

单个进程是**硬前提**，不是「暂时够用」。跨过它的东西不是一件事，是三件，而且只有第一件有明显的报错：

**已经做到的**（本轮）：按 `player` uid 的一致性哈希归属闸会在配了多节点拓扑时真正生效
（此前 `ServerOptions.NodeId` / `ClusterNodes` 从未被宿主赋值，那道闸等于不存在），
启动时打一行 `[placement]` 说明本机负责哪些 kind；定时器与 outbox 的恢复只装归本节点的部分
（`src/Apex.Core/Distribution/ActorPlacement.cs`）；节点级**归属租约**（见下一节）能在同一个节点名
被两个进程顶住时当场停一个。**没做到的**是下面三条，以及「归属判出来之后怎么办」——
被判为别人的请求现在只回 `421` 加一句节点名（宿主配了推送钩子时会再推一帧
`G2C_RedirectPush` 告诉客户端去哪儿，示例宿主无论有没有 `--node-address` 都配了，见下），
没有接管，环也不会随节点增减变化
（`PlayerRouter.SetNodes` 至今没有调用者）。

### 「这个玩家不归我」时告诉客户端去哪儿

`421 WrongNode` 带上节点名之后，客户端还是只能回登录页重新走一遍 DNS —— 它不知道 node-a 在哪。
现在框架在两个宿主钩子上把这件事做成结构化的（`ServerOptions.ResolveRedirect` / `RedirectNotice`）：
拒绝之前**先推一帧** `G2C_RedirectPush`（`node` / `host` / `port`），再回 `421`，客户端据此直连目标节点。
示例宿主用可重复的 `--node-address 节点名=主机:端口` 配地址表：

```bash
./Server.Host --serve --tcp --node node-2 \
  --node-address node-1=game-1.example.com:7101 --node-address node-2=game-2.example.com:7102 \\
  --mongo "$APEX_MONGO"
```

四个口径：

- **地址是部署事实，不进拓扑表**。节点名是算出来的（拓扑 + uid 环），地址是哪台机器哪个端口；
  换台机器不该重新生成拓扑代码。没配地址时仍会推这一帧，只是 `host` 为空。
- **不塞进 `ErrorPayload` 的文本里**。错误载荷的布局是 `[Code][UTF8 文本]`，4 字节之后整段被当成文本读，
  往中间插结构化字段等于让旧客户端把二进制当人话显示。新号推送则天然向后兼容：旧客户端不认识就该丢掉，
  `421` 照样到达。两件事要分清：**不配推送钩子 = 不发这一帧**；而**文本逐字节一致**的条件是
「两个钩子都不配」或「解析不出地址」——只配 `ResolveRedirect` 时文本会带地址（自测 `[114]` 两组都钉住）。
「旧客户端把未知号丢掉」是仓库外假设：本仓库没有客户端分发代码。
- **只有 RPC 才推**。单向帧本来就没有应答通道，客户端不会因此换节点；而一条停在错误节点上的连接
  每发一条单向帧就多收一帧推送，出站缓冲会被自己的错误放大。要拿到目标，客户端得发一条 RPC。
- **转发失败的 503 也推**：那条 503 的文本里带 owner 节点名，和 421 一样是在告诉客户端「这台不管
  你的号」，同样需要给出地址。**租约丢失的那条 503 有意不推**（`本节点已失去归属租约…`）：owner
  自己可能也刚失去租约，指过去只会让客户端在坏节点之间来回跳。
- **推送失败不拦 421，解析失败也不拦**。`RedirectNotice` 抛异常只留一行 `Notice`；`ResolveRedirect`
  抛异常退回「只知道节点名」。两者都不能把 `421` 换成 500——那是客户端唯一能据此重连的信号。
- **这里填的必须是客户端可达地址**，不是节点间内网地址。多节点常见拓扑是「对外 VIP + 对内 mesh」，
  照抄内网地址会让客户端连到一个它到不了的地方，而错误现场是一批连不上的重连。
  （上面示例用域名就是为此；换成 `10.0.0.1` 之类的内网地址时，先确认客户端真的到得了。）
- **推送有 2 秒上界**。出站队列被慢客户端撑满时，没有上界的写入会把这条拒绝一起拖住，
  而拒绝才是客户端唯一的救援信号。两种失败处理不同，不要合并成一句：
  **抛出异常**（宿主钩子出错）= 只留一行 `Notice`，`421` 照发；**写到 2 秒还没写完** = 直接断开
  这条连接，`421` 也**不发**——半帧留在流里，随后的 `421` 会被客户端当成前一帧的残余载荷，
  「服务端发了、客户端读不出来」比干脆断线更难查。
- **客户端侧不在本仓库**：这里只负责把目标推出去（消费方是游戏客户端）。可照着抄的例子是
  `./scripts/demo-redirect.sh`（`samples/Server.Host/RedirectDemo.cs`，裸 `TcpClient` + `FrameCodec`，
  不依赖测试基建），它把下面四条契约逐条打出来。
- **不带租约任期**。`Term` 是服务端 fencing 用的，客户端拿它没用；而且本节点并不知道别台的任期
  （任期是本机租约记录里的字段）。塞进去只会给后来的人一个错误暗示。
- **先推再回**。反了的话客户端收到 `421` 就断开，那一帧发不出去。推送失败只记一句 `Notice`，
  不拦 `421`——为了一条通知把拒绝本身吞掉是更坏的结果。


#### 客户端接线的四条契约

跑 `./scripts/demo-redirect.sh` 会把这一节的场景真跑一遍（两台 `ServerHost`、两个真端口）。

1. **推送先于 `421`，但客户端不能假设它一定到**：旧服务端不发；宿主没配地址表时 `host`/`port` 为空；
   推送在 2 秒内写不完时服务端会直接断开连接（那时连 `421` 都没有，客户端只看到断线）。
   所以「收到 `421` 就走重连」是唯一必须实现的分支，推送只是省一次查询。
2. **`421` 的文本里一定带节点名**，推送里的地址是「有则更好」。地址为空时用自己那份节点表去连，
   别把空 `host` 当成「连本机」——那会把客户端送到一台不归它的机器上，再收一次 `421`。
3. **重连之后要重新登录**，不要原样重发旧连接上的请求体：新连接上是新的会话，
   该不该重放旧操作由服务端的幂等键（`idemToken` / `IdemKey`）判断，客户端只负责**带上同一个键**。
4. **`503` 不带地址也不该带**：它的含义是「这台不能用了（失去归属租约），换一台」，
   不是「去某个节点」。客户端收到 `503` 就重新选节点，不要把 `503` 当成 `421` 处理。

### 跨节点登录占位：同一账号只能在一个节点上登录

多节点拓扑（`proto/topology.json` 里不止一个节点，注意 `--node` 只改网格名、不改拓扑里「本机是谁」）
且配了 `--mongo` 时，登录会往共享库写一条占位（`login:{uid}`，实现见
`src/Apex.Core/Sessions/LoginClaimRegistry.cs`）。语义是**后登赢**，与进程内的 `KickDuplicateLogins`
一致：新登录无条件拿走占位并把代号 `Term` 加一，先登的那一台在每 `LoginClaimInterval`（默认 5s）
校验一次，发现自己手里的号已经过期就把本地会话踢掉（`[login-claim]` 一行日志 + 顶号通知）。

三个必须说清的口径：

- **占位没有到期时间**：谁算数只由代号 `Term` 决定。断开连接不改写占位（写一次「我退了」既多一次
  存储往返，又会给两台机器互相顶号留缝），崩溃的节点也不需要清理——它的号永远比后来的小。
- **发现窗口是 5 秒，不是零**。这段时间里两条连接都可能在，客户端可能已经收到「你被顶号」之前的推送。
  要更短就调 `LoginClaimInterval`，代价是每台节点每周期一次批量读。
- **存储抖动不踢人**：占位写入失败只计数（`claimFailures`），校验失败只算本轮失败（`verifyFailures`）。
  抖动期间踢掉一个正常玩家，比多存在几秒的两条连接更糟——这与租约的失败姿态正好相反，
  因为租约失去就等于双写，而顶号慢一拍只是慢一拍。
- **被顶掉的一方不改写占位**：否则两台机器会互相把对方的登录顶下去，来回打架。

没配 `--mongo` 时这套逻辑完全不参与，行为退回进程内顶号（即多节点不安全，与上面「没做到的」一致）。

### 运行期换环：扩容不用重启

环（`PlayerRouter`）原来只在构造期按 `proto/topology.json` 的常量表算一次，改一次节点集合就得重启
**所有**节点。重启本身不贵，贵的是重启窗口里两台机器都认为自己负责同一批玩家。

现在网格的节点表一变就换环（`ServerHost.UpdateCluster`，由 `--node` 开启的网格自动接线）：

- 换环**不迁移数据**：状态一直在共享库里，换环只是让新主人开始接、旧主人开始回 `421`
  （文案里带新主人的名字与地址）。所以它是安全操作，随时可做。
- 同一份集合重复下发是幂等的（master 每次重连都会推一遍表）：返回 `false`、不打日志、不发事件。
  否则日志里全是「环变了」，真正的扩容被埋掉。
- 空集合会被拒绝：空集合在本类里的语义是**没配置集群**，归属恒真。用它表达「我们什么都不是」
  会让一台被踢出集群的节点把全部玩家认成自己的——正是这道闸要防的事。
- 节点表里**没有本机**时不自动摘自己，只打一行警告：下发表漏写本机是常见手滑，
  而代价是这台机器把所有请求都回 421，两边完全不对称。退役请改 `--peers`/拓扑后重启。
- 换环后归属**立刻**按新环判，不用等连接重连；已经在邮箱里的那几条消息按旧归属跑完，这是可接受的。

**没做的（重要，别把这条当成「扩容无痛」）**：

- **没有交接协议。** 换环只改变「谁来处理入站请求」，不改变「谁在跑本地定时器/outbox」——
  那两处归属只在启动时按租约算一次，旧主人会继续为自己已经不拥有的玩家跑定时器，直到它重启。
  这是**推断**（读码所得），没有双进程实测。
- **围栏不认识环的代数。** 状态写入的围栏比的是租约任期，不是「这一代环里谁拥有这个玩家」。
  被围栏拒绝时节点会先把任期抬到「库里的任期 + 1」再继续（只要能抬高就继续服务），
  而换环不做交接时新旧主人**各自**持有自己的节点租约，于是双方都能抬、双方都能写——
  交替成功、每次多一次失败写和一行 `[fence]`。围栏保证的是「每次写都带着更高的任期」，
  **不保证**「写的是环的主人」。这是**推断**（读码所得，无双进程实测）。
  换环不会自动解决写冲突，它只是让入站请求改道。
- **节点表的完整性没人验。** 扩容瞬间 A 的表 `[A,B,C]` 与 B 的表 `[A,B]` 会让两台机器对全部
  玩家算出生效不同的 owner，直到 master 把表推齐。表里没有本机时会打警告并保留原环（不自我摘除）。
- 环变了不会主动把「你该去哪」推给已经连着的客户端（客户端下次请求就会收到 `421` + 地址）；
  虚拟节点数固定 160，没有「按机器能力加权」。

### 归属租约：`ClusterLeaseKeeper`

多节点时必须显式开启（`--mongo` 提供共享存储，默认 TTL 15s，可用 `--lease-ttl` 调）：

```bash
dotnet run --project samples/Server.Host -- --serve --mongo "mongodb://127.0.0.1:27017" \
  --addr 0.0.0.0 --port 7000 --lease-ttl 15
```

它管的问题与路由闸门不同。路由回答「按节点名，这个 uid 该不该归我」，前提是「节点集合与我本人都还活着」；
租约回答「我现在还算这个节点吗」。少了后者，一次网络分区就能让两台机器都算出「归我」并同时写。
三条行为值得记住：

- **同一节点名第二个进程会被当场拒绝**（消息里带当前持有者的 `机器:pid#尾巴`、剩余秒数，以及
  「它在本机上 / 它在别的机器上」这个区分——重启时最常见的误判就是把上一代自己当成别人）。
  区分靠记录里的 `Machine` 字段，不靠切 holder 字符串：同机重启后 PID 变了，拿 `机器:pid` 比永远匹配不上。
  判成「本机上一代」时先等它过期再接手（一个 TTL 的轮数再加两次余量），等不到才放弃。
  持有者标识形如 `host-a:1234#9f3c1e02`：同一机器同一 pid 被复用时身份也不会撞，
  否则两个进程会互相把对方认成「我自己」。
- **续租被抢就立刻关闸**（失败关闭，不是继续重试）。闸门关上后本节点连自己名下的玩家都不服务，
  RPC 回 `503`，`/healthz` 变红（负载均衡据此摘流量），回给客户端的话是固定的「请重连到其它节点」，
  内部原因只进日志——把存储异常原文回给客户端等于把库地址和错误形态泄露给玩家。
  心跳也在闸门之后回：pong 是客户端判断「这台还能用」的依据，先回 pong 再拒请求，
  客户端就会一直挂在一台已经不该服务任何人的机器上重试。
  只有 `/healthz` 会变 503，`/metrics` 与 `/debug/*` 保持 200——失去租约与排空时正是最需要抓它们的时刻，
  一起关掉等于让监控和排障同时失明。
  健康检查的状态码**和 body** 同时变（`"ok":false`、`"ready":false`）：只改状态码、
  body 还写着 `ok:true` 的话，只看 body 的探针与告警会当它一切正常。
  不做「只读/只排队」的降级，因为降级后的行为没有任何一方验证过。
- **存储抖动与「被抢」不是一回事**：续租中途 `OperationCanceledException`（Mongo 单次调用超时）
  只记失败次数、不关闸，判断标准是**到期时间**——到期前还有救，到期后一律关闸；每次续租的写库
  还以一个「到期时刻」为上限（`CancelAfter`），否则一次慢调用会在租约已经过期之后才返回。
  把两者混成一件事的后果是续租循环静默退出而 `IsHeld` 永远为 true，也就是静默双写。
  续租撞上版本冲突时先**读回**一次：holder 还是自己的（写生效了、响应丢了）就继续续租，
  读回本身失败也只当「本轮失败」——读回抛出去就没有兄弟 catch 接了，一次网络抖动会把健康节点
  打成「失去归属」并让宿主 exit 3。只有读回确认 holder 换了人，才判被接手。
  `IsHeld` 除了「拿到且没被夺走」还看**时钟**：到期那一刻起它就是 false，不等下一个续租 tick
  （tick 会因为线程池饥饿或长 GC 迟到，而库里那份租约到点就失效、别人接手即生效）。
  可能的状态不止两态：持有 / 到期 / 假冲突读回后继续持有 / 记录被清理 / 被真接手，后三种的日志文案不同，
  因为排查方向不同（前两种查存储抖动与时钟，后一种查「谁起的第二个进程」）。
  另一个方向同样危险：本机的钟**快**一个 TTL，会让活人的租约看起来已经过期，于是「接手」变成抢活人的租约。
  所以接手前先等一个续租间隔再读一次：活着的持有者一定会在这段时间里把记录改掉，版本变了就不接手。
  因此**多节点时** `--lease-ttl` 必须长于存储单次调用超时（Mongo 默认 5s），否则启动就拒绝——这是硬约束，不是建议。
  单节点部署没有租约（拓扑里只有一个节点），此时给了 `--lease-ttl` 会打一行说明它被忽略；
  启动日志里一定有一行 `[placement]`，说明这个进程负责什么，别让人靠猜判断租约是否生效。
  **同一个节点名的 `--lease-ttl` 在所有机器上要一致**：接手前的探测只等「本机的」一个续租间隔
  （TTL/3），对方若配了长得多 TTL，它的续租周期就比你的探测窗口长，你可能在一个尾巴上看不到记录变化。
- **正常停机把到期时间推到过去**，接手进程不必等 TTL 走完；任期号 `Term` 每次易手 +1，
  并且已经接进写入路径（见下一节「写入围栏」）。
  释放写库失败会记一笔并打日志（`releaseFailures`，也能在 `/debug/config` 的 `lease` 行里看到），
  那种情况下别人只能等 TTL 到期。

### 写入围栏：租约的任期进库

租约本身只关得住**入口**：闸门关上之前已经排进邮箱的那几条消息照样会跑完并落库，
把新持有者刚写的数据覆盖回去。围栏把最后一道判定搬到数据库那一侧：

- 每次落库都带上本节点的任期（`ClusterLeaseKeeper.Term`），仓储只在「本任期 ≥ 库里记的任期」时才写，
  并把库里的任期更新成本任期。判据是**不小于**而不是大于：一个任期里会落库很多次，
  用「大于」会让同一个节点的第二次写入被自己挡住。
- 被拒时抛 `StateFencedException`（不是 `StateConflictException`）。两者对调用方的指示完全不同：
  版本冲突可以重载重试，围栏拒绝重试一辈子也写不进去——混成一个类型，调用方一定会按版本冲突处理，
  于是旧节点把新节点的写入覆盖回去。
- 宿主的反应分两步，**先自愈再停机**：
  1. 如果本节点**还持有租约**，就把租约任期抬到「库里的任期 + 1」（`ClusterLeaseKeeper.RaiseTermAsync`），
     记一行 `[fence]`，然后继续服务。**被拒的那一笔写入的命运分两条路，别混着看**：
     `Ask` 路径当场把异常交给调用方（客户端看到一次失败，这一笔就此作废）；
     后台落库/`Flush` 路径会保留脏状态，等到这一笔在**新的任期**下重试（那时它合法了），
     直到排空时才把仍然失败的原因抛出来。
     这种情形在真实世界里只有一个来源：租约记录被清掉或恢复到旧快照，于是任期从 1 重新开始，
     而状态上已经是 12。直接停机的后果是崩溃循环：退出 → 被拉起 → 任期又从 1 开始，
     每一笔写入都被拒绝，谁都修不好。
  2. 抬不动（席位已经不在手上）就**停机**（退出码同样是 `3`）：租约已经被接手，这个进程接下来
     写什么都写不进去，而它内存里的状态还在往前走，唯一的结果是对玩家显示成功、对库没生效。
  `ServerHost.FencedWrites` 无论走哪条路都 +1，`/healthz` 的 `config` 里有 `fenced=` 一行；
  `/metrics` 目前**没有**围栏计数（要接的话是在 `Apex.Diagnostics` 里加一项，不是改这里）。
- 单节点没有围栏（`Term` 为 null）：既不做检查，也**不会动库里的任期**（Mongo 侧是 `$set` 而不是整份
  `replace`——整份替换会把 `fence` 覆盖成 0，于是「先用单节点跑一次」就等于把围栏清零）。
- 读不清也算围栏：写入被拒之后要回读库里的版本/任期才能分清「版本冲突」和「围栏拒绝」，
  回读失败时按围栏处理（`StateFencedException.Undetermined`，`StoredFence = -1`）。
  把这种情况塞进版本冲突的后果很具体：上层会重载重试，每轮都被新的任期拒绝、每轮都被判成冲突，
  于是围栏永远不会被报到宿主那里，节点继续服务一个自己写不进去的库。
- 库里的 `fence` 允许是 `null`/缺失（早期版本、手工改库、从部分字段的备份恢复）：读的时候当 0 处理，
  条件写把「字段不存在」和 `null` 都放行。用严格的 `long` 读，一条脏数据会让整份状态抛
  `FormatException: Cannot deserialize a Int64 from BsonType Null`——比围栏失效严重得多。
- Mongo 侧的老文档没有 `fence` 字段，而 Mongo 的查询比较不会让「字段缺失」匹配 `$lte 数字`，
  所以条件写成 `$or: [{fence 不存在}, {fence 为 null}, {fence ≤ 本任期}]`；MySQL 侧靠 v2 迁移补列
  （`ALTER TABLE … ADD COLUMN fence BIGINT NOT NULL DEFAULT 0`，先查 `information_schema` 再改，可重跑）。
- **分区仓储与写合批暂时不支持围栏**，配了任期就明确抛 `NotSupportedException`。
  忽略任期照写等于给出一个不成立的保证，而它的症状只在真出现双主时暴露——半做的围栏比没有围栏更危险。
  要支持的话，围栏值得像分区版本号 `v` 一样进每一条分区行、与 `v` 同一个原子写。

没做的：租约只挂在 `ServerHost` 的请求入口与恢复入口上，不保护后台任务；分区/合批仓储没有围栏；
「抬任期」的对象是租约记录，所以租约存储不可用时它也会失败（那时按「抬不动」处理，也就是停机）；
跨节点备份的分片导与对账已经做了（`scripts/backup-cluster.sh`），没做的是**跨机调度**与
「备份期间不许写」的一致性快照；`503` 仍不带「该去哪个节点」的地址（客户端要靠自己的节点表重连）；
失去租约的进程会**自己排空退出**（退出码 `3` = `HostExitCodes.LeaseLost`），不会在原地一直回 503：
只回 503 的进程既不该继续占着端口和连接，也不该等人来重启。退出码是 3 而不是 0，是为了让编排
知道「这次退出不是滚动重启成功」——被接管的进程若被按原节奏再拉起来，会立刻又被顶回去，来回抖。
退出时日志写的是 `== 已失去归属租约：排空完成，本进程退出 ==`，**不是** `== 排空完成 ==`
——`scripts/drain.sh` 靠后者判断排空走完，混用会让它去找一个并不存在的在途写入。
它也不会自动重抢租约：原地重抢会在「只是抖了一下」的时候造出第二任持有者。
另有一个边界：租约可能在 `Lost` 订阅之前就已经丢了（拿到→续租失败→才走到订阅那一行），
事件不补发，所以宿主订阅完立刻对一次账，否则会留下一个「闸门关死但永不退出」的僵尸。

1. **重发去重表在网络里没有副本。** `RequestDeduplicator` 默认是一张进程内 `Dictionary`，
   键是 `(Uid, ConnectionId, MsgId, RequestId)`（客户端带幂等键时是 `(Uid, MsgId, IdemToken)`，
   因此能跨重连——但同样只在本进程里）。客户端重发落到另一台机器，那张表不知道，
   于是同一次扣币执行两次。`MongoProbe` 验过的是「同一个幂等账本键在两实例并发下只生效一次」——
   那条路护住的是**落库**，不是**执行**。
   **现在可以显式换成共享表**：`--redis 127.0.0.1:6379` 后，带幂等键的请求走 Redis
   （占位 SET NX + 按持有凭据 CAS 完成），跨实例共享；不带幂等键的仍走本地表（它本来就是
   同一连接的字节拷贝，没有跨机器语义）。去重表不可用时**拒绝执行**并回 503，不默默退回本地。
2. **同一账号的登录判重跨不了实例。** `Players` 是进程内的 uid → 会话表。
   两个实例各有一张，所以「同一账号在另一条连接上登录，旧连接收通知后断开」
   只在同一实例内成立；跨实例时两个实例都认为自己持有这个玩家。
   （账号级真权威是共享库里的 `LoginClaim`——见
   [跨节点顶号](docs/mozi/agent-notes/implemented/architecture/2026-11-27-cross-node-login-claim.md)；
   配了 `--redis` 后另有一张**分布观测表**（uid → 节点/连接，带 TTL），供运维和后续路由用，但它不是权威。）
3. **Actor 只在一个进程里存在。** `ActorSystem` 是进程内容器，没有跨进程寻址。
   两个实例各建一份同 `ActorId` 的 Actor，两份状态从此分叉，没有任何机制合并。

连接超时清扫、连接数上限、未认证名额、统计计数这些**不在此列**：它们盯的是本实例的连接，
多实例各盯一份是正确行为，不是缺陷。

两条出路，没有第三条：

- **显式单进程**（当前）：一个实例吃满，靠垂直扩容与快速重启。上面的清单里没有一项需要为它改代码。
- **多实例 + 外部粘性**：按 `ActorId` 做一致性哈希把玩家的全部请求钉到同一实例
  （同一账号的登录也就自然落到同一实例），再把去重表换成 Redis 或数据库唯一约束。
  这是结构性改动，不是加一个配置项。

第二条路上「去重表换 Redis」那半步已经现成：`--redis <url>` 会把去重（带幂等键的）、
玩家分布与消息配额三张表指向共享 Redis（`src/Apex.Persistence.Redis`），默认仍是进程内、零依赖。
但**按 uid 的一致性哈希路由仍然没有**——没有它，共享去重表只能保证「同一个幂等键不会执行两次」，
不会把同一个玩家的两次请求发到同一台机器。三张表的故障姿态是相反的：去重表不可用**拒绝**（503），
配额表不可用**放行**（把限流组件故障升级成全站 429 是更坏的可用性）。

## 验证

一条命令跑完全部：`./scripts/verify.sh`（契约校验 → 架构边界 → `dotnet build Apex.sln` → 端到端自测 →
MongoDB 仓储与备份演练 → MySQL 仓储 → **整套自测跑在 MySQL 上**（设 `APEX_MYSQL_URL` 时）→
Redis 跨实例共享表（第 7 步）→ 战斗确定性 → 黄金向量）。
第 5 步需要一个真 mongod（`APEX_MONGO_URL` 可覆盖，默认 `mongodb://127.0.0.1:27017`），连不上就打印 `skip:` 后继续。
第 7 步同理要一个真 redis（`APEX_REDIS_URL` 可覆盖，默认 `127.0.0.1:6379`）：共享表的三张表全靠 Lua 脚本
（占位 / 按凭据 CAS 完成 / 令牌桶），编译期一个错都不暴露，写错的后果是「同一幂等键执行两次」或「限流失效」，
只能靠真库看见。
第 6b 步只在设了 `APEX_MYSQL_URL` 时跑；它会把连接串里的库当探针库清空，所以**库名必须带 `probe`**，
并且清库要复述库名（`--reset-store <库名>`）。CI 里没设 `APEX_MYSQL_URL` 会**直接失败**——否则「整套自测从没在
MySQL 上跑过」这件事会一直静默为绿；确实要在 CI 里跳过时显式设 `APEX_MYSQL_ALLOW_SKIP=1`。
自测每个检查都能失败：改错一个期望值，脚本以 exit 1 退出并打印 `FAIL [n] ...`。

已实测覆盖（`samples/Server.Host` 自测 `[0]`–`[116]`，三传输各 1207 条）：契约元数据与 proto 对齐、粘包/半包拆帧、
推送、并发 Actor 串行、断线重连、空闲回收重建、热更、RPC 超时、仓储快照、
激活失败不僵尸、RPC 响应对不上 MsgId 时拒绝、停服排空在途写入、
邮箱/入站队列的有界与背压、连接数上限、内部错误不回灌、令牌身份、落库版本冲突、单连接限速、重发去重、
被踢后名额归还、异常后重发不静默、心跳不绕开限速、限流事件与内部异常分通道、
时钟注入（去重窗口/令牌宽限/空闲回收可整段推进）、落库键格式、拓扑归属常量、
幂等键跨重连、状态分区写放大、持久定时器、推送分组与合并写、读写分道、按用途配额、
跨文档 outbox、慢盘与落库失败、确定性战斗内核与上报校验、跨服通道与跨服战仲裁、
设备级踢人与审计、
soak（120s × 8 连接，见下）。

时间维度另有一条命令：`./scripts/soak.sh [秒数] [连接数]`（默认 120s / 8）。
它不属于 `verify.sh`：那个是几秒钟的提交门，这个是分钟级的浸泡。
本机基线（loopback）：120s × 8 连接，约 14 万 msg/s，p50 1ms / p99 7ms，
跑完 1683 万帧托管堆从 0.6MB 到 1.3MB（强制回收后），结束后 Session 表与 Actor 容器都回到 0。
判据写在 `Soak.cs` 顶部，比基线宽一个量级，只用来拦「变差了」而不是要求快——
第一次跑本来就是为了知道基线在哪。内存判据看托管堆不看工作集：工作集含没归还的段，
同一份代码 20s 跑出 +36MB、120s 跑出 −2MB，拿它当判据就是拿噪声当判据。

跨仓联调（游戏客户端 ↔ 本服务端）：本仓 `--serve` + 游戏仓 `tools/ci/interop.sh`，
用例在 `next/UnityProject/Assets/Tests/Editor/Core/InteropLoginTests.cs`（`[Explicit]`，
登录成功 / 令牌被拒 / 跨心跳周期三条）。它证明两端说的是同一种帧，其余自测只证明本端自洽。

三种传输都可以联调：默认裸 TCP，`TRANSPORT=ws bash tools/ci/interop.sh` 走 WebSocket，
`TRANSPORT=kcp bash tools/ci/interop.sh` 走 KCP。换传输时客户端代码一行不改 —— 端点前缀就是开关。
客户端用例一行都不用改 —— 帧格式逐字节相同，换的只是字节怎么搬；这本身就是 `ITransport` 的判据。

尚未验证：IL2CPP（Unity 侧）产物、多机 / 真实网卡下的压测数字（Native AOT 已验，见下节 `./scripts/aot.sh`；Mongo 真实实例已不在此列：`./scripts/verify_mongo.sh` 在 MongoDB 7.0 上跑过两条写入分支与并发竞争；TLS 与 KCP 也已各自有自测）。

### 容量基线（不是承诺，是观测）

上面那个「14 万 msg/s」是某一刻、某种连接数下的观测。要把它当数字引用，得先固定机器、连接数、时长：

```bash
./scripts/capacity.sh /tmp/capacity.md      # 默认 8 / 64 / 256 连接，每个 60s
CAPACITY_CLIENTS="64" CAPACITY_SECONDS=120 ./scripts/capacity.sh
```

本机（Apple M2 / 8 核、客户端与服务端同机回环、内存仓储）实测：

| 连接 | 每连接在途 | 吞吐 | p50 | p99 | 每帧分配 |
| --- | --- | --- | --- | --- | --- |
| 8 | 32 | 85923 msg/s | 2.0ms | 16.0ms | 2393B |
| 64 | 32 | 103482 msg/s | 16.0ms | 56.0ms | 2398B |
| 256 | 32 | 63544 msg/s | 110.0ms | 299.0ms | 2560B |

读法：吞吐在 6–10 万 msg/s 这个量级，延迟跟着在途请求数往上走——
256 连接时 p50 已是 8 连接时的 55 倍，而吞吐没有跟着涨，多出来的连接在排队。
所以「支持多少人在线」不是连接数问题，是「每人在途请求数 × 频率」除以 p99 预算。
每帧分配稳定在 2.4KB 且**不随连接数增长**：垃圾是「每帧常数」，不是「每连接累积」。

**这张表量的是传输天花板，不是业务容量。** 空 handler、内存仓储、小包——它回答「管道能搬多少」，
回答不了「每人 100KB 状态时还搬得动吗」。下面那张表才是。

### 卡牌 + SLG 业务基准（真实状态 + 真 Mongo）

```bash
./scripts/bench-cardslg.sh --runs 5 --actors 2000 --rate 5000 --seconds 30
```

**三档口径（同一份代码，量的是三件不同的事）**：

| 档 | 命令 | msg/s 的含义 |
| --- | --- | --- |
| 限速 | `--rate 5000` | 恒等于目标值。只回答「按这个速率进来时延迟多少」 |
| 饱和 | `--saturate`（=`--rate 0`） | 不限速、闭合回路。回答「这个连接数下最多跑多少」 |
| 分进程 | `--split` | 客户端与服务端各一个进程。回答「服务端自己还剩多少核」 |

**容量数字必须用 `--saturate --split`**：同进程里客户端与服务端抢同一批核，
限速档的 msg/s 恒等于你让它跑的值——拿它当上限是循环论证。
旧表的 4444 msg/s 是「5000 目标下的实现值」，不是容量。

分进程档的一个实测（`--in-memory --actors 1000 --connections 32 --seconds 20 --warmup 15 --runs 3 --saturate --split`，
同一台 M2 / 8 核、跑时 load 18–20）：

| 指标 | 中位数 | 范围（摆动） |
| --- | --- | --- |
| 吞吐（客户端侧闭合回路） | 14386 msg/s | 12708–17239（31.5%） |
| 服务端入站（服务端自述 10s 窗口） | 15376 msg/s | 单次 |
| 延迟 p50 / p99 | 1.61 / 15.42 ms | p99 13.8–15.9 |
| 服务端分配 / 帧 | 36.3 KB | 单次 |

31.5% 的摆动就是这台机器的真相：load 从 17.9 到 20.9 的三次跑分不能当作可比的等级。
引用容量时必须连着一行一起给：**机器、连接数、时长、当时的 load**。
分进程档不做「等全部落库」屏障（那道屏障靠服务端进程里的仓储计数器，跨进程拿不到），
所以写放大类指标（落库 MB/s、落库/actor）仍只看同进程档。

状态形状按已确认的假设铺：单玩家 **100 KB**（100 个道具条目 + 20 队部队 + 30 个定时器 + 50 条任务进度，BSON 实测 143 KB），
落库周期 5s（框架默认），handler 链 = 登录 → 拉主城 → 行军下达 → 结算 → 邮件拉取，4:2:1:2 混合读多写少。

5 轮中位数（Apple M2 / 8 核、服务端与压测客户端同机、MongoDB 7.0 本机）：

| 指标 | 中位数 | 范围 |
| --- | --- | --- |
| 吞吐 | 4444 msg/s | 4310–4531 |
| 延迟 p50 / p99 | 0.58 / 11.85 ms | p99 11.2–15.4 |
| 落库吞吐 | **109 MB/s** | 107–109 |
| 落库 / actor / 5s | **270 KB** | 266–271 |
| 服务端分配 / 帧 | 28 KB | 27.9–28.5 KB |
| 常驻内存 | 739 MB | 736–760 |
| GC gen2 | 1 | 1–3 |

结论只有一条：**瓶颈不在 RPC，在「每次落库搬整个文档」**。
2000 个 actor 每 5s 各写一次 143 KB，就是 109 MB/s；按 5000 在线线性外推 = 273 MB/s。
换成内存仓储同条件跑（落库 89 MB/s、每帧分配 48.9 KB、吞吐 3746 msg/s）差别不大——
说明慢的不是 Mongo，是文档形状。
所以下一步不是换存储，是把状态切片、只写变更的那一片（见 `.mozi/plans/02-state-time-push.md`）。

### 状态分区之后（实测）

按 `.mozi/plans/02-state-time-push.md` 的 #5 实施后，同工作量重跑（2000 actor / 500 msg/s / 稳态 60s）：

```bash
./samples/Bench.CardSlg/bin/Debug/net10.0/Bench.CardSlg \
  --mongo "mongodb://127.0.0.1:27017" --database bench --partitioned \
  --actors 2000 --rate 500 --seconds 60 --warmup 15
```

| 指标 | 分区前 | 分区后 | 判据 |
| --- | --- | --- | --- |
| 落库 / actor / 5s | 270.69 KB | **0.74 KB** | <5 KB ✅ |
| 落库吞吐 | 109 MB/s | **0.30 MB/s** | <10 MB/s ✅ |
| 每请求落库字节 | 23.21 KB | **0.65 KB** | — |
| 分区写 / 次 | —（整份） | **2.20** | — |
| 延迟 p99 | 924 ms | **25.65 ms** | — |

写放大降 **366×**，按 5000 在线外推 **1.5 MB/s**。

关键不在「拆成 4 个分区」（那样只到 14.5 KB），而在三件事叠加：
**部队一队一个分区**（改一队 257 B 而不是 8 KB）、**定时器独立分区**、
以及**干净分区不推版本**（每个分区文档的 `v` 是「它最后一次被写入时的版本」，filter 用 `v <= expectedVersion`）。
第三条最容易被忽略：第一版为了让所有分区版本号一致，每轮把 24 条 `$set` 都发一遍，
占了写入条目数的 90% 而它不携带任何业务信息。

### 分配归因：那 2.4KB 里服务端占多少

上面的每帧分配是**进程级**的数——客户端与服务端跑在同一个进程里，两边的垃圾混在一个计数器里。
把它们拆成两个进程才谈得上「服务端的每帧开销是多少」：

```bash
./scripts/alloc.sh                                  # 8 连接 / 30s
ALLOC_CLIENTS=64 ALLOC_SECONDS=20 ./scripts/alloc.sh
```

做法：服务端自己 `--serve` 起来，客户端是另一个进程（`--load <port> --load-tokens <文件>`，
票据从服务端日志抄——签名密钥在服务进程里随机生成，客户端签不出来）。服务端每处理一帧给
`frames` 加一，`/healthz` 一起报 `frames` 与 `allocatedBytes`；客户端自报自己的
`GC.GetTotalAllocatedBytes` 差值。两边各除各的帧数。

本机实测（Apple M2 / 8 核 / 回环 / 内存仓储）：

| 连接 | 服务端每帧 | 客户端每帧 | 服务端入站速率 |
| --- | --- | --- | --- |
| 8 | 829B | 301B | 518248 msg/s |
| 64 | 866B | 298B | 529052 msg/s |

读法：**大头在服务端，约 0.85KB/帧，且不随连接数变**；客户端那 0.3KB 也不随连接数变。
两者相加≈1.15KB，比同进程 soak 的 2.4KB 小一半——差的那部分是同进程测量自带的
（监视线程每 10s 采样、堆测量、以及两侧抢同一批核带来的额外 GC）。这不是说 soak 的数字错了，
而是说：「每帧 2.4KB」里能归到「一次请求在服务端要造多少垃圾」的只有 0.85KB 左右。

拆分进程还顺带说明一件事：同一份代码、8 个连接，同进程 8.6 万 msg/s，分成两个进程后
51 万 msg/s——回环压测的数字主要由「抢不抢核」决定，不主要由协议栈决定。

三个前提都不可外推：客户端与服务端抢同一个进程的 8 个核、回环网络没有 RTT、状态在内存里不在 Mongo。
绝对值抖动很大：同一台机器、同 8 连接、同 60s，两次跑出 6.1 万与 8.6 万 msg/s
（当时另一条构建在抢核）；20s 的短跑只有 3.7 万，量的是 JIT 与线程池爬坡。
所以这张表只能回答「量级与趋势」，不能当报价；跑之前先确保机器上没有别的构建在跑。

### 长稳与连接规模（分进程）

≥100 连接必须分进程测，理由和上面一样：同进程 soak 的 p99 里混着压测客户端自己排队的时间。

```bash
./scripts/soak-split.sh                              # 128 连接 / 600s
SOAK_SPLIT_CLIENTS=300 SOAK_SPLIT_SECONDS=180 ./scripts/soak-split.sh
```

判据只看服务端的真相：客户端不丢帧、服务端日志无 `[error]`/慢消费者/拒绝连接、压测期间 `/healthz` 仍 200、
SIGTERM 后进程自己退出（退出码 0）、在线连接回落到 0。延迟与吞吐只进表，不当阈值——
同一台机器上别的构建会把它们抬起来（下面两轮就是这样：load average 跑到 48→146）。

| 连接 | 时长 | 发出帧 | 登录失败 | 服务端入站 | 客户端 p50 / p99 / max | 服务端每帧分配 | 判据 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 128 | 300s | 84,163,351 | 0 | 306048 msg/s | 10ms / 60ms / 8888ms | 451B | 全绿 |
| 128 | 1800s | 318,137,214 | 0 | 176743 msg/s | 11ms / 336ms / 3325ms | 527B | 全绿 |
| 300 | 180s | 29,920,910 | 6（超时 0 / 拒连 2 / 其它 4） | 181335 msg/s | 26ms / 504ms / 1139ms | 777B | 登录失败一项红 |

读法：

- **128 连接 / 5 分钟是绿的**：不丢帧、不泄漏（托管堆与在线连接都回落）、能优雅排空。
- **128 连接 / 30 分钟也是绿的**：3.18 亿帧、零丢帧、每帧分配 527B（与 5 分钟那轮的 451B 同量级，
  没有随时长爬升）、在线连接 0 → 0、SIGTERM 退出码 0。**p99 飙到 336ms 而吞吐减半是外部负载造成的**：
  这一轮机器上 load average 在 30–80 之间（8 核），p99 跟的是别的进程，不是这条连接数曲线。
  这正好是「为什么延迟不进判据」的例子。
- **300 连接那一轮有 2% 建连失败**，而且分得清：0 个超时（不是工具排队）、2 个拒连、4 个其它。
  服务端日志里没有任何拒绝行——所以它**未归因**：可能是内核 backlog、可能是 accept 循环被挤住。
  这是当前唯一一条「≥100 连接」的未解项，要一台空闲机器重跑才谈得上定性。
- p99 从 60ms（128 连接）跳到 504ms（300 连接）而吞吐没涨：多出来的连接在排队，和容量表那一节同一个结论。
- `max 8888ms` 是单次抖动（外部构建把机器压到 load 146 时的 GC/调度停顿），不是稳态延迟。

装置自己踩过的三个坑（都会让数字变成「测量工具的性能」）：登录失败要分超时/拒连、
300 条阻塞 connect 要先抬 `ThreadPool.SetMinThreads`、未认证名额默认只到 `MaxConnections` 的 25%
（300 连接同时登录会拒掉一批，那一轮量到的不是吞吐而是名额上限，所以 `--serve` 有 `MAX_UNAUTH`）。

### Native AOT 发布件

```bash
./scripts/aot.sh                 # 用本机 RID
./scripts/aot.sh linux-x64       # 交叉发布
```

发布之后**用同一套断言跑发布件**，不是「能编译就算过」。

本机（Apple M2 / 8 核、同机回环、内存仓储）实测：

| 项 | JIT | Native AOT |
| --- | --- | --- |
| 产物 | `bin/Release/net8.0/` 目录 243MB | 单文件 31MB |
| 自测断言 | 726 条全绿 | 726 条全绿（同一套） |
| MySQL 仓储实测 | 114 条全绿 | 同上（需 `APEX_MYSQL_URL`，`--optional` 时缺 mysqld 会 skip） |
| 整套自测跑在 MySQL 上 | `[mysql] PASS 1204` + 3 条 `[skip]` | 同上（`verify.sh` 的 6b 步） |
| 8 连接浸泡吞吐（早前一轮实测） | 8.6 万 msg/s | 28 万 msg/s |

> 上表是迁到 .NET 10 之前、在 `net8.0` 上的实测数字；现在的目标框架是 `net10.0`，产物大小没有重测，别拿它当当前值。

AOT 下唯一需要代码配合的地方是 **JSON**。Native AOT 会把反射式 `System.Text.Json` 关掉，
而状态快照（`InMemoryStateRepository` / `MySqlStateRepository` / `MySqlPartitionedStateRepository`）
和热更模块的信封都走 JSON。它们都从 `DemoJson`（source-gen 上下文）取元数据，在 `Program.Main`
里赋值一次：

```csharp
InMemoryStateRepository<PlayerState>.DefaultTypeInfo = DemoJson.Default.PlayerState;
MySqlStateRepository<PlayerState>.DefaultTypeInfo = DemoJson.Default.PlayerState;
MySqlPartitionedStateRepository<PlayerState>.DefaultJsonOptions = DemoJson.Default.Options;  // 用了分区仓储才需要
```

分区仓储要的是 `JsonSerializerOptions` 而不是单个 `JsonTypeInfo`：分区体的类型由
`BodyTypeOf(partition)` 运行时给出，编译期拿不到完整类型集。漏登记一个类型不会在启动时报错，
而是**每次落库都抛 `Reflection-based serialization has been disabled`**，然后 Actor 逐个停机；
MySQL 仓储因此在 AOT 下构造期就按「有没有元数据」拦一次并指名缺哪个类型，所以这条命令必须跑得通，
它就是「零反射」这条架构约束的判据。

**MongoDB 存储在 AOT 下开不了机，这是故意的。** 驱动的 BSON 类映射与序列化器都靠运行时反射构造，
实测两种结局都不能接受：不裁剪时启动就炸 `MissingMethodException: No suitable constructor found for
serializer type: 'MongoDB.Bson.Serialization.Serializers.StringSerializer'`；把 `MongoDB.Bson` /
`MongoDB.Driver` 声明成 `TrimmerRootAssembly` 之后崩得少了，但 `BsonClassMap.AutoMap()` 映射到 0 个成员，
写入只落一个驱动自动生成的 ObjectId `_id`，`state/version/updatedAt` 全丢，读回来是 null——**静默丢数据**。
所以 `MongoStateRepository` 在构造时按 `RuntimeFeature.IsDynamicCodeSupported` 直接抛
`PlatformNotSupportedException`。两条路各自都验过：AOT 用内存仓储或 MySQL，MongoDB 用 JIT 发布。
`./scripts/aot.sh` 里有一条判据盯着这件事（AOT 发布件带 `--mongo-probe` 必须以非 0 退出，
且理由是上面那句话）。

**MySQL 存储在 AOT 下是能用的，与 MongoDB 相反。** 这个差异值得写清楚，因为直觉上两者都「靠反射」：

| | MongoDB | MySQL |
| --- | --- | --- |
| 反射依赖在哪 | **驱动内部**（BSON 类映射、序列化器构造） | **只有我们自己的快照 JSON** |
| 能否补救 | 不能。`BsonClassMap.AutoMap()` 映射到 0 个成员，没有元数据可交 | 能。交一次 `JsonTypeInfo` / 带 resolver 的 `JsonSerializerOptions` 就没有反射 |
| 失效形态 | **静默丢数据**（写进去只剩 `_id`，读回 null） | 启动即失败，并把缺元数据的类型名报出来 |
| 结论 | AOT 下拒绝 | AOT 下可用，`MySqlConnector` 本身只带 `IsTrimmable` / `RequiresUnreferencedCode`，没有 `RequiresDynamicCode` |

实测证据：AOT 发布件带 `--mysql <连接串>` 跑完整自测 723 条全绿、带 `--mysql-probe` 跑 92 条全绿
（`APEX_MYSQL_URL=… ./scripts/aot.sh`）。

仍然没覆盖：IL2CPP（Unity 侧）产物、Linux x64 交叉发布的运行时验证。

### 停机（SIGTERM / Ctrl-C）

```bash
DRAIN_GRACE_MS=5000 ./Server.Host --serve   # 生产：给负载均衡 5 秒把本节点摘掉
./scripts/drain.sh                          # 端到端证据：真进程 + 真信号 + 真退出码
```

顺序是固定的三段，缺一段就会在滚动重启时丢数据或踢人：

1. **摘流**：`server.BeginDraining()` 置标志。`/healthz` 当场回 **503**（body 里 `ok:false`、
   `draining:true`），`OnConnected` 当场关掉新连接，**已连上的会话照常收发**——
   摘流不是停机，砍连接等于把正在玩的人踢下线。
2. **等观察窗**：`DRAIN_GRACE_MS`（默认 0，本地调试用；生产设 5000 左右）。
   这段时间存在的唯一理由是负载均衡的探针轮询有间隔，不给自己留窗口等于摘流白做。
3. **停传输并排空**：`server.StopAsync()` 停监听、`Complete()` 所有会话、
   等消费链在 `ShutdownDrainTimeout`（默认 5s）内跑完，再关 Actor 容器。

退出码：**0 = 排空完成**，**2 = 排空超时（仍有在途写入未落库）**。
2 必须让编排看见，否则滚动重启会在丢数据的同时报成功。

SIGTERM 是显式注册的（`PosixSignalRegistration`），不走 `ProcessExit`：后者只给运行时一个很短的窗口，
排空会被拦腰截断，而退出码仍然是 0——这是「支持优雅停机」最容易假成的地方。SIGINT（Ctrl-C）仍走
`Console.CancelKeyPress`，因为 .NET 的 Console 自己装了 SIGINT 处理，再注册一条 `PosixSignal` 会被它
吞掉（实测：注册了也不再回调，进程停在那里不动）。

未覆盖：排空超时（退出码 2）没有端到端证据——要造一个超过 5 秒的在途 handler，
目前只有 `[RStop]` 证明超时确实抛 `TimeoutException`。SIGINT 在脚本里测不出来：
非交互 shell 用 `&` 起的进程按 POSIX 继承 `SIGINT=SIG_IGN`。

## 协议

MIT，见 [LICENSE](LICENSE)。NuGet 包在元数据里同样声明协议（`Directory.Build.props` 的
`<PackageLicenseExpression>MIT</PackageLicenseExpression>`），使用者不必回到仓库确认。
