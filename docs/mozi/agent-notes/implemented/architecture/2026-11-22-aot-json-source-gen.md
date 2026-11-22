# Native AOT 是受支持的发布目标，代价是 JSON 必须走 source-gen

- 日期：2026-11-22
- 状态：implemented

## 决定

`samples/Server.Host` 可以用 `./scripts/aot.sh` 发布成 Native AOT 单文件，并跑同一套自测（现在 345 条）。
为了让这件事成立，仓库接受两条约束：

1. **凡是被 JSON 序列化的类型，必须在 `samples/Server.Host/DemoJson.cs` 的 source-gen 上下文里登记。**
2. **`InMemoryStateRepository<TState>` 在 AOT 宿主里必须拿到 `JsonTypeInfo<TState>`**
   （构造参数或静态 `DefaultTypeInfo`；样例在 `Program.Main` 第一行赋值）。

判据是 `./scripts/aot.sh`（发布 + 跑自测），不是 `dotnet build`。

## 为什么

Native AOT 会把反射式 `System.Text.Json` 关掉（`JsonSerializerIsReflectionEnabledByDefault=false`）。
实测（AOT 发布件第一次运行）：

```text
[actor player:22473] InvalidOperationException: Reflection-based serialization has been disabled for this application.
[error] InvalidOperationException: Actor player:22473 提交失败，内存与库可能已不一致，已停止服务（等待从库重载）
Unhandled Exception: System.OperationCanceledException: The operation was canceled.
   at NexTs.Demo.Program.<Main>(String[] args)
```

失败方式值得记下来：它不是「启动时说一句不支持」，而是在**每一次 Actor 提交**上抛，
然后 Actor 逐个停机、请求挂到取消，最后以一个和原因无关的 `OperationCanceledException` 打穿进程。
只看退出码会以为是取消逻辑的问题。

`InMemoryStateRepository` 之所以走 JSON，是因为它要把状态序列化成字节来模拟「落库是拷贝」——
不做拷贝的话，Actor 之后改内存会污染已持久化快照，那些「提交失败就没有落库」的判据全部失效。
所以不能靠「AOT 下干脆不拷贝」绕开。

## 放弃的备选

- **把 `JsonSerializerIsReflectionEnabledByDefault` 打开**：编译能过，运行仍然炸（裁剪后没有元数据），
  只是把错误从「明确的一句」变成随类型不同而不同的失败。放弃。
- **换成 `JsonSerializerOptions` 加自定义 resolver**：仍然需要在某处知道闭类型，等于换了个地方登记，
  还要多一层间接；`JsonTypeInfo<T>` 就是 .NET 给的现成抽象。放弃。
- **给每个状态类型实现 `ICloneable` 做深拷贝**：不依赖 JSON，但把一个存储实现的选择扩散到每个领域类型上，
  而且 protobuf 契约类型也得跟着实现。放弃。
- **要求所有调用点显式传 `JsonTypeInfo`**（30 多处 `new InMemoryStateRepository<PlayerState>()`）：
  调用点噪声大，且新增自测时容易漏；静态 `DefaultTypeInfo` + 惰性解析让「进程级设置一次」够用。
  代价是 Core 里多了一个静态可变属性——写在这里是为了它不被当成随手可改的配置。

## 未覆盖

- MongoDB 存储在 AOT 下**不可用**，这是另一条决定，见
  `2026-11-23-aot-and-mongo-are-mutually-exclusive.md`（不是「未验」，是已定性：会出现静默丢数据，
  现在由 `MongoStateRepository` 在启动时拒跑）。
- IL2CPP（Unity 客户端侧）产物未验。
