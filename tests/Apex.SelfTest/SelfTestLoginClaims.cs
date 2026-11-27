using System.Net;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Routing;
using Apex.Server;
using Apex.Sessions;
using Apex.Time;
using Apex.Transport.Tcp;

namespace Apex.Demo;

/// <summary>
/// [110] 跨节点登录互斥：占位语义、后登赢、抖动不踢人，以及「被别人抢走之后本地会话真的被断」。
/// </summary>
public static class SelfTestLoginClaims
{
    private const long Uid = 90117;

    public static async Task RunAsync()
    {
        await RegistryAsync().ConfigureAwait(false);
        await EndToEndAsync().ConfigureAwait(false);
        await InterleavingAsync().ConfigureAwait(false);
        await ConcurrentLoginsAsync().ConfigureAwait(false);
    }

    private static async Task RegistryAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var store = new InMemoryStateRepository<LoginClaim>();
        var nodeA = new LoginClaimRegistry(store, "node-a", clock);
        var nodeB = new LoginClaimRegistry(store, "node-b", clock);

        // ── 1) 首登拿 1，节点与持有者落库 ──
        var termA = await nodeA.ClaimAsync(Uid, "node-a:1").ConfigureAwait(false);
        Check("[110] 第一次登录拿到第 1 代", termA == 1, $"(term={termA})");
        var stored = await store.LoadAsync(LoginClaimRegistry.KeyOf(Uid), default).ConfigureAwait(false);
        Check("[110] 占位记下了是哪台节点、哪条连接",
            stored is not null && stored.Value.State.Node == "node-a" && stored.Value.State.Holder == "node-a:1",
            $"(node={stored?.State.Node} holder={stored?.State.Holder})");

        // ── 2) 另一个节点登录同一账号：后登赢 ──
        var termB = await nodeB.ClaimAsync(Uid, "node-b:1").ConfigureAwait(false);
        Check("[110] 另一台节点登录拿到更大的代（后登赢）", termB == 2, $"(term={termB})");
        Check("[110] 抢过别的节点算一次 steal", nodeB.Steals == 1, $"(steals={nodeB.Steals})");

        // ── 3) 先登那台校验出被抢；后登那台安然无恙 ──
        var stolenA = await nodeA.StolenAsync(new[] { new LoginClaimEntry(Uid, "node-a:1", termA) }).ConfigureAwait(false);
        Check("[110] 先登的节点发现占位已经不在自己手上", stolenA.Count == 1 && stolenA[0] == Uid,
            $"(stolen={stolenA.Count})");
        var stolenB = await nodeB.StolenAsync(new[] { new LoginClaimEntry(Uid, "node-b:1", termB) }).ConfigureAwait(false);
        Check("[110] 后登的节点校验通过", stolenB.Count == 0, $"(stolen={stolenB.Count})");

        // ── 4) 同一个持有者但代更小：本地落后，也算丢 ──
        var stale = await nodeB.StolenAsync(new[] { new LoginClaimEntry(Uid, "node-b:1", termB - 1) }).ConfigureAwait(false);
        Check("[110] 本地记着一代旧号也算被抢", stale.Count == 1, $"(stolen={stale.Count})");

        // ── 5) 校验读失败不踢人 ──
        var brokenRead = new FlakyStore(store) { FailLoads = 1 };
        var nodeC = new LoginClaimRegistry(brokenRead, "node-c", clock);
        var stolenBroken = await nodeC.StolenAsync(new[] { new LoginClaimEntry(Uid, "node-b:1", termB) }).ConfigureAwait(false);
        Check("[110] 校验读失败时不踢人（抖动不等于被抢）", stolenBroken.Count == 0, $"(stolen={stolenBroken.Count})");
        Check("[110] 校验失败有计数可查", nodeC.VerifyFailures == 1, $"(verifyFailures={nodeC.VerifyFailures})");

