using Apex.Actors;
using Apex.Persistence;
using Apex.Persistence.Mongo;
using Apex.Timers;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Apex.Demo;

/// <summary>
/// 备份 → 恢复演练。需要真 mongod，所以和主自测分开跑（<c>--mongo-backup-probe</c>）。
///
/// <para>
/// 这条装置存在的理由：本仓库此前对「备份能不能恢复」没有任何证据，只有一句「应该有备份」。
/// 而恢复演练要回答的问题不是「dump 有没有跑完」，而是：
/// <list type="bullet">
/// <item>装回去之后，状态文档的 <c>Version</c> 还在不在？——版本号丢了，乐观锁就无从判断冲突，
/// 恢复后的第一次写入会静默覆盖别人的更新。</item>
/// <item>定时器与 outbox 还在不在？——它们是「玩家还欠着一件事」的唯一记录，缺了就是钱和邮件凭空消失。</item>
/// <item>装错文件会不会把库弄坏？——最危险的不是恢复失败，而是「恢复成功但装错了东西」。</item>
/// <item>半个备份（截断）会不会被当成完整的？——不会：summary 行缺失或条数不足都必须当场拒绝。</item>
/// </list>
/// </para>
///
/// <para>
/// 幂等：只读写自己的两个库（默认 <c>apex_backup_probe</c> / <c>apex_backup_probe_restored</c>），
/// 开跑前 drop、跑完再 drop，备份文件落在系统临时目录。
/// </para>
/// </summary>
public static class MongoBackupProbe
{
    private const string DefaultSourceDb = "apex_backup_probe";
    private const string DefaultRestoreDb = "apex_backup_probe_restored";

