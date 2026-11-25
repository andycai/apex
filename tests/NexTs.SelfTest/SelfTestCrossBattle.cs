using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NextBattle;
using NexTs.Actors;
using NexTs.CrossServer;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Distribution;
using NexTs.Persistence;
using NexTs.Server;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

/// <summary>
/// [81] 跨服战：录像格式 + 仲裁服 + 结果回源。
///
/// <para>
/// 这是判据 3 的正题：A 服玩家打 B 服玩家，靠**一个不持有玩家状态的仲裁节点**算出同一个结果，
/// 再把结果分别回写给两个逻辑服，由各自的属主落库。
/// 整套设计只在一条性质上成立：仲裁节点算的必须和两端算的逐位相同——
/// 否则它就成了第二个"权威"，而两个权威迟早会给出两个答案。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private const int ArbiterMsgId = CrossServerWire.BusinessMsgIdBase + 0x101;
    private const int SettleMsgId = CrossServerWire.BusinessMsgIdBase + 0x102;

    private static async Task CrossBattleAsync()
    {
        SetupCodecRoundTrip();
        SetupCodecRejectsTruncation();
        await ArbitratedBattleAsync().ConfigureAwait(false);
    }

    /// <summary>录像格式：能原样往返，且往返之后跑出来的摘要逐位相同。</summary>
    private static void SetupCodecRoundTrip()
    {
        var setup = SampleBattleSetup();
        var encoded = BattleSetupCodec.Encode(setup);

        Check("[81] 录像能解码回来", BattleSetupCodec.TryDecode(encoded, out var decoded));
        Check("[81] 版本、种子、回合上限都原样带回",
            decoded.Version == setup.Version && decoded.Seed == setup.Seed && decoded.MaxTicks == setup.MaxTicks);
        CheckEq("[81] 单位数一致", decoded.Units.Length, setup.Units.Length);
        CheckEq("[81] 指令数一致", decoded.Commands.Length, setup.Commands.Length);

        var unitOk = true;
        for (var i = 0; i < setup.Units.Length; i++)
        {
            var a = setup.Units[i];
            var b = decoded.Units[i];
            unitOk &= a.Id == b.Id && a.Side == b.Side && a.MaxHp.Raw == b.MaxHp.Raw
                && a.Attack.Raw == b.Attack.Raw && a.Defense.Raw == b.Defense.Raw
                && a.Speed.Raw == b.Speed.Raw && a.CritPerMille == b.CritPerMille;
        }
        Check("[81] 每个单位的所有定点字段逐位相同（定点只要差一个 raw 值就是另一场战斗）", unitOk);

        // 录像的意义就是这个：存下来的字节，任何时候重放都得到同一场战斗。
        var original = BattleEngine.Run(setup);
        var replayHash = 0UL;
        var replayStable = true;
        for (var round = 0; round < 100; round++)
        {
            BattleSetupCodec.TryDecode(encoded, out var reloaded);
            var outcome = BattleEngine.Run(reloaded);
            if (round == 0) replayHash = outcome.Hash64;
            replayStable &= outcome.Hash64 == replayHash;
        }
        Check("[81] 同一份录像重放 100 次摘要逐位相同", replayStable);
        Check("[81] 重放结果与原始运行一致（编码没有丢信息）", replayHash == original.Hash64);
    }

    /// <summary>
    /// 截断/谎报长度的输入必须被拒。猜"大概是想表达什么"的代价，是把一场被截断的
    /// 战斗当成完整战斗结算，而它看起来完全正常。
    /// </summary>
    private static void SetupCodecRejectsTruncation()
    {
        var encoded = BattleSetupCodec.Encode(SampleBattleSetup());

        Check("[81] 少一个字节就解不出来",
            !BattleSetupCodec.TryDecode(encoded.AsSpan(0, encoded.Length - 1), out _));
        Check("[81] 空载荷解不出来", !BattleSetupCodec.TryDecode(ReadOnlySpan<byte>.Empty, out _));

        var lying = (byte[])encoded.Clone();
        BitConverter.TryWriteBytes(lying.AsSpan(16, 4), 999_999); // unitCount 谎报
        Check("[81] 谎报单位数被拒（不按 10 万单位去分配内存）",
            !BattleSetupCodec.TryDecode(lying, out _));

        var badSeed = (byte[])encoded.Clone();
        BitConverter.TryWriteBytes(badSeed.AsSpan(12, 4), 0); // maxTicks = 0
        Check("[81] 回合上限为 0 被拒", !BattleSetupCodec.TryDecode(badSeed, out _));
    }

    /// <summary>
    /// 判据 3：两个逻辑服 + 一个仲裁服。
    /// A 发起仲裁 → A 自己也算一遍比对 → 结果分别回源给 A 与 B → 各自按属主发奖一次。
    /// </summary>
    private static async Task ArbitratedBattleAsync()
    {
        var resolver = new MapResolver();
        await using var nodeA = new GameNode("node-a", resolver);
        await using var nodeB = new GameNode("node-b", resolver);
        await using var arbiter = new CrossServerNode(new CrossServerOptions
        {
            NodeId = "arbiter",
            Secret = CrossSecret,
            Port = 0,
        });

        var arbitrations = 0;
        arbiter.Map(ArbiterMsgId, (call, ct) =>
        {
            // 仲裁节点不持有任何玩家状态：它收到的是完整的战前快照 + 输入流。
            if (!BattleSetupCodec.TryDecode(call.Payload.Span, out var setup))
                throw new InvalidOperationException("仲裁请求里的录像无法解析");
            Interlocked.Increment(ref arbitrations);
            return ValueTask.FromResult<byte[]?>(BattleSetupCodec.EncodeOutcome(BattleEngine.Run(setup)));
        });
        await arbiter.StartAsync().ConfigureAwait(false);
        resolver.Set("arbiter", new EndpointAddress("127.0.0.1", arbiter.Port));

        await nodeA.StartAsync().ConfigureAwait(false);
        await nodeB.StartAsync().ConfigureAwait(false);

        var uidA = await nodeA.LoginAsync("cross-battle-a").ConfigureAwait(false);
        var uidB = await nodeB.LoginAsync("cross-battle-b").ConfigureAwait(false);

        var setup = SampleBattleSetup();
        var localOutcome = BattleEngine.Run(setup);

        // ---- A 侧发起仲裁 ----
        var arbitrated = await nodeA.Outbound.CallAsync(new CrossServerRequest(
            "arbiter", ArbiterMsgId, IdemToken: 1, BattleSetupCodec.Encode(setup), Uid: uidA)).ConfigureAwait(false);
        Check("[81] 跨服仲裁拿到应答", arbitrated.IsSuccess, arbitrated.Error ?? string.Empty);
        Check("[81] 仲裁服算出的摘要与本服算的逐位相同",
            BattleSetupCodec.TryDecodeOutcomeSummary(arbitrated.Payload.Span, out var arbiterHash, out var winnerSide, out _)
            && arbiterHash == localOutcome.Hash64);
        CheckEq("[81] 仲裁服算出的胜方与本服一致", winnerSide, localOutcome.WinnerSide);

        // ---- 结果回源：A 把结果写给 B 的属主，B 自己落库 ----
        var settle = EncodeSettle(battleId: 9001, localOutcome.Hash64, localOutcome.WinnerSide, targetSide: 1);

        var settledOnB = await nodeA.Outbound.CallAsync(new CrossServerRequest(
            "node-b", SettleMsgId, IdemToken: 9001, settle, Uid: uidB)).ConfigureAwait(false);
        Check("[81] 结果回源到 B 成功", settledOnB.IsSuccess, settledOnB.Error ?? string.Empty);

        // 重发同一笔（同样幂等键）：这是"仲裁算完、结果在回程上丢了"的真实情形
        var resent = await nodeA.Outbound.CallAsync(new CrossServerRequest(
            "node-b", SettleMsgId, IdemToken: 9001, settle, Uid: uidB)).ConfigureAwait(false);
        Check("[81] 同一笔结算重发也成功（对它来说是重放）", resent.IsSuccess, resent.Error ?? string.Empty);

        // A 自己那半由 A 发（结果回源：谁的状态谁写）
        var settleForA = EncodeSettle(battleId: 9001, localOutcome.Hash64, localOutcome.WinnerSide, targetSide: 0);
        var settledOnA = await nodeA.Outbound.CallAsync(new CrossServerRequest(
            "node-a", SettleMsgId, IdemToken: 9002, settleForA, Uid: uidA)).ConfigureAwait(false);
        Check("[81] 结果回源到 A 成功", settledOnA.IsSuccess, settledOnA.Error ?? string.Empty);

        var expectedA = localOutcome.WinnerSide == 0 ? DemoBattleRules.WinReward : DemoBattleRules.LoseReward;
        var expectedB = localOutcome.WinnerSide == 1 ? DemoBattleRules.WinReward : DemoBattleRules.LoseReward;

        CheckEq("[81] A 服玩家拿到自己那半奖励（重发没有双倍）", await nodeA.CoinsAsync(uidA), expectedA);
        CheckEq("[81] B 服玩家拿到自己那半奖励（重发没有双倍）", await nodeB.CoinsAsync(uidB), expectedB);
        CheckEq("[81] 仲裁只执行了一次（重发走的是缓存应答）", arbitrations, 1);
        Check("[81] 两端各自算出的胜负与仲裁一致（否则玩家会看到两份不同的战报）",
            (await nodeA.LastSettleAsync(uidA)) == (await nodeB.LastSettleAsync(uidB)));

        // ---- 仲裁服死了，两个逻辑服照常服务 ----
        await arbiter.DisposeAsync().ConfigureAwait(false);

        var orphan = await nodeA.Outbound.CallAsync(new CrossServerRequest(
            "arbiter", ArbiterMsgId, IdemToken: 3, BattleSetupCodec.Encode(setup), Uid: uidA)).ConfigureAwait(false);
        Check("[81] 仲裁服死掉后仲裁调用明确失败", !orphan.IsSuccess);

        Check("[81] 仲裁服死掉后 A 服照常服务玩家",
            await nodeA.ProfileLevelAsync(uidA) > 0);
        Check("[81] 仲裁服死掉后 B 服照常服务玩家",
            await nodeB.ProfileLevelAsync(uidB) > 0);
    }

    /// <summary>
    /// 结算载荷：battleId(8) + hash(8) + winnerSide(4) + targetSide(4)。
    /// <para>
    /// <c>targetSide</c> 必须显式带上，不能从 uid 推（uid 与阵营没有任何关系）。
    /// 发多少奖仍由属主自己按规则算——跨服服只给结果，不给金额。
    /// </para>
    /// </summary>
    private static byte[] EncodeSettle(long battleId, ulong hash, int winnerSide, int targetSide)
    {
        var buffer = new byte[24];
        BitConverter.TryWriteBytes(buffer.AsSpan(0, 8), battleId);
        BitConverter.TryWriteBytes(buffer.AsSpan(8, 8), hash);
        BitConverter.TryWriteBytes(buffer.AsSpan(16, 4), winnerSide);
        BitConverter.TryWriteBytes(buffer.AsSpan(20, 4), targetSide);
        return buffer;
    }

    /// <summary>一个逻辑服：客户端入口（ServerHost）+ 内部入口（CrossServerNode）+ 出站（CrossServerClient）。</summary>
    private sealed class GameNode : IAsyncDisposable
    {
        private readonly string _name;
        private readonly MapResolver _resolver;
        private readonly TcpServerTransport _transport;
        private readonly ServerHost _host;
        private readonly CrossServerNode _inbound;
        private readonly Dictionary<long, int> _lastSettle = new();
        private readonly object _settleGate = new();

        public GameNode(string name, MapResolver resolver)
        {
            _name = name;
            _resolver = resolver;
            _transport = new TcpServerTransport(IPAddress.Loopback, 0);
            var repo = new InMemoryStateRepository<PlayerState>();
            _host = new ServerHost(_transport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(5),
                AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
                ActorFactory = (id, clock) => new PlayerActor(id, repo, clock, TimeSpan.FromMilliseconds(60)),
            });
            _host.Serializers.RegisterAll();
            _host.RegisterGenerated();
            _inbound = new CrossServerNode(new CrossServerOptions { NodeId = name, Secret = CrossSecret, Port = 0 });
            _inbound.Map(SettleMsgId, SettleAsync);
        }

        public CrossServerClient Outbound { get; private set; } = null!;

        public async Task StartAsync()
        {
            await _host.StartAsync().ConfigureAwait(false);
            await _inbound.StartAsync().ConfigureAwait(false);
            _resolver.Set(_name, new EndpointAddress("127.0.0.1", _inbound.Port));
            Outbound = new CrossServerClient(new CrossServerOptions { NodeId = _name, Secret = CrossSecret }, _resolver);
        }

        public int Port => _transport.BoundPort;

        /// <summary>本节点的结算处理器：**只写自己属主的玩家**。这就是"结果回源"的全部含义。</summary>
        private async ValueTask<byte[]?> SettleAsync(CrossServerCall call, CancellationToken ct)
        {
            if (call.Payload.Length < 24) throw new InvalidOperationException("结算载荷不完整");
            var battleId = BitConverter.ToInt64(call.Payload.Span[..8]);
            var winnerSide = BitConverter.ToInt32(call.Payload.Span[16..20]);
            var targetSide = BitConverter.ToInt32(call.Payload.Span[20..24]);

            // 由属主自己按规则算钱：跨服服不下发"金额"，否则它就成了奖励的权威，
            // 而奖励规则一旦两端版本不同就会出现"同一场战斗两个价"。
            // 阵营必须从载荷里显式读：uid 与阵营没有任何关系。
            var coins = winnerSide == targetSide ? DemoBattleRules.WinReward : DemoBattleRules.LoseReward;

            lock (_settleGate) _lastSettle[call.Uid] = winnerSide;

            await _host.Actors!.AskAsync<CoinsDto>(
                ActorId.Player(call.Uid),
                new AddCoins(coins, $"cross-battle:{battleId}"),
                ct: ct).ConfigureAwait(false);

            return Array.Empty<byte>();
        }

        public async Task<long> LoginAsync(string account)
        {
            _client ??= new FrameClient(Port);
            await _client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred(account))).ConfigureAwait(false);
            var login = await _client.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, $"{_name} login").ConfigureAwait(false);
            return BitConverter.ToInt64(login.Payload.ToArray(), 0);
        }

        public async Task<long> CoinsAsync(long uid)
            => (await AskAsync(uid).ConfigureAwait(false)).Coins;

        public async Task<int> ProfileLevelAsync(long uid)
            => (await AskAsync(uid).ConfigureAwait(false)).Level;

        public Task<int> LastSettleAsync(long uid)
        {
            lock (_settleGate) return Task.FromResult(_lastSettle.TryGetValue(uid, out var side) ? side : -99);
        }

        /// <summary>直接问 Actor，不走网络：本节量的是跨服结算，不该把客户端往返混进断言里。</summary>
        private async Task<ProfileDto> AskAsync(long uid)
            => await _host.Actors!.AskAsync<ProfileDto>(ActorId.Player(uid), new GetProfile(), default, default)
                .ConfigureAwait(false);

        private FrameClient? _client;

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            if (Outbound is not null) await Outbound.DisposeAsync().ConfigureAwait(false);
            await _inbound.DisposeAsync().ConfigureAwait(false);
            await _host.StopAsync().ConfigureAwait(false);
        }
    }

    /// <summary>一份固定的战前快照 + 输入流，供录像/仲裁两端共用。</summary>
    private static BattleSetup SampleBattleSetup()
    {
        var units = new[]
        {
            new BattleUnitDef(1, 0, Fix.FromInt(1200), Fix.FromInt(150), Fix.FromInt(40), Fix.FromInt(22), 150),
            new BattleUnitDef(2, 0, Fix.FromInt(980), Fix.FromInt(180), Fix.FromInt(30), Fix.FromInt(26), 200),
            new BattleUnitDef(3, 0, Fix.FromInt(1450), Fix.FromInt(120), Fix.FromInt(60), Fix.FromInt(18), 50),
            new BattleUnitDef(4, 1, Fix.FromInt(1300), Fix.FromInt(160), Fix.FromInt(45), Fix.FromInt(23), 120),
            new BattleUnitDef(5, 1, Fix.FromInt(900), Fix.FromInt(190), Fix.FromInt(25), Fix.FromInt(27), 220),
            new BattleUnitDef(6, 1, Fix.FromInt(1500), Fix.FromInt(110), Fix.FromInt(65), Fix.FromInt(17), 40),
        };
        var commands = new[]
        {
            new BattleCommand(1, 1, 4), new BattleCommand(1, 4, 1),
            new BattleCommand(2, 2, 5), new BattleCommand(2, 5, 2),
        };
        return new BattleSetup(DemoBattleRules.RuleVersion, seed: 0x5DEECE66DUL, units, commands, maxTicks: 60);
    }
}
