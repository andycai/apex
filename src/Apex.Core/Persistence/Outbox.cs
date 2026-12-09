using Apex.Actors;

namespace Apex.Persistence;

/// <summary>
/// 一笔外部副作用的身份：<c>{owner}#{序号}</c>，同时是 outbox 集合的 <c>_id</c>。
///
/// <para>
/// 为什么序号而不是 GUID：消费端要用它做幂等键，运维要能一眼看出「这个玩家的第几笔」。
/// 序号由 <see cref="ActorBase{TState}"/> 分配，起点取当前时钟 tick 数，
/// 所以进程重启后不会与上一轮残留的 pending 记录撞号（撞号的后果是消费端把新操作
/// 当成重复丢掉——静默少发一封邮件，比多写一次难查得多）。
/// </para>
/// </summary>
public readonly record struct OpId(string Owner, long Sequence)
{
    public override string ToString() => $"{Owner}#{Sequence}";
}

/// <summary>
/// 一笔待投递的外部副作用（发邮件、写流水、给别人加钱……）。
///
/// <para>
/// 它**不描述增量**，描述的是「结果应该长什么样」——重放一次必须是无害的。
/// 这是整套 outbox 的前提：落库成功但标记删除失败时，重启后会重放同一笔，
/// 消费端按 <see cref="OpId"/> 去重；即便去重失效，读到的也该是同一个结果。
/// </para>
/// </summary>
public sealed class OutboxOp
{
    public OpId Id { get; init; }

    /// <summary>消费端据此分派（<c>"mail.send"</c>、<c>"ledger.append"</c>……）。</summary>
    public string Kind { get; init; } = "";

    /// <summary>载荷。序列化格式由 <see cref="Kind"/> 的消费端决定，框架不解释它。</summary>
    public byte[] Payload { get; init; } = Array.Empty<byte>();

    /// <summary>
    /// 这笔副作用属于「状态至少写到哪个版本」的那次操作。
    ///
    /// <para>
    /// 崩溃恢复时用它判生死：库里状态版本 &lt; 它，说明状态根本没落库，
    /// 那这笔操作从未发生，必须丢弃而不是补发。少了这条判断，
    /// 「写 outbox 成功 + 写状态前崩溃」会变成凭空发一封带附件的邮件。
    /// </para>
    /// </summary>
    public long ExpectedVersion { get; init; }

    public DateTime CreatedUtc { get; init; }

    /// <summary>投递尝试次数，仅用于诊断；不参与判定。</summary>
    public int Attempts { get; set; }

    public string? LastError { get; set; }
}

/// <summary>
/// 副作用的投递端。实现方必须保证「同一 <see cref="OutboxOp.Id"/> 应用多次的效果
/// 与一次相同」——框架只保证「至少投一次」。
/// </summary>
public interface IOutboxSink
{
    Task ApplyAsync(OutboxOp op, CancellationToken ct);
}

/// <summary>待投递副作用的一笔记录（含属主，恢复时用来找对应的 Actor）。</summary>
public readonly record struct PendingOutboxOp(ActorId Owner, OutboxOp Op);

/// <summary>
/// outbox 的存储。与状态存储分开是刻意的：它记录的是「状态落库之后还要做什么」，
/// 生命周期比状态短（应用完就删），读写模式也不同（恢复时是一次全局扫描）。
/// </summary>
public interface IOutboxStore
{
    /// <summary>
    /// 写下一批待投递记录。**必须在状态落库之前调用**——顺序反过来的话，
    /// 状态已落库而记录没写成的窗口里崩溃，那笔副作用就永久丢了。
    /// </summary>
    Task SaveAsync(ActorId owner, IReadOnlyList<OutboxOp> ops, CancellationToken ct);

    Task DeleteAsync(ActorId owner, OpId id, CancellationToken ct);

    /// <summary>
    /// 启动恢复用：取全部 pending。<paramref name="limit"/> 是防御上限，
    /// 超出直接抛而不是截断——截断意味着「有一批副作用被静默忘了」。
    /// </summary>
    Task<IReadOnlyList<PendingOutboxOp>> LoadPendingAsync(int limit, CancellationToken ct);
}

/// <summary>
/// 恢复上限的拒绝文案。文案是契约语义的一部分（拒绝启动而不是静默丢一批副作用），
/// 所以它跟着接口住在这里：两侧适配器逐字相同，改一处不会只改一侧。
/// </summary>
internal static class OutboxLimits
{
    internal static string OverLimit(int limit) =>
        $"outbox 里待投递超过 {limit} 笔：拒绝启动而不是静默丢弃一批副作用（先查为什么没有投递成功）";
}

