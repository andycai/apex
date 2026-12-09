using System.Collections.Concurrent;
using Apex.Actors;
using Apex.Battle;
using Apex.Diagnostics;
using Apex.HotReload;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Push;
using Apex.Routing;
using Apex.Rpc;
using Apex.Security;
using Apex.Sessions;
using Apex.Time;
using Apex.Transport;

namespace Apex.Server;

/// <summary>把序列化、路由、RPC、中间件、热更、传输层组装起来。</summary>
public sealed partial class ServerHost : ITransportSink, IAsyncDisposable, ISessionAuthenticator
{
    private readonly ITransport _transport;
    private readonly ServerOptions _options;
    private readonly InFlightGate _inFlight;
    private readonly ConcurrentDictionary<long, Session> _sessions = new();
    private readonly ServerMetrics _metrics = new();
    private readonly object _stopGate = new();
    private readonly HashSet<Task> _consumptions = new();
    private volatile bool _stopping;
    private bool _inputClosed;
    private Session[]? _stoppingSessions;
    private Task? _draining;
    private Task? _stopTask;
    private CancellationTokenSource? _sweepCts;
    private Task? _sweep;
    private CancellationTokenSource? _claimCts;
    private Task? _claimSweep;
    private readonly LoginClaimRegistry? _claims;
    private readonly ConcurrentDictionary<long, LoginClaimEntry> _myClaims = new();
    // 同一账号的占位写入必须按登录顺序排队：否则「先登录那条连接的慢写入」可能后落库，
    // 用更大的号把刚登录的新连接顶掉——两条都以为自己是最新一代，下一轮校验必然误踢一条。
    private readonly ConcurrentDictionary<long, Task> _claimChain = new();
    private Task? _disposeTask;
    private MiddlewarePipeline _pipeline = null!;
    private readonly HashSet<int> _anonymousMsgIds;
    private readonly HashSet<int>? _concurrentLaneMsgIds;
    private readonly Dictionary<int, MessageQuota> _quotas;
    private readonly IReadOnlyDictionary<int, int> _messageMinProtocol;
    private readonly RequestDeduplicator? _dedupe;
    private readonly IPlayerDedupeStore? _playerDedupe;
    private readonly IPlayerBindingStore? _bindings;
    private readonly IQuotaStore? _quotaStore;
    private readonly PlayerRouter? _ownership;
    private Apex.Distribution.ICrossServerForwarder? _forwarder;
    private Apex.Distribution.IMeshObservability? _mesh;
    private readonly object _meshGate = new();
    private bool _disposed;

    /// <summary>当前生效的配置。handler 要取时钟与会话票有效期时只能从这里读。</summary>
    public ServerOptions Options => _options;

    public SerializerRegistry Serializers { get; } = new();
    public MessageRouter Router { get; }
    public List<IMessageMiddleware> Middlewares { get; } = new();
    public HotReloadHost HotReload { get; }

    /// <summary>按 ActorId 串行的状态层；未配置 ActorFactory 时为 null。</summary>
    public ActorSystem? Actors { get; }

    /// <summary>uid -> 当前连接，用于推送与断线重连。</summary>
    public PlayerSessionRegistry Players { get; }

    /// <summary>进程内推送分组的订阅表（guild / alliance / zone / channel）。</summary>
    public PushGroups Push { get; }

    /// <summary>
    /// 战斗票：服务端签发种子 + 一次性兑换。战斗规则本身属于业务，框架只负责
    /// 「种子不能由客户端挑」与「一个种子只能交一份结果」这两件与公平相关的事。
    /// </summary>
    public BattleTicketStore BattleTickets { get; }

    /// <summary>运维审计。谁在什么时候踢了谁、封了谁——只能追加，不能改也不能删。</summary>
    public AuditLog Audit { get; }

    /// <summary>向推送组广播。编码一次、多连接共享。</summary>
    public PushBroadcaster Broadcaster { get; }

