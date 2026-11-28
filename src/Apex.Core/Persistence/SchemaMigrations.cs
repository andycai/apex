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
/// <param name="Apply">往新版本前进时执行的动作。必须幂等。</param>
/// <param name="Rollback">
/// 退回**上一步**的动作（不是"退到 v0"）。为 null 表示这一步不能退——
/// 回滚时遇到它就是拒绝，而不是猜一个"看起来等价"的动作。
/// <para>
/// 为什么要有它：以前这里只有 <c>Apply</c>，于是"回滚"只能靠恢复快照或者手工敲 SQL，
/// 而两条路都没有任何东西记得"这一步到底改了什么"。加了它之后，一次回滚是
/// 「按声明倒着执行」，每一步都是被写下来、被测试过、被审查过的代码。
/// </para>
/// <para>
/// 它同样必须**幂等**：回滚到一半失败时运维会重跑同一条命令。
/// </para>
/// </param>
public readonly record struct SchemaStep(
    int Version,
    string Name,
    Func<CancellationToken, Task> Apply,
    Func<CancellationToken, Task>? Rollback = null);

/// <summary>库里的表结构版本。</summary>
public interface ISchemaVersionStore : IAsyncDisposable
{
    /// <summary>读当前版本；空库返回 0。</summary>
    Task<int> ReadAsync(CancellationToken ct);

    /// <summary>把版本写成 <paramref name="version"/>。必须单调：实现要拒绝回退。</summary>
    Task RecordAsync(int version, CancellationToken ct);

    /// <summary>
    /// 把版本**改小**，只给回滚用。它需要单独一个入口，因为
    /// <see cref="RecordAsync"/> 的单调性正是「并发节点把版本写回旧值」的保护，
    /// 而回滚要做的恰恰是把版本写小——两者合并会让保护失效。
    /// </summary>
    Task RewindAsync(int version, CancellationToken ct);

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

    /// <summary>
    /// 往回退到 <c>to</c> 指定的版本，倒序执行每一步的 <see cref="SchemaStep.Rollback"/>。
    /// 只由运维显式触发（<c>--schema-rollback-to</c>），绝不会在启动路径上自动发生：
    /// 自动回滚会在一夜之间把「升级失败」变成「数据消失」。
    /// </summary>
    Rollback,
}

/// <summary>这一步没有声明回滚动作，而回滚必须退过它。</summary>
public sealed class SchemaRollbackUnavailableException(IReadOnlyList<SchemaStep> blocking)
    : Exception("这几步没有声明回滚动作，退不过去：" +
                string.Join("、", blocking.Select(s => $"v{s.Version} {s.Name}")) +
                "。回滚不会去猜一个「看起来等价」的动作——那等于让框架替业务决定丢哪一列。" +
                "要么补上这一步的 Rollback，要么用备份快照恢复。")
{
    public IReadOnlyList<SchemaStep> Blocking { get; } = blocking;
}

/// <summary>等表结构迁移锁超时。</summary>
/// <remarks>
/// <see cref="TimeoutException"/> 太宽（连不上库、网络超时也用它），宿主没法区分
/// 「并发保护生效」和「库根本连不上」——两者的处置完全不同。
/// </remarks>
public sealed class SchemaLockTimeoutException(TimeSpan waited, SchemaAction action)
    : TimeoutException(
        $"等了 {waited.TotalSeconds:0}s 没拿到表结构迁移锁（{(action == SchemaAction.Rollback ? "回滚" : "迁移")}）：" +
        "另一个节点正在改表结构。这不是失败，是并发保护生效；但若每次启动都看到它，" +
        "说明那个节点卡在迁移里没退出。")
{
    /// <summary>等了多久。</summary>
    public TimeSpan Waited { get; } = waited;

    /// <summary>当时想做哪个方向。</summary>
    public SchemaAction Action { get; } = action;
}

/// <summary>
/// 跑完了，但账本上的版本与预期不一致：要么别的节点同时改了，要么写账本没生效。
/// </summary>
/// <remarks>
/// 单独成一类，是因为它的后果既不是失败也不是成功：真实结构可能已经改了。
/// 归进「失败」会让人重跑（可能重复 ALTER），归进「成功」会让下一次迁移从错的起点开始。
/// </remarks>
public sealed class SchemaLedgerException(int expected, int actual, SchemaAction action)
    : Exception(
        $"{(action == SchemaAction.Rollback ? "回滚" : "迁移")}结束时账本在 v{actual}，预期 v{expected}：" +
        "要么有别的节点同时在改（迁移锁没能挡住它），要么版本号写入没生效。" +
        "先查清当前结构再决定下一步，别直接重跑。")
{
    /// <summary>预期停在的版本。</summary>
    public int Expected { get; } = expected;

    /// <summary>实际读到的版本。</summary>
    public int Actual { get; } = actual;
}

