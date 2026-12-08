# Apex v3 使用指南

这份文档回答**怎么用**：怎么跑起来、怎么加一条消息、怎么加一个 Actor、怎么验证、怎么部署、出错了看哪里。
**为什么这样设计**（分层取舍、与 Fantasy 的对照、容量观测的读法）看 [README.md](README.md)；
每个模块内部的约定看 `src/*/README.md`；代理协作规则看 [docs/mozi/AGENTS.md](docs/mozi/AGENTS.md)。

> 约定：文中命令都在仓库根目录执行。标 `实测` 的结论是本次在当前机器上跑出来的；
> 标 `推断` 的是从代码读出来的行为，没跑过；两者都不写的通常是命令本身的用法说明。

---

## 0. 一页速查

```bash
git clone <repo> && cd apex
dotnet build Apex.sln                      # 构建（含源生成器）
dotnet run --project samples/Server.Host   # 默认形态：跑一整套自测，不是起服务
./scripts/verify.sh                        # 提交前的唯一判据，退出码 0 才算过
```

| 我想…… | 命令 |
| --- | --- |
| 跑自测 | `dotnet run --project samples/Server.Host` |
| 换传输跑同一套自测 | `dotnet run --project samples/Server.Host -- --ws`（或 `--kcp`） |
| 起一个能连的服务 | `dotnet run --project samples/Server.Host -- --serve --port 7101` |
| 跨进程压测 | `--load <port> --load-tokens <凭据文件>` |
| 只查契约 | `python3 tools/check_contract.py` |
| 只查分层边界 | `python3 tools/check_arch.py` |
| 验真 Mongo / 真 MySQL / 真 Redis | `./scripts/verify_mongo.sh` / `./scripts/verify_mysql.sh` / `./scripts/verify_redis.sh` |
| 出 NuGet 包 / AOT 发布件 | `./scripts/pack.sh` / `./scripts/aot.sh` |

三条红线（违反即被脚本或审查拦下）：**零反射**、**时间只走 `IClock`**、**协议编号只增不改**。

---

## 1. 前置条件

| 依赖 | 版本 / 说明 | 必需性 |
| --- | --- | --- |
| .NET SDK | 10.0.100+（`global.json` 钉住，`rollForward: latestFeature`；全部工程 `net10.0`；`NextBattle.Core` 双编 `netstandard2.1` 与 `net10.0`） | 必需 |
| python3 | 契约与边界检查脚本 | 必需 |
| bash、git | 脚本与版本控制 | 必需 |
| clang / Xcode CLI | 只有 `./scripts/aot.sh` 需要 | 可选 |
| mongod | `verify_mongo.sh`、Mongo 仓储、录像、审计 | 可选 |
| mysqld | `verify_mysql.sh`、MySQL 仓储 | 可选 |
| redis-server | `verify_redis.sh`、跨实例共享表（`--redis`） | 可选 |
| docker / kubectl | 出镜像、上集群 | 可选 |

本机环境事实（含端口、二进制位置）记在 `docs/mozi/local/MEMORY.md`，与这里冲突时以那里为准。
首次 `dotnet build` 需要联网拉 NuGet（`Google.Protobuf`、`Grpc.Tools`、`MongoDB.Driver`、`MySqlConnector`）。

---

## 2. 跑起来

### 2.1 默认形态 = 自测

```bash
dotnet build Apex.sln
dotnet run --project samples/Server.Host
```

默认**不是**起服务：它跑一整套进程内自测（真 socket、真帧、真停机信号），末尾打印 `== 自测通过 ==`。

实测（当前工作区，tcp + InMemory）：退出码 `0`，`983` 条 `PASS`、`0` 条 `FAIL`。

启动日志里的几行是装配事实，排障第一眼就该看它们：

```text
storage = InMemory
[battle] 录像落地端 = 内存（重启即丢，仅开发环境可接受）
[timers] 恢复上限 1000000 条，存储 = InMemory
[outbox] 恢复上限 100000 笔，存储 = InMemory
[audit] 落地端 = 内存（重启即丢，仅开发环境可接受）
[token] 签名密钥是进程内随机（仅限开发；生产请注入 APEX_TOKEN_KEY，否则每次重启全员重登）
listening 127.0.0.1:65145
transport tcp
```

断言按编号分组，`[1]` 是传输、`[65]` 是摘流、`[85]` 是批量写、`[RStop]` 是停机释放；
新增用例必须挂进 `tests/Apex.SelfTest/SelfTestSuite.cs` 的 `RunAsync`，否则不会执行（见 §6.6）。

### 2.2 换传输跑同一套自测

```bash
dotnet run --project samples/Server.Host -- --ws
dotnet run --project samples/Server.Host -- --kcp
```

客户端用例一行都不用改——帧格式逐字节相同，换的只是字节怎么搬。
`./scripts/verify.sh` 会断言三种传输的 PASS 条数**完全一致**，不一致是缺陷，不是「差异」。

### 2.3 起一个能连的服务

```bash
dotnet run --project samples/Server.Host -- --serve --port 7101
```

它会打印可以直接抄给压测客户端的凭据行：

```text
listening 127.0.0.1:7101
transport tcp
interop-cred=interop:<password>
```

- `--port 0`（默认）= 系统分配，端口从 `listening` 行解析。
- 账号数必须 ≥ 连接数：**同一个 uid 再登录会踢掉旧连接**（会话单活）。多连接压测用 `SERVE_ACCOUNTS=a,b,c,…`。
- 非环回明文监听会被拒绝启动，必须显式 `--behind-encryption` 声明「前面有加密层」（见 §9）。

