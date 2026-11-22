# AOT 与 MongoDB 二选一：宁可在启动时拒绝，也不能静默写空文档

- 日期：2026-11-23
- 状态：implemented

## 决定

`MongoStateRepository<TState>` 在构造时检查 `RuntimeFeature.IsDynamicCodeSupported`：为 `false`
（Native AOT）就抛 `PlatformNotSupportedException`，一句话说清「MongoDB 存储在 Native AOT 下不可用」。

支持的组合固定为两条，各自的判据都已存在：

| 组合 | 判据 |
| --- | --- |
| JIT 发布 + MongoDB | `scripts/verify.sh` 第 5 步（真 mongod）/ `--mongo-probe` |
| Native AOT + 内存仓储 | `scripts/aot.sh`（发布 + 同一套 345 条断言） |
| Native AOT + MongoDB | `scripts/aot.sh` 末段：必须以非 0 退出，**且理由是上面那句话** |

## 为什么

`MongoDB.Driver` / `MongoDB.Bson` 的 BSON 映射是反射式的：`BsonClassMap.AutoMap()` 用反射读成员，
序列化器（如 `StringSerializer`）也是靠反射构造的。裁剪之后这两件事各自坏在不同的地方，
而且**两种坏法互相掩盖**——实测（osx-arm64 / 驱动 3.14.1 / ILC 8.0.27）：

1. **不裁剪驱动**：启动即炸，是好的那种失败。

   ```text
   System.MissingMethodException: No suitable constructor found for serializer type:
     'MongoDB.Bson.Serialization.Serializers.StringSerializer'.
      at BsonMemberMap.GetSerializer() → StringObjectIdIdGeneratorConvention.PostProcess
      → BsonClassMap.AutoMapClass → MongoCollectionImpl..ctor
   ```

2. **把 `MongoDB.Bson` / `MongoDB.Driver` 声明成 `TrimmerRootAssembly`**：崩得少了，但错得更狠。
   应用侧 POCO 的属性元数据仍被裁掉，`BsonClassMap.AutoMap()` 映射到 **0 个成员**，
   写入只落一个驱动自动生成的 ObjectId。直查库取证（`/tmp/dumpdoc`，一次性 dotnet 项目）：

   ```text
   collection: actor_state_playerstate
     { "_id" : { "$oid" : "6b031af04d60a3cbc8310224" } }
   ```

   `state/version/updatedAt` 全丢，读回来是 `null`，同键重复插入也不撞 `_id` 唯一索引。
   **这是静默丢数据，而且是在经济写入路径上。**

3. **再用 `[DynamicallyAccessedMembers]` 补应用侧元数据**：`GetProperties()` 恢复到 4 个成员、
   `AutoMap` 也能映射了，但驱动自己的序列化器构造函数仍被裁掉，于是回到第 1 种的
   `MissingMethodException`。也就是说：保住应用侧元数据就把驱动的缺口暴露出来，
   保住驱动就把自己掩盖过去——没有一个旋钮能同时满足两边。

隔离实验（`/tmp/aotbson`，与仓库无关的最小复现：一个泛型 `Doc<T>` 加 `[BsonId]/[BsonElement]`）：
JIT 下 `AutoMap 成员数 = 4`、序列化完整；同一程序 AOT 发布后 `AutoMap 成员数 = 0`、`序列化 = { }`。

判据为什么要求「必须以这句话退出」而不是「必须报错」：裁剪策略一变，退出码还会是非 0
（比如又炸成 `MissingMethodException`），但那时错的是别的东西；更坏的情况是它某天能跑了——
那正说明第 2 种静默丢数据的路径回来了。所以这条检查盯的是**拒绝的理由**。

## 放弃的备选

- **让 AOT 支持 Mongo**：要么写自定义 `IBsonSerializer<T>`（等于把驱动的映射层重写一遍，
  并跟着驱动的每次升级维护），要么换驱动。收益是「少一种发布组合」，代价是长期维护面。
  在这个项目里 AOT 的价值主要是 Unity/IL2CPP 侧与冷启动，不需要背 Mongo。放弃。
- **AOT 时退回内存仓储、只打一行警告**：这是最坏的选择——进程起来了、跑通了自测、
  数据却没有落库，只有在重启之后才会发现状态全丢。放弃。
- **只在 README 写一句「AOT 下别用 Mongo」**：没有信号。`scripts/aot.sh` 里的判据是执行者，
  文档不是。放弃。
- **在 `Create(MongoOptions)` 里拒、不构造函数里拒**：`Create` 只是组合根之一，
  测试与自测里有直接 `new MongoStateRepository<T>(database)` 的路径（`SelfTestMongoCancellation`）。
  构造函数是唯一必经之地。放弃。

## 未覆盖

- IL2CPP（Unity 客户端侧）产物未验；Linux x64 交叉发布只验了「能发布」，没验运行时。
- 仓库若将来真的需要「AOT + 持久化」，方向是换一个 AOT 友好的存储（或手写映射层），
  而不是在这里加裁剪配置。
