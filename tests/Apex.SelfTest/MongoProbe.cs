using MongoDB.Bson;
using MongoDB.Driver;
using Apex.Actors;
using Apex.Persistence;
using Apex.Persistence.Mongo;

namespace Apex.Demo;

/// <summary>
/// `MongoStateRepository` 的仓储契约实测。与主自测分开，因为它需要一个真 mongod。
///
/// 为什么必须单独跑：`SaveAsync` 的两条路径——`expectedVersion == 0` 走 `InsertOne`
/// 撞 `_id` 唯一索引、其它走 `ReplaceOne` 带版本过滤——在此之前只经过编译，
/// 从未在真库上跑过。乐观锁是这个框架唯一的并发正确性保证，它错了上面所有
/// 「落库键是契约」的结论都建在沙上。
///
/// 幂等：每次跑先 drop 自己的库（默认 `apex_probe`），所以可以反复执行，
/// 也不碰 `--mongo` 主自测用的 `apex` 库。
/// </summary>
public static class MongoProbe
{
    private const string DefaultProbeDatabase = "apex_probe";

    public static async Task RunAsync(string connectionString, string? database)
    {
        var db = database ?? DefaultProbeDatabase;
        Console.WriteLine($"== MongoDB 仓储实测（{connectionString} / {db}）==");

        // 1s 超时：探针的意义之一是证明「连不上会快速失败」而不是挂死
        var options = new MongoOptions
        {
            ConnectionString = connectionString,
            Database = db,
            OperationTimeout = TimeSpan.FromSeconds(1),
        };
        var repo = MongoStateRepository<PlayerState>.Create(options);
        var client = new MongoClient(connectionString);

        // 先清库：上一轮残留会让「首次写入」直接撞冲突，整轮结论失真
        client.DropDatabase(db);
        var key = StateKey.Of(ActorId.Player(9001));
        var ct = CancellationToken.None;

        // ── 表结构版本（真库） ──
        // 锁是「带过期时间的锁文档」，接管过期锁靠的是带条件的 update —— 这两点只有真 Mongo 能验。
        await using (var schemaStore = new MongoSchemaVersionStore(options, $"{options.CollectionPrefix}_schema"))
        {
            var migrations = new SchemaMigrations([new SchemaStep(1, "探针基线", _ => Task.CompletedTask)]);
            var schemaFirst = await migrations.RunAsync(schemaStore, ct: ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("真库：表结构版本首次迁移", $"{schemaFirst.From}->{schemaFirst.To}", "0->1");
            var schemaSecond = await migrations.RunAsync(schemaStore, ct: ct).ConfigureAwait(false);
            SelfTestSuite.Check("真库：重跑不执行任何步骤（版本已最新）", schemaSecond.AlreadyCurrent);
            SelfTestSuite.CheckEq("真库：版本读回 1", await schemaStore.ReadAsync(ct).ConfigureAwait(false), 1);
            SelfTestSuite.Check("真库：迁移结束后锁已释放（锁文档被删掉，过期接管才有意义）",
                await schemaStore.TryLockAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false));
        }

        // ── 集合名与索引 ──
        SelfTestSuite.CheckEq("集合名按状态类型名推导",
            repo.Collection.CollectionNamespace.CollectionName, "actor_state_playerstate");
        await repo.EnsureIndexesAsync(ct).ConfigureAwait(false);
        await repo.EnsureIndexesAsync(ct).ConfigureAwait(false);   // 幂等：第二次不能抛
        using (var cursor = await repo.Collection.Indexes.ListAsync(ct).ConfigureAwait(false))
        {
            var indexes = await cursor.ToListAsync(ct).ConfigureAwait(false);
            var indexed = indexes.Any(d =>
                d.TryGetValue("key", out var k) && k.IsBsonDocument && k.AsBsonDocument.Contains("updatedAt"));
            SelfTestSuite.Check("UpdatedAtUtc 上有索引（归档/运维查询的入口）", indexed);
        }

        // ── 空库读 ──
        SelfTestSuite.Check("未写入的键读回 null（不是空状态）",
            await repo.LoadAsync(key, ct).ConfigureAwait(false) is null);

        // ── 首次写入：InsertOne 分支 ──
        SelfTestSuite.CheckEq("首次写入（expectedVersion=0）返回 1",
            await repo.SaveAsync(key, new PlayerState { Uid = 9001, Coins = 10 }, 0, ct).ConfigureAwait(false), 1L);
        var first = await repo.LoadAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("读回版本 1", first?.Version, 1L);
        SelfTestSuite.CheckEq("读回状态（字段不丢）", first?.State.Coins, 10L);

        // ── 状态字节数：真 BSON 长度，不是占位 0 ──
        // 这条必须跑在真库上：EstimateBytes 走的是 BSON 序列化，而装饰器转发、
        // 默认接口成员这些坑只有「接上真实现」之后才会暴露。
        var estimated = repo.EstimateBytes(key, new PlayerState { Uid = 9001, Coins = 10 });
        SelfTestSuite.Check("EstimateBytes 给出正的 BSON 长度（-1 = 没实现，0 = 骗人）",
            estimated > 0, $"({estimated})");

        // ── 同一 expectedVersion=0 再写：必须撞 _id 唯一索引并报冲突 ──
        var dup = await ExpectConflictAsync(
            () => repo.SaveAsync(key, new PlayerState { Coins = 20 }, 0, ct)).ConfigureAwait(false);
        SelfTestSuite.Check("重复的首次写入被拒（_id 唯一索引分支）", dup is not null);
        SelfTestSuite.CheckEq("冲突异常带真实版本而不是 -1", dup?.ActualVersion, 1L);
        SelfTestSuite.CheckEq("被拒的写入没有覆盖数据",
            (await repo.LoadAsync(key, ct).ConfigureAwait(false))?.State.Coins, 10L);

        // ── 正常前进：ReplaceOne 匹配到版本 ──
        SelfTestSuite.CheckEq("按版本 1 写入返回 2",
            await repo.SaveAsync(key, new PlayerState { Uid = 9001, Coins = 20 }, 1, ct).ConfigureAwait(false), 2L);

        // ── 陈旧版本：ReplaceOne 匹配不到（MatchedCount==0 分支）──
        var stale = await ExpectConflictAsync(
            () => repo.SaveAsync(key, new PlayerState { Coins = 999 }, 1, ct)).ConfigureAwait(false);
        SelfTestSuite.Check("陈旧版本写入被拒（ReplaceOne 条件写分支）", stale is not null);
        SelfTestSuite.CheckEq("陈旧写入报出当前真实版本", stale?.ActualVersion, 2L);
        SelfTestSuite.CheckEq("陈旧写入没有覆盖数据",
            (await repo.LoadAsync(key, ct).ConfigureAwait(false))?.State.Coins, 20L);

        // ── 围栏：任期进库，旧任期写不进去；老文档没有 fence 字段也要能升级后继续写 ──
        // 这段必须跑在真库上：InMemory 的围栏是「比对一条 record」，而 Mongo 的围栏是 filter 里的
        // `$or: [{fence 不存在}, {fence <= 本任期}]`——写错一个操作符就变成「要么永远写不进去，
        // 要么永远写得进去」，两种错在内存仓储上都看不出来。
        var fenceKey = StateKey.Of(ActorId.Room(31));
        var fenceVersion = await repo.SaveAsync(fenceKey, new PlayerState { Coins = 1 }, 0, 9, ct)
            .ConfigureAwait(false);
        SelfTestSuite.CheckEq("带任期的首次写入返回 1", fenceVersion, 1L);

        // 模拟升级前写下的老文档：把 fence 字段删掉，再确认它仍然能被带围栏的写入改到。
        // （老库上线后第一笔写入就走这条路，写不进去等于「升级即停摆」。）
        await repo.Collection.UpdateOneAsync(
            Builders<StateDocument<PlayerState>>.Filter.Eq(d => d.Id, fenceKey.Value),
            Builders<StateDocument<PlayerState>>.Update.Unset(d => d.Fence),
            cancellationToken: ct).ConfigureAwait(false);
        var legacy = await repo.LoadAsync(fenceKey, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("老文档（没有 fence 字段）仍能被带围栏的写入改到",
            await repo.SaveAsync(fenceKey, new PlayerState { Coins = 2 }, legacy?.Version ?? 0, 9, ct)
                .ConfigureAwait(false), (legacy?.Version ?? 0) + 1);

        var cur = await repo.LoadAsync(fenceKey, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("更高任期的写入成功",
            await repo.SaveAsync(fenceKey, new PlayerState { Coins = 3 }, cur?.Version ?? 0, 12, ct)
                .ConfigureAwait(false), (cur?.Version ?? 0) + 1);
        var afterHigher = await repo.LoadAsync(fenceKey, ct).ConfigureAwait(false);
        var fenced = await ExpectFencedAsync(
            () => repo.SaveAsync(fenceKey, new PlayerState { Coins = 999 }, afterHigher?.Version ?? 0, 5, ct))
            .ConfigureAwait(false);
        SelfTestSuite.Check("更低任期写入被围栏拒绝", fenced is not null);
        SelfTestSuite.CheckEq("围栏异常报出库里的任期", fenced?.StoredFence, 12L);
        SelfTestSuite.CheckEq("被围栏拒绝的写入没有覆盖数据",
            (await repo.LoadAsync(fenceKey, ct).ConfigureAwait(false))?.State.Coins, 3L);

        // 不带任期的写入必须**不动**库里的任期。整份 ReplaceOne 会把 fence 覆盖成 0，
        // 于是「单节点启动一次」就等于把围栏清零——而这正好是渐进上线时最常见的动作。
        var beforeNull = await repo.LoadAsync(fenceKey, ct).ConfigureAwait(false);
        await repo.SaveAsync(fenceKey, new PlayerState { Coins = 4 }, beforeNull?.Version ?? 0, ct)
            .ConfigureAwait(false);
        var afterNull = await repo.LoadAsync(fenceKey, ct).ConfigureAwait(false);
        var stillFenced = await ExpectFencedAsync(
            () => repo.SaveAsync(fenceKey, new PlayerState { Coins = 999 }, afterNull?.Version ?? 0, 5, ct))
            .ConfigureAwait(false);
        SelfTestSuite.Check("不带任期的写入不会把库里的任期清零（之后更低任期仍被拒）",
            stillFenced is not null, $"（异常类型={stillFenced?.GetType().Name ?? "无"}）");
        SelfTestSuite.CheckEq("清零的话这里会报 0，而不是 12", stillFenced?.StoredFence, 12L);

        // 老文档的 fence 字段被写成 null（手工改库 / 早期版本）时也要能写进去：
        // Mongo 的 $lte 在类型括号里同样不匹配 null。
        await repo.Collection.UpdateOneAsync(
            Builders<StateDocument<PlayerState>>.Filter.Eq(d => d.Id, fenceKey.Value),
            Builders<StateDocument<PlayerState>>.Update.Set(d => d.Fence, (long?)null),
            cancellationToken: ct).ConfigureAwait(false);
        var nullFence = await repo.LoadAsync(fenceKey, ct).ConfigureAwait(false);
        var nullWrite = await CatchFencedAsync(
            () => repo.SaveAsync(fenceKey, new PlayerState { Coins = 5 }, nullFence?.Version ?? 0, 9, ct))
            .ConfigureAwait(false);
        SelfTestSuite.Check("fence 字段是 null 的老文档也写得进去", nullWrite is null,
            $"（{nullWrite?.GetType().Name}: {nullWrite?.Message}）");

        // ── 并发：这是乐观锁唯一真正的证明 ──
        // 仓库若改成无条件 ReplaceOne，下面第一个断言会变成 20 而不是 1。
        int winners = 0, conflicts = 0;
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            try
            {
                await repo.SaveAsync(key, new PlayerState { Uid = 9001, Coins = 1000 + i }, 2, ct)
                    .ConfigureAwait(false);
                Interlocked.Increment(ref winners);
            }
            catch (StateConflictException)
            {
                Interlocked.Increment(ref conflicts);
            }
        })).ConfigureAwait(false);
        SelfTestSuite.CheckEq("20 个同版本并发写，只有 1 个成功", winners, 1);
        SelfTestSuite.CheckEq("另外 19 个全部报冲突", conflicts, 19);
        SelfTestSuite.CheckEq("并发后版本只前进一格",
            (await repo.LoadAsync(key, ct).ConfigureAwait(false))?.Version, 3L);