### 2.4 探针端口

`--serve`（以及任何真实运行形态）会同时起一个诊断 HTTP 端口：

| 端点 | 语义 |
| --- | --- |
| `GET /healthz` | 常态 `200`；摘流中 `503`；未知路径 `404` |
| `GET /metrics` | JSON 指标；`?format=prometheus` 或 `Accept: text/plain` 出 Prometheus 文本 |
| `GET /debug/config` | 生效配置的只读投影，敏感值打码 |
| `GET /debug/actors?limit=N` | Actor 快照，一行一个，按运行时长降序（默认 200，有硬上限） |

```bash
curl -s localhost:18080/healthz -o /dev/null -w '%{http_code}\n'
curl -s 'localhost:18080/metrics?format=prometheus' | head
curl -s localhost:18080/debug/actors?limit=5
```

端口与地址：`HEALTHZ_PORT`（默认 `18080`）、`HEALTHZ_ADDR=any`（默认只监听回环）。
**容器里必须设 `HEALTHZ_ADDR=any`**，否则 kubelet 从节点连 Pod IP 连不上，现象是「Pod 起来了但探针一直失败」。

---

## 3. 仓库地图：改哪里

| 路径 | 是什么 | 什么时候动 |
| --- | --- | --- |
| `proto/messages.proto` | 消息**形状**（proto3） | 加/改字段 |
| `proto/msg_id.json` | 消息**编号 + 角色 + 号段 + 契约版本** | 加消息、改角色 |
| `proto/topology.json` | kind → zone/node 归属 | 跨节点 |
| `src/Apex.Core/` | 原语：Server、Session、Actor、帧、超时、限流、安全 | 框架能力 |
| `src/Apex.SourceGenerator/` | 编译期生成 `MsgIds/MsgMeta/ProtoRegistry/Topology/*Extensions` | 生成规则 |
| `src/Apex.Hosting/` | 进程外壳：信号、摘流、探针、TLS | 部署相关行为 |
| `src/Apex.Persistence.{Mongo,MySql}/` | 仓储、定时器、outbox、审计、备份、schema 版本 | 真库 |
| `src/Apex.Transport.{Tcp,WebSocket,Kcp,Composite}/` | 传输实现 | 换/加传输 |
| `src/Apex.Diagnostics/` | 日志与指标消费（`MetricsCollector`、`ILogSink`） | 观测 |
| `src/NextBattle.Core/` | 确定性定点战斗内核（零 float、零随机、零包引用） | 玩法战斗 |
| `samples/Demo.Server/` | 演示业务：handler、Actor、推送、登录 | 学写法 / 加样例 |
| `samples/Server.Host/` | 命令行入口，7 种运行形态都在这 | 加开关 |
| `tests/Apex.SelfTest/` | 全部判据（983 条断言） | 加用例 |
| `tools/` | `check_contract.py`、`check_arch.py`、`gen_msgid.py`、`gen_proto.sh` | 校验与客户端产物 |
| `scripts/` | `verify.sh` 等一条条可复跑命令 | 验证 |
| `deploy/` | Dockerfile、k8s 清单 | 上线 |
| `generated/` | 给 Unity/TS/Go 的常量与 proto 产物（**入库**） | 客户端对接 |
| `docs/mozi/` | 代理规则、教训、架构记录 | 协作 |

生成物 `obj/generated`、`bin/` **不入库**，改契约或生成器后由 build 重出。

---

## 4. 运行形态与命令行

`samples/Server.Host` 是唯一入口，按开关分流：

| 形态 | 命令 | 用途 |
| --- | --- | --- |
| 自测 | （无参）、`--ws`、`--kcp` | 提交门 |
| 服务 | `--serve [--port N] [--tls]` | 联调、压测目标 |
| 压测客户端 | `--load <port> --load-tokens <file>` | 跨进程打点 |
| 浸泡 | `--soak <sec> [--soak-clients N]` | 看容器/表是否随请求数增长 |
| 仓储探针 | `--mongo-probe <url>`、`--mysql-probe <conn>` | 真库连通与并发 |
| 备份/恢复 | `--dump`、`--restore`、`--inspect` | 数据搬家 |
| 跨服 | `--node/--peers/--master/--secret`、`--mesh-ping` | 节点表与点对点探活 |

### 4.1 完整开关

| 开关 | 含义 |
| --- | --- |
| `--addr <ip>` | 监听地址（默认回环） |
| `--port <n>` | 监听端口，`0` = 系统分配 |
| `--ws` / `--kcp` | 换传输（自测与 `--serve` 都认） |
| `--tls` | TCP 本端开 TLS；与 `--ws`/`--kcp` 组合会拒绝启动（退出码 2） |
| `--behind-encryption` | 声明「明文监听由前置层加密」，解除非环回明文拒绝 |
| `--serve` | 起服务而不是跑自测 |
| `--mongo <url>` | 用 Mongo 仓储（缺省 InMemory） |
| `--mysql <conn>` | 用 MySQL 仓储 |
| `--mongo-probe <url>` / `--mysql-probe <conn>` / `--redis-probe <url>` | 真库/真 Redis 探针 |
| `--redis <url>` | 三张跨实例共享表（去重 / 分布 / 配额）改用 Redis（缺省进程内） |
| `--mongo-cancellation-only` | 只跑取消路径的 Mongo 探针 |
| `--dump <file>` / `--restore <file>` / `--inspect <file>` | 备份导出 / 导入 / 只读检查 |
| `--restore-any-db` / `--restore-replace` / `--db <name>` | 允许装进别的库 / 覆盖非空库 / 指定库名 |
| `--mongo-backup-probe <dir>` | 备份包完整性探针 |
| `--timer-recovery-limit <n>` / `--outbox-recovery-limit <n>` | 单次恢复上限（默认 1000000 / 100000） |
| `--node <name>` / `--peers a=host:port,…` / `--master <host:port>` / `--secret <s>` / `--node-port <n>` | 跨服网格（`--node-port 0` = 让系统分配，起监听后补进成员表；多机部署请固定端口） |
| `--node-listen <ip>` / `--node-allow-plaintext` | 跨服网格的监听地址（默认回环）/ 允许明文绑非回环 |
| `--mesh-ping <node>` / `--mesh-ping-count <n>` | 节点间点对点探活 |
| `--actor-lifecycle-only` / `--kcp-lifecycle-only` / `--ask-outcome-only` / `--stop-deadline-only` / `--ws-handshake-only` / `--mongo-shape-only` / `--transport-stop-only` / `--cross-node-stores-only` | 只跑某个子集的用例 |

