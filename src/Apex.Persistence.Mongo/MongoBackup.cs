using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

namespace Apex.Persistence.Mongo;

/// <summary>一次备份的结果。数字都来自实际写出的内容，不是估算。</summary>
/// <param name="Counts">
/// 每个集合导出了多少条。<see cref="ClusterBackup"/> 靠它证明「各节点备份之和 = 全库」，
/// 只给总数不够：总数对上、分配错了（同一批玩家被两个节点各备份一次、另一批谁都没备份）
/// 一样会把总数凑对。
/// </param>
public sealed record BackupSummary(
    int Collections, long Documents, long Indexes, long Bytes, TimeSpan Elapsed, string Sha256 = "",
    IReadOnlyDictionary<string, long>? Counts = null);

/// <summary>一次恢复的结果。文档数取自实际插入的条数。</summary>
/// <param name="SafetyDumpPath">
/// <c>replace</c> 覆盖非空库之前，先把目标库自己导出的那份文件。为 null 表示没做（目标库是空的）。
/// </param>
public sealed record RestoreSummary(
    int Collections, long Documents, long Indexes, TimeSpan Elapsed, string? SafetyDumpPath = null);

/// <summary>
/// 只读体检的结果：这份备份能不能用、装进去会得到什么。
/// </summary>
public sealed record BackupInspection(
    string SourceDatabase, DateTime DumpedAtUtc, long Bytes, long Documents,
    IReadOnlyList<(string Collection, long Documents)> Collections, string Sha256);

/// <summary>
/// 整库导出/导入：把 <c>apex</c> 库里的每一个集合（含索引）写成一个文件，再原样装回去。
///
/// <para>
/// 为什么不用 <c>mongodump</c>：本仓库的验收装置必须能在没有 MongoDB 工具链的机器上跑，
/// 否则「备份可恢复」这条结论永远停在「文档写了」。驱动已经在依赖里，用它把
/// BSON 文档读出来写成 Canonical Extended JSON，类型（ObjectId / DateTime / Decimal128 / byte[]）
/// 才不会被降级成字符串——降级过的备份是**看起来成功、恢复后类型全变**的那种失败。
/// </para>
///
/// <para>
/// 文件是行式格式，便于截断检测：
/// <list type="number">
/// <item>首行 header：格式名、库名、导出时刻。</item>
/// <item>每个集合一行 <c>collection</c>（带该集合的索引定义原样副本），随后每行一个 <c>doc</c>。</item>
/// <item>末行 summary：每个集合的文档数。恢复时逐集合核对，条数不够即拒绝——
/// 半个备份比没有备份更危险，因为它长得像成功。</item>
/// </list>
/// </para>
///
/// <para>
/// 恢复默认<b>不覆盖</b>非空集合：把一周前的备份装回正在跑的生产库，是这类工具最容易造成的
/// 事故，而它只需要一个写错的库名。要覆盖必须显式 <c>replace: true</c>。
/// </para>
/// </summary>
public static class MongoBackup
{
    /// <summary>文件格式标识。变化即意味着旧备份装不进来，所以带版本号。</summary>
    public const string Format = "apex-mongo-dump/2";

    /// <summary>默认文件名。库名不进文件名：同一份目录里放多个库的备份时，文件名不该是猜谜。</summary>
    public const string DefaultFileName = "apex.dump.jsonl";

    private const int InsertBatch = 1000;

    /// <summary>
    /// 写文件时显式指定 Canonical Extended JSON，不靠驱动的默认值。
    /// <para>
    /// 为什么必须显式：默认输出模式是 relaxed，`long` 会写成裸数字 <c>3</c>，
    /// <see cref="BsonDocument.Parse(string)"/> 把它读回成 <c>BsonInt32</c>。
    /// 类型降级对业务字段是致命的——<c>version</c> 就是乐观锁的基线，宽窄一变，
    /// 「备份恢复后数据一致」这句话就只在反序列化器宽容的前提下成立。
    /// 靠默认值的保证会在驱动升级时静默失效，而这里没有别的东西会变红。
    /// </para>
    /// </summary>
    private static readonly JsonWriterSettings Canonical = new()
    {
        OutputMode = JsonOutputMode.CanonicalExtendedJson,
    };

