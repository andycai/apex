using Luban;

namespace NexTs.Config;

/// <summary>
/// 配置表：加载一次，全局只读。
///
/// 表字节与客户端读的是同一批文件（<c>next/UnityProject/Assets/Game.Res/Config</c>）。不另存服务端副本：
/// 副本会漂移，而「服务端认为道具 1011001 叫金币、客户端认为叫别的」这类不一致没有任何编译期
/// 或运行期信号，只会表现为玩家看到的名字和实际扣的东西不一样。
///
/// 表的唯一来源是 <c>next/Configs</c>（Excel + schema + luban.conf）。本仓只消费产物：
/// 类型代码在 <c>Generated/</c>（入库），字节在 next 仓的资源目录。
/// 改表要回 next 仓跑 <c>tools/config/gen.sh</c> —— 它会把 server target 的代码写到这里。
///
/// 目录定位顺序：
///   1. 环境变量 <c>NEXTS_CONFIG_DIR</c>（运维/容器里指到别处时用）
///   2. 从程序目录向上找，命中的那一层下面若有 <c>Configs/luban.conf</c>（next 自身）
///      或 <c>next/Configs/luban.conf</c>（两个仓并列检出），再拼 Unity 的资源目录
/// 找不到就直接抛 —— 服务端没有表就没有任何一条业务能跑，静默降级成「空表」只会让
/// 每个调用方各自崩在更难读的地方。
/// </summary>
public static class ConfigTables
{
    /// <summary>next 仓里的表字节目录（相对 next 仓根）。</summary>
    private const string RelativeDataDir = "UnityProject/Assets/Game.Res/Config";

    /// <summary>用来确认「这一层是 next 仓根」的锚点文件。</summary>
    private const string RepoAnchor = "Configs/luban.conf";

    /// <summary>并列检出时 next 仓的目录名（与 nexts 同级）。</summary>
    private const string SiblingRepo = "next";

    private static Tables? _tables;

    /// <summary>表集合。未 <see cref="Load"/> 就取会抛。</summary>
    public static Tables Tables =>
        _tables ?? throw new InvalidOperationException("配置表还没加载：启动流程里要先调 ConfigTables.Load()");

    /// <summary>是否已加载。给「装配顺序错了」这类问题一个可查询的信号。</summary>
    public static bool IsLoaded => _tables != null;

    /// <summary>本次加载的表字节目录，便于把「读到的是哪份表」写进日志。</summary>
    public static string DataDirectory { get; private set; } = string.Empty;

    /// <summary>
    /// 加载全部表。重复调用只是重读一遍（不抛），方便测试与将来的热更重载。
    /// </summary>
    /// <param name="dataDirectory">表字节目录；为 null 时按类注释里的顺序自动定位。</param>
    public static Tables Load(string? dataDirectory = null)
    {
        var directory = dataDirectory ?? ResolveDataDirectory();
        DataDirectory = directory;
        _tables = new Tables(name => ReadTable(directory, name));
        return _tables;
    }

    /// <summary>
    /// 读一张表。名字是 Luban 的产物名（<c>config_tbitem</c>），与客户端
    /// <c>Next.Config.AssetTableSource</c> 用的是同一个名字 —— 两侧靠产物名对齐，而不是靠约定。
    /// </summary>
    private static ByteBuf ReadTable(string directory, string name)
    {
        var path = Path.Combine(directory, name + ".bytes");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"找不到配置表 {name}.bytes。表字节由 next 仓的 tools/config/gen.sh 生成到 {RelativeDataDir}/，" +
                $"当前查找目录是 {directory}。", path);
        }

        // 每表一个新实例：ByteBuf 的读指针会随读取推进，共用一个实例时第二张表会从表尾开始读。
        return new ByteBuf(File.ReadAllBytes(path));
    }

    /// <summary>按环境变量 → 仓库根 的顺序定位表字节目录。</summary>
    private static string ResolveDataDirectory()
    {
        var fromEnv = Environment.GetEnvironmentVariable("NEXTS_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            if (!Directory.Exists(fromEnv))
            {
                throw new DirectoryNotFoundException($"NEXTS_CONFIG_DIR 指向的目录不存在：{fromEnv}");
            }

            return fromEnv;
        }

        var root = FindNextRoot() ??
                   throw new DirectoryNotFoundException(
                       $"从 {AppContext.BaseDirectory} 向上没找到 {RepoAnchor} 或 {SiblingRepo}/{RepoAnchor}，" +
                       "无法定位配置表。可用环境变量 NEXTS_CONFIG_DIR 指定表字节目录。");

        var directory = Path.Combine(root, RelativeDataDir);
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"配置表目录不存在：{directory}（先跑 next 仓的 tools/config/gen.sh）");
        }

        return directory;
    }

    /// <summary>从程序目录逐层向上找 next 仓根：本层是 next，或本层下并列着 next。</summary>
    private static string? FindNextRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, RepoAnchor)))
            {
                return directory.FullName;
            }

            var sibling = Path.Combine(directory.FullName, SiblingRepo);
            if (File.Exists(Path.Combine(sibling, RepoAnchor)))
            {
                return sibling;
            }

            directory = directory.Parent;
        }

        return null;
    }
}