    /// <summary>
    /// 组装期服务表。生成器按 handler / 热更模块的构造参数从这里取依赖，
    /// 所以「这条消息需要什么」写在构造函数签名上，而不是藏在对 <see cref="Session"/> 的调用里。
    /// 框架自带的那几项在构造时已登记；宿主自有的服务在 <c>RegisterGenerated()</c> 之前 Add。
    /// </summary>
    public ServerServices Services { get; }

    public ServerHost(ITransport transport, ServerOptions? options = null)
    {
        _transport = transport;
        _options = options ?? new ServerOptions();
        _inFlight = new InFlightGate(_options.MaxConcurrentHandlers);
        Players = new PlayerSessionRegistry(_options.Clock);
        // 没有共享仓储就没有跨节点这回事：建 registry 只会让每次登录多一次存储往返。
        _claims = _options.LoginClaims is null
            ? null
            // 节点名与环同源规范化：这里 Trim 一次，占位记录里的节点名才不会和环里的名字分叉。
            : new LoginClaimRegistry(_options.LoginClaims,
                string.IsNullOrWhiteSpace(_options.NodeId) ? "unknown" : _options.NodeId.Trim(),
                _options.Clock, message => Notify(message));
        Push = new PushGroups();
        BattleTickets = new BattleTicketStore(_options.Clock, _options.BattleTicketCapacity);
        Audit = new AuditLog(_options.AuditSink, _options.Clock);
        if (_options.PushQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "PushQueueCapacity 必须为正数");
        if (_options.PushBatchBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "PushBatchBytes 必须为正数");
        if (_options.InboundQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "InboundQueueCapacity 必须为正数");
        if (_options.MaxConnections <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConnections 必须为正数");
        if (_options.ShutdownDrainTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ShutdownDrainTimeout 必须为正数");
        if (_options.SessionTicketLifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "SessionTicketLifetime 必须为正数");
        if (_options.UnauthenticatedTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "UnauthenticatedTimeout 不能为负");
        if (_options.PartialFrameTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "PartialFrameTimeout 不能为负");
        if (_options.SendTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "SendTimeout 不能为负");
        if (_options.IdleTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "IdleTimeout 不能为负");
        if (_options.ConnectionSweepInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ConnectionSweepInterval 必须为正数");
        _anonymousMsgIds = new HashSet<int>(_options.AnonymousMsgIds);
        if (_options.MaxLaneConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(_options), "MaxLaneConcurrency 必须为正数");
        _concurrentLaneMsgIds = _options.ConcurrentLaneMsgIds.Count == 0
            ? null
            : new HashSet<int>(_options.ConcurrentLaneMsgIds);
        _quotas = new Dictionary<int, MessageQuota>(_options.MessageQuotas);
        _messageMinProtocol = _options.MessageMinProtocol;
        _dedupe = _options.RequestDeduplicationWindow > TimeSpan.Zero
            ? new RequestDeduplicator(
                _options.RequestDeduplicationCapacity, _options.RequestDeduplicationWindow, _options.Clock)
            : null;
        // 没配共享表时用本进程的表包一层，请求管线于是只有一条路径。
        _playerDedupe = _options.PlayerDedupe ?? (_dedupe is null ? null : new LocalPlayerDedupeStore(_dedupe));
        _bindings = _options.PlayerBindings;
        _quotaStore = _options.Quotas;
        Router = new MessageRouter();
        Broadcaster = new PushBroadcaster(Push, Serializers, _options.MaxFrameSize);
        // 只给 NodeId 时就当单节点集群：否则「配了本节点名却什么都没配」会被静默当成不判归属。
        // 规范化**先于**「要不要判归属」这个决定：PlayerRouter 建环时会 Trim 并丢掉空白项，
        // 若这里用原始值判空，`NodeId = "  "` 会得到「Ownership 非空 + 环空 + Self 非空」，
        // 而空环的语义是「归属恒真」——一次配置手滑就把闸门变成 fail-open。
        var cluster = (_options.ClusterNodes.Count > 0
                ? _options.ClusterNodes
                : _options.NodeId is null ? Array.Empty<string>() : new[] { _options.NodeId })
            .Select(n => n?.Trim() ?? string.Empty)
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string? self = string.IsNullOrWhiteSpace(_options.NodeId) ? null : _options.NodeId.Trim();
        if (self is not null && cluster.Length > 0 && !cluster.Contains(self, StringComparer.Ordinal))
            throw new ArgumentException($"NodeId「{self}」不在 ClusterNodes 里", nameof(options));
        if (self is not null && cluster.Length == 0)
            throw new ArgumentException(
                $"NodeId「{self}」配了，但规范化之后没有任何节点名：空环的语义是「不判归属」，"
                + "用它表达「本节点谁也不拥有」会让这台机器把所有玩家都认成自己的。要单节点就把它自己写进 ClusterNodes，"
                + "要退役就别给 NodeId。", nameof(options));
        // 反方向同样不许静默：给了环却说不出自己是谁 → PlayerRouter 的 Self 是 null，
        // 而 IsOwnedHere 在 Self 为 null 时恒真。这条以前会撞上上面那条「不在 ClusterNodes 里」而报错，
        // 规范化之后不再撞了（空白 NodeId 会被规范成 null），所以这里单独兜住。
        if (self is null && cluster.Length > 0)
            throw new ArgumentException(
                "ClusterNodes 配了，但本机名（NodeId）是空的或只有空白：节点名不知道自己是哪一个，"
                + "归属判定会退化成「全部玩家都归我」。要嘛补 NodeId，要嘛去掉 ClusterNodes 走单节点。",
                nameof(options));
        _ownership = cluster.Length == 0 && self is null ? null : new PlayerRouter(cluster, self);
        Forwarder = _options.Forwarder;
        // 观测源优先用显式声明的那个；没声明时退回「转发表也实现了观测接口」的老路子。
        // 不回退到「转发表也实现观测接口」：那种合并实现只看得到出站那一半
        // （入站连接、验签拒绝、连接数都在节点对象上），而它会让装配看起来是完整的。
        MeshObservability = _options.MeshObservability;
        Ownership = _ownership;
        HotReload = new HotReloadHost(this);
        Actors = _options.ActorFactory is null
            ? null
            : new ActorSystem(_options.ActorFactory, _options.ActorIdleTimeout, _options.Clock, _options.ActorMaxCount,
                _options.ActorStuckThreshold,
                // 围栏只在配了租约时挂：单节点没有「任期」这回事，编一个 0 会让库记下 0
                // 并让之后启用的多节点部署永远写不进去（0 不大于任何已经记下的任期）。
                _options.OwnershipGuard is { } ownershipGuard ? () => ownershipGuard.Term : null,
                // 最终落库与排空共用一个预算：一次永不返回的写不能让停机永远挂着（next 的 [S1] 就挂在这里）。
                stopTimeout: _options.ShutdownDrainTimeout);
        if (Actors is not null)
        {
            // 围栏拒绝必须是「立刻停机」，不能像普通落库失败那样重试：任期已经被别人抬高了，
            // 这个进程写进去的每一笔都会被拒，而它内存里的状态还在往前走——那是最坏的一种「看起来在服务」。
            Actors.PersistError += (id, error) =>
            {
                if (error is not StateFencedException fenced) return;
                Interlocked.Increment(ref _fencedWrites);
                Notify($"[fence] 写入被围栏拒绝：{id}（{error.Message}）");
                // 先尝试自愈，再决定要不要停机：见 OnFencedWriteAsync 的注释。
                // 任务要留个引用：自愈里可能调 RaiseTermAsync 写库，停机路径必须等它落定，
                // 否则「抬任期还在飞」与「进程已经退出」会同时发生，退出码还可能被算成 Ok。
                // 多个 Actor 可能同时被拒，各起一个自愈任务。只存最后一个的话，
                // 前面那些在停机时不会有人等，而它们正在写租约记录——所以串成一条链。
                _fencedHandling = Task.WhenAll(_fencedHandling, OnFencedWriteAsync(id, fenced));
            };
        }

        // 这里就是「handler 的依赖从哪来」的唯一答案。故意不登记 ServerHost 自己：
        // 登记了等于把 session.Server 那条后门换个门牌重新开出来。
        Services = new ServerServices()
            .Add(_options)
            .Add(_options.Clock)
            .Add(Players)
            .Add(Router)
            .Add(Serializers)
            .Add(HotReload)
            .Add(BattleTickets)
            .Add<ISessionAuthenticator>(this);
        if (Actors is not null) Services.Add(Actors);
        if (Ownership is not null) Services.Add(Ownership);
        _transport.Attach(this);
        RebuildPipeline();
    }

    /// <summary>热更模块增删中间件后调用；引用赋值是原子的，运行期切换无锁。</summary>
    public void RebuildPipeline() => _pipeline = new MiddlewarePipeline(Middlewares, TerminalAsync);

    public Task StartAsync(CancellationToken ct = default)
    {
        RebuildPipeline();
        _sweepCts = new CancellationTokenSource();
        _sweep = SweepLoopAsync(_sweepCts.Token);
        if (_claims is not null)
        {
            _claimCts = new CancellationTokenSource();
            _claimSweep = ClaimSweepLoopAsync(_claimCts.Token);
        }
        return _transport.StartAsync(ct);
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.ConnectionSweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                SweepDeadlines();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 断开超过截止时间的连接。判据只看 Session 自己的时间戳与 <see cref="ServerOptions.Clock"/>，
    /// 所以手动推进时钟就能整段复验，不需要等真实时间。
    /// </summary>
    public void SweepDeadlines() => SweepDeadlines(_options.Clock.UtcNow);

    internal void SweepDeadlines(DateTimeOffset now)
    {
        if (_options.UnauthenticatedTimeout <= TimeSpan.Zero && _options.PartialFrameTimeout <= TimeSpan.Zero
            && _options.IdleTimeout <= TimeSpan.Zero)
            return;
        foreach (var session in _sessions.Values)
        {
            string? reason = null;
            // 「在飞」豁免：首包正在处理时不算连着不说话。PBKDF2 抖动、DB 慢查询都会让登录
            // 跨过窗口，而此时杀连接就是玩家看到登录无响应——最难查的一类线上问题。
            // 豁免本身必须有界：无凭据客户端持续刷登录请求就能一直保持一帧在飞，
            // 所以超过 <see cref="ServerOptions.RpcTimeout"/> 还在飞的那帧不再受保护——
            // handler 本来就该在这个尺度内结束。
            bool inFlight = session.InFlightSinceUtc is { } since
                && now.UtcDateTime - since < _options.RpcTimeout;
            if (_options.UnauthenticatedTimeout > TimeSpan.Zero && !session.IsAuthenticated && !inFlight
                && now.UtcDateTime - session.CreatedUtc >= _options.UnauthenticatedTimeout)
            {
                reason = $"连接 {session.Id} 在 {_options.UnauthenticatedTimeout.TotalSeconds:0.#}s 内没有完成认证，断开并归还名额";
            }
            else if (_options.PartialFrameTimeout > TimeSpan.Zero && session.StalledSinceUtc is { } stalled
                && now.UtcDateTime - stalled >= _options.PartialFrameTimeout)
            {
                // 判据是「最近一次收到字节之后停了多久」，不是「半包存在了多久」：
                // 一路推进的慢发送（每片几十毫秒）不算半包停住，否则移动网络下的慢客户端
                // 会被集体误杀（SelfTestConnectionDeadlines.SlowSenderAsync 锁的就是这条）。
                // 告警里的字节数必须取拆包器缓冲（session.BufferedBytes = assembler.Buffered），
                // 不能取 session.QueuedBytes——那是「已入队的完整帧」，半包时恒为 0（S0-4）。
                reason = $"连接 {session.Id} 的半包停留超过 {_options.PartialFrameTimeout.TotalSeconds:0.#}s（已收到 {session.BufferedBytes} 字节、还没凑成一帧），断开";
            }
            else if (_options.IdleTimeout > TimeSpan.Zero && session.IsAuthenticated
                && now.UtcDateTime - session.LastActiveUtc >= _options.IdleTimeout)
            {
                // 未认证的连接由上面那条更短的截止时间管，这里只管已认证的。
                reason = $"连接 {session.Id}（uid={session.UserId}）空闲超过 {_options.IdleTimeout.TotalSeconds:0.#}s，断开并归还名额";
            }
            if (reason is null) continue;
            // 先发信号再关：否则观察者看到连接消失时还看不到原因（这是唯一可观测的出口）。
            Notify(reason);
            // 再 Detach 后关：Detach 幂等（TryRemove），传输层随后报的 OnDisconnected 不会二次扣名额。
            Detach(session);
            session.Connection.Close();
        }
    }

    public Task StopAsync()
    {
        lock (_stopGate)
        {
            if (_stopTask is { IsCompleted: false } or { IsCompletedSuccessfully: true }) return _stopTask;
            _stopping = true;
            _sweepCts?.Cancel();
            if (_draining is null)
            {
                // 断链会从在线表摘除 Session，但它的消费链可能仍在写状态。
                // 只拍一次原消费链；超时后重试仍等待它们，不从已空的在线表重建。
                _stoppingSessions = _sessions.Values.ToArray();
                _draining = Task.WhenAll(_consumptions);
            }
            return _stopTask = StopCoreAsync();
        }
    }

    private async Task StopCoreAsync()
    {
        if (!_inputClosed)
        {
            await _transport.StopAsync().ConfigureAwait(false);
            foreach (var session in _stoppingSessions!) session.Complete();
            _stoppingSessions = null;
            _inputClosed = true;
        }

        // WaitAsync 超时只终止本轮等待，不取消原消费链；更不能提前关闭 Actor。
        await _draining!.WaitAsync(_options.ShutdownDrainTimeout).ConfigureAwait(false);

        // 围栏自愈可能正在写租约记录。它没落定就退出，「停机」与「抬任期」会同时发生，
        // 而调用方拿到的退出码可能还是 Ok。给一个短上界：等不到就照原样退出（异常已经被记过）。
        try
        {
            await _fencedHandling.WaitAsync(FencedSettleTimeout).ConfigureAwait(false);
        }
        catch
        {
            // 自愈任务自己的异常不该覆盖停机结果；它的结论已经通过 FencedWrite/Notice 出去了。
        }

        if (Actors is not null) await Actors.DisposeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_stopGate)
        {
            if (_disposeTask is { IsCompleted: false } or { IsCompletedSuccessfully: true }) return new(_disposeTask);
            return new(_disposeTask = DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await StopAsync().ConfigureAwait(false);
        if (_sweep is not null)
        {
            try { await _sweep.ConfigureAwait(false); } catch (Exception ex) { Error?.Invoke(ex); }
        }
        _sweepCts?.Dispose();
        _claimCts?.Cancel();
        if (_claimSweep is not null)
        {
            try { await _claimSweep.ConfigureAwait(false); } catch (Exception ex) { Error?.Invoke(ex); }
        }
        _claimCts?.Dispose();
        // 退订跨服观测：宿主先关，观测源可能还活着（它由宿主自己的装配代码持有），
        // 留着订阅就是在让一个已释放的 host 继续被回调。先立旗再退订，setter 之后一律被拒。
        lock (_meshGate) _disposed = true;
        AttachMesh(null);
        await _transport.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>当前还没认证完成的会话数（未认证名额的判据）。</summary>
    private int CountUnauthenticated()
    {
        int count = 0;
        foreach (var session in _sessions.Values)
            if (!session.IsAuthenticated) count++;
        return count;
    }

    void ITransportSink.OnConnected(IConnection connection)
    {
        lock (_stopGate)
        {
            if (_stopping) { connection.Close(); return; }
            // 连接数是这里唯一能拦的地方：超限就当场关，不建 session、不入字典。
            // 「+1 并判断」必须在 metrics 里一次做完，否则多条连接会同时看到同一个空位。
            if (!_metrics.TryOpen(_options.MaxConnections))
            {
                _metrics.RejectedOverflow();
                Notify($"连接数已达上限 {_options.MaxConnections}，拒绝连接 {connection.Id}");
                connection.Close();
                return;
            }

            // 未认证名额：只连不登录的连接不能把 MaxConnections 吃满（RequireAuthentication=false 时不适用，
            // 那种配置下「未认证」本来就是常态）。数一遍比维护一个增量计数器便宜，也不会与真实状态漂移。
            if (_options.RequireAuthentication)
            {
                int budget = _options.EffectiveUnauthenticatedConnections;
                if (budget < _options.MaxConnections && CountUnauthenticated() >= budget)
                {
                    _metrics.ConnectionClosed();
                    _metrics.RejectedUnauthenticated();
                    Notify(
                        $"未认证连接已达 {budget} 个（MaxConnections={_options.MaxConnections} 的未认证名额），拒绝连接 {connection.Id}");
                    connection.Close();
                    return;
                }
            }

            var session = new Session(
                this, connection, Serializers, _options.Clock, ProcessAsync,
                _options.MaxFrameSize, _options.RpcTimeout, _options.SendTimeout, _options.InboundQueueCapacity,
                _options.InboundQueueBytes,
                _options.MessagesPerSecondPerConnection, _options.MessageBurst,
                _options.PushQueueCapacity, _options.PushBatchBytes,
                _concurrentLaneMsgIds, _options.MaxLaneConcurrency);
            session.HandlerError += (_, ex) => Error?.Invoke(ex);
            // 推送抽水失败与业务异常分开报：前者是“连接写不动了”，后者是“代码抛了”。
            // 两者都上错误通道，但文本不同——告警分得清是网络还是 bug。
            session.PushError += (s, ex) =>
                Error?.Invoke(new IOException($"连接 {s.Id} 推送写出失败：{ex.Message}", ex));
            session.Overflow += (s, reason) =>
            {
                // 必须走 Detach：只从字典里删掉会漏掉 uid 解绑，注册表里留着一个永远不会断的会话
                _metrics.SlowConsumerDropped();
                ApexTelemetry.SlowConsumerDropped.Add(1);
                Detach(s);
                Notify(reason switch
                {
                    SessionOverflowReason.Frames
                        => $"连接 {s.Id} 入站队列已满（{s.InboundCapacity} 帧），判定为慢消费者并断开",
                    _ => $"连接 {s.Id} 入站队列字节超限（{s.QueuedBytes}/{s.InboundByteLimit}），判定为慢消费者并断开",
                });
            };
            session.OrphanResponse += (s, requestId) => Notify(
                $"连接 {s.Id} 的 uid={s.UserId} 发来无人等待的响应帧（请求号 {requestId}），已忽略");
            session.MalformedFrame += (s, inbound) => Notify(
                $"连接 {s.Id} 的 uid={s.UserId} 发来带请求号 {inbound.RequestId} 却没有 RpcRequest 标志的帧（msg={inbound.MsgId}），已丢弃");
            _sessions[connection.Id] = session;
            _consumptions.Add(session.Consumption);
            _ = session.Consumption.ContinueWith(task =>
            {
                // 失败消费链留到 Stop 报错；成功项可移除，避免随连接总数增长。
                if (task.IsCompletedSuccessfully)
                    lock (_stopGate) _consumptions.Remove(task);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    void ITransportSink.OnDisconnected(IConnection connection)
    {
        _dedupe?.ForgetConnection(connection.Id);
        if (_sessions.TryGetValue(connection.Id, out var session)) Detach(session);
    }

    /// <summary>
    /// 登录成功后由 handler 调用：把连接绑定到 uid 并登记进注册表。
    /// 走框架而不是让 handler 自己写 State，是为了让「已认证」只有一处真相。
    /// </summary>
    public void CompleteLogin(Session session, long uid) => CompleteLogin(session, uid, deviceId: null);

    /// <param name="deviceId">
    /// 客户端上报的设备标识（可为 null）。只用于「踢掉某一台设备」，不参与鉴权。
    /// </param>
    public void CompleteLogin(Session session, long uid, string? deviceId)
    {
        session.MarkAuthenticated(uid, deviceId);
        // 顶号：同账号还有一条活着的连接时，它必须先收到顶号通知再被断开。
        // 只覆盖绑定、不踢旧连接的话，两条连接都「活着」：旧连接仍带着 UserId、
        // 仍能通过鉴权，而 Players 里指向新连接 —— 两边的 actor 状态与推送各走一半。
        if (_options.KickDuplicateLogins
            && Players.TryGet(uid, out var existing) && existing is not null && !ReferenceEquals(existing, session))
            _ = KickDuplicateLoginAsync(existing, uid);
        Players.Bind(uid, session);
        if (_claims is not null) _ = RecordClaimAsync(uid, session);
        // 分布表只汇报「这个账号现在挂在哪」，不是归属的权威（权威是上面的 LoginClaim），
        // 所以不 await、失败只记一条 Notice：登录应答不该为观测数据多等一次往返。
        if (_bindings is not null) _ = RecordBindingAsync(uid, session);
    }

    /// <summary>
    /// 连接离开的唯一出口：摘出字典、解绑 uid、归还名额、封住入站队列。
    /// 「先摘字典」是幂等的关键：慢消费者断开走一次 Detach，传输层随后又报一次
    /// OnDisconnected 走第二次。无条件递减会让一次断开扣两个名额，别人反复踢自己
    /// 就能把 MaxConnections 变成没有上限——上限是唯一的内存闸门，不能这么漏。
    /// </summary>
    private void Detach(Session session)
    {
        if (!_sessions.TryRemove(session.Id, out _)) return;
        // 只删「这条连接自己那一代」：断开事件可能晚到（顶号时新连接已经登录并登记过了），
        // 无条件按 uid 删会把新会话的登记摘掉，于是这个账号从此不再被校验——顶号静默失效。
        if (_claims is not null && session.UserId != 0
            && _myClaims.TryGetValue(session.UserId, out var mine)
            && string.Equals(mine.Holder, $"{_claims.Node}:{session.Id}", StringComparison.Ordinal))
            _myClaims.TryRemove(new KeyValuePair<long, LoginClaimEntry>(session.UserId, mine));
        _metrics.ConnectionClosed();
        if (session.UserId != 0)
        {
            Players.Unbind(session.UserId, session); // 比对引用，旧断连不会踢掉重连的新连接
            // 带上这条连接自己的 Id：顶号时旧连接的断开事件可能晚到，按 uid 直接删
            // 会把新连接的记录擦掉（和前面 _myClaims 的处理同一个道理）。
            if (_bindings is not null) _ = DropBindingAsync(session.UserId, session.Id);
        }
        // 订阅表存的是连接，所以断连必须把它从所有组里摘掉。漏了的话这个 Session
        // 会活在组里直到进程重启：广播照常往一排死连接上写，而新登录的同一个人
        // 收不到——因为组里只有旧连接。
        Push.RemoveAll(session);
        session.Complete();
    }

    void ITransportSink.OnData(IConnection connection, ReadOnlyMemory<byte> data)
    {
        if (_sessions.TryGetValue(connection.Id, out var session)) session.OnData(data);
    }
}