        // ── 6) 写失败：登录照常，只计数 ──
        var brokenWrite = new FlakyStore(store) { FailSaves = 99 };
        var nodeD = new LoginClaimRegistry(brokenWrite, "node-d", clock);
        var termD = await nodeD.ClaimAsync(Uid, "node-d:1").ConfigureAwait(false);
        Check("[110] 占位写失败不抛异常，返回 0 表示「不知道自己是第几代」", termD == 0, $"(term={termD})");
        Check("[110] 写失败有计数可查", nodeD.ClaimFailures >= 1, $"(claimFailures={nodeD.ClaimFailures})");

        // ── 7) 没有到期概念：断开不写库，下一个登录照样拿更大号 ──
        // 早先版本会在这里把 ExpiresAtUtc 推到过去；现在占位只由「号」决定有效性，
        // 断连不再付一次读写（那条路径连测试一起删了，见 agent note）。
        var termE = await nodeA.ClaimAsync(Uid, "node-a:2").ConfigureAwait(false);
        Check("[110] 上一个持有者断开后重新登录仍拿递增的代", termE == termB + 1, $"(term={termE})");
        var afterReclaim = await store.LoadAsync(LoginClaimRegistry.KeyOf(Uid), default).ConfigureAwait(false);
        Check("[110] 占位里不再有到期时间这个概念（只有号能决定谁算数）",
            afterReclaim is not null && afterReclaim.Value.State.Holder == "node-a:2");

