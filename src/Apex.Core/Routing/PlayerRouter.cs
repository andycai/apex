namespace Apex.Routing;

/// <summary>
/// 按 uid 决定「这个玩家归哪台节点」。
///
/// 为什么需要它：<see cref="Actors.ActorSystem"/> 是**单进程**容器，同一个 uid 在两台机器上
/// 各有一份 Actor 就是两份可写的玩家状态——余额、背包、冷却都会各算各的，最后落库时靠版本号
/// 互撞。归属判定是这一层唯一便宜的前置条件：网关先按 uid 算一次，玩家就只会在一个地方活跃。
///
/// 为什么是一致性哈希而不是取模：取模在增删节点时会把几乎所有玩家的归属打乱，等于全员掉线重连、
/// 全员重载状态。哈希环只搬走被增删节点收回的那一段。
///
/// 为什么哈希是这里自己实现、而不是 <c>string.GetHashCode()</c>：后者在 .NET 里每进程随机播种，
/// 两台机器对同一串节点名算出不同的环——同一个玩家会被彼此判给对方，归属只在单进程内成立，
/// 而它存在的唯一理由就是跨进程。所以哈希必须是固定的（FNV-1a 32 位），并有用例钉住已知取值。
/// </summary>
public sealed class PlayerRouter
{
    /// <summary>每台节点的虚拟节点数。越多越均匀，160 在「均匀度」与「环的规模」之间是常见取值。</summary>
    public const int VirtualNodesPerNode = 160;

    private readonly object _gate = new();
    private uint[] _hashes = Array.Empty<uint>();
    private string[] _owners = Array.Empty<string>();
    private string[] _nodes = Array.Empty<string>();

    /// <param name="nodes">集群里的全部节点名。空集合 = 没配置集群，归属判定恒为真（默认行为不变）。</param>
    /// <param name="self">本节点名；非空且不在 <paramref name="nodes"/> 里时，本节点不拥有任何玩家（拒绝服务而不是猜测）。</param>
    public PlayerRouter(IEnumerable<string> nodes, string? self = null)
    {
        Self = self;
        SetNodes(nodes);
    }

    /// <summary>本节点名；null 表示不判归属。</summary>
    public string? Self { get; }

    /// <summary>
    /// 当前环里的节点名（已排序）。
    /// 返回副本：调用方一旦强转回 <c>string[]</c> 就能改坏环名视图，
    /// 而那会让「日志里的环」与「判定用的环」不是同一个东西。
    /// </summary>
    public IReadOnlyList<string> Nodes
    {
        get { lock (_gate) return (string[])_nodes.Clone(); }
    }

    /// <summary>当前环的大小（虚拟节点数）。诊断用。</summary>
    public int RingSize
    {
        get { lock (_gate) return _hashes.Length; }
    }

    /// <summary>
    /// 环变化时触发一次，参数是「改之前」与「改之后」的节点名（都已排序）。
    /// <para>
    /// 只有真的变了才触发：同一份集合重复下发（master 每次重连都会推一遍）不该产生事件，
    /// 否则日志里会全是「环变了」而实际上什么都没变，真正的扩容就被埋掉了。
    /// </para>
    /// </summary>
    public event Action<RingChange>? Changed;