    /// <summary>
    /// 运维入口用的重载：给连接串和库名，自己开客户端。
    /// <para>
    /// 放这一层而不是让宿主直接 new <c>MongoClient</c>：备份链路上唯一需要认识驱动的代码
    /// 应该和 wire 格式（dump 文件长什么样）待在一起——否则改一处格式要同时改两个项目。
    /// </para>
    /// </summary>
    public static async Task<BackupSummary> DumpAsync(
        string connectionString, string? database, string path, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        // using：MongoClient 带后台 cluster monitor 与连接池，用完即弃的实例不释放就是线程 + 套接字泄漏。
        using var client = new MongoClient(connectionString);
        return await DumpAsync(client.GetDatabase(database ?? DefaultDatabase), path, ct).ConfigureAwait(false);
    }

    /// <summary>运维入口用的重载，语义与 <see cref="RestoreAsync(IMongoDatabase,string,bool,bool,CancellationToken)"/> 完全一致。</summary>
    public static async Task<RestoreSummary> RestoreAsync(
        string connectionString, string? database, string path,
        bool replace = false, bool allowDifferentDatabase = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        using var client = new MongoClient(connectionString);
        return await RestoreAsync(client.GetDatabase(database ?? DefaultDatabase), path,
            replace, allowDifferentDatabase, ct).ConfigureAwait(false);
    }

    /// <summary>不指定库名时的目标库。与 <c>MongoOptions.Database</c> 的默认值一致。</summary>
    public const string DefaultDatabase = "apex";

    /// <summary>不筛文档的导出（等价于 <c>includeDocumentId: null</c>）。</summary>
    public static Task<BackupSummary> DumpAsync(IMongoDatabase database, string path, CancellationToken ct)
        => DumpAsync(database, path, null, ct);