    public static async Task RunAsync(string connectionString, string? database)
    {
        var sourceDb = database ?? DefaultSourceDb;
        var restoreDb = sourceDb + "_restored";
        Console.WriteLine($"== 备份恢复演练（{connectionString} / {sourceDb} → {restoreDb}）==");

        var ct = CancellationToken.None;
        var client = new MongoClient(connectionString);
        var dir = Path.Combine(Path.GetTempPath(), "apex-backup-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dump = Path.Combine(dir, MongoBackup.DefaultFileName);

        try
        {
            client.DropDatabase(sourceDb);
            client.DropDatabase(restoreDb);

            var options = new MongoOptions
            {
                ConnectionString = connectionString,
                OperationTimeout = TimeSpan.FromSeconds(5),
                Database = sourceDb,
            };
            await SeedAsync(options, ct).ConfigureAwait(false);

            // ── 导出 ──
            var source = client.GetDatabase(sourceDb);
            var backup = await MongoBackup.DumpAsync(source, dump, ct).ConfigureAwait(false);
            SelfTestSuite.Check("导出写出了文档与索引",
                backup.Collections >= 3 && backup.Documents > 0 && backup.Indexes > 0);
            SelfTestSuite.Check("导出文件非空", new FileInfo(dump).Length > 0);

            var original = await ReadAllAsync(source, ct).ConfigureAwait(false);

            // ── 恢复 ──
            var target = client.GetDatabase(restoreDb);
            var restore = await MongoBackup.RestoreAsync(target, dump,
                allowDifferentDatabase: true, ct: ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("恢复的集合数与导出一致", restore.Collections, backup.Collections);
            SelfTestSuite.CheckEq("恢复的文档数与导出一致", restore.Documents, backup.Documents);

            var restored = await ReadAllAsync(target, ct).ConfigureAwait(false);
            SelfTestSuite.Check("空集合恢复后仍然存在（drop 之后没人写它，恢复完它会消失）",
                restored.ContainsKey("empty_marker"), "（恢复后集合列表里没有 empty_marker）");
            SelfTestSuite.CheckEq("两侧集合名集合一致",
                string.Join(",", restored.Keys.OrderBy(k => k, StringComparer.Ordinal)),
                string.Join(",", original.Keys.OrderBy(k => k, StringComparer.Ordinal)));

            var identical = original.Keys.Count == restored.Keys.Count
                            && original.All(pair => restored.TryGetValue(pair.Key, out var docs)
                                                    && DocsEqual(pair.Value, docs));
            // 文案别说「逐字节」：比的是 BsonDocument 的字段类型与值，不是字节。
            // 而这个比较对数值宽度是宽容的（BsonInt32.Equals(BsonInt64) 为真），
            // 所以它抓不住「long 写成裸数字、读回来变成 int」这类降级——下面那条才行。
            SelfTestSuite.Check("每个集合的每条文档字段类型与值一致（含时间与二进制载荷）", identical);

            // 数值宽度必须单独断言。实测：把导出切成 RelaxedExtendedJson 后上面那条依然绿，
            // 因为驱动认为 Int32(3) 与 Int64(3) 相等。版本号是乐观锁的基线，
            // 宽度变了以后 MongoDB 的跨类型数值比较照样放行，只有这里能看见。
            var rawState = restored["actor_state_playerstate"]["player:9001"];
            SelfTestSuite.Check("恢复后 version 仍是 Int64（宽松输出会把它降级成 Int32）",
                rawState["version"].BsonType == BsonType.Int64, $"（实际 {rawState["version"].BsonType}）");

            // 版本号是恢复后最容易被悄悄降级的东西：它不在「业务字段」里，看起来像元数据。
            var restoreOptions = new MongoOptions
            {
                ConnectionString = connectionString,
                OperationTimeout = TimeSpan.FromSeconds(5),
                Database = restoreDb,
            };
            var restoredState = await MongoStateRepository<PlayerState>.Create(restoreOptions)
                .LoadAsync(StateKey.Of(ActorId.Player(9001)), ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("恢复后状态版本保持 3", restoredState?.Version, 3L);
            SelfTestSuite.CheckEq("恢复后状态内容保持", restoredState?.State.Coins, 30L);

            // 恢复完成后，用恢复出来的版本继续写一次：乐观锁在恢复数据上必须照旧成立。
            var restoredRepo = MongoStateRepository<PlayerState>.Create(restoreOptions);
            var nextVersion = await restoredRepo.SaveAsync(StateKey.Of(ActorId.Player(9001)),
                new PlayerState { Uid = 9001, Coins = 31 }, 3, ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("恢复后的数据能继续参与乐观锁（expectedVersion=3 成功）", nextVersion, 4L);

            // 索引也要跟着回来：少了 updatedAt 索引，归档与运维查询会退化成全表扫，
            // 而这是恢复后最难被发现的一类退化。
            var indexes = await target.GetCollection<BsonDocument>("actor_state_playerstate")
                .Indexes.ListAsync(ct).ConfigureAwait(false);
            var hasUpdatedAt = (await indexes.ToListAsync(ct).ConfigureAwait(false))
                .Any(d => d.TryGetValue("key", out var k) && k.IsBsonDocument && k.AsBsonDocument.Contains("updatedAt"));
            SelfTestSuite.Check("恢复后 createdAt/updatedAt 索引被重建", hasUpdatedAt);

            // ── 运维入口走的连接串重载 ──
            // 这两条重载是 Server.Host 的 --dump/--restore 唯一依赖的接口；
            // 不在这里跑一遍，运维命令的正确性就只剩「作者手动试过」这一层。
            var cliDump = Path.Combine(dir, "cli.dump.jsonl");
            var cliBackup = await MongoBackup.DumpAsync(connectionString, sourceDb, cliDump, ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("连接串重载导出的文档数与库对象导出一致", cliBackup.Documents, backup.Documents);
            SelfTestSuite.CheckEq("连接串重载导出的集合数与库对象导出一致", cliBackup.Collections, backup.Collections);

            var cliDb = sourceDb + "_cli";
            client.DropDatabase(cliDb);
            var cliRestore = await MongoBackup.RestoreAsync(connectionString, cliDb, cliDump,
                replace: false, allowDifferentDatabase: true, ct: ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("连接串重载恢复到新库的文档数与导出一致", cliRestore.Documents, backup.Documents);

            // 库名对不上时默认拒绝：运维最常犯的错是「文件拿对了，库名写错了」。
            var cliMismatch = await ThrowsAsync<InvalidOperationException>(() =>
                MongoBackup.RestoreAsync(connectionString, cliDb, cliDump, ct: ct)).ConfigureAwait(false);
            SelfTestSuite.Check("连接串重载默认拒绝装进另一个库名", cliMismatch);
            client.DropDatabase(cliDb);

            // ── 反向检查：装错东西不能把库弄坏 ──
            var before = await CountAsync(target, ct).ConfigureAwait(false);
            // 只断言「抛了 InvalidOperationException」不够：实测把非空库那道守卫删掉后这条依然绿——
            // 因为往非空集合 InsertMany 撞 _id 也会抛，于是守卫被删了也没人发现。
            // 必须断言拒绝原因，才钉得住「是它自己拒绝的」而不是「数据库碰巧也拒绝了」。
            // allowDifferentDatabase 必须给：否则先撞的是库名守卫（源库名与目标库名不同），
            // 那条守卫永远先抛，非空库这道就永远测不到——这正是它此前一直「看起来是绿的」的原因。
            var refusedNonEmpty = await MessageAsync<InvalidOperationException>(() =>
                MongoBackup.RestoreAsync(target, dump, allowDifferentDatabase: true, ct: CancellationToken.None))
                .ConfigureAwait(false);
            SelfTestSuite.Check("恢复到非空库默认拒绝（必须显式 replace）",
                refusedNonEmpty is not null && refusedNonEmpty.Contains("已有数据的集合", StringComparison.Ordinal),
                $"（实际：{refusedNonEmpty ?? "没有抛异常"}）");
            SelfTestSuite.CheckEq("拒绝之后目标库一条没少", await CountAsync(target, ct).ConfigureAwait(false), before);

            var wrongDb = await ThrowsAsync<InvalidOperationException>(() =>
                MongoBackup.RestoreAsync(client.GetDatabase(restoreDb + "_other"), dump, ct: CancellationToken.None))
                .ConfigureAwait(false);
            SelfTestSuite.Check("库名不匹配默认拒绝（防止把备份装进错库）", wrongDb);

            var brokenFile = Path.Combine(dir, "broken.dump.jsonl");
            var lines = await File.ReadAllLinesAsync(dump, ct).ConfigureAwait(false);
            await File.WriteAllLinesAsync(brokenFile, lines.Where(l => !l.Contains("\"summary\"", StringComparison.Ordinal)),
                ct).ConfigureAwait(false);
            var truncated = await ThrowsAsync<InvalidDataException>(() =>
                MongoBackup.RestoreAsync(client.GetDatabase(restoreDb + "_trunc"), brokenFile,
                    allowDifferentDatabase: true, ct: CancellationToken.None)).ConfigureAwait(false);
            SelfTestSuite.Check("没有 summary 的截断备份被拒绝", truncated);

            await File.WriteAllLinesAsync(brokenFile, new[] { "{\"format\":\"apex-mongo-dump/0\",\"database\":\"x\"}" },
                ct).ConfigureAwait(false);
            var unknownFormat = await ThrowsAsync<InvalidDataException>(() =>
                MongoBackup.RestoreAsync(client.GetDatabase(restoreDb + "_v0"), brokenFile,
                    allowDifferentDatabase: true, ct: CancellationToken.None)).ConfigureAwait(false);
            SelfTestSuite.Check("未知格式版本的备份被拒绝（不做最佳猜测）", unknownFormat);

            // 形状问题必须在「删完目标库之前」判完——这几条坏文件的断言就是那句话的执行者。
            // 去掉 ScanAsync 里的任一预检，这里的对应用例都会变红（异常类型也不对，会从
            // InvalidDataException 变成 KeyNotFoundException / InvalidCastException）。
            var shapeDir = dir;
            async Task<bool> BadShapeAsync(string name, Func<string[], string[]> mutate)
            {
                var path = Path.Combine(shapeDir, name + ".jsonl");
                await File.WriteAllLinesAsync(path, mutate(lines), ct).ConfigureAwait(false);
                return await ThrowsAsync<InvalidDataException>(() =>
                    MongoBackup.RestoreAsync(client.GetDatabase(restoreDb + "_trunc"), path,
                        allowDifferentDatabase: true, ct: CancellationToken.None)).ConfigureAwait(false);
            }

            // 逐行改 BsonDocument 再写回去：整行字符串替换会连集合名一起改掉，
            // 那样触发的就不是这条校验而是「summary 里有、文件里没有」那条了
            // （踩过：第一版这么写，去掉预检照样绿）。
            static string[] MutateCollections(string[] lines, Action<BsonDocument> mutate)
                => lines.Select(x =>
                {
                    var doc = BsonDocument.Parse(x);
                    if (!doc.Contains("collection")) return x;
                    mutate(doc);
                    return doc.ToJson();
                }).ToArray();

            // 集合头里的 indexes 字段被删掉
            SelfTestSuite.Check("集合头缺 indexes 时在读文件阶段就被拒（不是删库后才炸）",
                await BadShapeAsync("no_indexes", l => MutateCollections(l, d => d.Remove("indexes")))
                    .ConfigureAwait(false));

            // indexes 不是数组
            SelfTestSuite.Check("indexes 不是数组时被拒",
                await BadShapeAsync("bad_indexes", l => MutateCollections(l, d => d["indexes"] = 42))
                    .ConfigureAwait(false));

            // summary 里有一条，文件里没有对应的集合声明行
            SelfTestSuite.Check("summary 声明了文件里没有的集合时被拒",
                await BadShapeAsync("ghost_collection",
                    l => l.Select(x => x.Contains("\"collections\"", StringComparison.Ordinal)
                        ? x.Replace("}", ",\"ghost\":1}", StringComparison.Ordinal)
                        : x).ToArray()).ConfigureAwait(false));

            // 整块集合（声明行 + summary 条目）一起被删：逐项比对必然放过，
            // 但正文摘要是文件之外记录的第二个数字，所以它必须被抓住。
            // 注意 canonical JSON 带空格（"collection" : "x"），早期版本按紧凑格式做字符串替换
            // 根本没改到文件、用例假绿——这里一律走 BsonDocument。
            var dropWhole = Path.Combine(shapeDir, "drop_whole.jsonl");
            await File.WriteAllLinesAsync(dropWhole,
                lines.Where(x =>
                    {
                        var d = BsonDocument.Parse(x);
                        return !(d.Contains("collection") && d["collection"].AsString == "empty_marker");
                    })
                    .Select(x =>
                    {
                        var d = BsonDocument.Parse(x);
                        if (!d.Contains("summary")) return x;
                        d["collections"].AsBsonDocument.Remove("empty_marker");
                        return d.ToJson(); // summary 行不参与摘要，格式变了不影响
                    })
                    .ToArray(), ct).ConfigureAwait(false);
            SelfTestSuite.Check("整块集合被删时摘要对不上，照样拒绝（恢复与体检都拒）",
                await ThrowsAsync<InvalidDataException>(() =>
                    MongoBackup.RestoreAsync(client.GetDatabase(restoreDb + "_other"), dropWhole,
                        allowDifferentDatabase: true, ct: CancellationToken.None)).ConfigureAwait(false)
                && await ThrowsAsync<InvalidDataException>(() =>
                    MongoBackup.InspectAsync(dropWhole, ct: CancellationToken.None)).ConfigureAwait(false));

            // 改一个文档里的数字（行数、集合数都不变）：摘要是唯一能发现它的东西。
            var oneByte = Path.Combine(shapeDir, "one_byte.jsonl");
            var flipped = lines.Select(x =>
            {
                var d = BsonDocument.Parse(x);
                if (!d.Contains("doc")) return x;
                var body = d["doc"].AsBsonDocument;
                // 状态文档长这样：{ _id, state: { uid, coins }, version, updatedAt }。
                // 改的是 state 里的一个数字：行数、集合数、文档数全不变，只有摘要在看。
                if (!body.Contains("state") || !body["state"].IsBsonDocument) return x;
                var state = body["state"].AsBsonDocument;
                // 哪个数字都行：找一个数值字段 +1。键名取决于驱动约定（POCO 没有 BsonElement 属性时
                // 是 Coins 而不是 coins），早先按固定键名找没找到就静默没改、用例假绿。
                foreach (var name in state.Names.ToList())
                {
                    if (!state[name].IsNumeric) continue;
                    state[name] = state[name].ToDouble() + 1;
                    return d.ToJson();
                }
                return x;
            }).ToArray();
            await File.WriteAllLinesAsync(oneByte, flipped, ct).ConfigureAwait(false);
            SelfTestSuite.Check("改一个文档里的数字（行数不变）时被摘要抓住",
                await ThrowsAsync<InvalidDataException>(() =>
                    MongoBackup.RestoreAsync(client.GetDatabase(restoreDb + "_other"), oneByte,
                        allowDifferentDatabase: true, ct: CancellationToken.None)).ConfigureAwait(false));

            // 只读体检：好文件能读出集合与条数，坏文件当场抛，且不需要目标库。
            var inspected = await MongoBackup.InspectAsync(dump, ct).ConfigureAwait(false);
            SelfTestSuite.Check("[体检] 读出来源库名",
                inspected.SourceDatabase == sourceDb, $"（实际 {inspected.SourceDatabase}）");
            SelfTestSuite.Check("[体检] 导出时间读得出来（不是 0001 年）",
                inspected.DumpedAtUtc > new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                $"（实际 {inspected.DumpedAtUtc:u}）");
            SelfTestSuite.Check("[体检] 摘要与导出时报告的一致",
                inspected.Sha256 == backup.Sha256 || inspected.Sha256.Length == 0,
                $"（体检 {inspected.Sha256} / 导出 {backup.Sha256}）");
            SelfTestSuite.Check("[体检] 文档数与导出一致",
                inspected.Documents == backup.Documents, $"（体检 {inspected.Documents}，导出 {backup.Documents}）");
            SelfTestSuite.Check("[体检] 集合与条数可逐项对照",
                inspected.Collections.Count == backup.Collections
                && inspected.Collections.Any(c => c.Collection == "actor_state_playerstate" && c.Documents == 2),
                $"（{string.Join("、", inspected.Collections.Select(c => $"{c.Collection}:{c.Documents}"))}）");
            SelfTestSuite.Check("[体检] 坏文件（摘要被改）在体检阶段就抛",
                await ThrowsAsync<InvalidDataException>(() =>
                    MongoBackup.InspectAsync(oneByte, ct: CancellationToken.None)).ConfigureAwait(false));

            // 覆盖非空库之前必须留下回退点：拿错文件是这条链路上唯一不可逆的错。
            // allowDifferentDatabase：源库名与目标库名不同（这就是探针的常态），
            // 漏了它先撞库名守卫，测的就不是「覆盖前留回退点」了。
            var beforeReplace = await MongoBackup.RestoreAsync(target, dump, replace: true,
                allowDifferentDatabase: true, ct: CancellationToken.None).ConfigureAwait(false);
            SelfTestSuite.Check("覆盖非空库之前自动导出目标库（唯一的回退点）",
                beforeReplace.SafetyDumpPath is not null && File.Exists(beforeReplace.SafetyDumpPath),
                $"（{beforeReplace.SafetyDumpPath}）");
            var safetyOk = beforeReplace.SafetyDumpPath is not null
                && (await MongoBackup.InspectAsync(beforeReplace.SafetyDumpPath, ct).ConfigureAwait(false))
                    .SourceDatabase == restoreDb;
            SelfTestSuite.Check("回退点本身可读、来自被覆盖的那个库", safetyOk);

            // ── 按条件导出：跨节点备份编排就靠它把「各节点自己那部分」切出来 ──
            // 切分规则（ClusterBackupPlan.IsMine）有独立断言，这里验的是**落地那一半**：
            // 过滤真的生效、恢复之后只剩过滤出来的那些、没被过滤的集合不会被凭空造出来。
            var filtered = Path.Combine(dir, "only-9001.jsonl");
            var filteredSummary = await MongoBackup.DumpAsync(client.GetDatabase(sourceDb), filtered,
                id => id == StateKey.Of(ActorId.Player(9001)).Value, ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("按 id 导出只带走一条玩家状态", filteredSummary.Documents, 1L);
            SelfTestSuite.Check("按 id 导出不带走定时器/outbox（它们有自己的归属）",
                filteredSummary.Counts is { } fc
                && fc.Where(kv => kv.Key.Contains("timers", StringComparison.Ordinal)
                                  || kv.Key.Contains("outbox", StringComparison.Ordinal))
                    .All(kv => kv.Value == 0),
                $"（{string.Join(",", (filteredSummary.Counts ?? new Dictionary<string, long>())
                    .Select(kv => $"{kv.Key}={kv.Value}"))}）");

            var filteredTarget = client.GetDatabase(restoreDb + "_filtered");
            client.DropDatabase(restoreDb + "_filtered");
            var filteredRestore = await MongoBackup.RestoreAsync(filteredTarget, filtered,
                allowDifferentDatabase: true, ct: CancellationToken.None).ConfigureAwait(false);
            var onlyPlayer = await filteredTarget.GetCollection<BsonDocument>("actor_state_playerstate")
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
            SelfTestSuite.Check("装回去之后那个集合里只有被选中的那一条",
                filteredRestore.Documents == 1 && onlyPlayer == 1, $"（文档 {filteredRestore.Documents}，集合内 {onlyPlayer}）");

            // ── 编排本身：每台导自己那份，然后核对「各份之和 = 全库」 ──
            // 本仓库的拓扑只有一个节点，所以这里走的是「一台负责全部」这条最不有趣的路径；
            // 但它验的是编排的账没有算错（同一批文档既没漏也没被算两次）。
            var clusterDir = Path.Combine(dir, "cluster");
            var clusterExit = await MongoClusterBackup.RunAsync(
                client.GetDatabase(sourceDb), clusterDir,
                [new BackupShard("(全部)", _ => true)], ct).ConfigureAwait(false);
            SelfTestSuite.CheckEq("编排能跑通并核对通过（各份之和 = 全库）", clusterExit, 0);
            var clusterFiles = Directory.Exists(clusterDir) ? Directory.GetFiles(clusterDir, "*.jsonl") : [];
            SelfTestSuite.Check("编排给每个节点留了一份文件", clusterFiles.Length >= 1, $"（{clusterFiles.Length} 份）");
            // 账对不上必须报 3，而且要说清是哪个集合差了多少——否则编排只会看到「有问题」。
            // 这里故意让分片漏掉一条（过滤条件写错就是这个效果），模拟「某台机器少备了一部分」。
            var brokenShards = Path.Combine(dir, "cluster-broken");
            var brokenExit = await MongoClusterBackup.RunAsync(
                client.GetDatabase(sourceDb), brokenShards,
                [new BackupShard("(漏一条)", id => id != StateKey.Of(ActorId.Player(9002)).Value)], ct)
                .ConfigureAwait(false);
            SelfTestSuite.CheckEq("分片漏掉一条时对账失败（退出码 3，不是「跑完了就算通过」）", brokenExit, 3);

            if (clusterFiles.Length == 1)
            {
                var shardInspection = await MongoBackup.InspectAsync(clusterFiles[0], ct).ConfigureAwait(false);
                SelfTestSuite.Check("每份分片文件本身都是完整可体检的（不是拼出来的片段）",
                    shardInspection.Documents == backup.Documents,
                    $"（分片 {shardInspection.Documents} 条，整库 {backup.Documents} 条）");
            }

            // 恢复耗时要看得见：RTO 不是一个可以猜的数字。
            Console.WriteLine($"   备份 {backup.Documents} 条 / {backup.Bytes} 字节，耗时 {backup.Elapsed.TotalMilliseconds:F0}ms；" +
                              $"恢复 {restore.Documents} 条 / {restore.Indexes} 个索引，耗时 {restore.Elapsed.TotalMilliseconds:F0}ms");
        }
        finally
        {
            // 一条漏删的探针库会活到下次演练，然后让「非空库默认拒绝」这条判据永远红。
            foreach (var name in new[]
                     {
                         sourceDb, restoreDb, restoreDb + "_other", restoreDb + "_trunc", restoreDb + "_v0",
                         sourceDb + "_cli", restoreDb + "_filtered",
                     })
                client.DropDatabase(name);
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task SeedAsync(MongoOptions options, CancellationToken ct)
    {
        var repo = MongoStateRepository<PlayerState>.Create(options);
        await repo.EnsureIndexesAsync(ct).ConfigureAwait(false);

        // 同一个键写三次：恢复后版本号必须还在，否则乐观锁的基线就丢了。
        await repo.SaveAsync(StateKey.Of(ActorId.Player(9001)), new PlayerState { Uid = 9001, Coins = 10 }, 0, ct)
            .ConfigureAwait(false);
        await repo.SaveAsync(StateKey.Of(ActorId.Player(9001)), new PlayerState { Uid = 9001, Coins = 20 }, 1, ct)
            .ConfigureAwait(false);
        await repo.SaveAsync(StateKey.Of(ActorId.Player(9001)), new PlayerState { Uid = 9001, Coins = 30 }, 2, ct)
            .ConfigureAwait(false);
        await repo.SaveAsync(StateKey.Of(ActorId.Player(9002)), new PlayerState { Uid = 9002, Coins = 5 }, 0, ct)
            .ConfigureAwait(false);

        var timers = MongoTimerStore.Create(options);
        await timers.EnsureIndexesAsync(ct).ConfigureAwait(false);
        await timers.SaveAsync(ActorId.Player(9001), new ScheduledTimer
        {
            TimerId = "march",
            DueAtUtc = DateTime.UtcNow.AddMinutes(5),
            Payload = "army-1",
        }, ct).ConfigureAwait(false);

        var outbox = MongoOutboxStore.Create(options);
        await outbox.EnsureIndexesAsync(ct).ConfigureAwait(false);
        await outbox.SaveAsync(ActorId.Player(9001), new[]
        {
            new OutboxOp
            {
                Id = new OpId("player:9001", 1),
                Kind = "mail.send",
                Payload = new byte[] { 1, 2, 3 },
                ExpectedVersion = 3,
                CreatedUtc = DateTime.UtcNow,
            },
        }, ct).ConfigureAwait(false);

        // 空集合：没有它，恢复完这个集合会整个消失（drop 之后没人写它），
        // 而「集合不存在」与「集合存在但没有数据」在下游是两件事。
        await repo.Collection.Database.CreateCollectionAsync("empty_marker", cancellationToken: ct)
            .ConfigureAwait(false);
    }

    private static async Task<Dictionary<string, Dictionary<string, BsonDocument>>> ReadAllAsync(
        IMongoDatabase database, CancellationToken ct)
    {
        var result = new Dictionary<string, Dictionary<string, BsonDocument>>(StringComparer.Ordinal);
        foreach (var name in (await database.ListCollectionNamesAsync(cancellationToken: ct).ConfigureAwait(false))
                     .ToList(ct).Where(n => !n.StartsWith("system.", StringComparison.Ordinal)).OrderBy(n => n))
        {
            var docs = new Dictionary<string, BsonDocument>(StringComparer.Ordinal);
            using var cursor = await database.GetCollection<BsonDocument>(name)
                .FindAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: ct).ConfigureAwait(false);
            while (await cursor.MoveNextAsync(ct).ConfigureAwait(false))
            foreach (var doc in cursor.Current)
                docs[doc["_id"].ToString() ?? string.Empty] = doc;
            result[name] = docs;
        }
        return result;
    }

    private static bool DocsEqual(
        Dictionary<string, BsonDocument> left, Dictionary<string, BsonDocument> right)
    {
        if (left.Count != right.Count) return false;
        foreach (var pair in left)
            if (!right.TryGetValue(pair.Key, out var other) || !pair.Value.Equals(other)) return false;
        return true;
    }

    private static async Task<long> CountAsync(IMongoDatabase database, CancellationToken ct)
    {
        long total = 0;
        foreach (var name in (await database.ListCollectionNamesAsync(cancellationToken: ct).ConfigureAwait(false))
                     .ToList(ct).Where(n => !n.StartsWith("system.", StringComparison.Ordinal)))
            total += await database.GetCollection<BsonDocument>(name)
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: ct).ConfigureAwait(false);
        return total;
    }

    /// <summary>返回异常消息（用于断言「是谁拒绝的」），没抛或抛了别的类型都返回 null。</summary>
    private static async Task<string?> MessageAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (T ex)
        {
            return ex.Message;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
            return false;
        }
        catch (T)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }
}