### 4.2 环境变量

| 变量 | 默认 | 影响 |
| --- | --- | --- |
| `APEX_TOKEN_KEY` | 进程内随机 | 票据签名密钥（32 字节随机数的 base64）。不设则每次重启全员重登 |
| `APEX_MESH_SECRET` | 无 | 节点间签名共享密钥 |
| `APEX_TLS_PFX` / `APEX_TLS_PFX_PASSWORD` | 无 | TLS 证书；缺省用开发自签证书并在日志打 sha256 指纹 |
| `DRAIN_GRACE_MS` | `0` | 摘流观察窗；生产设 `5000` |
| `HEALTHZ_PORT` | `18080` | 探针端口 |
| `HEALTHZ_ADDR` | 回环 | 设 `any` 才能被容器外连到 |
| `SERVE_ACCOUNTS` | `interop` | `--serve` 的账号表，逗号分隔；数量必须 ≥ 连接数 |
| `SERVE_RATE` | `100` | 每连接每秒消息上限；压测时置 0/极大值，否则量到的是 429 |
| `MAX_UNAUTH` | `0` = 上限的 25% | 未认证连接名额；重连风暴时按「同时登录数」调高 |

`SecretSource` 会拒绝 `<REPLACE_ME>` 之类的占位值：**忘了替换会在启动时立刻失败**，而不是带着一个人人皆知的密钥跑起来。

---

## 5. 加一条消息（最常用的一条路）

顺序固定：**契约 → 生成 → handler → 用例 → 验证**。契约先绿再写代码，否则你会对着一个看不懂的编译错误改业务。

### 5.1 改号表 `proto/msg_id.json`

真实文件是纯 JSON（**不支持注释**；下面是片段，真实文件还有 `constants_namespace` 等键，注释只为讲解而加）：

```json
{
  "contract_version": 2,
  "ranges": { "Mail": [14000, 14999] },
  "ids": { "C2G_MailListReq": 14001, "G2C_MailListRes": 14002 },
  "kinds": {
    "C2G_MailListReq": { "kind": "rpc_req", "resp": "G2C_MailListRes" },
    "G2C_MailListRes": { "kind": "rpc_resp" }
  }
}
```

- `contract_version`：客户端要新增逻辑时就抬；登录握手用它判断双方是否同版契约。
- 号段（`ranges`）决定「这个号属于哪个域」，段名与语义是否一致只能靠 review。

规则（违反会变成 `APX0xx` 或检查脚本红）：

1. **编号只增不改、不回收**；新号必须落在 `ranges` 段内，且不与其他号重叠。
2. `rpc_req` 必须写 `resp`，且指向 `rpc_resp`；`notify` / `push` / `internal` 不配对。
3. `ids` 里每个名字都要在 `.proto` 里有 message，或显式写进 `extra`；反过来 `extra` 点名的必须有编号。
4. 段名与语义是否一致只能靠 review——脚本不知道「Bag 段里塞了签到的号」是错的。
5. 工作区里正在引入 `since`（消息从第几版契约开始存在），未合入前不要写进对外文档。

### 5.2 改形状 `proto/messages.proto`

```proto
message C2G_MailListReq {
  int32 page = 1;
}

message G2C_MailListRes {
  repeated MailItem mails = 1;   // MailItem 在同一个 .proto 里定义
  int32 code = 2;
}
```

proto 只描述**网络形状**：它不做 Actor 状态、不做 Mongo 文档、不做领域模型。
字段号只增不改（改了就是新消息）；删字段用 `reserved`。

### 5.3 看生成物（build 之后）

```bash
dotnet build Apex.sln
ls samples/Demo.Server/obj/generated/Apex.SourceGenerator/Apex.SourceGenerator.ApexGenerator/
```

七个文件：`MsgIds.g.cs`（常量）、`MsgMeta.g.cs`（Kind / `ResponseOf` / 版本表）、`ProtoRegistry.g.cs`（全量显式注册，AOT 侧无反射）、`Topology.g.cs`（kind 归属）、`SessionMessageExtensions.g.cs`（`LoginAsync` / `PushChatAsync` 这类强类型方法）、`HandlerRegistration.g.cs`（handler 注册表）、`HotReloadModules.g.cs`（热更模块入口）。产物不入库。

### 5.4 写 handler