/// <summary>某一步执行失败。带上版本与人话名字与方向，运维才知道卡在哪、以及别重跑。/// </summary>
public sealed class SchemaStepFailedException(
    int version, string name, Exception inner, SchemaAction action = SchemaAction.Apply)
    : Exception(
        action == SchemaAction.Rollback
            ? $"回滚 v{version}（{name}）失败：{inner.Message}。账本已退到 v{version - 1}，更早的步骤没退——" +
              "先看清库里的实际结构再修，别直接重跑。"
            : $"表结构步骤 v{version}（{name}）执行失败：{inner.Message}。" +
              "库停在这一步之前（版本号还是上一步记下的），修掉原因后重跑同一条命令即可——每一步都要求幂等。",
        inner)
{
    /// <summary>出问题的那一步。</summary>
    public int Version { get; } = version;

    /// <summary>那一步的名字。</summary>
    public string Name { get; } = name;

    /// <summary>当时在做哪个方向。</summary>
    public SchemaAction Action { get; } = action;
}

/// <summary>一次迁移的结果。</summary>
public readonly record struct SchemaOutcome(int From, int To, int Applied, int RolledBack = 0)
{
    public bool AlreadyCurrent => Applied == 0 && RolledBack == 0;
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
    /// 跑一次。返回从哪一版到了哪一版、实际执行（或回滚）了几步。
    /// </summary>
    /// <param name="store">版本账本。</param>
    /// <param name="action">前进、只检查、还是回滚。</param>
    /// <param name="to">回滚的目标版本（只有 <see cref="SchemaAction.Rollback"/> 用）。</param>
    /// <param name="log">人话日志出口。</param>
    /// <param name="lockTimeout">等迁移锁的上限。</param>
    /// <param name="ct">取消。</param>
    /// <exception cref="SchemaTooNewException">库比代码新。</exception>
    /// <exception cref="SchemaOutOfDateException">check 模式下库比代码旧。</exception>
    /// <exception cref="SchemaRollbackUnavailableException">要退过的步骤里有没声明回滚的。</exception>
    /// <exception cref="SchemaStepFailedException">某一步执行失败。</exception>
    /// <exception cref="TimeoutException">等不到迁移锁（另一个节点正在迁）。</exception>
    public async Task<SchemaOutcome> RunAsync(
        ISchemaVersionStore store,
        SchemaAction action = SchemaAction.Apply,
        int? to = null,
        Action<string>? log = null,
        TimeSpan? lockTimeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);

        int from = await store.ReadAsync(ct).ConfigureAwait(false);
        // 两种方向都拒绝「库比代码新」：回滚也一样——代码不知道 v5 是什么，
        // 就没法保证退到 v3 之后库里没有残留的 v4/v5 结构。
        if (from > Latest)
            throw new SchemaTooNewException(from, Latest);

        if (action == SchemaAction.Rollback)
            return await RollbackAsync(store, from, to, log, lockTimeout, ct).ConfigureAwait(false);

        var pending = PendingFrom(from);
        if (pending.Count == 0)
            return new SchemaOutcome(from, Latest, 0);

        if (action == SchemaAction.Check)
            throw new SchemaOutOfDateException(from, pending);

        var wait = lockTimeout ?? TimeSpan.FromSeconds(30);
        if (!await store.TryLockAsync(wait, ct).ConfigureAwait(false))
            throw new SchemaLockTimeoutException(wait, action);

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
                await RunStepAsync(step, ct).ConfigureAwait(false);
                // 逐条记账而不是最后写一次：中途失败时，已完成的步骤不该被重跑
                // （重跑安全是要求，但少跑一次是把"安全"让给真实的幂等性，而不是依赖它）。
                await store.RecordAsync(step.Version, ct).ConfigureAwait(false);
                applied++;
            }

            log?.Invoke(applied == 0
                ? (current == Latest
                    ? $"[schema] 已经在 v{Latest}，没有要执行的步骤"
                    : $"[schema] 已在 v{current}（另一节点刚刚迁完到 v{Latest}）")
                : $"[schema] v{current} → v{Latest}，执行 {applied} 步");

            // 账本必须真的跟上了：迁移锁只能挡住「同时进来的人」，挡不住「写账本被静默吞掉」
            // （Mongo 的 upsert 与 MySQL 的 UPDATE 都可能因为权限/网络只改了一半）。
            // 不核对的话，下一次迁移会从错的起点开始，而且没有任何信号。
            int settled = await store.ReadAsync(ct).ConfigureAwait(false);
            if (settled != Latest)
                throw new SchemaLedgerException(Latest, settled, action);
            return new SchemaOutcome(current, Latest, applied);
        }
        finally
        {
            await store.UnlockAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 只做读与校验：版本对不对、目标版本合不合法、要退过的步骤是否都声明了回滚。
    /// <para>
    /// 它的用途是**多库预检**：一个宿主同时有 MySQL 与 Mongo 两份仓储时，先对两边都预检、
    /// 全部通过再动手。否则会出现「MySQL 已经退到 v1，Mongo 那边因为缺回滚动作拒绝了」这种
    /// 一半升级一半回滚的现场，而两个库之间没有事务能救它。
    /// </para>
    /// </summary>
    public async Task PrecheckAsync(
        ISchemaVersionStore store, SchemaAction action = SchemaAction.Apply, int? to = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);

        int from = await store.ReadAsync(ct).ConfigureAwait(false);
        if (from > Latest)
            throw new SchemaTooNewException(from, Latest);

        if (action == SchemaAction.Check)
        {
            var pending = PendingFrom(from);
            if (pending.Count > 0)
                throw new SchemaOutOfDateException(from, pending);
            return;
        }

        if (action != SchemaAction.Rollback)
            return;

        int target = RollbackTarget(from, to);
        var blocking = StepsBetween(target, from).Where(s => s.Rollback is null).ToArray();
        if (blocking.Length > 0)
            throw new SchemaRollbackUnavailableException(blocking);
    }

    /// <summary>回滚参数校验（预检与真回滚共用，避免两处判断漂移）。</summary>
    private static int RollbackTarget(int from, int? to)
    {
        if (to is not { } target)
            throw new ArgumentException(
                "回滚必须显式给出目标版本：没有默认值。默认值只能靠猜，而猜错的代价是数据。" +
                "用 --schema-rollback-to <版本>。", nameof(to));
        if (target < 1)
            throw new ArgumentException(
                $"目标版本 {target} 不成立：退到 0 等于把所有表删掉。那是 --reset-store 的事" +
                "（它有库名复述与名字校验），不是迁移回滚。", nameof(to));
        if (target > from)
            throw new ArgumentException(
                $"回滚只能往下：库在 v{from}，目标是 v{target}。要往上升用 apply（默认就是）。", nameof(to));
        return target;
    }

    /// <summary>
    /// 往回退。倒序执行，每退完一步就把版本号改成「退到的那一版」。
    /// <para>
    /// **为什么先检查再动手**：缺回滚动作是配置错误，不是运行期故障。
    /// 检查放在加锁与执行之前，所以遇到它会一行都不改——运维看到的是"退不了"，
    /// 而不是"退了一半，剩下那步没声明回滚"。
    /// </para>
    /// </summary>
    private async Task<SchemaOutcome> RollbackAsync(
        ISchemaVersionStore store, int from, int? to, Action<string>? log,
        TimeSpan? lockTimeout, CancellationToken ct)
    {
        int target = RollbackTarget(from, to);
        if (target == from)
            return new SchemaOutcome(from, from, 0, 0);

        var blocking = StepsBetween(target, from).Where(s => s.Rollback is null).ToArray();
        if (blocking.Length > 0)
            throw new SchemaRollbackUnavailableException(blocking);

        var wait = lockTimeout ?? TimeSpan.FromSeconds(30);
        if (!await store.TryLockAsync(wait, ct).ConfigureAwait(false))
            throw new SchemaLockTimeoutException(wait, SchemaAction.Rollback);

        try
        {
            int current = await store.ReadAsync(ct).ConfigureAwait(false);
            if (current > Latest)
                throw new SchemaTooNewException(current, Latest);
            if (current <= target)
                return new SchemaOutcome(current, current, 0, 0);

            var undo = StepsBetween(target, current).Where(s => s.Rollback is not null).ToArray();
            if (undo.Length != current - target)
            {
                // 等锁期间版本被别的节点动了，重新判一次。宁可整条命令失败，也不要退一半。
                var now = StepsBetween(target, current).Where(s => s.Rollback is null).ToArray();
                throw new SchemaRollbackUnavailableException(now);
            }

            int rolledBack = 0;
            foreach (var step in undo)
            {
                log?.Invoke($"[schema] 回滚 v{step.Version} {step.Name}");
                try
                {
                    await step.Rollback!(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 方向要带对：回滚失败时"重跑同一条命令即可"是句假话——真实结构可能已经退了一半。
                    throw new SchemaStepFailedException(
                        step.Version, step.Name, ex, SchemaAction.Rollback);
                }
                await store.RewindAsync(step.Version - 1, ct).ConfigureAwait(false);
                rolledBack++;
            }

            log?.Invoke($"[schema] v{current} → v{target}，回滚 {rolledBack} 步");

            // 和 Apply 一样：账本必须真的退到了目标版本。退一半而不自知，下一次启动会按错的版本继续。
            int settled = await store.ReadAsync(ct).ConfigureAwait(false);
            if (settled != target)
                throw new SchemaLedgerException(target, settled, SchemaAction.Rollback);
            return new SchemaOutcome(current, target, 0, rolledBack);
        }
        finally
        {
            await store.UnlockAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>要退过的那些步骤，按倒序（先退最大的版本）。</summary>
    private IReadOnlyList<SchemaStep> StepsBetween(int target, int from)
        => _steps.Where(s => s.Version > target && s.Version <= from)
                 .OrderByDescending(s => s.Version)
                 .ToArray();

    private static async Task RunStepAsync(SchemaStep step, CancellationToken ct)
    {
        try
        {
            await step.Apply(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 带版本号的失败：不然运维只能从一坨 SQL 错误里猜卡在哪一步。
            throw new SchemaStepFailedException(step.Version, step.Name, ex);
        }
    }
}