    /// <summary>
    /// 重建环。节点集合变化时调用；同一集合重复调用是幂等的（返回 false 且不触发 <see cref="Changed"/>）。
    /// <return>节点的集合是否真的变了。</return>
    /// </summary>
    public bool SetNodes(IEnumerable<string> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        // Trim 是必须的，不是讲究：节点名在这里、在 --node、在节点表里各出现一次，
        // 任何一侧多一个空格就永远不相等（比较全是 Ordinal），而症状是「这台机器把全部请求
        // 都回 421」。把规范化放在唯一的入口上，比要求三处配置都干净现实。
        var list = nodes.Select(n => n?.Trim() ?? string.Empty)
            .Where(n => n.Length > 0).Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var count = list.Length * VirtualNodesPerNode;
        var hashes = new uint[count];
        var owners = new string[count];
        var index = 0;
        foreach (var node in list)
            for (var v = 0; v < VirtualNodesPerNode; v++)
            {
                hashes[index] = HashOf(node + "#" + v);
                owners[index] = node;
                index++;
            }
        // 同一个哈希被两个虚拟节点撞上时，Array.Sort 是**不稳定**排序：两次构建的顺序可能不同，
        // 于是同一批节点在不同进程里算出不同的归属。原来注释说"按 (哈希, 节点名) 排序即可确定"，
        // 而下面的比较器只比哈希——撞上时仍然是未定义顺序。这里真的比到节点名。
        var order = new int[count];
        for (var i = 0; i < count; i++) order[i] = i;
        Array.Sort(order, (a, b) =>
        {
            var byHash = hashes[a].CompareTo(hashes[b]);
            return byHash != 0 ? byHash : string.CompareOrdinal(owners[a], owners[b]);
        });
        var sortedHashes = new uint[count];
        var sortedOwners = new string[count];
        for (var i = 0; i < count; i++)
        {
            sortedHashes[i] = hashes[order[i]];
            sortedOwners[i] = owners[order[i]];
        }

        RingChange? change = null;
        lock (_gate)
        {
            if (!_nodes.SequenceEqual(list, StringComparer.Ordinal))
                change = new RingChange(_nodes, list);
            _nodes = list;
            _hashes = sortedHashes;
            _owners = sortedOwners;
        }

        if (change is { } moved) Changed?.Invoke(moved);
        return change is not null;
    }

    /// <summary>环的前后节点名（都按序），给日志与断言用。</summary>
    public readonly record struct RingChange(IReadOnlyList<string> From, IReadOnlyList<string> To)
    {
        /// <summary>新增的节点。</summary>
        public IEnumerable<string> Added
        {
            get { var before = From; return To.Where(n => !before.Contains(n, StringComparer.Ordinal)); }
        }

        /// <summary>被移除的节点。</summary>
        public IEnumerable<string> Removed
        {
            get { var after = To; return From.Where(n => !after.Contains(n, StringComparer.Ordinal)); }
        }
    }

    /// <summary>uid 归哪台节点；没配置集群时返回 null。</summary>
    public string? OwnerOf(long uid)
    {
        uint[] hashes;
        string[] owners;
        lock (_gate)
        {
            if (_hashes.Length == 0) return null;
            hashes = _hashes;
            owners = _owners;
        }
        var target = HashOf(uid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        // 环上第一个 ≥ target 的虚拟节点；绕回环首。
        var index = LowerBound(hashes, target);
        return index == hashes.Length ? owners[0] : owners[index];
    }

    /// <summary>
    /// 这个玩家是否该由本节点处理。没配 <see cref="Self"/> 或没配集群时恒为真——
    /// 单机部署不该因为「没填集群」而被自己的闸门挡住。
    /// </summary>
    public bool IsOwnedHere(long uid)
    {
        if (Self is null) return true;
        var owner = OwnerOf(uid);
        return owner is null || string.Equals(owner, Self, StringComparison.Ordinal);
    }

    private static int LowerBound(uint[] sorted, uint value)
    {
        var low = 0;
        var high = sorted.Length;
        while (low < high)
        {
            var mid = (int)((uint)(low + high) >> 1);
            if (sorted[mid] < value) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    /// <summary>
    /// FNV-1a 32 位 + murmur3 的 fmix32 终混，输入按 UTF-8 取字节。
    /// 固定算法是契约的一部分：换算法等于给全网玩家搬家一次。
    ///
    /// 为什么要那一步终混：纯 FNV-1a 对短且共享前缀的串（`a#0`…`a#159`）雪崩很弱，
    /// 实测 4 节点时新节点只拿到 13.3% 的玩家（应交出 25%），各节点份额 33%/26%/28% 也偏斜。
    /// 加上 fmix32 后同一个测试回到 25.5%，份额 46/52/51/51 万分之一内均匀。
    /// </summary>
    public static uint HashOf(string text)
    {
        const uint offset = 2166136261;
        const uint prime = 16777619;
        var hash = offset;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(text))
        {
            hash ^= b;
            hash *= prime;
        }
        // murmur3 fmix32：把高位的差异扩散到低位，环上的位置才真正均匀
        hash ^= hash >> 16;
        hash *= 0x85EBCA6Bu;
        hash ^= hash >> 13;
        hash *= 0xC2B2AE35u;
        hash ^= hash >> 16;
        return hash;
    }
}