```csharp
[MessageHandler(MsgIds.C2G_MailListReq)]
public sealed class MailListHandler : MessageHandlerBase<C2G_MailListReq, G2C_MailListRes>
{
    private readonly ActorSystem _actors;

    // 依赖走构造参数，由 server.RegisterGenerated() 按类型注入
    public MailListHandler(ActorSystem actors) => _actors = actors;

    public override async ValueTask<G2C_MailListRes> HandleAsync(
        Session session, C2G_MailListReq req, CancellationToken ct)
    {
        long uid = session.UserId;
        if (uid == 0) return new G2C_MailListRes { Code = 401 };   // 未登录（AnonymousMsgIds 里没它）

        // 状态只在 Actor 里读：handler 不碰仓储，也不缓存玩家数据
        var mail = await _actors
            .AskAsync<MailListDto>(ActorId.Player(uid), new ListMail(req.Page), ct: ct)
            .ConfigureAwait(false);
        var res = new G2C_MailListRes { Code = 0 };
        res.Mails.AddRange(mail.Items);
        return res;
    }
}
```

`MailListDto` / `ListMail` 是你写在 `samples/Demo.Server/Domain.cs` 里的普通类型，不是 proto 生成类。
照着仓库里已有的 `AddCoinsHandler` 抄最省事（它演示了幂等键校验 + Actor 提交 + 回包）。

三种形态：

| kind | 基类 | 返回值 | 服务端行为 |
| --- | --- | --- | --- |
| `rpc_req` + `rpc_resp` | `MessageHandlerBase<TReq, TResp>` | `TResp` | 回包，`requestId` 由框架配对 |
| `notify` / `push` | `MessageHandlerBase<TMsg>` | `object?` | 无回包 |
| `internal` | 不走网络 | — | 节点内伪消息 |

- **MsgId / 泛型 / 响应配对写错就是 APX006–APX008，编译不过**——这是刻意的。
- handler 拿不到原始字节，只能拿到强类型消息：鉴权、解包、配对写错都发生在你的代码之外。
- 需要权限的消息在宿主里集中声明：`ServerOptions.MessagePermissions`（MsgId → 权限名），
  未登录 = `1003`，未授权 = `403`；运维类操作在 `OperationMessages` 里登记后写审计。
- 需要放行的登录前消息写 `ServerOptions.AnonymousMsgIds`。

### 5.5 客户端怎么调

生成的扩展方法让客户端只认强类型：

```csharp
await session.LoginAsync(new C2G_LoginRequest { Account = "tom", Password = "…" });
var res = await session.MailListAsync(new C2G_MailListReq { Page = 1 });
```

Unity/TS/Go 侧拿常量与 proto 产物：

```bash
python3 tools/gen_msgid.py            # → generated/msg_ids.ts, generated/msg_ids.go（入库）
./tools/gen_proto.sh                  # → generated/csharp + generated/descriptor/messages.pb
```

### 5.6 加一条用例

自测是**帧级**的：自己建服务器、自己发帧、按 `RequestId` 等回包。`Check` / `CheckEq` 的第一个参数是编号 + 描述。

```csharp
// tests/Apex.SelfTest/SelfTestMail.cs
public static partial class SelfTestSuite
{
    private static async Task MailListAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var repository = new InMemoryStateRepository<PlayerState>();
        var server = new ServerHost(transport, new ServerOptions
        {
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, clock) => new PlayerActor(id, repository, clock, TimeSpan.FromMilliseconds(60)),
        });
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);
        try
        {
            using var client = new FrameClient(transport.BoundPort);
            await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("tom"))).ConfigureAwait(false);
            var login = await client.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "login").ConfigureAwait(false);
            Check("登录成功", G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId != 0);

            await client.SendAsync(MakeProto(MsgIds.C2G_MailListReq, 2, new C2G_MailListReq { Page = 1 }))
                .ConfigureAwait(false);
            var res = await client.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_MailListRes && f.RequestId == 2, "mail list").ConfigureAwait(false);
            CheckEq("[140] 空邮箱 0 封", G2C_MailListRes.Parser.ParseFrom(res.Payload.ToArray()).Mails.Count, 0);
        }
        finally { await server.StopAsync().ConfigureAwait(false); }
    }
}
```

`MakeProto(msgId, requestId, body)` 与 `Cred(account)` 是 `SelfTestSuite` 里的现成工具（`MakeProtoWithToken` 带幂等票）。

然后在 `tests/Apex.SelfTest/SelfTestSuite.cs` 的 `RunAsync` 末尾挂一行 `await MailListAsync();`。
判据是 `  PASS` / `  FAIL` 行 + 退出码；**「没有输出」也是一种失败**（用例没挂上）。

### 5.7 常见契约错误

| 码 / 现象 | 含义 | 改哪里 |
| --- | --- | --- |
| APX006–APX008 | MsgId / 泛型 / 请求-响应配对不一致 | handler 声明的泛型与号表 `resp` |
| APX013 | 一个 kind 归属了两处 | `proto/topology.json` |
| APX014 / APX015 | 新号越段 / 号段重叠 | `msg_id.json` 的 `ranges` 与 `ids` |
| `contract_version 缺` | 顶层字段缺失或非正整数 | `msg_id.json` 顶层 |
| `msg_id.json 有编号，但 .proto 里没有这条 message 且不在 extra 里` | 漏了 message 或拼错 | `.proto` 或 `extra` |
| `CS0121 二义性` | 生成器被挂了两次 | 只在 `Demo.Server.csproj` 挂 Analyzer |

---

## 6. 状态与 Actor

一句话分工：**handler 只做协议适配，状态住在 Actor 里，落库由 Actor 提交**。

### 6.1 状态是普通 POCO

