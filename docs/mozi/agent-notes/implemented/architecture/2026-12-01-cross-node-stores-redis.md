# 跨实例共享表：去重 / 分布 / 配额可选换成 Redis

- 状态：implemented（2026-12-01）
- 类别：architecture
- 相关：`2026-11-27-cross-node-login-claim.md`（账号级归属权威，这里的三张表都不替代它）、`2026-11-21-dedupe-key-by-request-id.md`（去重键的来历）

## 问题

三张表原来是进程内对象，多实例部署时它们各自为政：

- **去重**：客户端重发落到另一台机器，对方的内存表不知道，同一次扣币执行两次。落库层的
  幂等账本（`MongoProbe` 验过）护住的是「写」，不是「执行」。
- **分布**：`PlayerSessionRegistry` 是进程内 uid → 会话表，没有「这个玩家现在挂在哪台机器」的
  可查询答案，运维排查跨服问题只能逐台翻日志。
- **配额**：每会话令牌桶，多实例下同一个玩家连两台机器就拿到两倍额度。

`03-cross-server.md` 的 #10 把这三件事列为「只有真正多 gate 时才做」的条件项。

## 决策

把三张表抽成三个接口（`Apex.Core/Sessions/CrossNodeStores.cs`：`IPlayerDedupeStore` /
`IPlayerBindingStore` / `IQuotaStore`），并提供一份 Redis 实现（`src/Apex.Persistence.Redis`）。
**进程内实现仍是默认，`--redis` 才启用共享表**——单机部署一行都不用开，`Apex.Core` 依旧零依赖
（`StackExchange.Redis` 只出现在新工程里，`check_arch.py` 的包白名单与 Core 的 using 规则各加了它）。

四条配套约束：

1. **去重按幂等键分叉，不按连接。** 带 `IdemToken` 的请求走共享表（键 `(Uid, MsgId, IdemToken)`），
   不带的仍走本地表：`(Uid, ConnectionId, MsgId, RequestId)` 本来就是同一条连接上的字节拷贝，
   跨机器没有意义，硬塞进 Redis 只是多一次往返。
2. **占位的人才有权完成或释放。** `TryBeginAsync` 返回 `DedupeSlot(IsFirst, Lease, Frame)`，
   之后 `CompleteAsync`/`ForgetAsync` 必须带同一个 `lease`（Lua 里比对，不匹配就什么都不做）。
   否则一个慢请求会把别人的结果覆盖成自己的，或者替别人把占位放掉。
3. **两种故障姿态故意相反。** 去重表不可用 → **拒绝执行**并回 503（退回本地等于把跨节点保护关掉，
   症状是双倍发币）；配额表不可用 → **放行**（把限流组件故障升级成全站 429，比短暂超发更坏）。
   两者都打 `Notice`，都不静默。
4. **分布表是观测，不是权威。** 归属仍由共享库里的 `LoginClaim` 判定；分布表带 TTL、
   解绑按「当前连接号」比对（旧连接的晚到解绑不能把新连接摘掉），只回答「可能在谁那儿」。

## 曾考虑的替代方案

- **直接用 Redis 客户端散落在 `ServerHost` 里**：`Apex.Core` 就多了一个外部依赖，而 AOT/裁剪与
  包白名单都是按「Core 零依赖」立的规矩。放在 `src/Apex.Persistence.Redis` 里，Core 只认接口。
- **去重也用 `(Uid, ConnectionId, MsgId, RequestId)` 当共享键**：跨机器重连后 ConnectionId 与
  RequestId 都会变，等于没去重。保持「有幂等键才共享」。
- **去掉 `MsgId`，只用 `(Uid, IdemToken)`**：`03-cross-server.md` 原文这么写，实现时发现复用 token
  会拿到上一条消息的缓存响应（见 `2026-11-21-dedupe-key-by-request-id.md`），所以键里留着 `MsgId`。
- **配额表故障时退回本地桶**：本地桶在多实例下本来就是错的答案，但「用错的答案」比「完全不限流」
  更接近原意。放弃了——退回本地会让故障期间的行为随实例数漂移，没法解释也没法测；放行至少是一个
  说得清的口径。
- **分布表加 SessionId**：`PlayerBinding` 最初带 `SessionId`，后来删掉。会话标识在跨实例时不可比
  （每台机器各自编号），留着只会诱使别人拿它做归属判断。

## 已知缺口

- **没有按 uid 的一致性哈希路由。** 共享去重表只保证「同一幂等键不执行两次」，不会把同一玩家的
  两次请求送到同一台机器。跨实例寻址仍是 README「没做到的」清单里的第一条。
- **Lua 脚本的并发边界靠真 Redis 验**，自测里的 `[111]` 用假存储验的是接线与故障姿态，
  不验脚本本身。两者都在 `verify.sh` 里：第 4 步跑 `[111]`，第 7 步跑 `--redis-probe`。
- **在途条目不续期**：一次执行如果超过 `DedupeTtl`，键会在执行完成前过期，此时重发会变成
  新请求（双执行）。窗口是固定的，这一条是它的代价；`DedupeTtl` 必须覆盖最慢 handler 的耗时。
- **`RedisCrossNodeStores` 只验过单实例 Redis**（本机 8.12.0）；cluster/哨兵下的键分布没测过——
  Lua 脚本都只碰单键，理论上安全，但没有证据。
- **分布表没有任何内部读者**：`CrossServerForwarder` 的 `targetNode` 仍由外部给出。

## 后果

- 多实例部署多了一个可选依赖与一次额外的 Redis 往返（去重一次、配额一次）；单实例部署零变化。
- `Apex.Core` 多了三个接口与一个转接实现（`LocalPlayerDedupeStore`），换来宿主只有一条代码路径：
  有没有共享表都走 `IPlayerDedupeStore`，`ProcessAsync` 里不出现 `if (redis != null)`。
- `check_arch.py` 的依赖方向正则与包白名单各加了一处；新增外部依赖这件事从此有了先例，
  下次再引依赖要照着这份记录把理由写清楚。

## 回归入口

- `tests/Apex.SelfTest/SelfTestRedisStores.cs`（`[111]`，9 条）：两台宿主共用一份去重表时第二条连接
  拿到重放且不执行第二次、去重表故障拒绝执行并回 503、配额表故障全部放行、分布表随登录写入/断连消失。
  单跑：`dotnet run --project samples/Server.Host -- --cross-node-stores-only`。
- `tests/Apex.SelfTest/RedisProbe.cs`（21 条）：占位/凭据/执行中无帧/重放字节一致/陌生凭据不能覆盖或释放/
  窗口过期重新占位/绑定读回与按连接比对解绑/令牌桶突发与补充/非法配额放行/不同 MsgId 各自一个桶，
  外加三条只能看 PTTL 的：绑定写入带 TTL（原子写）、重放不延长窗口、时钟回拨不把桶扣成负数。
  跑法：`./scripts/verify_redis.sh`。
- 反向（四条都实跑过，各自只变红对应那一条）：删 `CompleteScript` 的凭据比对 → 「陌生凭据不能覆盖」红；
  把去重故障分支改成「退回本地」→「去重表故障时请求没有执行」红；删令牌桶的 `if now < ts` 夹紧 →
  `tokens=-58.09` 红；done 分支加回 `PEXPIRE` → 「重放不延长窗口」红。
