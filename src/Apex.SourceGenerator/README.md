# Apex.SourceGenerator

把「运行期反射」搬到编译期的那个分析器。它读契约文件（`proto/msg_id.json` + `proto/*.proto` + `proto/topology.json`），
产出 7 个 `.g.cs`，让 `ServerHost` 在启动时既不用扫描程序集、也不用构造 `Type`。

- 目标框架：`netstandard2.0`（分析器只能是它）
- 依赖：`Microsoft.CodeAnalysis.CSharp 4.8.0`、`System.Collections.Immutable 8.0.0`（均 `PrivateAssets=all`）
- **不引用 `Apex.Core`**：只按符号名字识别 `MessageHandlerBase<,>` 等，避免「生成器与框架互相引用」的鸡生蛋问题
- 规模：6 个 `.cs` / 约 1383 行

## 目录

| 文件 | 职责 |
| --- | --- |
| `ApexGenerator.cs` | `IIncrementalGenerator` 入口；收集 `AdditionalFiles`，串起三个 Spec 与发射 |
| `ContractSpec.cs` | 解析号表与 proto：编号 + 角色（`rpc_req`/`rpc_resp`/`notify`/`push`/`internal`）+ `csharp_namespace` + 号段 + DTO 清单 |
| `TopologySpec.cs` | 解析 `topology.json`：`kind → zone/node` 归属与 `local` 身份 |
| `CtorReader.cs` | 读 handler 构造参数类型，产出 DI 注册代码所需的依赖表 |
| `CodeEmitter.cs` | 发射 7 个源文件（见下） |
| `Diagnostics.cs` | `APX000`–`APX021` 全部诊断号与文案 |

## 产物

`CodeEmitter` 通过 `AddSource(ctx, hint, SourceText.From(content, Encoding.UTF8))` 生成：

| 文件 | 内容 |
| --- | --- |
| `MsgIds.g.cs` | 消息号常量，按号段分 `constants_namespace` |
| `Topology.g.cs` | `Topology.ZoneOfKind` / `NodeOfKind` / `IsLocalKind` / `LocalZone` / `LocalNode` |
| `MsgMeta.g.cs` | 每个 MsgId 的 kind、方向、`ResponseOf`、`quota`、权限 |
| `ProtoRegistry.g.cs` | proto 消息 ↔ 序列化器登记（AOT 友好，无反射） |
| `SessionMessageExtensions.g.cs` | 按 MsgId 生成的强类型 Send/Rpc 扩展方法 |
| `HandlerRegistration.g.cs` | handler 注册 + 依赖注入（构造参数按类型取服务） |
| `HotReloadModules.g.cs` | 热更模块清单与其无参构造校验 |

## 诊断（合同违规就是编译错误）

| 号 | 含义 |
| --- | --- |
| `APX000` | 契约文件缺失（`AdditionalFiles` 没接上） |
| `APX001` | 号表里的条目缺 `kind` 声明 |
| `APX002` | proto 消息缺 `MsgId` |
| `APX003` | `MsgId` 指向不存在的消息 |
| `APX004` | `MsgId` 重复 |
| `APX005` | `rpc_req` 的响应配对无效（缺 `resp` / 指向不存在的号 / 指向的 kind 不是 `rpc_resp`） |
| `APX006` | handler 的 MsgId 未登记在契约里 |
| `APX007` | handler 没继承 `MessageHandlerBase<...>` |
| `APX008` | handler 的 `TReq`/`TResp` 与契约不符 |
| `APX010` | 同一 MsgId 被两个 handler 标注 |
| `APX011` | handler 未 `sealed`（warning） |
| `APX012` | 热更模块的构造不可用（缺无参构造） |
| `APX013` | 拓扑配置无效（同一 kind 归属两处、块嵌套） |
| `APX014` | MsgId 不在任何号段内 |
| `APX015` | 号段重叠 |
| `APX016` | message 名重复 |
| `APX017` | proto 缺 `csharp_namespace` |
| `APX018` | 号表里**不该**有 `csharp_namespace` |
| `APX019` | DTO 清单里的消息不该有编号 |
| `APX020` | DTO 清单指向不存在的消息 |
| `APX021` | handler 的构造不可用（参数类型拿不到） |

## 不变量 / 约束

- **编号只在 `msg_id.json`**，proto 只描述形状与 `csharp_namespace`；注释不参与解析。DTO 落点看 proto 的
  `option csharp_namespace`，`MsgIds` 落点看号表的 `constants_namespace`——两者是不同文件里的不同字段，
  改名时必须一起改，漏一处生成器就静默识别不到任何 handler。
- **拓扑是编译期常量**：`topology.json` 的块不能嵌套，一个 kind 只能归属一处（重复即 `APX013`）。
- 增量生成：所有 Spec 走 `IIncrementalGenerator` 的可比较模型，改一个 proto 不该重跑全部发射。
- 生成器不读文件系统、不读环境变量；全部输入来自 `AdditionalFiles`。

## 验证

```bash
python3 tools/test_check_contract.py     # 契约校验器自身的用例
python3 tools/check_contract.py          # 号表/proto 一致性
dotnet build Apex.sln                    # 分析器随构建运行，APX 违规即失败
dotnet run --project samples/Server.Host # SelfTestContract 断言生成物与契约一致
```

`tests/Apex.SelfTest/SelfTestContract.cs` 在运行期对生成物做交叉校验（MsgId ↔ kind ↔ handler 一一对应）。