```csharp
// samples/Demo.Server/Domain.cs（节选）
public sealed class PlayerState
{
    public long Uid { get; set; }
    public string Nickname { get; set; } = "新玩家";
    public int Level { get; set; } = 1;
    public long Coins { get; set; }
    public int LoginCount { get; set; }

    // 已落库的业务幂等账本：幂等键 → 那次操作的结果。
    // 和余额在同一个文档里，「加币 + 记账」是一次带版本号的条件写，不存在「钱加了、账没记」的中间态。
    public Dictionary<string, AppliedOp> AppliedOps { get; set; } = new();
}
```

幂等账本按**时间窗**淘汰（`AppliedOpsWindowMs = 120_000`，硬上限 `MaxAppliedOps = 1024`）：只按条数淘汰时，忙碌玩家几十秒就能写满 64 条，重发窗口里最早的键被挤掉，同一次操作会被再执行一遍——账本静默失效，而它失效的方式是「多给一次钱」。

硬约束：

- **绝不复用 proto 生成类当状态**：proto 是网络 DTO，状态是持久化形状，两者演化节奏不同。
- 必须能落 BSON：`Dictionary<int,T>` 在 Mongo 写盘时会抛 `BsonSerializationException`，改形状前先 `state.ToBson()` 量一次。
- 变更后 `MarkDirty()`；经济/库存类要在**回包前** `await CommitAsync(ct)`，失败让异常穿到 handler——「回包成功但没落库」是最贵的一类缺陷。

### 6.2 Actor

```csharp
// samples/Demo.Server/PlayerActor.cs（节选，AddCoins 分支）
protected override async ValueTask<object?> HandleAsync(object message, CancellationToken ct)
{
    switch (message)
    {
        case AddCoins add:
            // 幂等账本和余额在同一个文档里：「判重 + 加币 + 记账 + 落库」是一个原子步骤
            if (add.IdemKey.Length != 0 && State.AppliedOps.TryGetValue(add.IdemKey, out var applied))
                return new CoinsDto(applied.Result);

            State.Coins += add.Delta;
            MarkDirty();
            // 落库失败让异常穿到 handler：客户端拿到 500，而不是一个只存在于内存的余额
            await CommitAsync(ct).ConfigureAwait(false);
            return new CoinsDto(State.Coins);

        default:
            throw new InvalidOperationException($"未知 Actor 消息: {message.GetType().Name}");
    }
}
```

邮箱单 reader，天然串行：**不用锁、不用 Interlocked**。并发 10 个 `AddCoins(+1)` 结果必然是 `+10`。

装配（`ServerOptions.ActorFactory`）：

```csharp
ActorFactory = (id, repo, clock) => new PlayerActor(id, repo, clock, timers: timers, outbox: outbox, outboxSink: sink)
```

- 空闲回收默认 `30s`；**内部维护消息不算活跃**，否则空闲回收永不触发。
- 卡死检测：handler 里的同步等待、死循环、30s 慢查询，症状都是「这批请求不回了」。宿主接 `ActorStuck` 打点，日志行 `[actor-stuck] <id> 在 <handler> 上已停 <n>ms` 是唯一现场。
- `PersistError` 必须有宿主侧汇总出口，否则「数据在丢」和「一切正常」在日志上长得一样。

### 6.3 定时器与 outbox

```csharp
// 只能在 HandleAsync / OnTimerAsync 里调：它要读当前状态来决定 payload
protected ValueTask ScheduleTimerAsync(string timerId, DateTimeOffset dueAt, string payload, CancellationToken ct);
protected ValueTask CancelTimerAsync(string timerId, CancellationToken ct);
protected virtual ValueTask OnTimerAsync(TimerFired fired, CancellationToken ct);
```

- 返回即已持久化；`CancelTimerAsync` 把「不存在」也算成功，**取消必须在结算成功之后调**，顺序反了会丢事件。
- 定时器按 `node` 归属恢复：换节点后旧节点的定时器不会被抢跑，启动行会报 `RecoveredSkipped`。
- 宿主的定时器/outbox 要么全配、要么全不配：半个配置的症状是「排了定时器但从来不触发」，所以框架在启动时就报错。
- outbox 是「状态落库之后还要做什么」的至少一次投递链，和状态分开存、应用完即删；重放是正常的，消费端必须幂等。

---

## 7. 推送

```csharp
// 单人：生成的强类型扩展（kind=push 才有）
await target.PushChatAsync(new ChatPush { Text = t, FromUid = uid }, ct);

// 按组广播：channel 是枚举，成员关系由 PushGroups 维护
pushBroadcaster.Broadcast(channel, MsgIds.ChatPush, new ChatPush { Text = t });
```

- 推送体是 push 类型消息，自动带 `Notify` 标志，不需要 `requestId`。
- `OnlineCount(channel)` 是当前组人数；单节点路由点对点投递。跨服只到「节点表 + 推送器」，**还没有跨服业务路由**（见 §13）。
- 推送失败与 handler 异常分开上报（`Session.PushError` / `HandlerError`），不要把推送失败算进业务错误率。
- 慢消费者不无限缓存：超预算的连接被断开并计入 `slow` 计数。

---

## 8. 热更与宿主自有服务

```csharp
server.AddModule(new HotEcho(increment: 3));                 // 模块
server.Services.Add(new AdminOps(server, tokens, clock));    // 宿主自有服务
```

- `server.Services.Add(...)` 里缺一个被 handler/模块构造参数点名的类型，**启动时就抛**，不会等到第一条消息。
- 热更模块的装载支持 Json / MessagePack，启动行 `[hot] demo.battle.v1 loaded (…)` 打出发送方式与时刻。
- 热更契约（哪些类型能出现在模块签名里、谁是 AOT 侧、替换时机）见 README「接 HybridCLR 的约束」，不要在这里自创规则。

---

