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

            // 整块集合（声明行 + summary 条目）一起被删：文件内部没有任何东西能证明它存在过。
            // 这不是缺陷，是格式的天花板；README 的保留策略一条要求外部记账。
            // 这里只断言「它确实装得进去」——把「静默少一个集合」写成期望行为，
            // 免得下一个人以为那是 bug 又去加一条猜出来的校验。
            // 注意：summary 是**一整行**，整行过滤会把 summary 一起删掉，那种情况上面已经测过
            // （没有 summary 一律拒绝）。这里要模拟的是「集合整个消失」，所以只从 summary 里
            // 摘掉那个键，再删掉它的声明行。
            var dropWhole = Path.Combine(shapeDir, "drop_whole.jsonl");
            await File.WriteAllLinesAsync(dropWhole,
                lines.Where(x => !(x.Contains("\"collection\":\"empty_marker\"", StringComparison.Ordinal)))
                    .Select(x => x.Contains("\"summary\"", StringComparison.Ordinal)
                        ? x.Replace(",\"empty_marker\":0", string.Empty, StringComparison.Ordinal)
                            .Replace("\"empty_marker\":0,", string.Empty, StringComparison.Ordinal)
                        : x)
                    .ToArray(), ct).ConfigureAwait(false);
            var wholeDropped = await ThrowsAsync<InvalidDataException>(() =>
                MongoBackup.RestoreAsync(client.GetDatabase(restoreDb + "_other"), dropWhole,
                    allowDifferentDatabase: true, ct: CancellationToken.None)).ConfigureAwait(false);
            SelfTestSuite.Check("整块集合被删时文件自检发现不了（格式的天花板，需外部记账）",
                !wholeDropped, "（居然被拒了——那说明有新校验，把这条注释一起改）");

            // 恢复耗时要看得见：RTO 不是一个可以猜的数字。
            Console.WriteLine($"   备份 {backup.Documents} 条 / {backup.Bytes} 字节，耗时 {backup.Elapsed.TotalMilliseconds:F0}ms；" +
                              $"恢复 {restore.Documents} 条 / {restore.Indexes} 个索引，耗时 {restore.Elapsed.TotalMilliseconds:F0}ms");
        }
        finally
        {
            // 一条漏删的探针库会活到下次演练，然后让「非空库默认拒绝」这条判据永远红。
            foreach (var name in new[] { sourceDb, restoreDb, restoreDb + "_other", restoreDb + "_trunc", restoreDb + "_v0", sourceDb + "_cli" })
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
