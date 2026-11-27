namespace Apex.CrossServer;

/// <summary>
/// 把本机的节点表推给对端。表一换版本就推一次，推给表里的每个节点。
/// <para>
/// 只做「推」，不做「选主」：谁是 master 由宿主决定（<c>--master</c> 或表里第一个），
/// 因为选主是产品决策——单 master 有单点，多 master 要共识，框架替业务选哪一个都是错的。
/// </para>
/// <para>
/// 默认发送失败不重试：下一版表还会推一次，而重试会把一次网络抖动放大成持续流量。
/// 但编排系统里「谁先起来」是随机的：master 常在対端还没监听时就开始推，
/// 那时一次失败之后不会再有任何变更——対端就永远没有表（表现是「探活解析失败」）。
/// 所以宿主可以显式要求重试（<paramref name="retries"/> &gt; 0），只重试失败的那些节点。
/// </para>
/// </summary>
public sealed class MembershipPublisher : IDisposable
{
    private readonly NodeTable _table;
    private readonly Func<string, int, byte[], CancellationToken, Task<bool>> _send;
    private readonly Func<string, bool>? _shouldSend;
    private readonly int _retries;
    private readonly int _retryDelayMs;
    private readonly CancellationTokenSource _lifetime = new();
    private int _lastPublished = -1;

    /// <param name="table">要发布的表。</param>
    /// <param name="send">(节点名, 消息号, 载荷, ct) → 是否送达。参数化是为了不绑死 CrossServerClient，也为了可测。</param>
    /// <param name="shouldSend">可选过滤：跳过自己、跳过非本 master 负责的节点。</param>
    /// <param name="retries">
    /// 失败节点的重试次数（默认 0 = 不重试）。编排系统里对端可能比本进程晚就绪，
    /// 那时不重试就等于「表永远推不过去」，而症状出现在对端（解析失败），很容易查错方向。
    /// </param>
    /// <param name="retryDelayMs">每次重试前的等待，按次数线性增长（默认 500ms）。</param>
    public MembershipPublisher(
        NodeTable table,
        Func<string, int, byte[], CancellationToken, Task<bool>> send,
        Func<string, bool>? shouldSend = null,
        int retries = 0,
        int retryDelayMs = 500)
    {
        _table = table ?? throw new ArgumentNullException(nameof(table));
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _shouldSend = shouldSend;
        _retries = Math.Max(0, retries);
        _retryDelayMs = Math.Max(0, retryDelayMs);
        _table.Changed += OnChanged;
    }

    /// <summary>已推送的版本号；-1 表示还没推过。</summary>
    public int PublishedVersion => Volatile.Read(ref _lastPublished);

    /// <summary>推给一个节点的次数与失败次数（运维问「表到底发出去了吗」时唯一能回答的东西）。</summary>
    private long _sendsRef;
    private long _failuresRef;

    public long Sends => Volatile.Read(ref _sendsRef);

    public long Failures => Volatile.Read(ref _failuresRef);

    /// <summary>立刻推一次当前表。宿主在启动时（表已经就位）调一次，不必等下一次变更。</summary>
    public async Task PublishAsync(CancellationToken ct = default)
    {
        int version = _table.Version;
        if (version <= 0) return;

        var pending = new List<string>();
        await PublishOnceAsync(version, pending, ct).ConfigureAwait(false);

        // 只重试失败的那些节点；表换版本就放弃（新版那轮自己会推）。
        for (int attempt = 1; attempt <= _retries && pending.Count > 0; attempt++)
        {
            try { await Task.Delay(_retryDelayMs * attempt, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (_table.Version != version) return;
            await PublishOnceAsync(version, pending, ct).ConfigureAwait(false);
        }
    }

    private async Task PublishOnceAsync(int version, List<string> pending, CancellationToken ct)
    {
        pending.Clear();

        var nodes = _table.Nodes.ToArray();
        var payload = CrossServerWire.EncodeMembership(version, Collect());
        int ok = 0;
        foreach (var node in nodes)
        {
            if (_shouldSend is not null && !_shouldSend(node)) continue;
            Interlocked.Increment(ref _sendsRef);
            try
            {
                // 每个节点独立超时：一个节点卡住不该拖住整轮，否则「表推了一半」比没推更糟。
                using var perNode = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
                perNode.CancelAfter(TimeSpan.FromSeconds(2));
                if (await _send(node, CrossServerWire.MembershipMsgId, payload, perNode.Token).ConfigureAwait(false))
                    ok++;
                else
                {
                    Interlocked.Increment(ref _failuresRef);
                    pending.Add(node);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref _failuresRef);
                pending.Add(node);
            }
        }

        if (ok > 0) Volatile.Write(ref _lastPublished, version);
    }

    private IEnumerable<KeyValuePair<string, Apex.Distribution.EndpointAddress>> Collect()
    {
        var list = new List<KeyValuePair<string, Apex.Distribution.EndpointAddress>>();
        foreach (var node in _table.Nodes)
            if (_table.TryResolve(node, out var address))
                list.Add(new KeyValuePair<string, Apex.Distribution.EndpointAddress>(node, address));
        return list;
    }

    private void OnChanged(int version) => _ = PublishAsync();

    public void Dispose()
    {
        _table.Changed -= OnChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
