using Apex.Sessions;

namespace Apex.Server;

public sealed partial class ServerHost
{
    /// <summary>
    /// 登录占位的写入。不 await：登录应答不该为了「顶号信息落库」多等一次往返。
    /// 失败已在 registry 里计过数——登录照常成功，代价只是顶号慢一个周期。
    /// </summary>
    private Task RecordClaimAsync(long uid, Session session)
    {
        // 入队必须是原子的：读到「链尾是谁」和「把自己挂上去」之间若被插进另一个登录，
        // 两笔就会以为自己都排在队首而并发写库——排队等于没排。
        // 做法是先用一个占位任务占住链尾，再用它的完成来放行真正的工作。
        var slot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        while (true)
        {
            var has = _claimChain.TryGetValue(uid, out var pending);
            previous = pending ?? Task.CompletedTask;
            // 只有「链尾仍是我刚才读到的那个」才算挂上去，否则重读再来。
            if (has ? _claimChain.TryUpdate(uid, slot.Task, pending!) : _claimChain.TryAdd(uid, slot.Task)) break;
        }

        _ = RecordClaimCoreAsync(uid, session, previous, slot);
        // 完成且仍是链尾就摘掉，否则这张表会按「登录过的账号数」无界增长。
        _ = slot.Task.ContinueWith(
            _ => _claimChain.TryRemove(new KeyValuePair<long, Task>(uid, slot.Task)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return slot.Task;
    }

    private async Task RecordClaimCoreAsync(long uid, Session session, Task previous, TaskCompletionSource slot)
    {
        try
        {
            try { await previous.ConfigureAwait(false); }
            catch (Exception) { /* 上一笔失败与本笔无关：它自己已经计过数 */ }

            var holder = $"{_claims!.Node}:{session.Id}";
            var term = await _claims.ClaimAsync(uid, holder).ConfigureAwait(false);
            // term = 0 表示写失败：不登记本地这一代，于是校验时不会拿一份没落库的号去比。
            if (term <= 0) return;

            // 落库是异步的，这期间连接可能已经断了、或者玩家已经在本机又登了一次。
            // 两种情况都不能登记：登记了就是「一个没有会话的占位」或「用旧号覆盖新号」，
            // 后者更糟——下一轮校验会拿旧号去比，把刚进来的那条连接判成被抢。
            if (IsCurrent(uid, session))
            {
                // 号只增不减：即使引用比对过了，也不让更小的号覆盖更大的号。
                if (_myClaims.TryGetValue(uid, out var existing) && existing.Term > term) return;
                _myClaims[uid] = new LoginClaimEntry(uid, holder, term);
                return;
            }

            await RepairClaimAsync(uid, session).ConfigureAwait(false);
        }
        finally
        {
            slot.TrySetResult();
        }
    }

    private bool IsCurrent(long uid, Session session)
        => session.UserId == uid
           && _sessions.TryGetValue(session.Id, out var current)
           && ReferenceEquals(current, session);

    /// <summary>
    /// 这一笔占位属于一个已经不在的会话：库里的号却是它拿去写的。
    /// 本机若还有当前会话，就把号收回到当前会话名下——否则库里最大的号挂在一条死连接上，
    /// 下一轮校验会把活着的那条判成被顶号，玩家好端端被踢下线。
    /// </summary>
    private async Task RepairClaimAsync(long uid, Session gone)
    {
        if (_claims is null) return;
        if (!Players.TryGet(uid, out var live) || live is null || ReferenceEquals(live, gone)) return;
        if (!_sessions.TryGetValue(live.Id, out var current) || !ReferenceEquals(current, live)) return;

        // 只在「库里那条死了的号确实是本机写的」时才收回。若期间别的节点已经登录过
        // （库里换成了它的号），收回就等于把后登的一方顶回去——后登赢是这条线的全部语义。
        var dead = $"{_claims.Node}:{gone.Id}";
        var record = await _claims.ReadAsync(uid, CancellationToken.None).ConfigureAwait(false);
        if (record is null || !string.Equals(record.Holder, dead, StringComparison.Ordinal)) return;

        var holder = $"{_claims.Node}:{live.Id}";
        var term = await _claims.ClaimAsync(uid, holder).ConfigureAwait(false);
        if (term <= 0) return;
        if (_myClaims.TryGetValue(uid, out var existing) && existing.Term > term) return;
        _myClaims[uid] = new LoginClaimEntry(uid, holder, term);
    }

    private async Task ClaimSweepLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.LoginClaimInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await SweepClaimsAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 校验一轮登录占位；返回被踢掉的会话数。
    /// 与 <see cref="SweepDeadlines()"/> 同样公开：诊断与测试都靠它，不必等真实时间。
    /// </summary>
    public async Task<int> SweepClaimsAsync(CancellationToken ct = default)
    {
        if (_claims is null) return 0;
        var live = _myClaims.Values.ToArray();
        if (live.Length == 0) return 0;

        var stolen = await _claims.StolenAsync(live, ct).ConfigureAwait(false);
        if (stolen.Count == 0) return 0;

        var kicked = 0;
        foreach (var uid in stolen)
        {
            // 先取再按值删：取不到说明这一代已经被别人（Detach / 并发的另一轮 sweep）摘掉了，
            // 这时候 mine 是 default，holder 守卫会形同虚设 —— 直接跳过，不能踢。
            if (!_myClaims.TryGetValue(uid, out var mine)) continue;
            if (!_myClaims.TryRemove(new KeyValuePair<long, LoginClaimEntry>(uid, mine))) continue;
            if (!Players.TryGet(uid, out var session) || session is null) continue;
            // 只踢「我记着的那一代」：这期间玩家可能已经在本机重新登录过一次，
            // 那个新连接持有的是更大的号，踢它就是把刚进来的玩家又踢出去。
            if (!string.Equals(mine.Holder, $"{_claims.Node}:{session.Id}", StringComparison.Ordinal)) continue;
            // 与进程内顶号走同一条路径：先推一条通知再断，客户端才分得清「被顶」和「掉线」。
            await KickDuplicateLoginAsync(session, uid, "同一账号已在其它节点登录（跨节点顶号）").ConfigureAwait(false);
            kicked++;
        }
        return kicked;
    }
}
