// 自测片段 —— 经济类操作的两条硬要求（[30]~[36]）。
//   ① 回包之前必须已经落库：客户端收到成功时数据还在内存里，进程挂掉就等于静默吞钱。
//   ② 同一笔业务操作只生效一次：重发、断线重连、进程重启都不能让它变成两次。
// 两条都是「本机回环 + 内存仓储」能判定的：仓储被换成一个可以阻断/破坏写入的探针，
// 判据就落在「回包时刻库里有没有这笔钱」上，而不是落在「代码看起来调了保存」。

using System.Net;
using NexTs.Actors;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Persistence;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

internal static partial class Program
{
    /// <summary>
    /// 包一层内存仓储，用来观察、阻断、破坏落库。
    /// 直接拿 InMemoryStateRepository 断言不了「回包前有没有落库」——它太快了，
    /// 快到你分不清是提交写的还是定时器顺手写的。
    /// </summary>
    private sealed class ProbeRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();

        public int Saves;
        /// <summary>非 null 时每次落库前先 await 它：用来把「回包」和「落库」的先后顺序顶开。</summary>
        public Func<Task>? Gate;
        public bool FailSaves;

        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);

        public async Task<long> SaveAsync(
            StateKey key, PlayerState state, long expectedVersion, CancellationToken ct)
        {
            Interlocked.Increment(ref Saves);
            if (Gate is { } gate) await gate().ConfigureAwait(false);
            if (FailSaves) throw new IOException("注入的落库故障");
            return await _inner.SaveAsync(key, state, expectedVersion, ct).ConfigureAwait(false);
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);

        public Task<StateEnvelope<PlayerState>?> CurrentAsync(ActorId id)
            => _inner.LoadAsync(StateKey.Of(id), CancellationToken.None);
    }

    /// <summary>
    /// 建一台只有 PlayerActor 的服务端。定时落库刻意拉到 10 分钟：
    /// 这些判据要看的是「提交是不是显式的」，不让定时器替它把检查蒙过去。
    /// </summary>
    private static async Task<(ServerHost Server, int Port)> StartEconomyServerAsync(
        ProbeRepository repository, TimeSpan? persistInterval = null)
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var server = new ServerHost(transport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(3),
            AnonymousMsgIds = new[] { MsgIds.LoginReq },
            ActorFactory = (id, clock) => new PlayerActor(
                id, repository, clock, persistInterval ?? TimeSpan.FromMinutes(10)),
        });
        server.Error += _ => { };
        if (server.Actors is not null) server.Actors.ActorError += (_, _) => { };
        server.Serializers.RegisterAll();
        server.Router.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);
        return (server, transport.BoundPort);
    }

    private static async Task<long> LoginAsync(FrameClient client, string account, int requestId)
    {
        await client.SendAsync(MakeProto(MsgIds.LoginReq, requestId, Cred(account))).ConfigureAwait(false);
        var frame = await client.WaitForAsync(
            f => f.MsgId == MsgIds.LoginRes && f.RequestId == requestId, "economy login").ConfigureAwait(false);
        return LoginRes.Parser.ParseFrom(frame.Payload.ToArray()).PlayerId;
    }

    private static async Task<long> AddCoinsAsync(
        FrameClient client, int requestId, long delta, string idemKey = "")
    {
        await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, requestId,
            new AddCoinsReq { Delta = delta, IdemKey = idemKey })).ConfigureAwait(false);
        var frame = await client.WaitForAsync(
            f => f.RequestId == requestId && f.MsgId == MsgIds.AddCoinsRes, $"add coins {requestId}")
            .ConfigureAwait(false);
        return AddCoinsRes.Parser.ParseFrom(frame.Payload.ToArray()).Coins;
    }

    /// <summary>[30] 成功响应是「已经落库」的承诺，而不是「已经改过内存」的通知。</summary>
    private static async Task DurableCommitBeforeReplyAsync()
    {
        // ── ① 落库被卡住时，回包不能先到 ──
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repo = new ProbeRepository { Gate = () => gate.Task };
        var (server, port) = await StartEconomyServerAsync(repo);
        try
        {
            using var client = new FrameClient(port);
            await LoginAsync(client, "durable-order", 30).ConfigureAwait(false);
            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 31,
                new AddCoinsReq { Delta = 1, IdemKey = "order-1" })).ConfigureAwait(false);

            var early = await TryWaitForAsync(client, f => f.RequestId == 31, TimeSpan.FromMilliseconds(400))
                .ConfigureAwait(false);
            Check("[30] 落库还没完成时不回包", early is null, $"(提前收到 msg=0x{early?.MsgId:X})");

            gate.SetResult();
            var reply = await client.WaitForAsync(
                f => f.RequestId == 31 && f.MsgId == MsgIds.AddCoinsRes, "order-1 reply").ConfigureAwait(false);
            CheckEq("[30] 放开落库后正常回包",
                AddCoinsRes.Parser.ParseFrom(reply.Payload.ToArray()).Coins, 1L);
            CheckEq("[30] 一次加币只写一次库", repo.Saves, 1);
        }
        finally { await server.DisposeAsync().ConfigureAwait(false); }

        // ── ② 回包之后立刻读库：不等待、不 flush，数据必须已经在里面 ──
        var repo2 = new ProbeRepository();
        var (server2, port2) = await StartEconomyServerAsync(repo2);
        try
        {
            using var client = new FrameClient(port2);
            long uid = await LoginAsync(client, "durable-read", 32).ConfigureAwait(false);
            CheckEq("[30] 回包余额", await AddCoinsAsync(client, 33, 5, "read-1").ConfigureAwait(false), 5L);

            var inDb = await repo2.CurrentAsync(ActorId.Player(uid)).ConfigureAwait(false);
            CheckEq("[30] 收到成功响应时库里已是新余额", inDb?.State.Coins, 5L);
            Check("[30] 库里版本号已推进", inDb?.Version >= 1, $"(version={inDb?.Version})");
        }
        finally { await server2.DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>[31] 落库失败时不能假装成功，也不能继续用那份内存状态服务。</summary>
    private static async Task CommitFailureIsNotSuccessAsync()
    {
        var repo = new ProbeRepository { FailSaves = true };
        var (server, port) = await StartEconomyServerAsync(repo);
        bool disposeThrew = false;
        try
        {
            using var client = new FrameClient(port);
            long uid = await LoginAsync(client, "commit-fail", 40).ConfigureAwait(false);

            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 41,
                new AddCoinsReq { Delta = 9, IdemKey = "fail-1" })).ConfigureAwait(false);
            var reply = await TryWaitForAsync(client, f => f.RequestId == 41).ConfigureAwait(false);
            Check("[31] 落库失败回的是错误帧", reply is { IsError: true },
                $"(flags={(reply is null ? "无响应" : reply.Value.Flags.ToString())})");
            CheckEq("[31] 错误码是内部错误",
                reply is null ? 0 : ErrorPayload.Decode(reply.Value.Payload.Span).Code, (int)ErrorCodes.Internal);

            // 第二条请求：实例已经「状态不确定」，必须当场失败，
            // 而不是接着用那份「内存里加了 9 块」的余额继续扣款。
            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 42,
                new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            var second = await TryWaitForAsync(client, f => f.RequestId == 42).ConfigureAwait(false);
            Check("[31] 提交失败后不再接受新请求", second is { IsError: true },
                $"(flags={(second is null ? "无响应" : second.Value.Flags.ToString())})");

            var inDb = await repo.CurrentAsync(ActorId.Player(uid)).ConfigureAwait(false);
            Check("[31] 库里的余额没有被半途写坏", inDb is null || inDb.Value.State.Coins == 0,
                $"(coins={inDb?.State.Coins.ToString() ?? "无文档"})");
        }
        finally
        {
            try { await server.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { disposeThrew = true; }
        }
        // 提交失败后停机再 flush 一次，等于把「不确定」写成「确定写错」。
        Check("[31] 停机不会把不确定的内存状态写回库", !disposeThrew);
    }

    /// <summary>
    /// [41] 幂等键是客户端给的、要原样进文档当字段名的字符串，形状必须由服务端判。
    /// 不判的话：`.` / `$` 进 BSON 是保留字节，几 KB 的键直接把状态文档撑大。
    /// </summary>
    private static async Task IdemKeyValidationAsync()
    {
        Check("[41] 正常键（UUID 形状）通过", PlayerActor.IsValidIdemKey("3f2a9c11-8b04-4a4e-9d1f-77aa00bb11cc"));
        Check("[41] 下划线/冒号/点号仍然可用", PlayerActor.IsValidIdemKey("order:2026-11-22.01"));
        Check("[41] 空键表示「不要幂等保护」", PlayerActor.IsValidIdemKey(string.Empty));
        Check("[41] 超过 64 字节的键被拒", !PlayerActor.IsValidIdemKey(new string('a', 65)));
        Check("[41] 含空格的键被拒", !PlayerActor.IsValidIdemKey("op 1"));
        Check("[41] 含换行的键被拒", !PlayerActor.IsValidIdemKey("op\n1"));
        Check("[41] 以 $ 开头的键被拒", !PlayerActor.IsValidIdemKey("$where"));

        var repo = new ProbeRepository();
        var (server, port) = await StartEconomyServerAsync(repo);
        try
        {
            using var client = new FrameClient(port);
            await LoginAsync(client, "idem-key-shape", 70).ConfigureAwait(false);

            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 71,
                new AddCoinsReq { Delta = 5, IdemKey = "$where" })).ConfigureAwait(false);
            var bad = await TryWaitForAsync(client, f => f.RequestId == 71).ConfigureAwait(false);
            Check("[41] 非法幂等键回业务错误码 400",
                bad is { IsError: false } &&
                AddCoinsRes.Parser.ParseFrom(bad.Value.Payload.ToArray()).Code == 400,
                $"(flags={(bad is null ? "无响应" : bad.Value.Flags.ToString())})");

            await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, 72,
                new AddCoinsReq { Delta = 5, IdemKey = new string('a', 200) })).ConfigureAwait(false);
            var tooLong = await TryWaitForAsync(client, f => f.RequestId == 72).ConfigureAwait(false);
            Check("[41] 超长幂等键同样回 400",
                tooLong is { IsError: false } &&
                AddCoinsRes.Parser.ParseFrom(tooLong.Value.Payload.ToArray()).Code == 400);

            // 被拒的请求一次都不该摸到状态：余额仍是 0，库里也没有文档
            var inDb = await repo.CurrentAsync(ActorId.Player(DemoUids.Of("idem-key-shape")))
                .ConfigureAwait(false);
            Check("[41] 非法键没有改动任何状态", inDb is null || inDb.Value.State.Coins == 0,
                $"(coins={inDb?.State.Coins.ToString() ?? "无文档"})");
        }
        finally { await server.DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>[33] 幂等键跨连接：断线重连后重发同一笔操作，不能加两次。</summary>
    private static async Task IdempotencySurvivesReconnectAsync()
    {
        var repo = new ProbeRepository();
        var (server, port) = await StartEconomyServerAsync(repo);
        long uid;
        using (var first = new FrameClient(port))
        {
            uid = await LoginAsync(first, "idem-reconnect", 50).ConfigureAwait(false);
            CheckEq("[33] 首次执行", await AddCoinsAsync(first, 51, 1, "op-1").ConfigureAwait(false), 1L);
        }

        // 换连接、换 RequestId，幂等键不变 —— 对服务端就是同一次逻辑操作。
        using (var second = new FrameClient(port))
        {
            CheckEq("[33] 重连拿到同一个 uid",
                await LoginAsync(second, "idem-reconnect", 1).ConfigureAwait(false), uid);
            CheckEq("[33] 跨连接重放不再加币",
                await AddCoinsAsync(second, 2, 1, "op-1").ConfigureAwait(false), 1L);
            CheckEq("[33] 新幂等键照常执行",
                await AddCoinsAsync(second, 3, 1, "op-2").ConfigureAwait(false), 2L);
            CheckEq("[33] 重放返回当初的结果而不是当前余额",
                await AddCoinsAsync(second, 4, 1, "op-1").ConfigureAwait(false), 1L);
        }
        await server.DisposeAsync().ConfigureAwait(false);

        var inDb = await repo.CurrentAsync(ActorId.Player(uid)).ConfigureAwait(false);
        CheckEq("[33] 库里只记了两次真实操作", inDb?.State.Coins, 2L);
    }

    /// <summary>[34] 幂等账本随状态落库，所以进程重启之后仍然认得同一笔操作。</summary>
    private static async Task IdempotencySurvivesRestartAsync()
    {
        var repo = new ProbeRepository();
        long uid;
        var (before, portBefore) = await StartEconomyServerAsync(repo);
        using (var client = new FrameClient(portBefore))
        {
            uid = await LoginAsync(client, "idem-restart", 60).ConfigureAwait(false);
            CheckEq("[34] 重启前执行", await AddCoinsAsync(client, 61, 3, "restart-1").ConfigureAwait(false), 3L);
        }
        // 「进程重启」：全新的 ServerHost 与 Actor 容器，唯一留下来的是库。
        await before.DisposeAsync().ConfigureAwait(false);

        var (after, portAfter) = await StartEconomyServerAsync(repo);
        using (var client = new FrameClient(portAfter))
        {
            CheckEq("[34] 重启后是同一个 uid",
                await LoginAsync(client, "idem-restart", 62).ConfigureAwait(false), uid);
            CheckEq("[34] 跨重启重放不再加币",
                await AddCoinsAsync(client, 63, 3, "restart-1").ConfigureAwait(false), 3L);
        }
        await after.DisposeAsync().ConfigureAwait(false);

        var inDb = await repo.CurrentAsync(ActorId.Player(uid)).ConfigureAwait(false);
        CheckEq("[34] 重启前后只生效一次", inDb?.State.Coins, 3L);
    }

    /// <summary>[35]/[36] 幂等是「键」开的：不带键照旧；账本必须是有界的。</summary>
    private static async Task IdempotencyLedgerIsOptInAndBoundedAsync()
    {
        // ── 不带幂等键：退回按连接去重的旧行为，两次请求是两笔真实操作 ──
        var plainRepo = new ProbeRepository();
        var (plainServer, plainPort) = await StartEconomyServerAsync(plainRepo);
        long plainUid;
        using (var client = new FrameClient(plainPort))
        {
            plainUid = await LoginAsync(client, "no-idem", 70).ConfigureAwait(false);
            CheckEq("[35] 第一次", await AddCoinsAsync(client, 71, 1).ConfigureAwait(false), 1L);
            CheckEq("[35] 不带键的第二次照常执行", await AddCoinsAsync(client, 72, 1).ConfigureAwait(false), 2L);
        }
        await plainServer.DisposeAsync().ConfigureAwait(false);
        var plainDb = await plainRepo.CurrentAsync(ActorId.Player(plainUid)).ConfigureAwait(false);
        CheckEq("[35] 库里也是两笔", plainDb?.State.Coins, 2L);
        CheckEq("[35] 不带键时不写账本", plainDb?.State.AppliedOps?.Count ?? -1, 0);

        // ── 账本有界：写满上限再多几条，只留最近的，且每一笔都真的生效 ──
        var boundRepo = new ProbeRepository();
        var (boundServer, boundPort) = await StartEconomyServerAsync(boundRepo);
        long boundUid;
        int count = PlayerState.MaxAppliedOps + 6;
        using (var client = new FrameClient(boundPort))
        {
            boundUid = await LoginAsync(client, "ledger-bound", 80).ConfigureAwait(false);
            for (int i = 0; i < count; i++)
                await AddCoinsAsync(client, 100 + i, 1, $"bound-{i}").ConfigureAwait(false);
        }
        await boundServer.DisposeAsync().ConfigureAwait(false);

        var boundDb = await boundRepo.CurrentAsync(ActorId.Player(boundUid)).ConfigureAwait(false);
        var ops = boundDb?.State.AppliedOps;
        CheckEq("[36] 账本不超过上限", ops?.Count ?? -1, PlayerState.MaxAppliedOps);
        Check("[36] 最近一条还在账本里", ops?.ContainsKey($"bound-{count - 1}") == true);
        Check("[36] 最旧的一条已被淘汰", ops?.ContainsKey("bound-0") == false);
        CheckEq("[36] 每一笔都真的生效", boundDb?.State.Coins, (long)count);
    }
}