/// <summary>
/// 进程内实现：测试与单机部署用。崩溃恢复场景需要重启后仍在，所以生产必须用
/// <c>Apex.Persistence.Mongo.MongoOutboxStore</c>。
/// </summary>
public sealed class InMemoryOutboxStore : IOutboxStore
{
    private readonly Dictionary<string, PendingOutboxOp> _pending = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public Task SaveAsync(ActorId owner, IReadOnlyList<OutboxOp> ops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ops);
        lock (_gate)
        {
            foreach (var op in ops)
                _pending[op.Id.ToString()] = new PendingOutboxOp(owner, op);
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(ActorId owner, OpId id, CancellationToken ct)
    {
        lock (_gate) _pending.Remove(id.ToString());
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PendingOutboxOp>> LoadPendingAsync(int limit, CancellationToken ct)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "上限必须为正数");
        lock (_gate)
        {
            if (_pending.Count > limit)
                throw new InvalidOperationException(
                    $"outbox 里有 {_pending.Count} 笔待投递，超过上限 {limit}：拒绝启动而不是静默丢弃一批副作用");

            return Task.FromResult<IReadOnlyList<PendingOutboxOp>>(
                _pending.Values.OrderBy(p => p.Op.Id.Sequence).ToArray());
        }
    }

    /// <summary>当前待投递笔数。测试与运维用。</summary>
    public int Count
    {
        get { lock (_gate) return _pending.Count; }
    }
}

/// <summary>
/// 发给 Actor 的恢复消息：把库里残留的待投递记录交给属主判断生死。
///
/// <para>
/// 为什么绕回 Actor 而不是由恢复服务自己去比对版本：状态版本的权威是 Actor 实例
/// （它刚从库里读出来），让恢复服务去再读一遍状态文档，就多了一处「以为版本是几」的副本。
/// </para>
/// </summary>
public sealed record OutboxReplay(IReadOnlyList<OutboxOp> Ops);

/// <summary>一次启动恢复的结果。两个数要一起看：只有 <see cref="Owners"/> 说明不了集群形状。</summary>
/// <param name="Owners">实际投出去的属主数。</param>
/// <param name="Skipped">因为不归本节点而留在库里的 pending 条数。</param>
public readonly record struct OutboxReplayResult(int Owners, int Skipped);

/// <summary>启动恢复：把 pending 记录按属主投回各自的 Actor。</summary>
public static class OutboxRecovery
{
    /// <summary>
    /// 返回实际投出的属主数与隔过的条数。**必须在宿主开始接受连接之前调用**——
    /// 晚于它的话，同一个玩家可能先处理了新请求，而旧副作用排在新请求后面恢复。
    /// <para>
    /// <paramref name="limit"/> 没有默认值：这个数字决定「积压多少条时拒绝启动」，
    /// 而它应该由知道自己峰值的人写出来。给一个藏在签名里的 10 万，
    /// 结果是没人知道这个上限存在，直到某天启动失败而错误信息里出现一个陌生数字。
    /// </para>
    /// <para>
    /// <paramref name="isLocal"/> 为 null 时全部属主都投（单机部署）。非 null 时不归本节点的
    /// pending 会被跳过且**保留在库里**——副作用不是定时器，删掉它等于永久丢一次发奖。
    /// </para>
    /// </summary>
    public static async Task<OutboxReplayResult> ReplayAsync(
        IOutboxStore store,
        ActorSystem actors,
        int limit,
        Func<ActorId, bool>? isLocal = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(actors);

        var pending = await store.LoadPendingAsync(limit, ct).ConfigureAwait(false);
        if (pending.Count == 0) return new OutboxReplayResult(0, 0);

        var byOwner = new Dictionary<ActorId, List<OutboxOp>>();
        int skipped = 0;
        foreach (var item in pending)
        {
            if (isLocal is not null && !isLocal(item.Owner))
            {
                skipped++;
                continue;
            }
            if (!byOwner.TryGetValue(item.Owner, out var list))
                byOwner[item.Owner] = list = new List<OutboxOp>();
            list.Add(item.Op);
        }

        int delivered = 0;
        foreach (var pair in byOwner)
        {
            await actors.TellAsync(pair.Key, new OutboxReplay(pair.Value), ct).ConfigureAwait(false);
            delivered++;
        }

        return new OutboxReplayResult(delivered, skipped);
    }
}
