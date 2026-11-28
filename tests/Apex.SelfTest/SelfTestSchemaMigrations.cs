// 自测片段 —— 表结构版本（[108]）。
//
// 这一层的风险不是"迁移写错"，而是"版本号与真实结构不一致时没人发现"：
// 旧代码跑新库会静默写坏新列，新代码跑旧库会把默认值当成真实数据算下去。
// 所以断言集中在三个可判定的行为上：
// ① 按序执行、逐条记账；② 库比代码新一律拒绝；③ 中途失败后停在真实进度上，重跑能接着走。
//
// 假 store 存在的理由：真库测不了"第 2 步炸了"和"等锁期间别人迁完了"这两种时序。

using Apex.Persistence;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task SchemaMigrationsAsync()
    {
        // ── ① 空库：按序执行、逐条记账 ──
        var store = new FakeSchemaStore();
        var ran = new List<int>();
        var migrations = new SchemaMigrations(
        [
            new SchemaStep(1, "历史基线", _ => { ran.Add(1); return Task.CompletedTask; }),
            new SchemaStep(2, "加索引", _ => { ran.Add(2); return Task.CompletedTask; }),
            new SchemaStep(3, "回填", _ => { ran.Add(3); return Task.CompletedTask; }),
        ]);

        var outcome = await migrations.RunAsync(store).ConfigureAwait(false);
        CheckEq("[108] 空库从 0 迁到最新", $"{outcome.From}->{outcome.To} 执行{outcome.Applied}", "0->3 执行3");
        CheckEq("[108] 步骤按版本号顺序执行", string.Join(",", ran), "1,2,3");
        CheckEq("[108] 每条步骤都单独记账", string.Join(",", store.Records), "1,2,3");
        Check("[108] 迁移结束后锁已释放", !store.LockHeld);

        // ── ② 已最新：一步都不跑 ──
        ran.Clear();
        var again = await migrations.RunAsync(store).ConfigureAwait(false);
        Check("[108] 已是最新时不执行任何步骤", again.AlreadyCurrent && ran.Count == 0);

        // ── ③ 库比代码新：拒绝启动 ──
        var newer = new FakeSchemaStore { Version = 9 };
        string tooNew = "";
        try { await migrations.RunAsync(newer).ConfigureAwait(false); }
        catch (SchemaTooNewException ex) { tooNew = ex.Message; }
        Check("[108] 库比代码新时拒绝启动", tooNew.Contains("v9", StringComparison.Ordinal) &&
                                             tooNew.Contains("v3", StringComparison.Ordinal));
        Check("[108] 拒绝时没有取锁、也没跑任何步骤", !newer.LockTaken);

        // ── ④ check 模式：落后就拒绝，并且把待执行的步骤名带出来 ──
        var behind = new FakeSchemaStore { Version = 1 };
        string stale = "";
        try { await migrations.RunAsync(behind, SchemaAction.Check).ConfigureAwait(false); }
        catch (SchemaOutOfDateException ex) { stale = ex.Message; }
        Check("[108] check 模式落后时拒绝启动", stale.Contains("v2", StringComparison.Ordinal) &&
                                                stale.Contains("加索引", StringComparison.Ordinal));
        Check("[108] check 模式一步都不执行", behind.Records.Count == 0);

        // ── ⑤ 拿不到锁：超时而不是并发跑 ──
        var locked = new FakeSchemaStore { LockAvailable = false, Version = 0 };
        string timeout = "";
        try { await migrations.RunAsync(locked).ConfigureAwait(false); }
        catch (TimeoutException ex) { timeout = ex.Message; }
        Check("[108] 拿不到迁移锁时超时", timeout.Contains("迁移锁", StringComparison.Ordinal));
        Check("[108] 没拿到锁时一步都不执行", locked.Records.Count == 0);

        // ── ⑥ 等锁期间别人迁完：不把版本写回去 ──
        var raced = new FakeSchemaStore { Version = 0, FromSecondRead = 3 };
        var racedRun = await migrations.RunAsync(raced).ConfigureAwait(false);
        Check("[108] 等锁期间别人迁完后本节点不重复执行",
            racedRun.Applied == 0 && raced.Records.Count == 0);

        // ── ⑦ 中途失败：版本停在真实进度上，重跑从下一步继续 ──
        var flaky = new FakeSchemaStore();
        int attempts = 0;
        var failing = new SchemaMigrations(
        [
            new SchemaStep(1, "历史基线", _ => Task.CompletedTask),
            new SchemaStep(2, "会炸的那一步", _ =>
            {
                // 只炸第一次：这样才能验证「重跑从中断处继续」而不是「每次都在同一处炸」。
                if (++attempts == 1) throw new IOException("磁盘满了");
                return Task.CompletedTask;
            }),
            new SchemaStep(3, "之后的一步", _ => Task.CompletedTask),
        ]);
        SchemaStepFailedException? stepFailure = null;
        try { await failing.RunAsync(flaky).ConfigureAwait(false); }
        catch (SchemaStepFailedException ex) { stepFailure = ex; }
        Check("[108] 步骤失败时带上版本号与名字（运维才知道卡在哪）",
            stepFailure is { Version: 2, Name: "会炸的那一步" } &&
            stepFailure.InnerException is IOException, stepFailure?.Message ?? "没有抛出");
        CheckEq("[108] 第 2 步失败后版本停在 1", flaky.Version, 1);
        Check("[108] 失败后锁已释放（否则下次启动永远等锁）", !flaky.LockHeld);

        var resumed = await failing.RunAsync(flaky).ConfigureAwait(false);
        CheckEq("[108] 重跑从中断处继续而不是从 1 开始", resumed.From, 1);
        CheckEq("[108] 重跑把剩下的步骤走完", $"{resumed.To} 执行{resumed.Applied}", "3 执行2");

        // ── ⑧ 列表校验：空/跳号/无名 ──
        Check("[108] 空迁移列表被拒绝", Throws<ArgumentException>(() => new SchemaMigrations([])));
        Check("[108] 跳号的迁移被拒绝（库会缺一块结构）", Throws<ArgumentException>(() =>
            new SchemaMigrations([new SchemaStep(1, "a", _ => Task.CompletedTask),
                                  new SchemaStep(3, "c", _ => Task.CompletedTask)])));
        Check("[108] 没有名字的步骤被拒绝（出错时运维只能看到版本号）", Throws<ArgumentException>(() =>
            new SchemaMigrations([new SchemaStep(1, " ", _ => Task.CompletedTask)])));

        // ── ⑨ 回滚：倒序执行、逐条改小版本、缺声明就一步不动 ──
        // 回滚是运维手动触发的破坏性动作，所以断言的重点不是"能退"，而是"退之前就把话说清楚"。
        var undoLog = new List<int>();
        void Undo(int v) => undoLog.Add(v);
        var reversible = new SchemaMigrations(
        [
            new SchemaStep(1, "基线", _ => Task.CompletedTask),
            new SchemaStep(2, "加列", _ => Task.CompletedTask, _ => { Undo(2); return Task.CompletedTask; }),
            new SchemaStep(3, "加表", _ => Task.CompletedTask, _ => { Undo(3); return Task.CompletedTask; }),
        ]);
        var back = new FakeSchemaStore { Version = 3 };
        var backOutcome = await reversible.RunAsync(back, SchemaAction.Rollback, to: 1).ConfigureAwait(false);
        CheckEq("[108] 回滚倒序执行（先退 v3 再退 v2）", string.Join(",", undoLog), "3,2");
        CheckEq("[108] 每退一步就把版本改成退到的那一版", string.Join(",", back.Rewinds), "2,1");
        CheckEq("[108] 回滚结束停在目标版本", $"{backOutcome.From}->{backOutcome.To} 回滚{backOutcome.RolledBack}",
            "3->1 回滚2");
        Check("[108] 回滚也走迁移锁（不与会迁移的节点打架）", back.LockTaken && !back.LockHeld);

        // 缺回滚声明：必须在动手之前拒绝，而且要把卡住的那几步点名。
        var partial = new SchemaMigrations(
        [
            new SchemaStep(1, "基线", _ => Task.CompletedTask),
            new SchemaStep(2, "只进不退的一步", _ => Task.CompletedTask),
        ]);
        var stuck = new FakeSchemaStore { Version = 2 };
        SchemaRollbackUnavailableException? unavailable = null;
        try { await partial.RunAsync(stuck, SchemaAction.Rollback, to: 1).ConfigureAwait(false); }
        catch (SchemaRollbackUnavailableException ex) { unavailable = ex; }
        Check("[108] 缺回滚声明时拒绝回滚并点名那一步",
            unavailable is not null && unavailable.Message.Contains("v2 只进不退的一步", StringComparison.Ordinal),
            unavailable?.Message ?? "没有抛出");
        Check("[108] 缺回滚声明时连锁都不取（一行都不改）", !stuck.LockTaken && stuck.Rewinds.Count == 0);

        // 目标版本的各种错法
        var misc = new FakeSchemaStore { Version = 3 };
        Check("[108] 回滚不给目标版本被拒绝（默认值只能靠猜）",
            await ThrowsAsync<ArgumentException>(() => reversible.RunAsync(misc, SchemaAction.Rollback)));
        Check("[108] 回滚目标 0 被拒绝（退到 0 等于删库，那是 --reset-store 的事）",
            await ThrowsAsync<ArgumentException>(() => reversible.RunAsync(misc, SchemaAction.Rollback, to: 0)));
        Check("[108] 回滚目标高于当前版本被拒绝（那是升级不是回滚）",
            await ThrowsAsync<ArgumentException>(() => reversible.RunAsync(misc, SchemaAction.Rollback, to: 5)));
        Check("[108] 回滚到当前版本是空操作",
            (await reversible.RunAsync(misc, SchemaAction.Rollback, to: 3).ConfigureAwait(false)).AlreadyCurrent);

        // 库比代码新时回滚也拒绝：代码不知道 v9 是什么，就无法保证退干净。
        Check("[108] 库比代码新时回滚同样拒绝",
            await ThrowsAsync<SchemaTooNewException>(() =>
                reversible.RunAsync(new FakeSchemaStore { Version = 9 }, SchemaAction.Rollback, to: 1)));

        await GuardsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 回滚的收尾核对与失败方向：
    /// <list type="number">
    /// <item>账本没落到目标版本时必须报错——当成成功会让下一次迁移从错的起点开始。</item>
    /// <item>回滚失败的消息必须是「别直接重跑」，不能沿用升级那句「重跑同一条命令即可」。</item>
    /// <item>等不到锁时抛专用异常，不是笼统的 <c>TimeoutException</c>（宿主靠它区分并发保护与连不上库）。</item>
    /// <item>预检只读：不取锁、不改版本。</item>
    /// </list>
    /// </summary>
    private static async Task GuardsAsync()
    {
        var reversible = new SchemaMigrations(
        [
            new SchemaStep(1, "基线", _ => Task.CompletedTask),
            new SchemaStep(2, "加列", _ => Task.CompletedTask, _ => Task.CompletedTask),
        ]);

        var deaf = new FakeSchemaStore { Version = 2, IgnoreWrites = true };
        SchemaLedgerException? drifted = null;
        try { await reversible.RunAsync(deaf, SchemaAction.Rollback, to: 1).ConfigureAwait(false); }
        catch (SchemaLedgerException ex) { drifted = ex; }
        Check("[108] 回滚结束时账本没落到目标版本要明确报错（不能当成成功）",
            drifted is { Expected: 1, Actual: 2 }, drifted?.Message ?? "没有抛出");

        var deafApply = new FakeSchemaStore { Version = 0, IgnoreWrites = true };
        SchemaLedgerException? forward = null;
        try { await reversible.RunAsync(deafApply).ConfigureAwait(false); }
        catch (SchemaLedgerException ex) { forward = ex; }
        Check("[108] 升级结束时账本没跟上同样报错", forward is { Actual: 0 }, forward?.Message ?? "没有抛出");

        var broken = new SchemaMigrations(
        [
            new SchemaStep(1, "基线", _ => Task.CompletedTask),
            new SchemaStep(2, "加列", _ => Task.CompletedTask,
                _ => throw new InvalidOperationException("模拟：DROP COLUMN 失败")),
        ]);
        SchemaStepFailedException? failed = null;
        try { await broken.RunAsync(new FakeSchemaStore { Version = 2 }, SchemaAction.Rollback, to: 1).ConfigureAwait(false); }
        catch (SchemaStepFailedException ex) { failed = ex; }
        Check("[108] 回滚失败的消息说的是回滚、且不叫人直接重跑",
            failed is { Action: SchemaAction.Rollback } && failed.Message.Contains("回滚 v2", StringComparison.Ordinal)
            && failed.Message.Contains("别直接重跑", StringComparison.Ordinal),
            failed?.Message ?? "没有抛出");

        var locked = new FakeSchemaStore { Version = 2, LockAvailable = false };
        Check("[108] 等不到迁移锁时抛专用异常（宿主才分得清并发保护与连不上库）",
            await ThrowsAsync<SchemaLockTimeoutException>(() =>
                reversible.RunAsync(locked, SchemaAction.Rollback, to: 1, lockTimeout: TimeSpan.FromMilliseconds(10))));

        // 预检只读：这是「两个库先都验一遍再动手」能成立的前提。
        var peek = new FakeSchemaStore { Version = 2 };
        await reversible.PrecheckAsync(peek, SchemaAction.Rollback, to: 1).ConfigureAwait(false);
        Check("[108] 预检不取锁、不改版本",
            !peek.LockTaken && peek.Rewinds.Count == 0 && peek.Version == 2);

        var peekBlocked = new SchemaMigrations(
        [
            new SchemaStep(1, "基线", _ => Task.CompletedTask),
            new SchemaStep(2, "只进不退的一步", _ => Task.CompletedTask),
        ]);
        Check("[108] 预检就能发现缺回滚声明（不必等到动手）",
            await ThrowsAsync<SchemaRollbackUnavailableException>(() =>
                peekBlocked.PrecheckAsync(new FakeSchemaStore { Version = 2 }, SchemaAction.Rollback, to: 1)));
    }

    /// <summary>异步版：回滚断言要等任务，不能用同步的 <see cref="Throws"/>。</summary>
    private static async Task<bool> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action().ConfigureAwait(false); return false; }
        catch (T) { return true; }
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    /// <summary>
    /// 假 store：把"版本 / 锁 / 第二次读"三件可观测的事都做成可控的。
    /// <c>FromSecondRead</c> 用来模拟"等锁期间另一个节点迁完了"这个真实时序。
    /// </summary>
    private sealed class FakeSchemaStore : ISchemaVersionStore
    {
        public int Version { get; set; }
        public int? FromSecondRead { get; init; }
        public bool LockAvailable { get; init; } = true;

        /// <summary>模拟「版本号写入被静默吞掉」：写调用照常返回，但版本不变。</summary>
        public bool IgnoreWrites { get; init; }
        public bool LockTaken { get; private set; }
        public bool LockHeld { get; private set; }
        // 锁是连接级的，内存假实现没有需要释放的东西——接口要求它是为了让真实实现
        // （持有 GET_LOCK 专用连接的那种）能被 `await using` 收掉。
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public List<int> Records { get; } = [];
        private int _reads;

        public Task<int> ReadAsync(CancellationToken ct)
        {
            _reads++;
            if (_reads > 1 && FromSecondRead is { } second)
                return Task.FromResult(second);
            return Task.FromResult(Version);
        }

        public Task RecordAsync(int version, CancellationToken ct)
        {
            Records.Add(version);
            if (!IgnoreWrites) Version = Math.Max(Version, version);
            return Task.CompletedTask;
        }

        /// <summary>回滚时被写小的版本（与 <see cref="Records"/> 分开记，才能断言"只许小、不许大"）。</summary>
        public List<int> Rewinds { get; } = [];

        public Task RewindAsync(int version, CancellationToken ct)
        {
            Rewinds.Add(version);
            if (!IgnoreWrites) Version = Math.Min(Version, version);
            return Task.CompletedTask;
        }

        public Task<bool> TryLockAsync(TimeSpan ttl, CancellationToken ct)
        {
            LockTaken = true;
            LockHeld = LockAvailable;
            return Task.FromResult(LockAvailable);
        }

        public Task UnlockAsync(CancellationToken ct)
        {
            LockHeld = false;
            return Task.CompletedTask;
        }
    }
}
