using System.Globalization;

namespace Apex.Persistence;

/// <summary>
/// 一个可被"重跑"的表结构变更步骤。
///
/// <para>
/// **每一步必须是幂等的**（<c>ADD COLUMN IF NOT EXISTS</c>、可重复的 <c>CREATE INDEX</c>、
/// 用 <c>WHERE</c> 收敛过的回填）。原因是 DDL 与「版本号写入」没法放进同一个事务：
/// MySQL 的 DDL 隐式提交，Mongo 的建索引更不是事务的一部分。
/// 于是"执行成功但版本没记上"必然存在——只有靠重跑安全来兜住它。
/// </para>
/// </summary>
/// <param name="Version">版本号从 1 递增，不允许跳号（跳号意味着这一步在别人的分支里被删过）。</param>
/// <param name="Name">写进日志与错误消息的人话名字，出问题时运维要能直接看懂"卡在哪一步"。</param>
public readonly record struct SchemaStep(int Version, string Name, Func<CancellationToken, Task> Apply);

/// <summary>库里的表结构版本。</summary>
public interface ISchemaVersionStore
{
    /// <summary>读当前版本；空库返回 0。</summary>
    Task<int> ReadAsync(CancellationToken ct);

    /// <summary>把版本写成 <paramref name="version"/>。必须单调：实现要拒绝回退。</summary>
    Task RecordAsync(int version, CancellationToken ct);

    /// <summary>
    /// 取一个跨进程互斥锁。多节点同时启动时，只有拿到锁的那个节点跑迁移——
    /// 否则两个节点同时 <c>ALTER TABLE</c>，第二个会在等元数据锁时超时，
    /// 表现为"新版本有一半节点起不来"，而且每次重启的受害者不同。
    /// </summary>
    Task<bool> TryLockAsync(TimeSpan ttl, CancellationToken ct);

    /// <summary>释放锁。拿不到锁也要能安全调用。</summary>
    Task UnlockAsync(CancellationToken ct);
}

/// <summary>库比代码新：旧代码跑新库会静默写坏新列。</summary>
public sealed class SchemaTooNewException(int databaseVersion, int codeVersion)
    : Exception($"库的表结构是 v{databaseVersion}，当前代码只认识到 v{codeVersion}。" +
                "旧代码跑新库会写坏新增的列（而且不报错），所以这里直接拒绝启动。" +
                "两条正确出路：把代码升到同一版本，或者把库恢复到 v" + codeVersion.ToString(CultureInfo.InvariantCulture) + " 的快照。")
{
    public int DatabaseVersion { get; } = databaseVersion;
    public int CodeVersion { get; } = codeVersion;
}

/// <summary>库比代码旧，而当前模式不允许自动迁移。</summary>
public sealed class SchemaOutOfDateException(int databaseVersion, IReadOnlyList<SchemaStep> pending)
    : Exception($"库的表结构是 v{databaseVersion}，代码要求 v{pending[^1].Version}：" +
                "待执行 " + string.Join("、", pending.Select(s => $"v{s.Version} {s.Name}")) +
                "。当前是 check 模式，不会自动迁移；确认发布顺序后把它改为 apply，或先手工执行这些变更。")
{
    public int DatabaseVersion { get; } = databaseVersion;
    public IReadOnlyList<SchemaStep> Pending { get; } = pending;
}

/// <summary>迁移该自动跑还是只检查。生产上第一次发布用 check、确认变更脚本后改 apply 是常见流程。</summary>
public enum SchemaAction
{
    /// <summary>落后就迁移。要求每一步幂等（见 <see cref="SchemaStep"/>）。</summary>
    Apply,

    /// <summary>落后就拒绝启动。给"我先看一眼会改什么"留的入口。</summary>
    Check,
}

/// <summary>一次迁移的结果。</summary>
public readonly record struct SchemaOutcome(int From, int To, int Applied)
{
    public bool AlreadyCurrent => Applied == 0;
}

