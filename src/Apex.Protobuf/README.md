# Apex.Protobuf

protobuf 适配器：把 `Google.Protobuf` 挂到 `Apex.Core` 的 `SerializerRegistry` 上。
**只负责 Payload 的「对象 ↔ 字节」**——信封、路由、RPC 全在 Core 里，所以生成出来的 `.proto` 类
不需要实现任何框架接口，也不需要 partial 补丁。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`、`Google.Protobuf 3.28.3`
- 规模：1 个 `.cs` / 约 27 行

## 对外契约

```csharp
registry.RegisterProto<LoginReq>(MsgIds.LoginReq, LoginReq.Parser);
```

`RegisterProto<T>(this SerializerRegistry, int msgId, MessageParser<T> parser, string moduleId = "aot")`：
内部落成 `write: msg => msg.ToByteArray()`、`read: parser.ParseFrom(new ReadOnlySequence<byte>(payload))`。

- `moduleId` 是热更反注册用的键；默认 `"aot"` 表示随 AOT 一起编进去。
- 注册由生成的 `ProtoRegistry.g.cs` 调用，业务侧通常不需要手写这一行。

## 不变量 / 约束

- **框架不认识 protobuf**：`IMessageSerializer` 只有 `Serialize(int msgId, object)` / `Deserialize(int msgId, ReadOnlyMemory<byte>)`。
  protobuf / MessagePack / JSON 各写一个适配器即可整体替换，不需要改 `ServerHost`。
- **必须走 `MessageParser<T>.ParseFrom`**，不能用反射式 `Activator.CreateInstance` —— 后者在 AOT 下直接失败，
  也违反 `tools/check_arch.py` 规则 5（零反射）。
- 序列化器注册表本身住在 `Apex.Core/Protocol/IMessageSerializer.cs`；这个工程只加不依赖 Core 之外的东西。

## 验证

```bash
dotnet build Apex.sln
dotnet run --project samples/Server.Host        # SelfTestContract：生成物里的注册项与契约一一对应
./scripts/aot.sh                                # AOT 发布后跑自测，验证剪裁没剪掉 protobuf 消息类
```
