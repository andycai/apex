using Apex.Actors;
using Apex.Demo.Generated;
using Apex.Persistence;
using Apex.Persistence.MySql;
using Apex.Timers;
using MySqlConnector;

namespace Apex.Demo;

/// <summary>
/// <see cref="MySqlStateRepository{TState}"/> 的仓储契约实测。与主自测分开，因为它需要一个真 mysqld。
///
/// <para>
/// 为什么必须单独跑：`SaveAsync` 的两条路径——`expectedVersion == 0` 走 `INSERT` 撞主键唯一索引、
/// 其它走 `UPDATE … WHERE version = @expected` 并检查影响行数——在此之前只经过编译。
/// 乐观锁是这个框架唯一的并发正确性保证，它错了上面所有「落库键是契约」的结论都建在沙上。
/// </para>
/// <para>
/// **和 Mongo 探针相比多一条**：MySQL 的冲突检测依赖连接串的 `UseAffectedRows=true`。
/// 少了它，一条「什么都没改」的 UPDATE 会报 1 行受影响，冲突被当成成功——静默丢写，
/// 而且并发测试之外任何地方都看不出来。所以这里显式断言它。
/// </para>
/// <para>
/// 幂等：每次跑先 DROP 自己用的表（默认前缀 `apex_probe_`），可以反复执行，也不碰 `--mysql` 主自测的表。
/// </para>
/// </summary>
public static class MySqlProbe
{
    private const string ProbePrefix = "apex_probe";