/// <summary>
/// 表结构版本的执行器。只做四件事：比较、加锁、按序执行、逐条记账。
///
/// <para>
/// **为什么要有它**：以前的建表是每个适配器在装配期"顺手建"（<c>CREATE TABLE IF NOT EXISTS</c>），
/// 这套做法在只有一个版本时是对的，但一旦要加列/改类型/回填，就没有任何地方记得
/// "这个库现在是哪一版"——多版本并存的窗口里，旧代码会静默写坏新列，
/// 新代码会在旧列上读到默认值并当成真实数据。
/// </para>
/// <para>
/// **它不管什么**：不做在线变更（大表加列、双写、回填分批），也不做回滚。
/// 那些属于一次发布的具体变更，应该写成一个 <see cref="SchemaStep"/> 并在这里被记录，
/// 而不是让框架替业务猜。
/// </para>
/// </summary>
public sealed class SchemaMigrations
{
    private readonly SchemaStep[] _steps;

    public SchemaMigrations(IReadOnlyList<SchemaStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count == 0)
            throw new ArgumentException("迁移列表不能为空：至少要有 v1 基线，否则版本号无处起算", nameof(steps));

        _steps = steps.OrderBy(s => s.Version).ToArray();
        for (int i = 0; i < _steps.Length; i++)
        {
            if (_steps[i].Version != i + 1)
                throw new ArgumentException(
                    $"迁移版本必须从 1 开始连续递增，第 {i + 1} 条是 v{_steps[i].Version}" +
                    "（跳号意味着某一步在别人的分支里被删过，库会缺一块结构且没人发现）", nameof(steps));
            if (string.IsNullOrWhiteSpace(_steps[i].Name))
                throw new ArgumentException($"v{_steps[i].Version} 没有名字：出错时运维只能看到版本号", nameof(steps));
        }
    }

    /// <summary>代码认识的最高版本。</summary>
    public int Latest => _steps.Length;

    /// <summary>当前未执行到最新时的待执行步骤（空数组 = 已最新）。</summary>
    public IReadOnlyList<SchemaStep> PendingFrom(int databaseVersion)
        => _steps.Where(s => s.Version > databaseVersion).ToArray();

    /// <summary>
    /// 跑一次。返回从哪一版到了哪一版、实际执行了几步。
    /// </summary>
    /// <exception cref="SchemaTooNewException">库比代码新。</exception>
    /// <exception cref="SchemaOutOfDateException">check 模式下库比代码旧。</exception>
    /// <exception cref="TimeoutException">等不到迁移锁（另一个节点正在迁）。</exception>
    public async Task<SchemaOutcome> RunAsync(
        ISchemaVersionStore store,
        SchemaAction action = SchemaAction.Apply,
        Action<string>? log = null,
        TimeSpan? lockTimeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);

        int from = await store.ReadAsync(ct).ConfigureAwait(false);
        if (from > Latest)
            throw new SchemaTooNewException(from, Latest);

        var pending = PendingFrom(from);
        if (pending.Count == 0)
            return new SchemaOutcome(from, Latest, 0);

        if (action == SchemaAction.Check)
            throw new SchemaOutOfDateException(from, pending);

        var wait = lockTimeout ?? TimeSpan.FromSeconds(30);
        if (!await store.TryLockAsync(wait, ct).ConfigureAwait(false))
            throw new TimeoutException(
                $"等了 {wait.TotalSeconds:0}s 没拿到表结构迁移锁：另一个节点正在迁移。" +
                "这不是失败，是并发保护生效——但若每次重启都看到它，说明那个节点卡在迁移里没退出。");

        try
        {
            // 拿到锁之后再读一次：等锁期间可能已经有节点迁移完了。
            // 少了这次重读，第二个节点会把幂等步骤再跑一遍（安全但白花时间），
            // 更糟的是它会把版本号从别人刚写的新版本往回写。
            int current = await store.ReadAsync(ct).ConfigureAwait(false);
            if (current > Latest)
                throw new SchemaTooNewException(current, Latest);

            int applied = 0;
            foreach (var step in PendingFrom(current))
            {
                log?.Invoke($"[schema] 执行 v{step.Version} {step.Name}");
                await step.Apply(ct).ConfigureAwait(false);
                // 逐条记账而不是最后写一次：中途失败时，已完成的步骤不该被重跑
                // （重跑安全是要求，但少跑一次是把"安全"让给真实的幂等性，而不是依赖它）。
                await store.RecordAsync(step.Version, ct).ConfigureAwait(false);
                applied++;
            }

            log?.Invoke(applied == 0
                ? $"[schema] 已是最新 v{Latest}（另一节点刚刚迁完）"
                : $"[schema] v{current} → v{Latest}，执行 {applied} 步");
            return new SchemaOutcome(current, Latest, applied);
        }
        finally
        {
            await store.UnlockAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