        // ── 8) 构造校验：节点名不能为空 ──
        bool threw = false;
        try { _ = new LoginClaimRegistry(store, "  "); }
        catch (ArgumentException) { threw = true; }
        Check("[110] 节点名为空直接拒绝（占位靠它区分是谁）", threw);
    }

    /// <summary>
    /// 端到端：本机登录 → 别的节点把这个账号顶掉 → 本机在校验时把本地会话断掉。
    /// 只起一台 host，「另一台节点」直接往共享库里写一条占位来模拟。
    /// </summary>
    private static async Task EndToEndAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var store = new InMemoryStateRepository<LoginClaim>();
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var host = new ServerHost(transport, new ServerOptions
        {
            // 这里验的是跨节点顶号，登录本身由测试处理器直接调 CompleteLogin。
            RequireAuthentication = false,
            NodeId = "node-a",
            Clock = clock,
            LoginClaims = store,
            // 循环开到很长：本进程只手工推进，避免后台循环把断言时序搅乱。
            LoginClaimInterval = TimeSpan.FromMinutes(10),
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.AddCoinsReq, new LoginHandler(host), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        var notices = new List<string>();
        host.Notice += text => notices.Add(text);

        using var client = new FrameClient(transport.BoundPort);
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
        var reply = await ReplyAsync(client, 1).ConfigureAwait(false);
        Check("[110] 登录成功", reply.Coins == 1, $"(coins={reply.Coins})");

        var claim = await store.LoadAsync(LoginClaimRegistry.KeyOf(Uid), default).ConfigureAwait(false);
        Check("[110] 登录后共享库里有这台节点的占位",
            claim is not null && claim.Value.State.Node == "node-a", $"(node={claim?.State.Node})");

        // ── 占位没被动过：校验不踢人 ──
        CheckEq("[110] 占位还在自己手上时校验不踢人", await host.SweepClaimsAsync().ConfigureAwait(false), 0);
        Check("[110] 会话还在", host.Players.TryGet(Uid, out var still) && still is not null);

        // ── 模拟另一台节点登录同一账号：更大的代 + 不同的持有者 ──
        var mine = claim!.Value;
        var theirs = new LoginClaim
        {
            Uid = Uid,
            Node = "node-b",
            Holder = "node-b:1",
            Term = mine.State.Term + 1,
        };
        await store.SaveAsync(LoginClaimRegistry.KeyOf(Uid), theirs, mine.Version, default).ConfigureAwait(false);

        CheckEq("[110] 校验发现占位被别的节点拿走，踢掉本地会话",
            await host.SweepClaimsAsync().ConfigureAwait(false), 1);
        Check("[110] 本地会话已经不在在线表里", !host.Players.TryGet(Uid, out _));
        Check("[110] 踢人原因说清了是跨节点顶号",
            notices.Any(n => n.Contains("其它节点登录", StringComparison.Ordinal)),
            $"({string.Join(" / ", notices)})");

        // 被顶掉的一方不许回头改写库里的占位：否则两台机器会互相把对方的登录顶下去。
        var after = await store.LoadAsync(LoginClaimRegistry.KeyOf(Uid), default).ConfigureAwait(false);
        Check("[110] 被顶掉的节点不动库里的占位（不把对方顶回去）",
            after is not null && after.Value.State.Node == "node-b" && after.Value.State.Term == theirs.Term,
            $"(node={after?.State.Node} term={after?.State.Term})");

        // ── 正常断开不改写占位：下一次登录直接拿更大号，不需要谁「让位」 ──
        using (var again = new FrameClient(transport.BoundPort))
        {
            await again.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            await ReplyAsync(again, 1).ConfigureAwait(false);
            var reclaimed = await store.LoadAsync(LoginClaimRegistry.KeyOf(Uid), default).ConfigureAwait(false);
            Check("[110] 重新登录把占位收回本节点",
                reclaimed is not null && reclaimed.Value.State.Node == "node-a", $"(node={reclaimed?.State.Node})");
        }

        await Task.Delay(200).ConfigureAwait(false); // 让传输侧的断开事件跑完
        var afterDisconnect = await store.LoadAsync(LoginClaimRegistry.KeyOf(Uid), default).ConfigureAwait(false);
        Check("[110] 断开之后占位留在库里（不再有「释放」这一步）",
            afterDisconnect is not null && afterDisconnect.Value.State.Node == "node-a",
            $"(node={afterDisconnect?.State.Node})");

        // ── 没配共享库时整套逻辑不参与：多一台节点也不会有额外往返 ──
        var plain = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var bare = new ServerHost(plain, new ServerOptions { RequireAuthentication = false });
        await bare.StartAsync().ConfigureAwait(false);
        CheckEq("[110] 没配共享库时校验恒为 0", await bare.SweepClaimsAsync().ConfigureAwait(false), 0);
    }

    /// <summary>
    /// 登记是 fire-and-forget 的：第一次占位落库被卡住的这段时间里，连接断了、玩家又在本机登了一次。
    /// 旧会话那一笔落库晚到，绝不能再用「旧 holder + 旧号」覆盖新会话的登记——
    /// 覆盖了之后这个账号就永远通不过校验，跨节点顶号静默失效。
    /// </summary>
    private static async Task InterleavingAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var gated = new GatedStore(new InMemoryStateRepository<LoginClaim>());
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            NodeId = "node-a",
            Clock = clock,
            LoginClaims = gated,
            LoginClaimInterval = TimeSpan.FromMinutes(10),
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.AddCoinsReq, new LoginHandler(host), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        // 第一条连接登录：它的 ClaimAsync 卡在写库上。
        var first = new FrameClient(transport.BoundPort);
        await first.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
        await ReplyAsync(first, 1).ConfigureAwait(false);
        Check("[110] 第一次登录的占位写入被卡住（模拟慢存储）",
            await WaitUntilAsync(() => Task.FromResult(gated.Blocked > 0), TimeSpan.FromSeconds(5)).ConfigureAwait(false),
            $"(blocked={gated.Blocked})");

        // 这条连接断掉：此时它还没有登记，Detach 什么也摘不到。
        first.Dispose();
        await Task.Delay(200).ConfigureAwait(false);

        // 玩家在本机重登：这一笔走得快，正常登记。
        using var second = new FrameClient(transport.BoundPort);
        await second.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
        await ReplyAsync(second, 1).ConfigureAwait(false);

        // 放行那一笔晚到的写入。
        gated.Release();
        await Task.Delay(300).ConfigureAwait(false);

        CheckEq("[110] 晚到的旧占位不产生假踢", await host.SweepClaimsAsync().ConfigureAwait(false), 0);
        Check("[110] 重登的会话还在", host.Players.TryGet(Uid, out _));

        // 再让「别的节点」顶掉它：能被踢，说明本地登记的仍是新会话那一代（没被旧笔覆盖）。
        var now = await gated.LoadAsync(LoginClaimRegistry.KeyOf(Uid), default).ConfigureAwait(false);
        var theirs = new LoginClaim
        {
            Uid = Uid,
            Node = "node-b",
            Holder = "node-b:1",
            Term = (now?.State.Term ?? 0) + 1,
        };
        await gated.SaveAsync(LoginClaimRegistry.KeyOf(Uid), theirs, now?.Version ?? 0, null, default).ConfigureAwait(false);
        CheckEq("[110] 新会话那一代仍在被校验（被别的节点顶掉时能踢）",
            await host.SweepClaimsAsync().ConfigureAwait(false), 1);
    }

    /// <summary>
    /// 同一账号几乎同时登录两次：占位写入必须排队，且事后不能有人被误踢。
    /// 排队若只做到「读到链尾再挂上去」这种两步，这两笔就会并发写库、后落库的用更大的号
    /// 覆盖前一笔，校验时把活着的那条判成被顶号——而它的会话其实好好的。
    /// </summary>
    private static async Task ConcurrentLoginsAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var store = new SlowStore(new InMemoryStateRepository<LoginClaim>(), TimeSpan.FromMilliseconds(40));
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            NodeId = "node-a",
            Clock = clock,
            LoginClaims = store,
            LoginClaimInterval = TimeSpan.FromMinutes(10),
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.AddCoinsReq, new LoginHandler(host), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        using (var a = new FrameClient(transport.BoundPort))
        using (var b = new FrameClient(transport.BoundPort))
        {
            await Task.WhenAll(
                LoginAsync(a, 1),
                LoginAsync(b, 2)).ConfigureAwait(false);
            Check("[110] 两条并发登录都拿到了应答", true);

            Check("[110] 两条并发登录都把占位写下去了",
                await WaitUntilAsync(() => Task.FromResult(store.Saves >= 2), TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                $"(saves={store.Saves})");
            await Task.Delay(300).ConfigureAwait(false);
        }

        CheckEq("[110] 同一账号的占位写入排成一条队，不并发", store.MaxConcurrent, 1);
        CheckEq("[110] 两条并发登录之后没有人被误踢", await host.SweepClaimsAsync().ConfigureAwait(false), 0);
    }

    private static async Task LoginAsync(FrameClient client, int requestId)
    {
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, requestId, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
        var reply = await client.WaitForAsync(
            f => (f.Flags & FrameFlags.RpcResponse) != 0 && f.RequestId == requestId,
            "并发登录应答").ConfigureAwait(false);
        Check($"[110] 并发登录的应答不是错误（reqId={requestId}）", (reply.Flags & FrameFlags.Error) == 0);
    }

    /// <summary>每次写库都慢一点，并记录同时在飞的最大笔数——用来证明「排队」真的排上了。</summary>
    private sealed class SlowStore : IStateRepository<LoginClaim>
    {
        private readonly IStateRepository<LoginClaim> _inner;
        private readonly TimeSpan _delay;
        private int _inFlight;
        private int _maxConcurrent;
        private int _saves;

        public SlowStore(IStateRepository<LoginClaim> inner, TimeSpan delay)
        {
            _inner = inner;
            _delay = delay;
        }

        public int Saves => Volatile.Read(ref _saves);
        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

        public Task<StateEnvelope<LoginClaim>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);

        public async Task<long> SaveAsync(StateKey key, LoginClaim state, long expectedVersion, long? fence, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref _inFlight);
            InterlockedMax(ref _maxConcurrent, now);
            try
            {
                await Task.Delay(_delay, ct).ConfigureAwait(false);
                var version = await _inner.SaveAsync(key, state, expectedVersion, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _saves);
                return version;
            }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);

        private static void InterlockedMax(ref int target, int value)
        {
            var seen = Volatile.Read(ref target);
            while (value > seen)
            {
                var was = Interlocked.CompareExchange(ref target, value, seen);
                if (was == seen) return;
                seen = was;
            }
        }
    }

    private sealed class LoginHandler : MessageHandlerBase<AddCoinsReq>
    {
        private readonly ServerHost _host;

        public LoginHandler(ServerHost host) => _host = host;

        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
        {
            _host.CompleteLogin(session, Uid);
            return new ValueTask<object?>(new AddCoinsRes { Coins = 1 });
        }
    }

    /// <summary>第一次写库会卡住的仓储：用来看清「登记是异步的」这件事的后果。</summary>
    private sealed class GatedStore : IStateRepository<LoginClaim>
    {
        private readonly IStateRepository<LoginClaim> _inner;
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _blocked;
        private int _saves;

        public GatedStore(IStateRepository<LoginClaim> inner) => _inner = inner;

        public int Blocked => Volatile.Read(ref _blocked);

        public void Release() => _gate.TrySetResult();

        public Task<StateEnvelope<LoginClaim>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);

        public async Task<long> SaveAsync(StateKey key, LoginClaim state, long expectedVersion, long? fence, CancellationToken ct)
        {
            // 只卡第一笔：第二笔（重登那一笔）必须能正常往下走，否则测不出「晚到的旧笔」。
            if (Interlocked.Increment(ref _saves) == 1)
            {
                Interlocked.Increment(ref _blocked);
                await _gate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            return await _inner.SaveAsync(key, state, expectedVersion, ct).ConfigureAwait(false);
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);
    }

    /// <summary>按次数失败的仓储：用来证明「抖动不踢人」与「写失败只计数」。</summary>
    private sealed class FlakyStore : IStateRepository<LoginClaim>
    {
        private readonly IStateRepository<LoginClaim> _inner;

        public FlakyStore(IStateRepository<LoginClaim> inner) => _inner = inner;

        public int FailLoads;
        public int FailSaves;

        public Task<StateEnvelope<LoginClaim>?> LoadAsync(StateKey key, CancellationToken ct)
            => FailLoads > 0 ? throw new InvalidOperationException("模拟：读超时") : _inner.LoadAsync(key, ct);

        public Task<long> SaveAsync(StateKey key, LoginClaim state, long expectedVersion, long? fence, CancellationToken ct)
            => FailSaves > 0 ? throw new InvalidOperationException("模拟：写超时") : _inner.SaveAsync(key, state, expectedVersion, ct);

        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);
    }

    private static async Task<AddCoinsRes> ReplyAsync(FrameClient client, int requestId)
    {
        var frame = await client.WaitForAsync(
            f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == requestId,
            $"reply {requestId}").ConfigureAwait(false);
        return AddCoinsRes.Parser.ParseFrom(frame.Payload.ToArray());
    }

    private static Task<AddCoinsRes> ReplyAsync(FrameClient client, int requestId, bool _ = false)
        => ReplyAsync(client, requestId);

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition().ConfigureAwait(false)) return true;
            await Task.Delay(25).ConfigureAwait(false);
        }
        return await condition().ConfigureAwait(false);
    }

    private static void Check(string label, bool ok, string detail = "") => SelfTestSuite.Check(label, ok, detail);

    private static void CheckEq(string label, long actual, long expected)
        => SelfTestSuite.Check(label, actual == expected, $"（实际 {actual}，期望 {expected}）");
}