    public static async Task RunAsync(string connectionString)
    {
        Console.WriteLine($"== MySQL 仓储实测（{connectionString} / 表前缀 {ProbePrefix}）==");

        // 1s 超时：探针的意义之一是证明「连不上会快速失败」而不是挂死
        var options = new MySqlOptions
        {
            ConnectionString = connectionString,
            TablePrefix = ProbePrefix,
            OperationTimeout = TimeSpan.FromSeconds(1),
        };
        var repo = new MySqlStateRepository<PlayerState>(options);

        // 先清表：上一轮残留会让「首次写入」直接撞冲突，整轮结论失真
        await DropTableAsync(options, repo.Table).ConfigureAwait(false);
        await repo.CreateSchemaAsync().ConfigureAwait(false);
        var key = StateKey.Of(ActorId.Player(9001));
        var ct = CancellationToken.None;

        SelfTestSuite.CheckEq("表名按状态类型名推导", repo.Table, "apex_probe_state_playerstate");

        // ── 空库读 ──
        SelfTestSuite.Check("未写入的键读回 null（不是空状态）",
            await repo.LoadAsync(key, ct).ConfigureAwait(false) is null);

        // ── 首次写入：INSERT 分支 ──
        SelfTestSuite.CheckEq("首次写入（expectedVersion=0）返回 1",
            await repo.SaveAsync(key, new PlayerState { Uid = 9001, Coins = 10 }, 0, ct).ConfigureAwait(false), 1L);
        var first = await repo.LoadAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("读回版本 1", first?.Version, 1L);
        SelfTestSuite.CheckEq("读回状态（字段不丢）", first?.State.Coins, 10L);

        // ── 同一 expectedVersion=0 再写：必须撞主键唯一索引并报冲突 ──
        var dup = await ExpectConflictAsync(
            () => repo.SaveAsync(key, new PlayerState { Coins = 20 }, 0, ct)).ConfigureAwait(false);
        SelfTestSuite.Check("重复的首次写入被拒（主键唯一索引分支）", dup is not null);
        SelfTestSuite.CheckEq("冲突异常带真实版本而不是 -1", dup?.ActualVersion, 1L);
        SelfTestSuite.CheckEq("被拒的写入没有覆盖数据",
            (await repo.LoadAsync(key, ct).ConfigureAwait(false))?.State.Coins, 10L);

        // ── 正常前进：UPDATE 带版本条件 ──
        SelfTestSuite.CheckEq("按版本 1 写入返回 2",
            await repo.SaveAsync(key, new PlayerState { Uid = 9001, Coins = 20 }, 1, ct).ConfigureAwait(false), 2L);

        // ── 陈旧版本：UPDATE 影响 0 行（UseAffectedRows 分支）──
        var stale = await ExpectConflictAsync(
            () => repo.SaveAsync(key, new PlayerState { Coins = 999 }, 1, ct)).ConfigureAwait(false);
        SelfTestSuite.Check("陈旧版本写入被拒（条件 UPDATE 分支）", stale is not null);
        SelfTestSuite.CheckEq("陈旧写入报出当前真实版本", stale?.ActualVersion, 2L);
        SelfTestSuite.CheckEq("陈旧写入没有覆盖数据",
            (await repo.LoadAsync(key, ct).ConfigureAwait(false))?.State.Coins, 20L);

        // ── 并发：这是乐观锁唯一真正的证明 ──
        // 仓库若改成无条件 UPDATE，下面第一个断言会变成 20 而不是 1。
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

        // ── 大小写不能合并（utf8mb4_bin 的证明）──
        // 默认排序规则 utf8mb4_0900_ai_ci 大小写不敏感，`room:ProbeCase` 与 `room:probecase`
        // 会撞主键——两条身份静默合成一条，且没有任何报错。
        var upper = StateKey.Of(new ActorId("room", "ProbeCase"));
        var lower = StateKey.Of(new ActorId("room", "probecase"));
        await repo.SaveAsync(upper, new PlayerState { Coins = 111 }, 0, ct).ConfigureAwait(false);
        await repo.SaveAsync(lower, new PlayerState { Coins = 222 }, 0, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("大小写不同的两个键是两条记录",
            (await repo.LoadAsync(upper, ct).ConfigureAwait(false))?.State.Coins, 111L);

        // ── 删除后可以按版本 0 重建（DeleteAsync 真的删掉了，不是打标记）──
        await repo.DeleteAsync(colonKey, ct).ConfigureAwait(false);
        SelfTestSuite.Check("删除后读回 null",
            await repo.LoadAsync(colonKey, ct).ConfigureAwait(false) is null);
        SelfTestSuite.CheckEq("删除后能按 expectedVersion=0 重新写入",
            await repo.SaveAsync(colonKey, new PlayerState { Coins = 8 }, 0, ct).ConfigureAwait(false), 1L);

        // ── 连不上必须快速失败，不能挂死 ──
        var deadOptions = new MySqlOptions
        {
            ConnectionString = RewritePort(connectionString, 1),
            TablePrefix = ProbePrefix,
            OperationTimeout = TimeSpan.FromSeconds(1),
        };
        var dead = new MySqlStateRepository<PlayerState>(deadOptions);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var deadError = await ExpectAnyErrorAsync(() => dead.LoadAsync(StateKey.Of(ActorId.Player(1)), ct))
            .ConfigureAwait(false);
        sw.Stop();
        SelfTestSuite.Check("死端口读失败而不是挂住", deadError is not null);
        SelfTestSuite.Check($"死端口在 1s 超时附近放弃（实际 {sw.ElapsedMilliseconds}ms）", sw.ElapsedMilliseconds < 4000);

        // ── 经济类操作在真库上的两条硬要求（提交先于回包、幂等跨重启）──
        // 主自测用的是内存仓储，这里换成真 MySQL 再跑一遍：内存仓储不会把「已经回包但没落库」
        // 暴露出来，真库会——崩溃时的窗口就是它。
        var ecoId = ActorId.Player(9101);
        var ecoKey = StateKey.Of(ecoId);
        await repo.DeleteAsync(ecoKey, ct).ConfigureAwait(false);
        await using (var firstRun = new ActorSystem((k, c) => new PlayerActor(k, repo, c, TimeSpan.FromMinutes(10))))
        {
            SelfTestSuite.CheckEq("真库首次加币",
                (await firstRun.AskAsync<CoinsDto>(ecoId, new AddCoins(3, "mysql-op-1")).ConfigureAwait(false)).Coins, 3L);
        }
        var ecoSaved = await repo.LoadAsync(ecoKey, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("回包那一刻真库里已是新余额", ecoSaved?.State.Coins, 3L);
        SelfTestSuite.Check("真库里记下了幂等账本",
            ecoSaved?.State.AppliedOps?.ContainsKey("mysql-op-1") == true);

        // 「进程重启」：新的 ActorSystem 从库里重新加载，账本随状态一起回来
        await using (var restartRun = new ActorSystem((k, c) => new PlayerActor(k, repo, c, TimeSpan.FromMinutes(10))))
        {
            SelfTestSuite.CheckEq("重启后重放同一幂等键不再加币",
                (await restartRun.AskAsync<CoinsDto>(ecoId, new AddCoins(3, "mysql-op-1")).ConfigureAwait(false)).Coins, 3L);
        }
        ecoSaved = await repo.LoadAsync(ecoKey, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("真库里最终只生效一次", ecoSaved?.State.Coins, 3L);

        // ── 跨实例幂等：两台「节点」同时处理同一笔业务操作 ──
        var xId = ActorId.Player(9102);
        var xKey = StateKey.Of(xId);
        await repo.DeleteAsync(xKey, ct).ConfigureAwait(false);
        var loserErrors = new List<Exception>();
        await using (var nodeA = new ActorSystem((k, c) => new PlayerActor(k, repo, c, TimeSpan.FromMinutes(10))))
        await using (var nodeB = new ActorSystem((k, c) => new PlayerActor(k, repo, c, TimeSpan.FromMinutes(10))))
        {
            var a = nodeA.AskAsync<CoinsDto>(xId, new AddCoins(3, "x-mysql-1"), ct: ct);
            var b = nodeB.AskAsync<CoinsDto>(xId, new AddCoins(3, "x-mysql-1"), ct: ct);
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

        await using (var retry = new ActorSystem((k, c) => new PlayerActor(k, repo, c, TimeSpan.FromMinutes(10))))
        {
            SelfTestSuite.CheckEq("跨实例重试收敛到原结果",
                (await retry.AskAsync<CoinsDto>(xId, new AddCoins(3, "x-mysql-1"), ct: ct).ConfigureAwait(false)).Coins, 3L);
        }
        xSaved = await repo.LoadAsync(xKey, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("重试之后库里仍然只有一次", xSaved?.State.Coins, 3L);

        // ── outbox / 定时器：真库上的基本往返 ──
        // 这两张表不走 Actor，写坏的话表现是「恢复时什么都读不到」，比状态丢更难发现。
        var outbox = new MySqlOutboxStore(options);
        await DropTableAsync(options, outbox.Table).ConfigureAwait(false);
        await outbox.CreateSchemaAsync().ConfigureAwait(false);
        var opId = new OpId(ecoKey.Value, 1);
        await outbox.SaveAsync(ecoId, new[]
        {
            new OutboxOp
            {
                Id = opId, Kind = "ledger", Payload = new byte[] { 1, 2, 3 },
                ExpectedVersion = 1, CreatedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            },
        }, ct).ConfigureAwait(false);
        var pendingOps = await outbox.LoadPendingAsync(10, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("outbox 读回 1 笔", pendingOps.Count, 1);
        SelfTestSuite.CheckEq("outbox 载荷往返无损", pendingOps[0].Op.Payload.Length, 3);
        SelfTestSuite.CheckEq("outbox 属主往返无损", pendingOps[0].Owner.ToString(), ecoId.ToString());
        SelfTestSuite.CheckEq("outbox 创建时间往返无损", pendingOps[0].Op.CreatedUtc,
            new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        await outbox.SaveAsync(ecoId, new[]
        {
            new OutboxOp
            {
                Id = opId, Kind = "ledger", Payload = new byte[] { 1, 2, 3 },
                ExpectedVersion = 1, CreatedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            },
        }, ct).ConfigureAwait(false);   // 重试必须幂等：第二次不能撞主键
        SelfTestSuite.CheckEq("重复保存同一批 op 不新增行",
            (await outbox.LoadPendingAsync(10, ct).ConfigureAwait(false)).Count, 1);
        await outbox.DeleteAsync(ecoId, opId, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("outbox 删除后读回 0 笔",
            (await outbox.LoadPendingAsync(10, ct).ConfigureAwait(false)).Count, 0);

        var timers = new MySqlTimerStore(options);
        await DropTableAsync(options, timers.Table).ConfigureAwait(false);
        await timers.CreateSchemaAsync().ConfigureAwait(false);
        // ScheduledTimer.DueAtUtc 是 DateTime（不是 DateTimeOffset），与 Mongo 那边的文档字段一致。
        var due = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await timers.SaveAsync(ecoId, new ScheduledTimer { TimerId = "t1", DueAtUtc = due, Payload = "p" }, ct)
            .ConfigureAwait(false);
        await timers.SaveAsync(ecoId, new ScheduledTimer { TimerId = "t1", DueAtUtc = due.AddMinutes(1), Payload = "p2" }, ct)
            .ConfigureAwait(false);   // 同名重排必须覆盖
        var loaded = await timers.LoadAsync(ecoId, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("同名定时器重排后仍只有 1 条", loaded.Count, 1);
        SelfTestSuite.CheckEq("重排覆盖了到期时间", loaded[0].DueAtUtc, due.AddMinutes(1));
        SelfTestSuite.CheckEq("重排覆盖了载荷", loaded[0].Payload, "p2");
        SelfTestSuite.CheckEq("Scan 能扫到期的那条",
            (await timers.ScanAsync(due.AddMinutes(2), 10, ct).ConfigureAwait(false)).Count, 1);
        SelfTestSuite.CheckEq("Scan 扫不到未到期的那条",
            (await timers.ScanAsync(due, 10, ct).ConfigureAwait(false)).Count, 0);
        await timers.DeleteAsync(ecoId, "t1", ct).ConfigureAwait(false);
        await timers.DeleteAsync(ecoId, "t1", ct).ConfigureAwait(false);   // 幂等
        SelfTestSuite.CheckEq("定时器删除后计数为 0", await timers.CountAsync(ct).ConfigureAwait(false), 0);

        // ── 分区仓储：`UseAffectedRows` 真正起作用的地方 ──
        // 分区写走 INSERT … ON DUPLICATE KEY UPDATE … IF(v <= @expected, …)。
        // 冲突时它一行都不改，所以「found-rows 报 1 行」会把冲突读成成功；
        // 而这条路径在单份状态仓储上测不出来（那边的冲突是 WHERE 不匹配，两种语义都报 0 行）。
        await PartitionedAsync(options).ConfigureAwait(false);

        // 探针表保持干净，下一轮从零开始
        await DropTableAsync(options, repo.Table).ConfigureAwait(false);
        await DropTableAsync(options, outbox.Table).ConfigureAwait(false);
        await DropTableAsync(options, timers.Table).ConfigureAwait(false);
    }

    /// <summary>
    /// 分区仓储：只写脏分区、陈旧版本必须报冲突、批量写里一条冲突不得拖垮整批。
    /// </summary>
    private static async Task PartitionedAsync(MySqlOptions options)
    {
        var ct = CancellationToken.None;
        var partitioned = new MySqlPartitionedStateRepository<ProbePartitionedState>(options);
        await DropTableAsync(options, partitioned.Table).ConfigureAwait(false);
        await partitioned.CreateSchemaAsync().ConfigureAwait(false);

        var key = StateKey.Of(ActorId.Player(9500));
        var state = new ProbePartitionedState { Coins = 30, Wins = 3 };
        SelfTestSuite.CheckEq("分区首次写入返回 1",
            await partitioned.SavePartitionsAsync(key, state, 0,
                new[] { ProbePartitionedState.Wallet, ProbePartitionedState.Stats }, ct).ConfigureAwait(false), 1L);

        var loaded = await partitioned.LoadAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("分区状态版本读回 1", loaded?.Version, 1L);
        SelfTestSuite.CheckEq("两个分区都合并回了内存", (loaded?.State.Coins, loaded?.State.Wins), (30L, 3L));

        // 只写钱包分区：另一个分区在内存里被改成 999 也不该落库
        state.Wins = 999;
        state.Coins = 40;
        SelfTestSuite.CheckEq("只写脏分区返回 2",
            await partitioned.SavePartitionsAsync(key, state, 1,
                new[] { ProbePartitionedState.Wallet }, ct).ConfigureAwait(false), 2L);
        var afterDirty = await partitioned.LoadAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("脏分区写进去了", afterDirty?.State.Coins, 40L);
        SelfTestSuite.CheckEq("没脏的分区没被覆盖", afterDirty?.State.Wins, 3L);

        // 陈旧版本：ON DUPLICATE KEY UPDATE 的 IF 条件不成立，影响行数必须是 0
        var conflict = new ProbePartitionedState { Coins = 777, Wins = 777 };
        var stale = await ExpectConflictAsync(
            () => partitioned.SavePartitionsAsync(key, conflict, 1,
                new[] { ProbePartitionedState.Wallet }, ct)).ConfigureAwait(false);
        SelfTestSuite.Check("分区陈旧版本写入被拒（UseAffectedRows 分支）", stale is not null);
        SelfTestSuite.CheckEq("分区冲突报出当前真实版本", stale?.ActualVersion, 2L);
        var afterConflict = await partitioned.LoadAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("分区冲突没有覆盖数据", afterConflict?.State.Coins, 40L);

        // 批量写：一条成功一条冲突，不得用异常表达部分失败
        var freshKey = StateKey.Of(ActorId.Player(9501));
        var writes = new[]
        {
            new StateWrite<ProbePartitionedState>(freshKey,
                new ProbePartitionedState { Coins = 5, Wins = 1 }, 0, new[] { ProbePartitionedState.Wallet }),
            new StateWrite<ProbePartitionedState>(key, conflict, 1, new[] { ProbePartitionedState.Wallet }),
        };
        var outcomes = await partitioned.SaveBatchAsync(writes, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("批量写返回与输入一一对应的结果", outcomes.Length, 2);
        SelfTestSuite.Check("批量写里干净的那条成功", outcomes[0].Succeeded);
        SelfTestSuite.Check("批量写里冲突的那条失败而不是抛", !outcomes[1].Succeeded);
        SelfTestSuite.Check("失败原因是状态冲突", outcomes[1].Error is StateConflictException);
        SelfTestSuite.CheckEq("批量写成功后新键真的落库",
            (await partitioned.LoadAsync(freshKey, ct).ConfigureAwait(false))?.State.Coins, 5L);

        await partitioned.DeleteAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("分区删除后读回 null",
            await partitioned.LoadAsync(key, ct).ConfigureAwait(false) is null);

        await DropTableAsync(options, partitioned.Table).ConfigureAwait(false);
    }

    /// <summary>探针自己的分区状态：两份大小一致的快照，用来验「只写脏分区」。</summary>
    private sealed class ProbePartitionedState : IPartitionedState
    {
        public static readonly StatePartition Wallet = StatePartition.Named("wallet");
        public static readonly StatePartition Stats = StatePartition.Named("stats");

        public long Coins { get; set; }
        public long Wins { get; set; }

        public IReadOnlyList<StatePartition> Partitions => new[] { Wallet, Stats };

        public object BodyOf(StatePartition partition) => new ProbePartitionBody
        {
            Value = partition.Equals(Wallet) ? Coins : Wins,
        };

        public void MergeBody(StatePartition partition, object body)
        {
            var value = ((ProbePartitionBody)body).Value;
            if (partition.Equals(Wallet)) Coins = value;
            else Wins = value;
        }

        public Type BodyTypeOf(StatePartition partition) => typeof(ProbePartitionBody);
    }

    private sealed class ProbePartitionBody
    {
        public long Value { get; set; }
    }

    private static async Task DropTableAsync(MySqlOptions options, string table)
    {
        await using var conn = new MySqlConnection(options.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>把连接串里的端口换成死端口（保留其它参数，超时设置才是被测对象）。</summary>
    private static string RewritePort(string connectionString, uint port)
    {
        var builder = new MySqlConnectionStringBuilder(connectionString) { Port = port };
        return builder.ConnectionString;
    }

    /// <summary>把「预期抛 StateConflictException」收成一个返回值；不抛或抛别的都返回 null。</summary>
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