        // ── 键里的冒号能往返（kind:key 是契约格式）──
        var colonKey = StateKey.Of(ActorId.Room(7));
        await repo.SaveAsync(colonKey, new PlayerState { Coins = 7 }, 0, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("含冒号的键（room:7）能原样读回",
            (await repo.LoadAsync(colonKey, ct).ConfigureAwait(false))?.State.Coins, 7L);

        // ── 删除后可以按版本 0 重建（DeleteAsync 真的删掉了，不是打标记）──
        await repo.DeleteAsync(colonKey, ct).ConfigureAwait(false);
        SelfTestSuite.Check("删除后读回 null",
            await repo.LoadAsync(colonKey, ct).ConfigureAwait(false) is null);
        SelfTestSuite.CheckEq("删除后能按 expectedVersion=0 重新写入",
            await repo.SaveAsync(colonKey, new PlayerState { Coins = 8 }, 0, ct).ConfigureAwait(false), 1L);

        // ── 连不上必须快速失败，不能挂死 ──
        // MongoOptions 同时设了 Connect/ServerSelection/Socket 三个超时，这条是它们的证明。
        var deadSettings = MongoClientSettings.FromConnectionString("mongodb://127.0.0.1:1");
        deadSettings.ConnectTimeout = TimeSpan.FromSeconds(1);
        deadSettings.ServerSelectionTimeout = TimeSpan.FromSeconds(1);
        deadSettings.SocketTimeout = TimeSpan.FromSeconds(1);
        var dead = new MongoStateRepository<PlayerState>(
            new MongoClient(deadSettings).GetDatabase(db), "dead_probe", TimeSpan.FromSeconds(1));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var deadError = await ExpectAnyErrorAsync(() => dead.LoadAsync(StateKey.Of(ActorId.Player(1)), ct)).ConfigureAwait(false);
        sw.Stop();
        SelfTestSuite.Check("死端口读失败而不是挂住", deadError is not null);
        SelfTestSuite.Check($"死端口在 1s 超时附近放弃（实际 {sw.ElapsedMilliseconds}ms）", sw.ElapsedMilliseconds < 4000);

        // ── 经济类操作在真库上的两条硬要求（提交先于回包、幂等跨重启）──
        // 主自测用的是内存仓储，这里换成真 Mongo 再跑一遍：内存仓储不会把「已经回包但没落库」
        // 暴露出来，真库会——崩溃时的窗口就是它。
        var ecoId = ActorId.Player(9101);
        var ecoKey = StateKey.Of(ecoId);
        await repo.DeleteAsync(ecoKey, ct).ConfigureAwait(false);
        await using (var firstRun = new ActorSystem((k, c) => new PlayerActor(k, repo, c, TimeSpan.FromMinutes(10))))
        {
            SelfTestSuite.CheckEq("真库首次加币",
                (await firstRun.AskAsync<CoinsDto>(ecoId, new AddCoins(3, "mongo-op-1")).ConfigureAwait(false)).Coins, 3L);
        }
        var ecoSaved = await repo.LoadAsync(ecoKey, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("回包那一刻真库里已是新余额", ecoSaved?.State.Coins, 3L);
        SelfTestSuite.Check("真库里记下了幂等账本",
            ecoSaved?.State.AppliedOps?.ContainsKey("mongo-op-1") == true);

        // 「进程重启」：新的 ActorSystem 从库里重新加载，账本随状态一起回来
        await using (var restartRun = new ActorSystem((k, c) => new PlayerActor(k, repo, c, TimeSpan.FromMinutes(10))))
        {
            SelfTestSuite.CheckEq("重启后重放同一幂等键不再加币",
                (await restartRun.AskAsync<CoinsDto>(ecoId, new AddCoins(3, "mongo-op-1")).ConfigureAwait(false)).Coins, 3L);
        }
        ecoSaved = await repo.LoadAsync(ecoKey, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("真库里最终只生效一次", ecoSaved?.State.Coins, 3L);

        // ── 跨实例幂等：两台「节点」同时处理同一笔业务操作 ──
        // 归属路由（PlayerRouter）正常情况下只让一台实例处理一个玩家，但归属会失效：
        // 节点重启、环变更、客户端连错节点、运维手工直连。失效时不能变成「加两次」。
        // 这里故意绕过归属判定，让两个独立的 ActorSystem 共享同一个真库并发写。
        var xId = ActorId.Player(9102);
        var xKey = StateKey.Of(xId);
        await repo.DeleteAsync(xKey, ct).ConfigureAwait(false);
        var loserErrors = new List<Exception>();
        await using (var nodeA = new ActorSystem((k, c) => new PlayerActor(k, repo, c, TimeSpan.FromMinutes(10))))
        await using (var nodeB = new ActorSystem((k, c) => new PlayerActor(k, repo, c, TimeSpan.FromMinutes(10))))
        {
            var a = nodeA.AskAsync<CoinsDto>(xId, new AddCoins(3, "x-node-1"), ct: ct);
            var b = nodeB.AskAsync<CoinsDto>(xId, new AddCoins(3, "x-node-1"), ct: ct);
            foreach (var pending in new[] { a, b })
            {
                try { await pending.ConfigureAwait(false); }
                catch (Exception ex) { loserErrors.Add(ex); }
            }
        }
        var xSaved = await repo.LoadAsync(xKey, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("两个实例并发同一幂等键只加一次", xSaved?.State.Coins, 3L);
        SelfTestSuite.Check("落后的那一次失败得干净（不是静默成功）",
            loserErrors.Count <= 1 && loserErrors.TrueForAll(e => e is StateConflictException));

        // 客户端重试收敛：换一个实例重发同一个键，拿回原结果而不是再扣一次
        await using (var retry = new ActorSystem((k, c) => new PlayerActor(k, repo, c, TimeSpan.FromMinutes(10))))
        {
            SelfTestSuite.CheckEq("跨实例重试收敛到原结果",
                (await retry.AskAsync<CoinsDto>(xId, new AddCoins(3, "x-node-1"), ct: ct).ConfigureAwait(false)).Coins, 3L);
        }
        xSaved = await repo.LoadAsync(xKey, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("重试之后库里仍然只有一次", xSaved?.State.Coins, 3L);

        // 探针自己的库保持干净，下一轮从零开始
        client.DropDatabase(db);
    }

    /// <summary>把「预期抛 StateConflictException」收成一个返回值；不抛或抛别的都返回 null。</summary>
    /// <summary>跑一次写入并把异常原样带回来；用于「预期不该抛」的用例。</summary>
    private static async Task<Exception?> CatchFencedAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task<StateFencedException?> ExpectFencedAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (StateFencedException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  （预期 StateFencedException，实际 {ex.GetType().Name}: {ex.Message}）");
            return null;
        }
    }

    private static async Task<StateConflictException?> ExpectConflictAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (StateConflictException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  （预期 StateConflictException，实际 {ex.GetType().Name}: {ex.Message}）");
            return null;
        }
    }

    /// <summary>不挑异常类型的版本，只回答「有没有失败得干净」。</summary>
    private static async Task<Exception?> ExpectAnyErrorAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
