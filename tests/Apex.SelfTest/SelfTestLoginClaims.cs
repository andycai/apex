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

        // ── 7) 释放：到期时间被推到过去，下一个登录仍拿更大号 ──
        // 用 nodeB 的持有者身份释放，nodeA 那一代早就被顶掉了，释放必须认人。
        await nodeB.ReleaseAsync(new LoginClaimEntry(Uid, "node-b:1", termB)).ConfigureAwait(false);
        var afterRelease = await store.LoadAsync(LoginClaimRegistry.KeyOf(Uid), default).ConfigureAwait(false);
        Check("[110] 释放把到期时间推到过去",
            afterRelease is not null && afterRelease.Value.State.ExpiresAtUtc < clock.UtcNow,
            $"(expires={afterRelease?.State.ExpiresAtUtc:O})");
        var termE = await nodeA.ClaimAsync(Uid, "node-a:2").ConfigureAwait(false);
        Check("[110] 释放之后重新登录仍拿递增的代", termE == termB + 1, $"(term={termE})");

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
            ExpiresAtUtc = clock.UtcNow.AddMinutes(5),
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

        // ── 正常断开要释放：库里的到期时间被推到过去，别人不用等 TTL ──
        using (var again = new FrameClient(transport.BoundPort))
        {
            await again.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            await ReplyAsync(again, 1).ConfigureAwait(false);
            var reclaimed = await store.LoadAsync(LoginClaimRegistry.KeyOf(Uid), default).ConfigureAwait(false);
            Check("[110] 重新登录把占位收回本节点",
                reclaimed is not null && reclaimed.Value.State.Node == "node-a", $"(node={reclaimed?.State.Node})");
        }

        // 断开是传输侧事件，给它一点时间；这一步本身就是「断开即让位」的判据。
        var released = await WaitUntilAsync(async () =>
        {
            var now = await store.LoadAsync(LoginClaimRegistry.KeyOf(Uid), default).ConfigureAwait(false);
            return now is not null && now.Value.State.ExpiresAtUtc < clock.UtcNow;
        }, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Check("[110] 会话正常断开后占位被释放（到期时间在过去）", released);

        // ── 没配共享库时整套逻辑不参与：多一台节点也不会有额外往返 ──
        var plain = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var bare = new ServerHost(plain, new ServerOptions { RequireAuthentication = false });
        await bare.StartAsync().ConfigureAwait(false);
        CheckEq("[110] 没配共享库时校验恒为 0", await bare.SweepClaimsAsync().ConfigureAwait(false), 0);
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

    /// <summary>按次数失败的仓储：用来证明「抖动不踢人」与「写失败只计数」。</summary>
    private sealed class FlakyStore : IStateRepository<LoginClaim>
    {
        private readonly IStateRepository<LoginClaim> _inner;

        public FlakyStore(IStateRepository<LoginClaim> inner) => _inner = inner;

        public int FailLoads;
        public int FailSaves;

        public Task<StateEnvelope<LoginClaim>?> LoadAsync(StateKey key, CancellationToken ct)
            => FailLoads > 0 ? throw new InvalidOperationException("模拟：读超时") : _inner.LoadAsync(key, ct);

        public Task<long> SaveAsync(StateKey key, LoginClaim state, long expectedVersion, CancellationToken ct)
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
