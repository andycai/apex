using System.Net;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Protocol;
using Apex.Routing;
using Apex.Server;
using Apex.Sessions;
using Apex.Transport.Tcp;

namespace Apex.Demo;

/// <summary>
/// [111] 跨实例共享表的宿主侧接线：两台宿主共用一份去重表时「第二条连接拿到重放」，
/// 以及两张表故障时的相反处置——去重表不可用**拒绝执行**（fail-closed），配额表不可用**放行**。
///
/// <para>
/// 这里用假存储，不需要真 Redis：要验的是 <see cref="ServerOptions.PlayerDedupe"/> /
/// <see cref="ServerOptions.Quotas"/> / <see cref="ServerOptions.PlayerBindings"/> 这三条接线
/// 和它们的失败语义。Lua 脚本本身的边界由 <c>--redis-probe</c> 在真 redis 上验（RedisProbe）。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private const string Account = "redis-shared";

    private const long Uid = 4001;

    public static async Task SharedCrossNodeStoresAsync()
    {
        await SharedDedupeReplaysAcrossHostsAsync().ConfigureAwait(false);
        await DedupeFailureRejectsAsync().ConfigureAwait(false);
        await SharedDedupeExpiredRejectsAsync().ConfigureAwait(false);
        await QuotaFailureAllowsAsync().ConfigureAwait(false);
        await BindingFollowsLoginAsync().ConfigureAwait(false);
    }

    /// <summary>单用例入口：CI 按片重跑时用。</summary>
    public static Task CrossNodeStoresOnlyAsync() => SharedCrossNodeStoresAsync();

    /// <summary>两台宿主共用一份去重表：第二台不许再执行一次，直接重放第一台的响应帧。</summary>
    private static async Task SharedDedupeReplaysAcrossHostsAsync()
    {
        var store = new FakeDedupe();
        var handlerA = new CountingHandler();
        var hostA = await StartAsync(new ServerOptions { PlayerDedupe = store }, handlerA).ConfigureAwait(false);
        var handlerB = new CountingHandler();
        var hostB = await StartAsync(new ServerOptions { PlayerDedupe = store }, handlerB).ConfigureAwait(false);

        try
        {
            using var a = new FrameClient(hostA.Port);
            await LoginAsync(a).ConfigureAwait(false);
            await a.SendAsync(MakeProtoWithToken(MsgIds.AddCoinsReq, 5, new AddCoinsReq { Delta = 1 }, 777))
                .ConfigureAwait(false);
            var first = await a.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 5, "第一次执行").ConfigureAwait(false);
            Check("[111] 第一台执行并应答", !first.IsError && handlerA.Calls == 1, $"(calls={handlerA.Calls})");

            using var b = new FrameClient(hostB.Port);
            await LoginAsync(b).ConfigureAwait(false);
            // 同一个玩家、同一个幂等键，RequestId 换了（重连后按连接重新编号，这正是要覆盖的场景）。
            await b.SendAsync(MakeProtoWithToken(MsgIds.AddCoinsReq, 6, new AddCoinsReq { Delta = 1 }, 777))
                .ConfigureAwait(false);
            var replay = await b.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 6, "跨节点重放").ConfigureAwait(false);

            Check("[111] 第二台没有再执行一次（去重表跨节点共享）", handlerB.Calls == 0,
                $"(calls={handlerB.Calls})");
            Check("[111] 重放的 RequestId 是这次的、内容才是上一次的",
                replay.RequestId != first.RequestId && replay.RequestId == 6,
                $"(first={first.RequestId}, replay={replay.RequestId})");
            CheckEq("[111] 重放帧的内容与第一次一致",
                Convert.ToHexString(replay.Payload.Span), Convert.ToHexString(first.Payload.Span));
        }
        finally
        {
            await hostA.Host.DisposeAsync().ConfigureAwait(false);
            await hostB.Host.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 跨节点共享表上的窗口外重复（D1）：条目还在、但已经出了窗口，第二台宿主（或重连后的同一条连接）
    /// 必须收到可重试错误，而不是重放旧帧、更不是再执行一次。真 Redis 上的同一判据由 RedisProbe 验。
    /// </summary>
    private static async Task SharedDedupeExpiredRejectsAsync()
    {
        var store = new FakeDedupe();
        var handlerA = new CountingHandler();
        var hostA = await StartAsync(new ServerOptions { PlayerDedupe = store }, handlerA).ConfigureAwait(false);
        var handlerB = new CountingHandler();
        var hostB = await StartAsync(new ServerOptions { PlayerDedupe = store }, handlerB).ConfigureAwait(false);
        var notices = new List<string>();
        hostB.Host.Notice += notices.Add;

        try
        {
            using var a = new FrameClient(hostA.Port);
            await LoginAsync(a).ConfigureAwait(false);
            await a.SendAsync(MakeProtoWithToken(MsgIds.AddCoinsReq, 11, new AddCoinsReq { Delta = 1 }, 999))
                .ConfigureAwait(false);
            await a.WaitForAsync(f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 11, "过期前第一次")
                .ConfigureAwait(false);

            store.ExpireAll();

            // 读数从 MetricsCollector 的口子读（不是内部字段、也不是去 Redis 数键）：
            // B1 的缺口就是「跨节点 Expired 不入账」，只有这个口子能看见它。
            using var metrics = new Apex.Diagnostics.MetricsCollector();

            using var b = new FrameClient(hostB.Port);
            await LoginAsync(b).ConfigureAwait(false);
            await b.SendAsync(MakeProtoWithToken(MsgIds.AddCoinsReq, 12, new AddCoinsReq { Delta = 1 }, 999))
                .ConfigureAwait(false);
            var rejected = await b.WaitForAsync(
                f => (f.Flags & FrameFlags.RpcResponse) != 0 && f.RequestId == 12, "跨节点过期拒绝")
                .ConfigureAwait(false);

            Check("[111] 共享表上的窗口外重复没有重放旧帧（回的是错误帧）", rejected.IsError,
                $"(msg={rejected.MsgId}, flags={rejected.Flags})");
            CheckEq("[111] 共享表上的窗口外重复回 503（可重试）",
                ErrorPayload.Decode(rejected.Payload.Span).Code, ErrorCodes.Unavailable);
            Check("[111] 共享表上的窗口外重复没有重新执行", handlerB.Calls == 0, $"(calls={handlerB.Calls})");
            Check("[111] 拒绝这件事有 Notice（运维看得见是哪台、哪个键）",
                notices.Any(n => n.Contains("已出窗口", StringComparison.Ordinal)),
                $"({string.Join(" | ", notices)})");
            CheckEq("[111] 跨节点窗口外拒绝在读数出口 dedupeExpired 记了 1 次",
                metrics.Snapshot().DedupeExpired, 1);
        }
        finally
        {
            await hostA.Host.DisposeAsync().ConfigureAwait(false);
            await hostB.Host.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>去重表不可用：不许偷偷退回本地（那等于把跨节点保护关掉，症状是双倍发币）。</summary>
    private static async Task DedupeFailureRejectsAsync()
    {
        var handler = new CountingHandler();
        var host = await StartAsync(new ServerOptions { PlayerDedupe = new BrokenDedupe() }, handler)
            .ConfigureAwait(false);
        try
        {
            using var client = new FrameClient(host.Port);
            await LoginAsync(client).ConfigureAwait(false);
            await client.SendAsync(MakeProtoWithToken(MsgIds.AddCoinsReq, 7, new AddCoinsReq { Delta = 1 }, 888))
                .ConfigureAwait(false);
            var reply = await client.WaitForAsync(
                f => (f.Flags & FrameFlags.RpcResponse) != 0 && f.RequestId == 7, "去重表故障应答")
                .ConfigureAwait(false);

            Check("[111] 去重表故障时请求没有执行", handler.Calls == 0, $"(calls={handler.Calls})");
            Check("[111] 去重表故障回 503（可重试，不是 500）",
                reply.IsError && ErrorPayload.Decode(reply.Payload.Span).Code == ErrorCodes.Unavailable,
                $"(code={ErrorPayload.Decode(reply.Payload.Span).Code})");
        }
        finally
        {
            await host.Host.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>配额表不可用：放行。把「限流组件故障」升级成全站 429 是更坏的可用性。</summary>
    private static async Task QuotaFailureAllowsAsync()
    {
        var host = await StartAsync(
            new ServerOptions
            {
                Quotas = new BrokenQuota(),
                MessageQuotas = new Dictionary<int, MessageQuota>
                {
                    [MsgIds.CitySnapshotReq] = new(PerSecond: 1, Burst: 1),
                },
            },
            counter: new CountingHandler(),
            snapshot: new SnapshotHandler()).ConfigureAwait(false);
        try
        {
            using var client = new FrameClient(host.Port);
            await LoginAsync(client).ConfigureAwait(false);
            for (int i = 1; i <= 3; i++)
                await client.SendAsync(MakeProto(MsgIds.CitySnapshotReq, 20 + i, new CitySnapshotReq()))
                    .ConfigureAwait(false);

            var frames = new List<Frame>();
            while (frames.Count < 3)
                frames.Add(await client.ReadAsync(CancellationToken.None).ConfigureAwait(false));

            Check("[111] 配额表故障时请求全部放行（不是全站 429）",
                frames.Count(f => f.MsgId == MsgIds.CitySnapshotRes && !f.IsError) == 3,
                $"({frames.Count(f => f.MsgId == MsgIds.CitySnapshotRes && !f.IsError)}/3)");
        }
        finally
        {
            await host.Host.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>登录后分布表里有一条「这个账号挂在本节点」，断连后消失。</summary>
    private static async Task BindingFollowsLoginAsync()
    {
        var bindings = new FakeBindings();
        var host = await StartAsync(
            new ServerOptions { PlayerBindings = bindings, NodeId = "node-under-test" }, new CountingHandler())
            .ConfigureAwait(false);
        try
        {
            using (var client = new FrameClient(host.Port))
            {
                await LoginAsync(client).ConfigureAwait(false);
                var binding = await WaitForBindingAsync(host.Host, Uid).ConfigureAwait(false);
                Check("[111] 登录后分布表能查到本节点",
                    binding is { NodeId: "node-under-test" }, $"(binding={binding?.NodeId})");
            }

            // Detach 是异步的：等它把记录摘掉，而不是假定「Dispose 完就已经写完了」。
            PlayerBinding? gone = null;
            for (int i = 0; i < 50; i++)
            {
                gone = await host.Host.LookupPlayerNodeAsync(Uid).ConfigureAwait(false);
                if (gone is null) break;
                await Task.Delay(20).ConfigureAwait(false);
            }
            Check("[111] 断连后分布表不再指向本节点", gone is null, $"(binding={gone?.NodeId})");
        }
        finally
        {
            await host.Host.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<PlayerBinding?> WaitForBindingAsync(ServerHost host, long uid)
    {
        for (int i = 0; i < 50; i++)
        {
            var binding = await host.LookupPlayerNodeAsync(uid).ConfigureAwait(false);
            if (binding is not null) return binding;
            await Task.Delay(20).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>登录（处理器直接调 CompleteLogin：本组测共享表，不测凭据校验）。</summary>
    private static async Task LoginAsync(FrameClient client)
    {
        await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred(Account))).ConfigureAwait(false);
        await client.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "登录应答")
            .ConfigureAwait(false);
    }

    private static async Task<(ServerHost Host, int Port)> StartAsync(
        ServerOptions options, CountingHandler? counter = null, SnapshotHandler? snapshot = null)
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        ServerHost host = null!;
        host = new ServerHost(transport, new ServerOptions
        {
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            // 本组只测共享表：连接级限速关掉，否则量到的是两层里更严的那一层。
            MessagesPerSecondPerConnection = 0,
            PlayerDedupe = options.PlayerDedupe,
            PlayerBindings = options.PlayerBindings,
            Quotas = options.Quotas,
            MessageQuotas = options.MessageQuotas,
            NodeId = options.NodeId,
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        // 不调 RegisterGenerated()：那会要求 ActorSystem / 配表等一堆本组用不到的服务，
        // 而这里被测的是共享表接线，登录本身只用它把会话认证上。
        host.Router.Register(MsgIds.C2G_LoginRequest, new ProbeLoginHandler(() => host), MsgIds.G2C_LoginResponse);
        host.Router.Register(MsgIds.AddCoinsReq, counter ?? new CountingHandler(), MsgIds.AddCoinsRes);
        if (snapshot is not null) host.Router.Register(MsgIds.CitySnapshotReq, snapshot, MsgIds.CitySnapshotRes);
        await host.StartAsync().ConfigureAwait(false);
        return (host, transport.BoundPort);
    }

    private sealed class ProbeLoginHandler(Func<ServerHost> host) : MessageHandlerBase<C2G_LoginRequest>
    {
        public override ValueTask<object?> HandleAsync(Session session, C2G_LoginRequest message, CancellationToken ct)
        {
            host().CompleteLogin(session, Uid);
            return ValueTask.FromResult<object?>(new G2C_LoginResponse { PlayerId = Uid });
        }
    }

    private sealed class CountingHandler : MessageHandlerBase<AddCoinsReq>
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return ValueTask.FromResult<object?>(new AddCoinsRes { Code = 1 });
        }
    }

    private sealed class SnapshotHandler : MessageHandlerBase<CitySnapshotReq>
    {
        public override ValueTask<object?> HandleAsync(Session session, CitySnapshotReq message, CancellationToken ct)
            => ValueTask.FromResult<object?>(new CitySnapshotRes());
    }

    /// <summary>进程内的一份去重表，语义与 Redis 实现一致（First / 执行中 / 已完成重放）。</summary>
    private sealed class FakeDedupe : IPlayerDedupeStore
    {
        private readonly Dictionary<PlayerDedupeKey, (string Lease, byte[]? Frame)> _state = new();

        public ValueTask<DedupeSlot> TryBeginAsync(PlayerDedupeKey key, CancellationToken ct)
        {
            lock (_state)
            {
                if (!_state.TryGetValue(key, out var entry))
                {
                    var lease = Guid.NewGuid().ToString("N");
                    _state[key] = (lease, null);
                    return ValueTask.FromResult(DedupeSlot.First(lease));
                }
                if (_expired) return ValueTask.FromResult(DedupeSlot.Expired);
                return ValueTask.FromResult(entry.Frame is null
                    ? DedupeSlot.InFlight
                    : DedupeSlot.Replay(entry.Frame));
            }
        }

        /// <summary>模拟「窗口已过」：条目还在（墓碑），但后续 TryBegin 一律 Expired。</summary>
        public void ExpireAll()
        {
            lock (_state) _expired = true;
        }

        private bool _expired;

        public ValueTask CompleteAsync(PlayerDedupeKey key, string lease, ReadOnlyMemory<byte> frame, CancellationToken ct)
        {
            lock (_state)
            {
                if (_state.TryGetValue(key, out var entry) && entry.Lease == lease)
                    _state[key] = (lease, frame.ToArray());
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask ForgetAsync(PlayerDedupeKey key, string lease, CancellationToken ct)
        {
            lock (_state)
            {
                if (_state.TryGetValue(key, out var entry) && entry.Lease == lease) _state.Remove(key);
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BrokenDedupe : IPlayerDedupeStore
    {
        public ValueTask<DedupeSlot> TryBeginAsync(PlayerDedupeKey key, CancellationToken ct)
            => throw new InvalidOperationException("redis 不可用");

        public ValueTask CompleteAsync(PlayerDedupeKey key, string lease, ReadOnlyMemory<byte> frame, CancellationToken ct)
            => throw new InvalidOperationException("redis 不可用");

        public ValueTask ForgetAsync(PlayerDedupeKey key, string lease, CancellationToken ct)
            => throw new InvalidOperationException("redis 不可用");
    }

    private sealed class BrokenQuota : IQuotaStore
    {
        public ValueTask<bool> TryConsumeAsync(long uid, int msgId, MessageQuota quota, CancellationToken ct)
            => throw new InvalidOperationException("redis 不可用");
    }

    private sealed class FakeBindings : IPlayerBindingStore
    {
        private readonly Dictionary<long, PlayerBinding> _map = new();

        public ValueTask BindAsync(PlayerBinding binding, CancellationToken ct)
        {
            lock (_map) _map[binding.Uid] = binding;
            return ValueTask.CompletedTask;
        }

        public ValueTask UnbindAsync(long uid, long connectionId, CancellationToken ct)
        {
            lock (_map)
            {
                if (_map.TryGetValue(uid, out var current) && current.ConnectionId == connectionId)
                    _map.Remove(uid);
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask<PlayerBinding?> LookupAsync(long uid, CancellationToken ct)
        {
            lock (_map) return ValueTask.FromResult(_map.TryGetValue(uid, out var binding) ? binding : (PlayerBinding?)null);
        }
    }
}
