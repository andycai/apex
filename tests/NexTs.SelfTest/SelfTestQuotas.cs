using System.Net;
using NexTs.Demo.Proto;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Routing;
using NexTs.Time;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

/// <summary>
/// 按用途配额（#16）的语义断言。
///
/// <para>
/// 这里<b>不能用 <see cref="Task.Delay"/> 等令牌回填</b>：那会把判据变成「机器有多快」。
/// 用注入的 <see cref="ManualClock"/> 推进时间，配额桶的回填就是确定性的。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task QuotasAsync()
    {
        QuotaContractAsync();
        await QuotaRejectsBurstAsync().ConfigureAwait(false);
        await QuotaRefillsWithTimeAsync().ConfigureAwait(false);
        await QuotaDoesNotBlockUnlistedAsync().ConfigureAwait(false);
    }

    /// <summary>配额来自契约，不是业务代码里的魔法数字。</summary>
    private static void QuotaContractAsync()
    {
        Check("[72] 契约里给 CitySnapshotReq 声明了配额",
            MsgMeta.Quotas.ContainsKey(MsgIds.CitySnapshotReq));
        Check("[72] 没有配额的消息不在这张表里（免得热路径白查）",
            !MsgMeta.Quotas.ContainsKey(MsgIds.AddCoinsReq));

        bool invalid = false;
        try { _ = new MessageQuota(0, 5); } catch { invalid = true; }
        // 结构体构造不会抛（它是 readonly record struct），所以判据是 IsValid 为假：
        // 让「写了 perSecond=0」在下游变成一个明确的不受限，而不是 0 除法的 undefined。
        Check("[72] perSecond=0 的配额被判为无效", !new MessageQuota(0, 5).IsValid, $"({invalid})");
        Check("[72] 正常配额有效", new MessageQuota(1, 3).IsValid);
    }

    /// <summary>突发额度用完就拒。突发以内的第一秒必须全部放行。</summary>
    private static async Task QuotaRejectsBurstAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var host = await StartQuotaHostAsync(clock, new MessageQuota(1, 2)).ConfigureAwait(false);
        try
        {
            using var client = new FrameClient(host.Port);
            // burst=2：前两次放行，第三次在当前时刻已经没有令牌。
            for (int i = 1; i <= 3; i++)
                await client.SendAsync(MakeProto(MsgIds.CitySnapshotReq, i, new CitySnapshotReq()))
                    .ConfigureAwait(false);

            var frames = await ReadNAsync(client, 3).ConfigureAwait(false);
            Check("[72] 突发内的前两次放行",
                frames.Count(f => f.MsgId == MsgIds.CitySnapshotRes && !f.IsError) == 2,
                $"({frames.Count(f => f.MsgId == MsgIds.CitySnapshotRes && !f.IsError)} 条正常应答)");
            // 错误帧的 MsgId 是 0（见 Session.BuildError），只能按 RequestId + Error 位认。
            Check("[72] 超出突发的第三次被 429 拒",
                frames.Any(f => f.RequestId == 3 && IsRateLimited(f)),
                "(第三次没被拒)");
        }
        finally
        {
            await host.Host.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>时间推进后令牌回填——这是「按用途配额」而非「一次性上限」的关键。</summary>
    private static async Task QuotaRefillsWithTimeAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var host = await StartQuotaHostAsync(clock, new MessageQuota(1, 1)).ConfigureAwait(false);
        try
        {
            using var client = new FrameClient(host.Port);
            await client.SendAsync(MakeProto(MsgIds.CitySnapshotReq, 1, new CitySnapshotReq()))
                .ConfigureAwait(false);
            await client.SendAsync(MakeProto(MsgIds.CitySnapshotReq, 2, new CitySnapshotReq()))
                .ConfigureAwait(false);
            var first = await ReadNAsync(client, 2).ConfigureAwait(false);
            Check("[72] 第二笔立刻被拒（桶容量 1）",
                first.Any(f => f.RequestId == 2 && IsRateLimited(f)),
                $"({first.Count} 条应答，无 429)");

            // 推进 1.5 秒：perSecond=1 时应回填到满桶（上限 burst=1）。
            clock.Advance(TimeSpan.FromSeconds(1.5));
            await client.SendAsync(MakeProto(MsgIds.CitySnapshotReq, 3, new CitySnapshotReq()))
                .ConfigureAwait(false);
            var after = await ReadNAsync(client, 1).ConfigureAwait(false);
            Check("[72] 时间推进后令牌回填，请求重新放行",
                after.Any(f => f.RequestId == 3 && !f.IsError),
                "(推进 1.5s 后仍被拒)");
        }
        finally
        {
            await host.Host.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 没声明配额的消息完全不受影响。这一条防的是「配额表被误当成全局限速」：
    /// 一旦把判断写反（不在表里就拒），整个服务器只有三个接口能用。
    /// </summary>
    private static async Task QuotaDoesNotBlockUnlistedAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var host = await StartQuotaHostAsync(clock, new MessageQuota(1, 1)).ConfigureAwait(false);
        try
        {
            using var client = new FrameClient(host.Port);
            for (int i = 1; i <= 5; i++)
                await client.SendAsync(MakeProto(MsgIds.AddCoinsReq, i, new AddCoinsReq { Delta = 1 }))
                    .ConfigureAwait(false);

            var frames = await ReadNAsync(client, 5).ConfigureAwait(false);
            Check("[72] 没配额的消息连发 5 次全部放行",
                frames.Count(f => f.MsgId == MsgIds.AddCoinsRes) == 5,
                $"({frames.Count(f => f.MsgId == MsgIds.AddCoinsRes)}/5)");
        }
        finally
        {
            await host.Host.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool IsRateLimited(in Frame frame)
        => frame.IsError
           && ErrorPayload.Decode(frame.Payload.Span).Code == ErrorCodes.RateLimited;

    private static async Task<(ServerHost Host, int Port)> StartQuotaHostAsync(IClock clock, MessageQuota quota)
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            Clock = clock,
            // 本组只测按用途配额：连接级限速必须关掉，否则量到的是这两层里更严的那一层。
            MessagesPerSecondPerConnection = 0,
            MessageQuotas = new Dictionary<int, MessageQuota> { [MsgIds.CitySnapshotReq] = quota },
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.CitySnapshotReq, new QuotaTestHandler(), MsgIds.CitySnapshotRes);
        host.Router.Register(MsgIds.AddCoinsReq, new AddCoinsTestHandler(), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);
        return (host, transport.BoundPort);
    }

    private static async Task<List<Frame>> ReadNAsync(FrameClient client, int count)
    {
        var frames = new List<Frame>(count);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (frames.Count < count)
            frames.Add(await client.ReadAsync(timeout.Token).ConfigureAwait(false));
        return frames;
    }

    private sealed class QuotaTestHandler : MessageHandlerBase<CitySnapshotReq>
    {
        public override ValueTask<object?> HandleAsync(Session session, CitySnapshotReq message, CancellationToken ct)
            => ValueTask.FromResult<object?>(new CitySnapshotRes());
    }

    private sealed class AddCoinsTestHandler : MessageHandlerBase<AddCoinsReq>
    {
        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
            => ValueTask.FromResult<object?>(new AddCoinsRes { Code = 1 });
    }
}