## 9. 传输与安全

| 传输 | 开法 | 加密 | 备注 |
| --- | --- | --- | --- |
| TCP | `--serve`（默认） | `--tls` 本端 TLS | 生产主路 |
| WebSocket | `--serve --ws` | **不在本端做**，靠前置代理终止 | 代理把 `https://host/ws/` 转到 `http://127.0.0.1:N/ws/` |
| KCP | `--serve --kcp` | 无内建加密 | 放内网或 WireGuard 隧道，配 `--behind-encryption` |
| Composite | 代码里组合 | 取决于子传输 | 一个端口上同时接受多传输 |

规则：

1. **非环回明文监听拒绝启动**，必须 `--behind-encryption` 显式声明（`src/Apex.Core/Transport/PlaintextBinding.cs`）。这是「我不知道自己在裸奔」与「我知道，前面有代理」的区别。
2. `--tls` 与 `--ws`/`--kcp` 组合会**直接打印部署办法并退出 2**，不会半开。
3. 缺 `APEX_TLS_PFX` 时用临时开发证书，日志打 `sha256=` 指纹，客户端要 pin 就 pin 它。
4. 登录鉴权两条路：密码（PBKDF2，约 21 万轮）与票据（只验签，供重连省掉哈希）。**uid 只来自校验结果**，绝不拿 `req.Account` 当身份。
5. 令牌与恢复码用不同密钥派生：票据寿命上限 7 天，恢复码要活几年，混用会一起放松安全边界。

---

## 10. 持久化

```bash
dotnet run --project samples/Server.Host -- --serve \
  --mongo "mongodb://127.0.0.1:27017" --db apex
dotnet run --project samples/Server.Host -- --serve \
  --mysql "Server=127.0.0.1;Port=3307;Database=apex;User Id=apex;Password=…"
```

| 落地端 | 存档 | 定时器 | outbox | 审计 | 录像 | 备注 |
| --- | --- | --- | --- | --- | --- | --- |
| InMemory | ✅ | ✅ | ✅ | ✅ | ✅ | 重启即丢，仅开发 |
| MongoDB | ✅ | ✅ | ✅ | ✅ 只追加 | ✅ TTL 30 天 | 主推 |
| MySQL | ✅ | ✅ | ✅ | ✅ 只追加 | ✅ 无 TTL | 需外部定时 `PruneAsync` |

- **表不存在时的错误会出现在 Actor 提交路径上**，所以建表必须在装配期完成：Mongo `EnsureIndexesAsync`、MySQL `CreateSchemaAsync`。
- 结构变更统一登记进 `SchemaSetup.RunAsync`（按版本执行并记账），`APEX_SCHEMA=check|apply` 控制校验/执行。改了表结构不登记版本，线上第一次落库才会炸。
- 真库外面套一层 `ResilientStateRepository`（3 次尝试、连续 20 次失败熔断 2s）；内存仓储不套。启动行 `[persist] …` 会把它念出来。
- 每连接限流 `MessagesPerSecondPerConnection`（默认 100）由 `SERVE_RATE` 覆盖；量吞吐前先确认它不是 429 的来源。

### 10.1 备份与恢复

```bash
# 导出（备份的是「某个库」的事实，所以必须给 --mongo）
dotnet run --project samples/Server.Host -- --dump /tmp/apex.dump --mongo "$APEX_MONGO_URL" --db apex

# 只读检查
dotnet run --project samples/Server.Host -- --inspect /tmp/apex.dump

# 恢复：默认拒绝装进非空库
dotnet run --project samples/Server.Host -- --restore /tmp/apex.dump \
  --mongo "$APEX_MONGO_URL" --db apex_restore --restore-any-db
```

- 换库名装：`--restore-any-db`；覆盖非空库：`--restore-replace`（覆盖前自动做安全导出）。
- 恢复完起一次服，看启动行的 `[timers] 恢复 N 条` / `[outbox] 恢复 N 笔`：**为 0 而库里不空**，说明装错库或表名不对。
- 退出码 `2` = 拒绝执行（比如目标库非空又没给覆盖开关），不是一个可以忽略的警告。

---

## 11. 诊断、指标与停机

### 11.1 指标

`StatsReporter.FormatLine` 周期性打一行账（`HostOptions.StatsInterval`，默认 10s）：
`conn` / `accepted` / `overflow` / `unauth` / `rateLimited` / `slow` / `frames` / `bytesPerFrame`，
传了指标再追加去重计数 `dedupeDropped` / `dedupeEvicted` / `maxDedupeEntries`。
采样自己抛异常只丢那一行，不会把统计循环打死。
`/metrics` 出同一份（Prometheus 文本或 JSON），接 Prometheus 用注解：

```yaml
prometheus.io/scrape: "true"
prometheus.io/port: "8080"
prometheus.io/path: "/metrics?format=prometheus"
```

聚合必须是**有界**的：handler 按 MsgId、Actor 按种类，**绝不按 ActorId**——按玩家聚合等于按在线人数泄漏内存。

### 11.2 停机

```bash
./scripts/drain.sh      # 真进程、真 SIGTERM、真退出码
```

判据三条（脚本逐条断言）：摘流窗口内 `/healthz` 回 `503`、进程自行退出、**退出码是 0 而不是被信号打断的 143**。

生产时序：`DRAIN_GRACE_MS=5000` 观察窗 → 摘流（`/healthz` 503，readiness 失败，新连接不再进来）→ 10s 排空预算 → 退出。
`terminationGracePeriodSeconds` 必须 **大于「观察窗 + 排空预算」**，清单里给的是 `30`；低于 20s 会稳定出现「少量客户端连接被重置」。

