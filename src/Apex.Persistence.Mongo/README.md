# Apex.Persistence.Mongo

MongoDB 适配器：状态（整份 + 分区）、outbox、定时器、审计、战斗录像。
框架只定义了契约（`Apex.Core/Persistence/`），实现全部在这里。

- 目标框架：`net10.0`
- 依赖：`Apex.Core`、`NextBattle.Core`（录像复用了战斗模型）、`MongoDB.Driver 3.14.1`
- 规模：7 个 `.cs` / 约 1404 行

## 目录

| 文件 | 职责 |
| --- | --- |
| `MongoStateRepository.cs` | `IStateRepository<TState>` + `IAtomicListAppend`；`MongoOptions`、`StateDocument<TState>` |
| `MongoPartitionedStateRepository.cs` | 按分区落库：一条文档 = 一个分区，`_id = "{状态键}#{分区名}"` |
| `MongoOutboxStore.cs` | `IOutboxStore`：`_id` 与 `OpId` 的字符串形式一致；另存 owner 便于按属主扫 |
| `MongoTimerStore.cs` | `ITimerStore`：独立集合（与状态的写频率差两个数量级） |
| `MongoAuditSink.cs` | `IAuditSink`：只追加，`_id` 交给驱动生成 |
| `MongoBattleRecordingSink.cs` | `IBattleRecordingSink`：战斗录像 |
| `MongoAotGuard.cs` | Native AOT 下拒绝启动的唯一判定点（两个仓储构造函数都调它） |

## 对外契约

- `MongoOptions`：`ConnectionString`、`Database`、`CollectionPrefix = "actor_state"`、
  `OperationTimeout = 5s`、`MaxConnectionPoolSize = 100`。
- 集合命名：整份状态 = `{CollectionPrefix}_{typeof(TState).Name.ToLowerInvariant()}`（默认前缀 `actor_state`）；
  分区 = `{CollectionPrefix}_{kind}`；其余四类各自一个集合，默认 `actor_outbox` / `actor_timers` / `audit_log` / `battle_recordings`。
- `MongoPartitionedStateRepository<TState> : IPartitionedStateBatchWriter<TState>`：
  **一份状态的一个分区 = 一条文档**。不把分区塞进整份文档的子文档里——那样一次 `ReplaceOne` 仍要把整份
  143KB 发出去，拆文档只是换了排版；要真省掉「改 8 个字节搬 143KB」，被改的部分必须成为独立的写入单位。
- **版本号是状态级而不是分区级**：防的是「实例被换掉、旧实例还在写」的分裂脑。干净分区不推版本。

## 不变量 / 约束

- **Native AOT 下必须拒绝启动**。实测（osx-arm64 / 驱动 3.14.1 / ILC 8.0.27）两种结局都不能接受：
  不裁剪时启动就炸 `MissingMethodException: No suitable constructor found for serializer type:
  'MongoDB.Bson.Serialization.Serializers.StringSerializer'`；把 `MongoDB.Bson`/`MongoDB.Driver`
  声明成 `TrimmerRootAssembly` 之后崩得更少但错得更狠——静默丢字段。所以「AOT + Mongo」是互斥的，
  见 `docs/mozi/agent-notes/implemented/architecture/2026-11-23-aot-and-mongo-are-mutually-exclusive.md`。
- **`OperationTimeout` 不可省**：没有它，驱动等集群选主时会一直挂着，Actor 的落库永远不返回。
- **连接池上限不要指望靠抬值解决**：上千个 Actor 同一轮 flush 时实测 2000 Actor 就会
  `MongoWaitQueueFullException`（队列溢满，那一轮状态没落库）。真正的解法是跨 Actor 合批（`StateWriteBatcher`），
  抬池只能缓解。
- 状态必须能当 BSON 存：POCO 里的 `Dictionary<int, T>` 落不了 BSON（键必须是 string），
  用 `List<KeyValuePair<,>>` 或 string 键——`SelfTestPersist` 守这条。
- 分区名受 `StatePartition` 字符集限制（无 `#`、无大写），因为 `_id` 是拼出来的。
- 批量写用 `IsOrdered = false`：允许部分成功，冲突靠「这一行没改动」表达，然后整份状态按冲突重读。

## 验证

```bash
./scripts/verify_mongo.sh mongodb://127.0.0.1:27017   # 只在 apex_probe 库里读写，前后 drop
dotnet run --project samples/Server.Host -- --mongo mongodb://127.0.0.1:27017
dotnet run --project samples/Server.Host -- --mongo-cancellation-only
dotnet run --project samples/Server.Host              # SelfTestPersist / PartitionContract / Outbox / WriteBatch
```

`scripts/verify.sh` 第 5 步跑这套；CI 下不许 skip，除非显式 `APEX_MONGO_ALLOW_SKIP=1`。
