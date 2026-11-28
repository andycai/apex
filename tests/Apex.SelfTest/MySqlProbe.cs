using Apex.Actors;
using Apex.Demo.Generated;
using Apex.Persistence;
using Apex.Persistence.MySql;
using Apex.Security;
using Apex.Timers;
using MySqlConnector;
using NextBattle;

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

        // 探针本身也要能在 AOT 发布件下跑（scripts/aot.sh 用它当「AOT 下 MySQL 必须可用」的判据），
        // 所以元数据在这里就地登记。JIT 下这两行是空操作：有元数据就走 source-gen，没有才走反射。
        MySqlStateRepository<PlayerState>.DefaultTypeInfo = DemoJson.Default.PlayerState;
        MySqlPartitionedStateRepository<ProbePartitionedState>.DefaultJsonOptions = MySqlProbeJson.Default.Options;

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

        // ── 表结构版本（真库） ──
        // 假 store 能证明执行器的逻辑，但证明不了 GET_LOCK、`ON DUPLICATE KEY UPDATE ... IF(...)`
        // 这些 SQL 本身是对的 —— 而它们错了的表现是「多节点同时迁移」或「版本被写回旧值」，
        // 恰好是最难在测试环境复现的两种事故。
        await using (var schemaStore = new MySqlSchemaVersionStore(options, $"{ProbePrefix}_schema"))
        {
            await DropTableAsync(options, schemaStore.TableName).ConfigureAwait(false);
            await schemaStore.CreateSchemaAsync(ct).ConfigureAwait(false);
            var migrations = new SchemaMigrations([new SchemaStep(1, "探针基线", _ => Task.CompletedTask)]);
            var schemaFirst = await migrations.RunAsync(schemaStore, ct: ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("真库：表结构版本首次迁移", $"{schemaFirst.From}->{schemaFirst.To}", "0->1");
            var schemaSecond = await migrations.RunAsync(schemaStore, ct: ct).ConfigureAwait(false);
            SelfTestSuite.Check("真库：重跑不执行任何步骤（版本已最新）", schemaSecond.AlreadyCurrent);
            SelfTestSuite.CheckEq("真库：版本表读回 1", await schemaStore.ReadAsync(ct).ConfigureAwait(false), 1);
            SelfTestSuite.Check("真库：迁移结束后锁已释放（否则下次启动等 30s 超时）",
                await schemaStore.TryLockAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false));
        }

        // ── 表结构版本记在状态表上（真库） ──
        // 独立账本表更干净，但「只批了既有表 DDL 权限」的部署建不出新表，版本就只能落在既有表里。
        // 这条路径的 SQL（`INSERT … ON DUPLICATE KEY UPDATE IF(…)` 落在**业务表**上）与独立表那条
        // 有实质差别：body 是 NOT NULL、id 与业务键共处一列，参数顺序写错就是"迁移成功但状态被覆盖"。
        {
            var ledgerOptions = new MySqlOptions
            {
                ConnectionString = connectionString,
                TablePrefix = $"{ProbePrefix}_ledger",
                OperationTimeout = TimeSpan.FromSeconds(1),
                SchemaVersionOnStateTable = true,
            };
            await using var ledger = new MySqlStateVersionStore(ledgerOptions);
            await DropTableAsync(ledgerOptions, ledger.TableName).ConfigureAwait(false);
            await DropTableAsync(ledgerOptions, $"{ProbePrefix}_ledger_schema").ConfigureAwait(false);
            await ledger.EnsureAsync(ct).ConfigureAwait(false);

            var twoSteps = new SchemaMigrations(
            [
                new SchemaStep(1, "探针基线", _ => Task.CompletedTask),
                new SchemaStep(2, "探针第二版", _ => Task.CompletedTask, _ => Task.CompletedTask),
            ]);
            var ledgerFirst = await twoSteps.RunAsync(ledger, ct: ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("真库：账本落在状态表上也能迁到 v2",
                $"{ledgerFirst.From}->{ledgerFirst.To}", "0->2");
            SelfTestSuite.CheckEq("真库：账本行读回 2",
                await ledger.ReadAsync(ct).ConfigureAwait(false), 2);
            SelfTestSuite.CheckEq("真库：状态表里那一行的 id 是 __schema", ledger.TableName,
                $"{ProbePrefix}_ledger_state_playerstate");
            SelfTestSuite.Check("真库：账本模式下不建独立账本表",
                await ScalarAsync(ledgerOptions,
                    $"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{ProbePrefix}_ledger_schema'")
                    .ConfigureAwait(false) == 0);

            // 账本行与业务行共表：写一次业务状态，账本不能把它顶掉。
            var ledgerRepo = new MySqlStateRepository<PlayerState>(ledgerOptions);
            await ledgerRepo.SaveAsync(StateKey.Of(ActorId.Player(9101)), new PlayerState { Uid = 9101, Coins = 7 },
                0, ct).ConfigureAwait(false);
            await ledger.RecordAsync(2, ct).ConfigureAwait(false);
            var survivor = await ledgerRepo.LoadAsync(StateKey.Of(ActorId.Player(9101)), ct).ConfigureAwait(false);
            SelfTestSuite.Check("真库：记版本不会碰业务行（账本与状态共表）",
                survivor is { State: { Coins: 7 } });

            await ledger.RewindAsync(1, ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("真库：回滚把账本行改小", await ledger.ReadAsync(ct).ConfigureAwait(false), 1);
            await DropTableAsync(ledgerOptions, ledger.TableName).ConfigureAwait(false);
        }

        // ── 空库读 ──
        SelfTestSuite.Check("未写入的键读回 null（不是空状态）",
            await repo.LoadAsync(key, ct).ConfigureAwait(false) is null);

        // ── 首次写入：INSERT 分支 ──
        SelfTestSuite.CheckEq("首次写入（expectedVersion=0）返回 1",
            await repo.SaveAsync(key, new PlayerState { Uid = 9001, Coins = 10 }, 0, ct).ConfigureAwait(false), 1L);

        // 状态字节数：真 JSON 长度（不是占位 0）。分区仓储的实现在另一处，
        // 那条路径由 [103] 在内存假件上钉住语义，这里只验单文档这条真实现。
        var estimated = repo.EstimateBytes(key, new PlayerState { Uid = 9001, Coins = 10 });
        SelfTestSuite.Check("EstimateBytes 给出正的 JSON 长度（-1 = 没实现，0 = 骗人）",
            estimated > 0, $"({estimated})");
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

        // ── 围栏（fence 列）──
        // 这一段只能靠真库：条件 UPDATE 的 `AND fence <= @fence`、`UseAffectedRows=true` 下
        // 「影响 0 行」的含义、以及「无任期写入不 SET fence」这三件事，编译期一律看不出来。
        await FenceAsync(options, ct).ConfigureAwait(false);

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

        // ── 审计与录像：两条只被宿主「建表」用到的实现 ──
        // 这两个适配器在 --mysql 主自测里一行业务都不写（审计/录像用例都跑内存实现），
        // 所以它们的列类型往返（TINYINT→bool、ulong→hex、DATETIME）只能在这里验。
        await AuditAsync(options).ConfigureAwait(false);
        await RecordingAsync(options).ConfigureAwait(false);

        // 探针表保持干净，下一轮从零开始
        await DropTableAsync(options, repo.Table).ConfigureAwait(false);
        await DropTableAsync(options, outbox.Table).ConfigureAwait(false);
        await DropTableAsync(options, timers.Table).ConfigureAwait(false);
        // 版本账本表也是这个探针建的：漏掉它，跑完就在探针库里留一张 apex_probe_schema，
        // 与「跑完再 DROP」的承诺不符，而且下一轮 --reset-store 之前会一直是脏的。
        await DropTableAsync(options, $"{ProbePrefix}_schema").ConfigureAwait(false);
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

        // 中途失败必须是返回值而不是异常（契约：异常通道只留给「整批连不上库」），
        // 并且已成功的那条要照实返回（丢掉了 Actor 就会重放 = 二次扣款），
        // 没跑到的不能留成 default(StateWriteOutcome)——那等于「成功、版本 0」。
        var aborted = await BatchUnderRowLockAsync(options, partitioned.Table).ConfigureAwait(false);
        SelfTestSuite.Check("批量写被行锁挡住时仍走返回值而不是抛异常", aborted is not null);
        SelfTestSuite.Check("中断时已成功的那条 outcome 被保留（不是整批失败）", aborted?.completedKept == true);
        SelfTestSuite.Check("中断时没跑的与失败的那条都标成失败（没有 default 漏网）",
            aborted?.restFailed == true);
        SelfTestSuite.Check("中断前已落库的那条确实在库里", aborted?.landed == true);

        // 取消是调用方的意图，必须原样冒出去，不能被降级成「失败结果」
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            var cancelError = await ExpectAnyErrorAsync(
                () => partitioned.SaveBatchAsync(writes, canceled.Token)).ConfigureAwait(false);
            SelfTestSuite.Check("批量写取消时原样抛 OperationCanceledException",
                cancelError is OperationCanceledException);
        }

        await partitioned.DeleteAsync(key, ct).ConfigureAwait(false);
        SelfTestSuite.Check("分区删除后读回 null",
            await partitioned.LoadAsync(key, ct).ConfigureAwait(false) is null);

        await DropTableAsync(options, partitioned.Table).ConfigureAwait(false);
    }

    /// <summary>审计端：只追加、按目标倒序读、可空字段往返。</summary>
    private static async Task AuditAsync(MySqlOptions options)
    {
        var ct = CancellationToken.None;
        var audit = new MySqlAuditSink(options);
        await DropTableAsync(options, audit.Table).ConfigureAwait(false);
        await audit.CreateSchemaAsync().ConfigureAwait(false);

        var at1 = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        await audit.WriteAsync(new AuditEntry(at1, 11, "grant", 42, "dev-1", "note-1"), ct)
            .ConfigureAwait(false);
        await audit.WriteAsync(new AuditEntry(at1.AddMinutes(5), 12, "revoke", 42, null, null), ct)
            .ConfigureAwait(false);
        await audit.WriteAsync(new AuditEntry(at1.AddMinutes(10), 13, "grant", 99, "dev-3", "other"), ct)
            .ConfigureAwait(false);

        var forTarget = await audit.RecentForTargetAsync(42, 10, ct).ConfigureAwait(false);
        SelfTestSuite.CheckEq("审计按目标过滤后剩 2 条", forTarget.Count, 2);
        SelfTestSuite.CheckEq("审计按时间倒序（最新在前）", forTarget[0].Action, "revoke");
        SelfTestSuite.CheckEq("审计时间戳往返无损", forTarget[1].AtUtc, at1);
        SelfTestSuite.CheckEq("审计可空设备号往返无损", forTarget[1].DeviceId, "dev-1");
        SelfTestSuite.CheckEq("审计可空详情往返无损", forTarget[1].Detail, "note-1");
        SelfTestSuite.Check("审计写空设备号读回 null", forTarget[0].DeviceId is null);
        SelfTestSuite.CheckEq("审计 limit 生效（取 1 条）",
            (await audit.RecentForTargetAsync(42, 1, ct).ConfigureAwait(false)).Count, 1);
        SelfTestSuite.CheckEq("审计对没被操作过的账号读回 0 条",
            (await audit.RecentForTargetAsync(4242, 10, ct).ConfigureAwait(false)).Count, 0);

        await DropTableAsync(options, audit.Table).ConfigureAwait(false);
    }

    /// <summary>录像端：upsert 同一场、列类型往返、显式清理只删过期的。</summary>
    private static async Task RecordingAsync(MySqlOptions options)
    {
        // 录像接口本身是同步的（IBattleRecordingSink），但探针是异步方法：建的删表的等待走 await。
        var recordings = new MySqlBattleRecordingSink(options);
        await DropTableAsync(options, recordings.Table).ConfigureAwait(false);
        await recordings.CreateSchemaAsync().ConfigureAwait(false);

        // 故意用超过 int32 的值：seed 是 ulong，MySQL 没有无符号 64 位，存的是 16 进制字符串
        const ulong seed = 0xFEDC_BA98_7654_3210UL;
        const ulong hash = 0x0123_4567_89AB_CDEFUL;
        var old = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        // 带 123 微秒：DATETIME(6) 之外的精度（DATETIME 秒级）会把它抹平，
        // 这条断言就是用来抓「列精度写错」的
        var fresh = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1230);

        recordings.Record(new BattleRecording(7001, 42, seed, 3,
            new byte[] { 1, 2 }, new byte[] { 3, 4, 5 }, hash, 120, 8, 1, true, old));

        SelfTestSuite.Check("录像不存在的场次找回来是 null", recordings.Find(9999) is null);

        var found = recordings.Find(7001);
        SelfTestSuite.CheckEq("录像种子（ulong）往返无损", found?.Seed, seed);
        SelfTestSuite.CheckEq("录像摘要（ulong）往返无损", found?.ResultHash, hash);
        SelfTestSuite.CheckEq("录像规则版本往返无损", found?.RuleVersion, 3);
        // byte[] 必须按内容比：CheckEq 用的是 EqualityComparer<T>.Default，对数组就是引用相等
        SelfTestSuite.Check("录像 setup 字节往返无损", found is not null && found.Setup.SequenceEqual(new byte[] { 1, 2 }));
        SelfTestSuite.Check("录像 commands 字节往返无损",
            found is not null && found.Commands.SequenceEqual(new byte[] { 3, 4, 5 }));
        SelfTestSuite.CheckEq("录像 ticks 往返无损", found?.Ticks, 120);
        SelfTestSuite.CheckEq("录像 actions 往返无损", found?.Actions, 8);
        SelfTestSuite.CheckEq("录像胜方往返无损", found?.WinnerSide, 1);
        SelfTestSuite.Check("录像 matched（TINYINT→bool）往返无损", found?.Matched == true);
        SelfTestSuite.CheckEq("录像时间戳往返无损", found?.RecordedAtUtc, old);

        // 重传同一场：覆盖而不是撞主键（客户端的重试不该变成报错）
        recordings.Record(new BattleRecording(7001, 42, seed, 3,
            new byte[] { 9 }, new byte[] { 8 }, hash, 130, 9, 2, false, fresh));
        var replaced = recordings.Find(7001);
        SelfTestSuite.CheckEq("重传同一场覆盖 ticks", replaced?.Ticks, 130);
        SelfTestSuite.Check("重传同一场覆盖 matched", replaced?.Matched == false);
        SelfTestSuite.CheckEq("重传没有新增行（battle_id 是主键）",
            await CountRowsAsync(options, recordings.Table).ConfigureAwait(false), 1L);

        // 清理：只删 cutoff 之前的，新的一条留着。
        // 注意 7001 刚被重传成 fresh 时间戳了，所以这里要另造「旧」的当被删对象。
        recordings.Record(new BattleRecording(7002, 43, seed, 3,
            new byte[] { 1 }, new byte[] { 2 }, hash, 10, 1, 0, true, fresh));
        var cutoff = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        foreach (var staleId in new long[] { 7003, 7004, 7005 })
            recordings.Record(new BattleRecording(staleId, 44, seed, 3,
                new byte[] { 1 }, new byte[] { 2 }, hash, 10, 1, 0, true, old));

        // 一批只删 batch 条：这是 PruneAsync 在「表大到一次删不完」时的核心语义，
        // 断言必须同时看「删掉几条」和「还剩几条旧行」，否则删光也算绿。
        SelfTestSuite.CheckEq("Prune 一次只删 batch 条（删 2 条）",
            await recordings.PruneAsync(cutoff, 2).ConfigureAwait(false), 2);
        SelfTestSuite.CheckEq("删完一批后旧行还剩 1 条（没被一次删光）",
            await CountRowsAsync(options, recordings.Table,
                $"`recorded_at` < '{cutoff.DateTime:yyyy-MM-dd HH:mm:ss}'").ConfigureAwait(false), 1L);
        SelfTestSuite.CheckEq("再删一批把剩下的旧行删掉",
            await recordings.PruneAsync(cutoff, 100).ConfigureAwait(false), 1);
        SelfTestSuite.CheckEq("旧行已清空",
            await CountRowsAsync(options, recordings.Table,
                $"`recorded_at` < '{cutoff.DateTime:yyyy-MM-dd HH:mm:ss}'").ConfigureAwait(false), 0L);
        SelfTestSuite.Check("过期的那场被删掉了", recordings.Find(7003) is null);
        SelfTestSuite.Check("没过期的那场还在", recordings.Find(7002) is not null);
        SelfTestSuite.Check("被重传过的那场（时间戳已是新的）也还在", recordings.Find(7001) is not null);
        SelfTestSuite.CheckEq("微秒精度没被抹平（DATETIME(6) 而不是 DATETIME）",
            recordings.Find(7002)?.RecordedAtUtc, fresh);

        await DropTableAsync(options, recordings.Table).ConfigureAwait(false);
    }

    /// <summary>
    /// 让批量写「第二条」被行锁挡住超时，用来验证中断时**已完成的 outcome 被保留**。
    /// <para>
    /// 这里必须是行级锁而不是表级锁：表锁会让第一条就写不进去，<c>done</c> 恒等于 0，
    /// 那样即使代码把已完成的 outcome 全丢掉、甚至回退成「整批异常冒出」，断言也照样绿——
    /// 检查会变成永远为真的摆设。行锁 + 一条正常写入才真正压到 <c>done == 1</c> 那条路径。
    /// </para>
    /// </summary>
    private static async Task<(bool completedKept, bool restFailed, bool landed, Exception? error)?>
        BatchUnderRowLockAsync(MySqlOptions options, string table)
    {
        var tight = new MySqlOptions
        {
            ConnectionString = options.ConnectionString,
            TablePrefix = options.TablePrefix,
            OperationTimeout = TimeSpan.FromSeconds(1),
        };
        var repo = new MySqlPartitionedStateRepository<ProbePartitionedState>(tight, null, table);

        // 让 9702 已存在（版本 1），才有行可锁
        var lockedKey = StateKey.Of(ActorId.Player(9702));
        await repo.SavePartitionsAsync(lockedKey, new ProbePartitionedState { Coins = 10, Wins = 1 }, 0,
            new[] { ProbePartitionedState.Wallet }, CancellationToken.None).ConfigureAwait(false);

        var fastKey = StateKey.Of(ActorId.Player(9701));
        var writes = new[]
        {
            // 这条必须真的成功落库：它是「已完成的 outcome 不能丢」的实证
            new StateWrite<ProbePartitionedState>(fastKey,
                new ProbePartitionedState { Coins = 1, Wins = 1 }, 0, new[] { ProbePartitionedState.Wallet }),
            // 这条会被行锁挡住，1 秒后超时
            new StateWrite<ProbePartitionedState>(lockedKey,
                new ProbePartitionedState { Coins = 2, Wins = 2 }, 1, new[] { ProbePartitionedState.Wallet }),
        };

        await using var blocker = new MySqlConnection(options.ConnectionString);
        await blocker.OpenAsync().ConfigureAwait(false);
        await using var tx = blocker.BeginTransaction();
        await using var lockCmd = blocker.CreateCommand();
        lockCmd.Transaction = tx;
        lockCmd.CommandText =
            $"SELECT `id` FROM `{table}` WHERE `id` = @id FOR UPDATE";
        lockCmd.Parameters.Add(new MySqlParameter("@id", MySqlDbType.VarChar)
        {
            Value = $"{lockedKey.Value}#{ProbePartitionedState.Wallet.Name}",
        });
        await using (var reader = await lockCmd.ExecuteReaderAsync().ConfigureAwait(false))
        {
            if (!await reader.ReadAsync().ConfigureAwait(false)) return null; // 没锁上，检查无效
        }

        StateWriteOutcome[]? outcomes = null;
        Exception? thrown = null;
        try
        {
            outcomes = await repo.SaveBatchAsync(writes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            thrown = ex;
        }
        finally
        {
            await tx.RollbackAsync().ConfigureAwait(false);
        }

        if (thrown is not null || outcomes is null || outcomes.Length != writes.Length) return null;

        // 第一条：真的成功，版本推进到 1；它在库里必须能读到——这正是会被重放毁掉的那笔
        var landed = await repo.LoadAsync(fastKey, CancellationToken.None).ConfigureAwait(false);
        var completedKept = outcomes[0].Succeeded && outcomes[0].Version == 1 && landed?.State.Coins == 1;
        // 第二条与被中断后没跑到的：必须显式失败且带原因，绝不能是 default（= 成功、版本 0）
        var restFailed = true;
        for (int i = 1; i < outcomes.Length; i++)
            if (outcomes[i].Succeeded || outcomes[i].Error is null) restFailed = false;

        await repo.DeleteAsync(fastKey, CancellationToken.None).ConfigureAwait(false);
        await repo.DeleteAsync(lockedKey, CancellationToken.None).ConfigureAwait(false);
        return (completedKept, restFailed, landed is not null, outcomes[1].Error);
    }

    /// <summary>直接数行数：断言「重传没有新增行」只能看行数，不能看单条内容。</summary>
    /// <summary>
    /// 围栏列在真库上的语义：更低任期被拒、无任期写入不清零、迁移补列后老行可继续写。
    /// </summary>
    private static async Task FenceAsync(MySqlOptions options, CancellationToken ct)
    {
        var repo = new MySqlStateRepository<PlayerState>(options);
        var key = StateKey.Of(ActorId.Player(9301));
        await DropTableAsync(options, repo.Table).ConfigureAwait(false);
        await repo.CreateSchemaAsync().ConfigureAwait(false);

        SelfTestSuite.CheckEq("新表就带 fence 列（迁移不用等老库）",
            await ScalarAsync(options, $"""
                SELECT COUNT(*) FROM information_schema.COLUMNS
                 WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{repo.Table}' AND COLUMN_NAME = 'fence'
                """).ConfigureAwait(false), 1L);

        var v1 = await repo.SaveAsync(key, new PlayerState { Uid = 9301, Coins = 1 }, 0, 7, ct)
            .ConfigureAwait(false);
        SelfTestSuite.CheckEq("带任期写入拿到版本 1", v1, 1L);
        SelfTestSuite.CheckEq("任期写进了列里", await FenceOfAsync(options, repo.Table, key).ConfigureAwait(false), 7L);

        var lower = await ExpectFencedAsync(() =>
            repo.SaveAsync(key, new PlayerState { Uid = 9301, Coins = 99 }, v1, 5, ct)).ConfigureAwait(false);
        SelfTestSuite.Check("更低任期被拒", lower is not null);
        SelfTestSuite.CheckEq("拒绝里带自己的任期", lower?.WriterFence, 5L);
        SelfTestSuite.CheckEq("拒绝里带库里的任期", lower?.StoredFence, 7L);
        SelfTestSuite.CheckEq("被拒之后库里还是旧余额",
            (await repo.LoadAsync(key, ct).ConfigureAwait(false))?.State.Coins, 1L);

        // 无任期写入：UPDATE 里根本不 SET fence —— 于是库里任期保持 7，
        // 之后 6 仍然被拒。整份替换语义（Mongo 的 replace）在这里会把它清成 0。
        var v2 = await repo.SaveAsync(key, new PlayerState { Uid = 9301, Coins = 2 }, v1, null, ct)
            .ConfigureAwait(false);
        SelfTestSuite.CheckEq("无任期写入照常成功", v2, 2L);
        SelfTestSuite.CheckEq("无任期写入没把库里的任期清零",
            await FenceOfAsync(options, repo.Table, key).ConfigureAwait(false), 7L);
        var stillFenced = await ExpectFencedAsync(() =>
            repo.SaveAsync(key, new PlayerState { Uid = 9301, Coins = 98 }, v2, 6, ct)).ConfigureAwait(false);
        SelfTestSuite.Check("清零的话这里会写成功，而不是被拒", stillFenced is not null);
        SelfTestSuite.CheckEq("仍按库里的 7 拒绝", stillFenced?.StoredFence, 7L);

        var v3 = await repo.SaveAsync(key, new PlayerState { Uid = 9301, Coins = 3 }, v2, 8, ct)
            .ConfigureAwait(false);
        SelfTestSuite.CheckEq("更高任期写得进去", v3, 3L);
        SelfTestSuite.CheckEq("库里任期跟着推进",
            await FenceOfAsync(options, repo.Table, key).ConfigureAwait(false), 8L);

        // ── 迁移：老库（建表语句里没有 fence 列）──
        // 这才是真实升级路径：`CREATE TABLE IF NOT EXISTS` 对已存在的表是空转，只能靠 ALTER 补。
        // 用独立表前缀，免得把上面那些行删掉、影响后面的段（第一次写这段就是栽在这上面：
        // 删完表，后面「经济类操作」的 DeleteAsync 直接砸表不存在）。
        var migOptions = new MySqlOptions
        {
            ConnectionString = options.ConnectionString,
            TablePrefix = options.TablePrefix + "_mig",
            OperationTimeout = options.OperationTimeout,
        };
        var migRepo = new MySqlStateRepository<PlayerState>(migOptions);
        await DropTableAsync(migOptions, migRepo.Table).ConfigureAwait(false);
        await ExecuteAsync(migOptions, $"""
            CREATE TABLE `{migRepo.Table}` (
                `id` VARCHAR(191) NOT NULL,
                `version` BIGINT NOT NULL,
                `body` MEDIUMBLOB NOT NULL,
                `updated_at` DATETIME(6) NOT NULL,
                PRIMARY KEY (`id`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
            """).ConfigureAwait(false);
        await ExecuteAsync(migOptions,
            $"INSERT INTO `{migRepo.Table}` (`id`, `version`, `body`, `updated_at`) VALUES (@id, 5, @body, UTC_TIMESTAMP(6))",
            ("@id", key.Value),
            ("@body", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new PlayerState { Uid = 9301, Coins = 42 }, DemoJson.Default.PlayerState)))
            .ConfigureAwait(false);

        await migRepo.CreateSchemaAsync().ConfigureAwait(false);
        SelfTestSuite.CheckEq("迁移把 fence 列补上了（老库不重建表）",
            await ScalarAsync(migOptions, $"""
                SELECT COUNT(*) FROM information_schema.COLUMNS
                 WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{migRepo.Table}' AND COLUMN_NAME = 'fence'
                """).ConfigureAwait(false), 1L);
        SelfTestSuite.CheckEq("老行默认任期是 0（不是 NULL，也不是随机的）",
            await FenceOfAsync(migOptions, migRepo.Table, key).ConfigureAwait(false), 0L);
        var migrated = await migRepo.SaveAsync(key, new PlayerState { Uid = 9301, Coins = 43 }, 5, 1, ct)
            .ConfigureAwait(false);
        SelfTestSuite.CheckEq("迁移后老行还能带任期继续写", migrated, 6L);
        SelfTestSuite.CheckEq("探针又一次证明自己不是空转：版本真的推进到 6",
            (await migRepo.LoadAsync(key, ct).ConfigureAwait(false))?.Version, 6L);

        await DropTableAsync(migOptions, migRepo.Table).ConfigureAwait(false);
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
    }

    private static async Task<long> ScalarAsync(MySqlOptions options, string sql)
    {
        await using var conn = new MySqlConnection(options.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync().ConfigureAwait(false));
    }

    private static async Task ExecuteAsync(MySqlOptions options, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new MySqlConnection(options.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static Task<long> FenceOfAsync(MySqlOptions options, string table, StateKey key)
        => ScalarAsync(options, $"SELECT `fence` FROM `{table}` WHERE `id` = '{key.Value}'");
    private static async Task<long> CountRowsAsync(MySqlOptions options, string table, string? where = null)
    {
        await using var conn = new MySqlConnection(options.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = where is null
            ? $"SELECT COUNT(*) FROM `{table}`"
            : $"SELECT COUNT(*) FROM `{table}` WHERE {where}";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync().ConfigureAwait(false));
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

    internal sealed class ProbePartitionBody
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

/// <summary>
/// 探针的分区体快照的 source-gen 元数据。只登记 <see cref="MySqlProbe.ProbePartitionBody"/>：
/// 分区仓储是按 <c>BodyTypeOf</c> 给出的类型逐个序列化的，需要的是这一个；<c>JsonSerializerOptions</c>
/// 从上下文取，resolver 只认登记过的类型，AOT 下就不会退到反射。
/// </summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(MySqlProbe.ProbePartitionBody))]
internal partial class MySqlProbeJson : System.Text.Json.Serialization.JsonSerializerContext
{
}