k8s 清单里最重要的一条：**readiness 打 `/healthz`、liveness 打 TCP**。
liveness 也打 `/healthz` 的话，正常停机会被判成「进程死了」，kubelet 在排空途中 SIGKILL——于是「优雅停机」在集群上从未真正发生过。

---

## 12. 验证矩阵

`./scripts/verify.sh` 是**唯一完成判据**，八步串起来：

| # | 步骤 | 失败形状 |
| --- | --- | --- |
| 1 | `python3 tools/check_contract.py` | `APX0xx`、越段、重叠 |
| 2 | `python3 tools/check_arch.py` | 规则名 + 文件:行 |
| 3 | `dotnet build Apex.sln` | 编译错误 |
| 4 | tcp / ws / kcp 三传输自测 | PASS 条数不一致 |
| 5 | Mongo 探针（`--mongo-probe`） | 连接失败、并发丢写 |
| 6 | MySQL 探针（`--mysql-probe`） | 同上 |
| 7 | Redis 探针（`--redis-probe`） | 连接失败、Lua 脚本边界（占位/凭据/令牌桶） |
| 8 | 战斗基准（`--battle-bench`） | `mismatches != 0` |
| 9 | 黄金向量 diff | 有任何 diff |

```bash
./scripts/verify.sh >/tmp/v.log 2>&1; echo $?      # 不要用管道取退出码，那会变成 grep 的 0
grep -E '^==|^  FAIL' /tmp/v.log
```

注意：**两个 verify 并发会撞出假红**（固定的 3s 等待），判回归前先确认没有另一套自测在跑。

按改动范围选最小判据：

| 改了什么 | 至少跑 | 说明 |
| --- | --- | --- |
| 只改文档 | `check_contract.py` + `check_arch.py` | 并在汇报里写明没跑 verify 的理由 |
| 契约 / 生成器 | `check_contract.py` + build | 生成物不对时先看 `obj/generated` |
| handler / Actor | verify.sh | 三传输条数必须一致 |
| 仓储 | `verify_mongo.sh` + `verify_mysql.sh` | 真库才算证据 |
| 跨实例共享表 | `verify_redis.sh` + `--cross-node-stores-only` | 脚本靠 Lua，编译期看不到错 |
| 战斗 | `--battle-bench 20000 --battle-units 12` + 黄金向量 | 规则变 = 升 `BattleSetup.Version`，向量只追加 |

其余装置：

```bash
./scripts/soak.sh 120 8                 # 分钟级浸泡：容器/表会不会随请求数涨
./scripts/capacity.sh /tmp/capacity.md  # 容量基线（CAPACITY_CLIENTS / CAPACITY_SECONDS）
./scripts/bench-cardslg.sh --runs 5 --actors 2000 --rate 5000 --seconds 30
./scripts/bench-cardslg.sh --saturate --split --runs 3   # 容量判据用这一条（见 README 三档口径）
./scripts/mesh.sh                       # 两进程网格 + 双双优雅退出
./scripts/aot.sh                        # Native AOT 发布件跑同一套自测
./scripts/pack.sh 1.0.1                 # NuGet 包 + 用包冒烟编译
./scripts/image.sh                      # 镜像
```

数字怎么读（别当承诺）：容量表量的是**传输天花板**（空 handler、内存仓储、小包）；
卡牌+SLG 基准才是业务形状（100KB 状态、真 Mongo）。两者的差别极大，引用时必须带上机器、连接数、时长。

---

## 13. 部署

### 13.1 镜像

```bash
docker build -t apex-game:latest -f deploy/Dockerfile .
kubectl apply -f deploy/kubernetes/configmap.yaml
kubectl apply -f deploy/kubernetes/service.yaml
kubectl apply -f deploy/kubernetes/deployment.yaml
```

顺序不能反：**先建 Secret（§13.2）再 apply Deployment**，否则 Pod 会卡在 `CreateContainerConfigError`——`token-key` 是必需键，没有它容器起不来。

### 13.2 Secret（不要 commit 真实值）

```bash
kubectl create secret generic apex-game-secrets \
  --from-literal=token-key="$(openssl rand -base64 32)" \
  --from-literal=mesh-secret="$(openssl rand -base64 32)" \
  --dry-run=client -o yaml | kubectl apply -f -
```

用 base64 而不是十六进制：长度自校验（解码后必须 ≥ 32 字节），少打一位会当场报错。
密钥**只经 Secret 注入**，不写 ConfigMap、不写命令行参数——命令行会出现在 `ps`、容器 spec 和 CI 日志里。

### 13.3 清单里那些不是「风格」的值

| 项 | 值 | 为什么 |
| --- | --- | --- |
| `replicas` | `2` | 单副本时任何滚动发布都是一次完全停机 |
| `maxUnavailable/maxSurge` | `0/1` | 先起新的再停旧的，容量不掉 |
| `terminationGracePeriodSeconds` | `30` | 观察窗 + 排空预算 + 余量 |
| readiness | `GET /healthz`，`periodSeconds: 2` | 摘流唯一机制；周期决定「连上就被重置」的窗口 |
| liveness | `tcpSocket: 7101` | 见 §11.2，打 `/healthz` 会让优雅停机失效 |
| `HEALTHZ_ADDR` | `any` | 不设则 kubelet 连不上 Pod IP，表现为反复重启 |
| `readOnlyRootFilesystem` + `/tmp` emptyDir | — | 进程被拿下后改不了自己的二进制 |
| 内存 limit | `2Gi` | 必须高于稳态 RSS（2000 Actor / 100KB 状态实测 739MB） |