    /// <summary>
    /// 导出整库到 <paramref name="path"/>。父目录不存在就建。
    /// </summary>
    /// <param name="includeDocumentId">
    /// 只导出 <c>_id</c> 满足条件的文档（<see cref="ClusterBackup"/> 用来「每个节点只备份自己名下那部分」）。
    /// 为 null 时导出全部。过滤在客户端做：条件是「这个 id 归不归我」这种业务判定，
    /// 不适合翻译成 Mongo 查询；分片导出要按集合切分而不是按文档切分时再下沉到服务端。
    /// </param>
    public static async Task<BackupSummary> DumpAsync(
        IMongoDatabase database, string path, Func<string, bool>? includeDocumentId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var started = System.Diagnostics.Stopwatch.StartNew();
        var names = (await database.ListCollectionNamesAsync(cancellationToken: ct).ConfigureAwait(false))
            .ToList(ct)
            .Where(n => !n.StartsWith("system.", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        long totalDocs = 0, totalIndexes = 0;
        var counts = new BsonDocument();

        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024,
            useAsync: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024)
        {
            // 显式换行符：哈希覆盖文件正文，Windows 上默认的 \r\n 会让同一份逻辑内容算出不同的摘要，
            // 于是在哪台机器上导出、到哪台机器上校验就对不上。
            NewLine = "\n",
        };
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);

        // 正文逐行喂哈希，summary 那一行不喂（它要带上这个摘要本身）。
        async Task WriteHashedAsync(string line)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(line + "\n"));
            await writer.WriteLineAsync(line).ConfigureAwait(false);
        }

        await WriteHashedAsync(Header(database.DatabaseNamespace.DatabaseName).ToJson(Canonical)).ConfigureAwait(false);

        foreach (var name in names)
        {
            var collection = database.GetCollection<BsonDocument>(name);
            var indexes = await ReadIndexesAsync(collection, ct).ConfigureAwait(false);

            var head = new BsonDocument
            {
                { "collection", name },
                { "indexes", new BsonArray(indexes) },
            };
            await WriteHashedAsync(head.ToJson(Canonical)).ConfigureAwait(false);

            long count = 0;
            using var cursor = await collection.FindAsync(FilterDefinition<BsonDocument>.Empty,
                new FindOptions<BsonDocument> { BatchSize = 2000 }, ct).ConfigureAwait(false);
            while (await cursor.MoveNextAsync(ct).ConfigureAwait(false))
            {
                foreach (var doc in cursor.Current)
                {
                    if (includeDocumentId is not null &&
                        !includeDocumentId(doc["_id"].ToString() ?? string.Empty)) continue;

                    var line = new BsonDocument { { "doc", doc } };
                    await WriteHashedAsync(line.ToJson(Canonical)).ConfigureAwait(false);
                    count++;
                }
            }

            counts[name] = count;
            totalDocs += count;
            totalIndexes += indexes.Count;
        }

        // summary 最后写：它存在，才说明前面每条都写完了（中途崩溃留下的是没有 summary 的文件）。
        var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        var summary = new BsonDocument
        {
            { "summary", true },
            { "collections", counts },
            { "sha256", digest },
        };
        await writer.WriteLineAsync(summary.ToJson(Canonical)).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        started.Stop();
        return new BackupSummary(names.Count, totalDocs, totalIndexes, stream.Length, started.Elapsed, digest,
            counts.Elements.ToDictionary(e => e.Name, e => e.Value.ToInt64()));
    }

    /// <summary>
    /// 从 <paramref name="path"/> 恢复到 <paramref name="database"/>。
    /// <paramref name="replace"/> 为 false 时，目标库里有任何一个非空集合就拒绝，且不写任何东西。
    /// </summary>
    public static async Task<RestoreSummary> RestoreAsync(
        IMongoDatabase database, string path, bool replace = false, bool allowDifferentDatabase = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var started = System.Diagnostics.Stopwatch.StartNew();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            64 * 1024);

        var first = await reader.ReadLineAsync(ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException($"备份文件是空的：{path}");
        var header = ParseLine(first, 1);
        if (!header.TryGetValue("format", out var format) || format.AsString != Format)
            throw new InvalidDataException(
                $"不是本工具认识的备份格式：期望 {Format}，实际 {(header.TryGetValue("format", out var f) ? f.ToString() : "（无 format 字段）")}。文件：{path}");

        var sourceDb = header.TryGetValue("database", out var dbName) ? dbName.AsString : string.Empty;
        var targetDb = database.DatabaseNamespace.DatabaseName;
        if (!allowDifferentDatabase && !string.Equals(sourceDb, targetDb, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"备份来自库「{sourceDb}」，当前目标是「{targetDb}」。确认这是你要的结果就传 allowDifferentDatabase: true" +
                "（库名写错一次，就是把一周前的数据装进生产库）。");

        // 先完整扫一遍：格式、summary、每个集合的条数，以及内容摘要。扫描前不碰目标库。
        using var scanHash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        scanHash.AppendData(Encoding.UTF8.GetBytes(first + "\n"));
        var plan = await ScanAsync(reader, path, scanHash, ct).ConfigureAwait(false);

        // 看目标库的全部集合，不只看本次要写的那几个：目标库里留着备份没有的集合
        // （比如更早版本的 schema）时，恢复完就是「新数据 + 旧残留」的混合体，
        // 而按「本次要写的集合空不空」去判会把它当成空库放行。
        var existing = await NonEmptyAsync(database, ct).ConfigureAwait(false);
        if (existing.Count > 0 && !replace)
            throw new InvalidOperationException(
                $"目标库「{targetDb}」已有数据的集合：{string.Join("、", existing)}。" +
                "恢复会覆盖备份里有的集合、保留备份里没有的；确认这是你要的结果就传 replace: true" +
                "（这个默认值是故意的：误恢复一次就可能把在线数据退回到一周前）。");

        // 覆盖之前先把目标库自己导一份。「恢复完发现拿错文件」是这条链路上唯一不可逆的错，
        // 而它只需要一次 DumpAsync；不留这一手的代价是当场没有回退点。
        string? safetyDump = null;
        if (existing.Count > 0)
        {
            safetyDump = path + ".pre-restore.jsonl";
            await DumpAsync(database, safetyDump, ct).ConfigureAwait(false);
        }

        foreach (var name in plan.Keys)
            await database.DropCollectionAsync(name, ct).ConfigureAwait(false);

        // 第二轮：真正写入。
        stream.Position = 0;
        reader.DiscardBufferedData();

        long docs = 0, indexes = 0;
        var written = new Dictionary<string, long>(StringComparer.Ordinal);
        string? current = null;
        var batch = new List<BsonDocument>(InsertBatch);

        async Task FlushAsync()
        {
            if (current is null || batch.Count == 0) return;
            var collection = database.GetCollection<BsonDocument>(current);
            await collection.InsertManyAsync(batch, new InsertManyOptions { IsOrdered = true }, ct)
                .ConfigureAwait(false);
            batch.Clear();
        }

        _ = await reader.ReadLineAsync(ct).ConfigureAwait(false); // header，已经不看了
        var lineNumber = 1;
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            lineNumber++;
            if (line.Length == 0) continue;
            var doc = ParseLine(line, lineNumber);
            if (doc.Contains("collection"))
            {
                await FlushAsync().ConfigureAwait(false);
                current = doc["collection"].AsString;
                continue;
            }

            if (doc.Contains("summary")) break;
            if (current is null)
                throw new InvalidDataException("备份文件结构损坏：文档出现在任何集合声明之前");

            batch.Add(doc["doc"].AsBsonDocument);
            docs++;
            written[current] = written.GetValueOrDefault(current) + 1;
            if (batch.Count >= InsertBatch) await FlushAsync().ConfigureAwait(false);
        }

        await FlushAsync().ConfigureAwait(false);

        // 逐集合核对条数：截断的备份必须在恢复后立刻炸掉，而不是留一半数据等着人发现。
        foreach (var pair in plan)
        {
            var got = written.GetValueOrDefault(pair.Key);
            if (got != pair.Value)
                throw new InvalidDataException(
                    $"集合「{pair.Key}」恢复了 {got} 条，备份声明的 {pair.Value} 条。备份文件可能被截断。");
        }

        // 空集合也要建出来：drop 之后没有人写它，恢复完它就消失了——
        // 而「集合不存在」与「集合存在但没有数据」在下游是两件事（迁移脚本、计数面板、
        // 甚至 EnsureIndexes 的调用者都会据它判断这个库是不是新的）。
        foreach (var pair in plan)
        {
            if (pair.Value != 0) continue;
            try
            {
                await database.CreateCollectionAsync(pair.Key, cancellationToken: ct).ConfigureAwait(false);
            }
            catch (MongoCommandException ex) when (ex.CodeName == "NamespaceExists")
            {
                // 已经因为建索引存在了，正是想要的状态。
            }
        }

        // 索引最后建：数据都在了才建唯一索引，重复键会当场暴露成错误，而不是悄悄留下两个 id。
        stream.Position = 0;
        reader.DiscardBufferedData();
        _ = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0) continue;
            var doc = ParseLine(line, 0);
            if (doc.Contains("summary")) break;
            if (!doc.Contains("collection")) continue;

            var name = doc["collection"].AsString;
            foreach (var index in doc["indexes"].AsBsonArray.Select(v => v.AsBsonDocument))
            {
                if (index.TryGetValue("name", out var n) && n.AsString == "_id_") continue;
                await CreateIndexAsync(database, name, index, ct).ConfigureAwait(false);
                indexes++;
            }
        }

        started.Stop();
        return new RestoreSummary(plan.Count, docs, indexes, started.Elapsed, safetyDump);
    }

    /// <summary>
    /// 只读扫描：返回每个集合声明的文档数。文件坏了或不完整都在这里炸，目标库一行没动。
    /// <para>
    /// 写入阶段又把同一个流读一遍，看起来是重复逻辑。这样做是因为备份文件不设上限：
    /// 一遍走完就得把全部文档攒在内存里才能等「文件确实完整」这个判断落地，
    /// 而恢复正是最没有内存余量的时刻。两遍的代价是这里必须和写入阶段保持同一套结构假设，
    /// 所以写入阶段对结构的每一处抱怨都要在这里先出现一次（下面这些抛出点就是那些假设）。
    /// </para>
    /// </summary>
    private static async Task<Dictionary<string, long>> ScanAsync(
        StreamReader reader, string path,
        System.Security.Cryptography.IncrementalHash hash, CancellationToken ct)
    {
        string? current = null;
        var plan = new Dictionary<string, long>(StringComparer.Ordinal);
        // 第一遍就数文档，而不是只在第二遍数：第二遍数出来的数字如果只跟 summary 比，
        // 那么「summary 少写了一条、文件里也确实少了一条」这种损坏会通过——
        // 两个数字来自同一份坏文件，比对只是在确认它和自己一致。
        var counted = new Dictionary<string, long>(StringComparer.Ordinal);
        BsonDocument? summary = null;
        var lineNumber = 1; // 首行 header 在外面已经读掉并校验过

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            lineNumber++;
            if (line.Length == 0) continue;
            var doc = ParseLine(line, lineNumber);
            if (doc.Contains("summary")) { summary = doc; break; }
            // 正文逐行喂哈希：任何一行被改、被删、被整块摘掉，摘要都对不上。
            hash.AppendData(Encoding.UTF8.GetBytes(line + "\n"));

            if (doc.Contains("collection"))
            {
                if (!doc["collection"].IsString)
                    throw new InvalidDataException($"第 {lineNumber} 行的 collection 不是字符串");
                var declared = doc["collection"].AsString;
                // 索引形状也要在 drop 之前判：第三遍直接 doc["indexes"].AsBsonArray，
                // 缺字段会抛 KeyNotFoundException、不是数组会抛 InvalidCastException，
                // 两个都不在 Main 的 catch 里——那时目标库已经被清空并重写了一半。
                if (!doc.TryGetValue("indexes", out var ix) || !ix.IsBsonArray)
                    throw new InvalidDataException(
                        $"第 {lineNumber} 行的索引列表缺失或不是数组：备份文件被改坏了（{path}）");
                plan[declared] = 0;
                current = declared;
                continue;
            }

            // 写入阶段才校验这些，等于「删完目标库再发现文件坏了」。
            // 形状问题必须在 drop 之前判完，这是本方法存在的全部理由。
            if (!doc.TryGetValue("doc", out var body) || !body.IsBsonDocument)
                throw new InvalidDataException(
                    $"第 {lineNumber} 行既不是集合声明，也没有 doc 文档：备份文件被改坏了（{path}）");
            if (plan.Count == 0)
                throw new InvalidDataException($"第 {lineNumber} 行的文档出现在任何集合声明之前（{path}）");
            counted[current!] = counted.GetValueOrDefault(current!) + 1;
        }

        if (summary is null)
            throw new InvalidDataException(
                $"备份文件没有结尾 summary，说明它在写完之前就中断了：{path}（半个备份装回生产库，比没有备份更糟）");

        if (!summary.TryGetValue("collections", out var counts) || !counts.IsBsonDocument)
            throw new InvalidDataException($"结尾 summary 缺少 collections 字段：{path}");

        // 摘要盖住 summary 之前的全部内容，因此它也能抓到「整块集合被删」——
        // 那种删法让「文件里有多少个集合」与「summary 声明了几个」同源变化，
        // 逐项比对发现不了，而摘要是从文件外部记录的第二个数字。
        var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (!summary.TryGetValue("sha256", out var declaredDigest) || !declaredDigest.IsString)
            throw new InvalidDataException(
                $"结尾 summary 没有 sha256：这份文件不是本工具写的，或写完 summary 后被改过（{path}）");
        if (!string.Equals(declaredDigest.AsString, digest, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"备份文件的内容摘要与 summary 声明的不一致（文件被改过或截断）：{path}。"
                + "摘要对不上时按哪一份恢复都是猜，所以一行都不写。");

        // 集合级别的漏报：「声明行还在、summary 里没有它」由上面的 ContainsKey 抓，
        // 「summary 里有、声明行被删」由下面这条抓。
        // 整块集合（声明行 + summary 条目）一起被删的情况，这两个数字会同源变化、比对必然通过，
        // 由上面那条 sha256 兜住——那是文件之外的第二个数字。
        if (counts.AsBsonDocument.ElementCount != plan.Count)
            throw new InvalidDataException(
                $"summary 声明了 {counts.AsBsonDocument.ElementCount} 个集合，文件里只有 {plan.Count} 个：{path}");

        foreach (var pair in counts.AsBsonDocument)
        {
            // 文件里出现过、summary 却没记的集合，会在「已经 drop 完」之后才被发现。
            if (!plan.ContainsKey(pair.Name))
                throw new InvalidDataException(
                    $"summary 声明了集合「{pair.Name}」，但文件里没有它的声明行：{path}");
            var declared = pair.Value.ToInt64();
            // 文件里实际出现的条数与 summary 声明的不一致：这份文件在写完 summary 之后
            // 又被改过（或写入时丢了一段）。此时按哪个数字恢复都是猜。
            if (counted.GetValueOrDefault(pair.Name) != declared)
                throw new InvalidDataException(
                    $"集合「{pair.Name}」在文件里有 {counted.GetValueOrDefault(pair.Name)} 条，summary 声明 {declared} 条：{path}");
            plan[pair.Name] = declared;
        }

        return plan;
    }

    /// <summary>
    /// 只读体检：这份备份能不能用、装进去会得到什么。一行都不写目标库，也不建库。
    /// <para>
    /// 存在的理由：恢复是一条破坏性命令，而「先验证一次」如果只能靠恢复本身，
    /// 那验证就是一次破坏性操作的彩排——演练环境里可以，生产上没人敢按。
    /// </para>
    /// </summary>
    public static async Task<BackupInspection> InspectAsync(string path, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            64 * 1024);

        var first = await reader.ReadLineAsync(ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException($"备份文件是空的：{path}");
        var header = ParseLine(first, 1);
        if (!header.TryGetValue("format", out var format) || format.AsString != Format)
            throw new InvalidDataException(
                $"不是本工具认识的备份格式：期望 {Format}，实际 {(header.TryGetValue("format", out var f) ? f.ToString() : "（无 format 字段）")}。文件：{path}");

        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(first + "\n"));
        // 摘要校验、条数核对、结构断言全在 ScanAsync 里，坏文件到这里就会抛。
        var plan = await ScanAsync(reader, path, hash, ct).ConfigureAwait(false);

        // 写入时是 ISO-8601 字符串（canonical JSON 不会把它变成 BsonDateTime），
        // 早先按 ISODate 读，取到的永远是 MinValue——一个看起来像「这份备份导出于 0001 年」的输出。
        var dumpedAt = header.TryGetValue("dumpedAtUtc", out var at) && at.IsString
            && DateTime.TryParse(at.AsString, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : DateTime.MinValue;
        var sourceDb = header.TryGetValue("database", out var dbName) ? dbName.AsString : string.Empty;
        return new BackupInspection(
            sourceDb, dumpedAt, stream.Length, plan.Values.Sum(),
            plan.Select(p => (p.Key, p.Value)).ToList(), string.Empty);
    }

    private static async Task<List<string>> NonEmptyAsync(IMongoDatabase database, CancellationToken ct)
    {
        var found = new List<string>();
        var names = (await database.ListCollectionNamesAsync(cancellationToken: ct).ConfigureAwait(false))
            .ToList(ct).Where(n => !n.StartsWith("system.", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal);
        foreach (var name in names)
        {
            var count = await database.GetCollection<BsonDocument>(name)
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty,
                    new CountOptions { Limit = 1 }, ct).ConfigureAwait(false);
            if (count > 0) found.Add(name);
        }
        return found;
    }

    private static async Task<List<BsonDocument>> ReadIndexesAsync(
        IMongoCollection<BsonDocument> collection, CancellationToken ct)
    {
        var result = new List<BsonDocument>();
        using var cursor = await collection.Indexes.ListAsync(ct).ConfigureAwait(false);
        foreach (var index in await cursor.ToListAsync(ct).ConfigureAwait(false))
        {
            // v / ns 是服务端内部字段，装回另一个库时带上会报错。
            index.Remove("v");
            index.Remove("ns");
            result.Add(index);
        }
        return result;
    }

    private static Task CreateIndexAsync(
        IMongoDatabase database, string collection, BsonDocument index, CancellationToken ct)
    {
        var command = new BsonDocument
        {
            { "createIndexes", collection },
            { "indexes", new BsonArray { index } },
        };
        return database.RunCommandAsync<BsonDocument>(new BsonDocumentCommand<BsonDocument>(command),
            cancellationToken: ct);
    }

    private static BsonDocument Header(string database) => new()
    {
        { "format", Format },
        { "database", database },
        { "dumpedAtUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) },
    };

    private static BsonDocument ParseLine(string line, int lineNumber)
    {
        try
        {
            return BsonDocument.Parse(line);
        }
        catch (Exception ex)
        {
            var hint = lineNumber > 0 ? $"第 {lineNumber} 行" : "某一行";
            throw new InvalidDataException($"{hint}不是合法的 JSON：{ex.Message}", ex);
        }
    }
}
