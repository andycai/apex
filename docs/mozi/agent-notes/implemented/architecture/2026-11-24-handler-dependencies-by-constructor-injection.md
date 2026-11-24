# Agent Note: handler 与热更模块的依赖改由构造参数显式注入

Status: implemented

## 问题

handler 与热更模块原先无参构造，需要 `ActorSystem`、`PlayerSessionRegistry`、`IClock`、登录完成动作时，只能从 `Session.Server`（`ServerHost`）上现摸。这条后门有三个后果：依赖不出现在签名里，读代码与读编译错误都看不出某个 handler 到底要什么；`Session` 因此被 `ServerHost` 反向污染，任何持有 `Session` 的人都能顺手拿到整台服务器；宿主想替换实现（换桩、加装饰）也没有缝，只能改持有 `Session` 的每一处调用。

## 决策

handler 与 `IHotReloadModule` 的依赖由**构造参数**声明，源生成器在装配期从服务表按参数**类型**取实例填进去。

`NexTs.Core/Server/ServerServices.cs` 是唯一的服务表：`Add<T>(T) where T : class` 后写覆盖先写，`Require<T>()` 缺失时抛 `InvalidOperationException`（消息带缺失类型的全名与登记命令），`GetOptional<T>()` 缺失返回 `null`。`ServerHost` 在构造里登记自己已有的部件——`ServerOptions`、`IClock`、`PlayerSessionRegistry`、`MessageRouter`、`SerializerRegistry`、`HotReloadHost`、`ISessionAuthenticator`（`ServerHost` 自身实现），`ActorSystem` 与 `PlayerOwnershipRegistry` 仅在配了 `ActorFactory` / 开启所有权时登记。**不登记 `ServerHost` 自己**，否则等于把旧后门换个门牌重开。

`Session.Server` 降为 `internal`，只留给框架内部回填 RPC 响应用；登录完成动作改由 `ISessionAuthenticator.CompleteLogin(Session, long)` 提供，handler 拿接口而不拿宿主。

生成物形态据此改变（`NexTs.SourceGenerator/CodeEmitter.cs`）：`RegisterGenerated` 的接收者是 `ServerHost` 而不是 `MessageRouter`（内部先取 `server.Router` 与 `server.Services`），`HotReloadModules.CreateAll` 接收 `ServerServices`。参数类型由 `CtorReader.Read` 解析，`T` 生成 `services.Require<T>()`、`T?` 生成 `services.GetOptional<T>()`。构造不可用（0 个或多个 public 构造、参数类型是 `ServerHost`/`Session`/`IConnection`/`ServerServices`）时不生成注册代码，改报 `NXT021 HandlerCtorInvalid` / `NXT012 ModuleNoCtor`。

`HotReloadContext.Server` 同步降为 `internal`：模块通过 `ctx.Router`/`ctx.Serializers`/`ctx.Middlewares` 注册东西，依赖走构造参数。

## 曾考虑的替代方案

**保留 `session.Server`，只加一层宿主自查。** 依赖仍然不在签名里，读代码看不出 handler 要什么，也换不了实现；只把问题从「能摸到」变成「摸了会被告状」。

**引入完整 DI 容器（Microsoft.Extensions.DependencyInjection）。** 要多一个包依赖与一套生命周期语义（作用域、释放顺序），而这里只需要「按类型取唯一实例」；`ServerServices` 约 60 行就够，且释放顺序仍由 `ServerHost` 掌控。

**按参数名匹配服务、或允许字段/属性注入。** 参数名是字符串，改名即静默改变行为；字段属性注入绕开构造函数，等于把后门从 `session.Server` 挪到 `[Inject]` 上。

**把 `ServerHost` 也登记进服务表，求「兼容旧写法」。** 后门原样保留，改造目的落空。

## 后果

缺依赖从「第一条消息进来才 NRE」提前到「组装期抛异常并点名类型」，代价是宿主必须保证 `server.Services.Add(...)` 在 `RegisterGenerated()` / `LoadModules()` 之前执行（`ServerHost` 构造内登记的部件不受影响）。

handler 的构造签名成为对外契约的一部分：新增依赖 = 改构造函数，宿主必须提供；`T?` 是唯一的可选形式。把 `ServerServices` 本身当依赖同样被 `NXT021` 拒绝——否则 handler 能在运行期任意 `Require<T>`，构造签名重新失去意义。生成器对非法参数（`Session`/`ServerHost`/`IConnection`/`ServerServices`）报 `NXT021` 并跳过注册，构建期就挡住「换个门牌走后门」。

`ServerServices` 只接纳引用类型，值类型依赖（如自定义结构体时钟）需装箱或改为接口。注册键是 `Add<T>` 的**静态类型**：handler 声明 `IClock` 就必须 `Add<IClock>(实例)`，写成 `Add(new SystemClock())` 会注册到具体类型上，取不到——错误消息会点名缺的是 `IClock`，但这条约定靠自觉，编译器管不了。

正式回归由 `./scripts/verify.sh` 执行，其中第 4 步三传输各跑 `samples/Server.Host` 自测；注入相关的断言在 `SelfTestInjection.cs` 与主流程 `[67]` 用例：服务表同实例/后写覆盖、缺必需依赖抛错并点名、可选依赖缺失得 `null`、空表上 `HotReloadModules.CreateAll` 组装期失败、注入的 `HotEcho(3)` 参与 `HotPing 5 → 8` 的热更回包。