### 13.4 当前能力边界（别按它规划集群）

**多实例部署当前不支持**：清单是单实例模板，跨服网格只到「节点表 + 推送器」。
上线前还要补的：证书获取/轮换与代理模板、外部账号体系对接（`SignedToken` 只验签与有效期）。
`README.md` 的「上生产前要补的清单」是权威列表。

---

## 14. 故障排查

### 14.1 构建与自测

| 现象 | 原因 | 处理 |
| --- | --- | --- |
| `CS0121` 二义性 | 生成器挂了两次 | Analyzer 只挂在 `samples/Demo.Server.csproj` |
| `NETSDK1207` | 用了全局 `-p:PublishAot=true` | 用 `./scripts/aot.sh` 或 `-p:ApexPublishAot=true` |
| 自测条数比上次少 | 用例没挂进 `RunAsync`，或条件跳过 | 对比 `grep -c '^  PASS'`，找没挂的 `await XxxAsync();` |
| tcp/ws/kcp 条数不一致 | 传输实现回归 | 单独跑 `-- --ws` 看第一条 FAIL |
| verify 假红 | 两个 verify 并发 | 串行重跑 |

### 14.2 连接与鉴权

| 现象 | 可能原因 |
| --- | --- |
| `connection refused` | 服务没起、端口从 `listening` 行解析错了、`--port 0` 时没读日志 |
| 连上就被断开 | 超过 `MAX_UNAUTH` 未认证名额；或同一 uid 二次登录把旧连接踢了 |
| `401` / `1001` | 未登录就发业务消息；`AnonymousMsgIds` 漏了登录前消息 |
| `403` | 权限没配：`MessagePermissions` 未命中 = 谁都发不了（不是「都能发」） |
| `426`（升级） | 客户端 `protocol_version` 低于服务端要求 |
| `429` | 每连接限流：`SERVE_RATE` / `MessagesPerSecondPerConnection` |
| 登录一直失败 | 账号表里没有该账号（`SERVE_ACCOUNTS`）或密码校验器没注入 |

### 14.3 运行与部署

| 现象 | 原因 |
| --- | --- |
| 启动即退出 2 | 非环回明文监听（补 `--behind-encryption`）或 `--tls` + `--ws/--kcp` 组合 |
| 容器里探针一直失败 | `HEALTHZ_ADDR` 没设 `any` |
| 滚动发布时客户端被重置 | `terminationGracePeriodSeconds` 小于观察窗+排空，或 `DRAIN_GRACE_MS=0` |
| 重启后全员重登 | 没注入 `APEX_TOKEN_KEY`（日志会念 `签名密钥是进程内随机`） |
| 数据在丢但日志正常 | `PersistError` 没接宿主出口 |
| 恢复后定时器为 0 | 装错库/表名，或 `timer-recovery-limit` 被设小 |
| Mongo/MySQL 探针失败 | 服务没起、URL 缺 `authSource`、表/索引没建（`APEX_SCHEMA=apply`） |

### 14.4 编辑器里的「红」

`obj/generated` 是构建产物：**新克隆的仓库在第一次 build 之前，IDE 会报 `MsgIds` 不存在**。
先 build 一次再看波浪线；仍然红就重启语言服务，别去改生成器。

---

## 15. 和 AI 代理一起干活

本仓库是「代理优先」的：规则文件就是判据，不是建议。

- 入口链：`AGENTS.md` → `docs/mozi/AGENTS.md` → `docs/mozi/local/{USER,MEMORY,ARCHITECTURE,LESSONS}.md`。
  `LESSONS.md` 里是真实踩过的错，效力高于默认习惯。
- 代理规格：`harness/agents/apex-coder.md`（实现者）、`harness/skills/mozi-apex.md`（框架落点与判据）。
- 门禁脚本就是判据：`tools/check_arch.py`（Core 禁第三方仓储依赖；禁 `Channel.CreateUnbounded`；时间只走 `IClock`，禁 `DateTime.UtcNow` / `Stopwatch.GetTimestamp` / `Environment.TickCount` / `TimeProvider`；禁 `Assembly.GetTypes` / `Activator.CreateInstance`；禁裸 `Socket` / `TcpClient`（传输层与压测客户端除外）；`Players.Bind/Unbind` 只许在 `ServerHost.cs`）、`tools/check_contract.py`。
- 决策记录：`docs/mozi/agent-notes/`（`implemented/{class}/yyyy-mm-dd-topic.md`），改对外契约/持久化格式/安全规则时要写一份。

给代理的任务最好带齐五样：目标、可判定的完成判据、想看的证据、已知信息、真实约束（「先复现」「别改代码」「零行为变化」）。

---

## 16. 一页索引

| 想深入 | 去哪 |
| --- | --- |
| 为什么这么分层、借了 Fantasy 什么 | `README.md` |
| 契约/生成器细节 | `src/Apex.SourceGenerator/README.md`、`src/Apex.Protobuf/README.md` |
| 进程外壳与探针 | `src/Apex.Hosting/README.md` |
| Core 原语 | `src/Apex.Core/README.md` |
| 仓储与表结构 | `src/Apex.Persistence.Mongo/README.md`、`src/Apex.Persistence.MySql/README.md` |
| KCP / 传输 | `src/Apex.Transport.Kcp/README.md` |
| 战斗内核 | `src/NextBattle.Core/README.md` |
| 观测 | `src/Apex.Diagnostics/README.md` |
| 部署 | `deploy/README.md` |
| 代理规则与教训 | `docs/mozi/AGENTS.md`、`docs/mozi/local/LESSONS.md` |
