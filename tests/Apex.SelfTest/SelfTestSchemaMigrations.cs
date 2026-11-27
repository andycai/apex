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
        try { await failing.RunAsync(flaky).ConfigureAwait(false); }
        catch (IOException) { }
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
        public bool LockTaken { get; private set; }
        public bool LockHeld { get; private set; }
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
            Version = Math.Max(Version, version);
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
