using Apex.Distribution;

namespace Apex.CrossServer;

/// <summary>
/// 运行期的节点表：节点名 → 地址，带版本号，只接受更新的版本。
/// <para>
/// 为什么要版本：这张表由 master 下发，而「下发」一定会乱序（重连、多次广播、迟到的心跳响应）。
/// 没有版本号时，一次网络重排就能让刚下线的节点复活，症状是「偶尔有一条请求打到已停的机器上」，
/// 而且只在压测或重启窗口里出现。
/// </para>
/// <para>
/// 它实现 <see cref="IEndpointResolver"/>，所以 <see cref="CrossServerClient"/> 不用改一行就能用运行期表
/// 换掉编译期静态表——这是「master 下发」这条路唯一的接口代价。
/// </para>
/// </summary>
public sealed class NodeTable : IEndpointResolver
{
    private readonly object _gate = new();
    private volatile Snapshot _snapshot = Snapshot.Empty;

    /// <summary>当前表的版本。0 表示还没收到过下发。</summary>
    public int Version => _snapshot.Version;

    public int Count => _snapshot.Entries.Count;

    /// <summary>表被接受（版本变新）时触发一次，参数是新版本号。用于让日志/探活跟上。</summary>
    public event Action<int>? Changed;

    public bool TryResolve(string node, out EndpointAddress address)
        => _snapshot.Entries.TryGetValue(node, out address);

    /// <summary>表里的所有节点名（探活/统计用）。</summary>
    public IEnumerable<string> Nodes => _snapshot.Entries.Keys;

    /// <summary>
    /// 应用一份下发的表。<paramref name="version"/> 不大于当前版本时丢弃并返回 false：
    /// 旧表不是「差不多」，它是错的——照它路由会把请求送到已经下线的节点。
    /// </summary>
    public bool TryApply(int version, IEnumerable<KeyValuePair<string, EndpointAddress>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        lock (_gate)
        {
            if (version <= _snapshot.Version) return false;

            var map = new Dictionary<string, EndpointAddress>(StringComparer.Ordinal);
            foreach (var pair in entries)
            {
                if (string.IsNullOrEmpty(pair.Key)) continue;
                map[pair.Key] = pair.Value;
            }

            _snapshot = new Snapshot(version, map);
        }

        Changed?.Invoke(version);
        return true;
    }

    /// <summary>整张表换掉：早期返回的是不可变快照，所以读者不需要加锁。</summary>
    private sealed record Snapshot(int Version, IReadOnlyDictionary<string, EndpointAddress> Entries)
    {
        public static readonly Snapshot Empty =
            new(0, new Dictionary<string, EndpointAddress>(StringComparer.Ordinal));
    }
}
