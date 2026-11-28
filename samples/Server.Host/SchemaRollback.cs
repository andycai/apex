using Apex.Persistence;
using Apex.Persistence.Mongo;
using Apex.Persistence.MySql;
using MongoDB.Driver;
using MySqlConnector;

namespace Apex.Demo;

/// <summary>
/// <c>--schema-rollback-to &lt;版本&gt; --schema-rollback-confirm &lt;库名&gt;</c>：把表结构显式退回旧版本。
///
/// <para>
/// 为什么需要它：没有回滚时，升级出错的唯一出路是「恢复快照」，而那条路上没有任何东西记得
/// 「这一步改了什么」——恢复快照还会把快照之后写进去的业务数据一起丢掉。
/// 有了声明式回滚，退一步是执行一段被写下来、被测试过、被审查过的代码。
/// </para>
/// <para>
/// 为什么它是**一次性入口**而不是启动参数：自动回滚会在一夜之间把「升级失败」变成「数据消失」。
/// 所以只有显式点名版本号、并复述库名，它才会动。复述的理由与 <c>--reset-store</c> 相同：
/// 这条命令会删列/删表，而「我以为在 pre 环境」是这类事故最标准的开场白。
/// </para>
/// <para>
/// 回滚**不等于**恢复备份：删掉的列里原来的数据不会回来（<c>ALTER TABLE ... DROP COLUMN</c> 不保留它）。
/// 需要数据回来时，正确的是恢复快照，而不是回滚表结构。
/// </para>
/// </summary>
internal static class SchemaRollback
{
    internal const string Flag = "--schema-rollback-to";
    internal const string ConfirmFlag = "--schema-rollback-confirm";

    /// <summary>读版本号并做完所有静态校验。返回 null 表示这次运行没要求回滚。</summary>
    /// <param name="mysqlConnection">
    /// 连接串而不是解析好的选项：这个校验发生在宿主创建 <c>MySqlOptions</c> 之前，
    /// 而"用户有没有配 MySQL"这件事从字符串就能看出来。
    /// </param>
    internal static int? ReadTarget(IReadOnlyList<string> args, string? mongo, string? mysqlConnection)
    {
        int at = IndexOfFlag(args, Flag);
        if (at < 0) return null;

        if (at + 1 >= args.Count)
            throw new ArgumentException($"{Flag} 后面要跟目标版本号，例如 {Flag} 1", "args");

        if (!int.TryParse(args[at + 1], out int target) || target < 1)
            throw new ArgumentException(
                $"{Flag} 需要一个 ≥ 1 的版本号（读到的是「{args[at + 1]}」）。"
                + "退到 0 等于把所有表删掉——那是 --reset-store 的事，不是表结构回滚。",
                "args");

        if (mongo is null && mysqlConnection is null)
            throw new ArgumentException(
                $"没有任何仓储可回滚：没配 --mongo 也没配 --mysql（{Flag} 作用于它们的表结构版本账本）。",
                "args");

        // 复述库名：这条命令会 DROP COLUMN / DROP TABLE，而「我以为在 pre 环境」是这类事故的开场白。
        int confirmAt = IndexOfFlag(args, ConfirmFlag);
        if (confirmAt < 0 || confirmAt + 1 >= args.Count)
            throw new ArgumentException(
                $"{Flag} 必须配 {ConfirmFlag} <库名> 复述目标库（例如 {ConfirmFlag} apex_probe）："
                + "它要删列或删表，只写版本号挡不住手滑到生产库。",
                "args");

        string confirm = args[confirmAt + 1];
        var databases = new List<string>();
        if (mysqlConnection is not null) databases.Add(new MySqlConnectionStringBuilder(mysqlConnection).Database);
        if (mongo is not null) databases.Add(MongoUrl.Create(mongo).DatabaseName);

        foreach (var database in databases)
        {
            if (!string.Equals(database, confirm, StringComparison.Ordinal))
                throw new ArgumentException(
                    $"{ConfirmFlag} 与连接串里的库名不一致：你复述的是「{confirm}」，"
                    + $"连接串指向的是「{database}」。回滚会改动这个库的表结构，对不上就不动。",
                    "args");
        }

        return target;
    }

    /// <summary>执行回滚。返回进程退出码（0 成功）。</summary>
    internal static async Task<int> RunAsync(
        int target,
        MySqlOptions? mysql,
        string? mongo,
        List<(string Name, Func<CancellationToken, Task> Apply)> mysqlParts,
        List<(string Name, Func<CancellationToken, Task> Apply)> mongoParts,
        CancellationToken ct)
    {
        Console.WriteLine($"[schema] 回滚到 v{target}（这是一次性动作，不会在启动路径上自动发生）");
        try
        {
            await SchemaSetup.RollbackAsync(mysql, mongo, mysqlParts, mongoParts, target, ct).ConfigureAwait(false);
        }
        catch (SchemaRollbackUnavailableException ex)
        {
            // 拒绝是**预期**结局之一：没有声明回滚的步骤不能靠猜。这里给一行可执行的话，不抛栈。
            Console.WriteLine($"[schema] 拒绝回滚：{ex.Message}");
            return 2;
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine($"[args] {ex.Message}");
            return 2;
        }
        catch (Exception ex) when (ex is SchemaStepFailedException or SchemaTooNewException)
        {
            Console.WriteLine($"[schema] 回滚中止：{ex.Message}");
            return 2;
        }

        Console.WriteLine($"[schema] 已回滚到 v{target}。注意：回滚不等于恢复备份——"
                          + "被删掉的列/表里原来的数据没有回来，需要数据请恢复快照。");
        return 0;
    }

    /// <summary>
    /// 找开关的位置。写成 <c>--flag=值</c> 会**报错**而不是被忽略：
    /// 它在这条路径上等于「以为指定了版本号，其实没有」。
    /// </summary>
    private static int IndexOfFlag(IReadOnlyList<string> args, string flag)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal)) return i;
            if (args[i].StartsWith(flag + "=", StringComparison.Ordinal))
                throw new ArgumentException(
                    $"{flag} 要用空格分隔的写法（{flag} 1），不要写成 {flag}=1。",
                    "args");
        }

        return -1;
    }
}
