using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Protocol;
using Apex.Routing;
using Apex.Sessions;
using Apex.Time;

namespace Apex.Demo;

/// <summary>
/// 自测用的可切换归属闸门：把「失去租约」变成一个开关，而不是等 15 秒 TTL 真的过去。
/// <para>
/// 它存在的理由和 <see cref="ManualClock"/> 一样：闸门的行为必须有一条断言钉住，
/// 否则「失去归属时请求会被拒」就只是代码阅读得出的结论——删掉 ServerHost 里那段判断，没人会红。
/// </para>
/// </summary>
public sealed class SwitchableOwnershipGuard : IOwnershipGuard
{
    private string? _lostReason;

    public bool IsHeld => Volatile.Read(ref _lostReason) is null;

    public string? LostReason => Volatile.Read(ref _lostReason);

    public void Lose(string reason) => Volatile.Write(ref _lostReason, reason);

    public void Regain() => Volatile.Write(ref _lostReason, null);
}

/// <summary>
/// [88] 归属租约：拿到 / 冲突 / 过期接手 / 续租失败即关闸 / 释放让接手立刻发生。
///
/// 这一组断言防的是「租约看起来在工作、其实不设防」：状态都在内存仓储里，
/// 时间由 <see cref="ManualClock"/> 推，所以每条判据都能在毫秒内跑出来。
/// </summary>
public static class SelfTestLease
{
    private static async Task<Frame?> TryWaitAsync(FrameClient client, Func<Frame, bool> predicate, string label)
    {
        try
        {
            return await client.WaitForAsync(predicate, label).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public static async Task RunAsync(FrameTransport clientTransport)
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var store = new Apex.Persistence.InMemoryStateRepository<LeaseState>();

        // 1) 第一个进程拿到租约：term=1，未过期
        await using var first = new ClusterLeaseKeeper(
            store, "node-1", "host-a:1", TimeSpan.FromSeconds(9), clock);
        await first.StartAsync().ConfigureAwait(false);
        SelfTestSuite.Check("[109] 拿到租约后可以服务", first.IsHeld);
        SelfTestSuite.CheckEq("[109] 首任任期号", first.Term, 1);
        SelfTestSuite.Check("[109] 到期时间在租约时长之后", first.ExpiresAtUtc > clock.UtcNow);

        // 2) 同一个节点名再起一个进程：必须当场拒绝，而不是两个都觉得自己是主人
        await using var intruder = new ClusterLeaseKeeper(
            store, "node-1", "host-b:2", TimeSpan.FromSeconds(9), clock);
        var conflict = string.Empty;
        try
        {
            await intruder.StartAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            conflict = ex.Message;
        }
        SelfTestSuite.Check("[109] 同名节点起第二个进程被拒（并说清该改什么）",
            conflict.Contains("host-a:1", StringComparison.Ordinal)
            && conflict.Contains("--node", StringComparison.Ordinal),
            $"（实际：{conflict}）");
        SelfTestSuite.Check("[109] 被拒的那个没有拿到服务权", !intruder.IsHeld);

        // 3) 续租正常：时间推进但没到期，租约一直有效
        clock.Advance(TimeSpan.FromSeconds(6));
        await Task.Delay(150).ConfigureAwait(false);
        SelfTestSuite.Check("[109] 未到期时续租成功、仍在服务", first.IsHeld && first.RenewFailures == 0,
            $"（尝试 {first.RenewAttempts} 次，失败 {first.RenewFailures} 次）");

        // 4) 进程死掉：到期后另一个进程接手，任期 +1
        clock.Advance(TimeSpan.FromSeconds(30));
        await using var successor = new ClusterLeaseKeeper(
            store, "node-1", "host-c:3", TimeSpan.FromSeconds(9), clock);
        await successor.StartAsync().ConfigureAwait(false);
        SelfTestSuite.CheckEq("[109] 前任过期后可以接手", successor.IsHeld ? 1 : 0, 1);
        SelfTestSuite.CheckEq("[109] 接手时任期 +1（不是重复用旧任期）", successor.Term, 2);

        // 5) 旧进程再想续租：CAS 失败 → 立刻关闸，而不是继续服务
        clock.Advance(TimeSpan.FromSeconds(6));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (first.IsHeld && DateTime.UtcNow < deadline)
            await Task.Delay(50).ConfigureAwait(false);
        SelfTestSuite.Check("[109] 租约被别人接手后旧进程立刻停止服务", !first.IsHeld);
        SelfTestSuite.Check("[109] 失去归属的原因里带节点名（运维要找得到）",
            first.LostReason?.Contains("node-1", StringComparison.Ordinal) == true, $"（实际：{first.LostReason}）");

        // 6) 释放：不必等 TTL，立刻可接手
        var now = clock.UtcNow;
        await successor.StopAsync().ConfigureAwait(false);
        var leaseDoc = (await store.LoadAsync(ClusterLeaseKeeper.KeyOf("node-1"), CancellationToken.None)
            .ConfigureAwait(false))!.Value.State;
        SelfTestSuite.Check("[109] 释放把到期时间推到过去（别人不用等 TTL）",
            leaseDoc.ExpiresAtUtc < now, $"（到期 {leaseDoc.ExpiresAtUtc:O}，现在 {now:O}）");

        // 7) 闸门本身：失去归属时 ServerHost 必须回 421，而不是照常执行
        var guard = SelfTestSuite.OwnershipGuard;
        // 走当前这一轮用的传输：自测会在 tcp/ws/kcp 上各跑一遍，直接用 TCP 连 ws 端口只会读到天书。
        using var client = FrameClient.For(SelfTestSuite.BoundPort, clientTransport);
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.C2G_LoginRequest, 9100,
            SelfTestSuite.Cred("tom"))).ConfigureAwait(false);
        var loginFrame = await client.WaitForAsync(
            f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 9100, "G2C_LoginResponse")
            .ConfigureAwait(false);
        var login = G2C_LoginResponse.Parser.ParseFrom(loginFrame.Payload.ToArray());
        SelfTestSuite.CheckEq("[109] 有归属时登录正常", login.Error, ErrorCode.Unspecified);

        guard.Lose("单测：租约被另一个进程接手");
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.GetProfileReq, 9101, new GetProfileReq()))
            .ConfigureAwait(false);
        // 等不到回包也是「闸门没生效」的一种表现：这里必须把超时降级成一条 FAIL，
        // 而不是让整个套件抛出去——那会让后面的断言一条都跑不到，失败信息也丢了原因。
        var rejectedFrame = await TryWaitAsync(
            client, f => f.RequestId == 9101, "被拒的 GetProfile 回包").ConfigureAwait(false);
        var rejected = rejectedFrame is null
            ? new ErrorPayload(-1, "没有回任何帧")
            : (rejectedFrame.Value.Flags & FrameFlags.Error) != 0
                ? ErrorPayload.Decode(rejectedFrame.Value.Payload.Span)
                : new ErrorPayload(-2, "回了正常应答（闸门没拦住）");
        SelfTestSuite.CheckEq("[109] 失去归属后请求被拒（421 = 该重连到别的节点）",
            rejected.Code, ErrorCodes.WrongNode);
        SelfTestSuite.Check("[109] 拒绝理由带原因（不是一句「错误」）",
            rejected.Message.Contains("租约", StringComparison.Ordinal),
            $"（实际：{rejected.Message}）");

        guard.Regain();
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.GetProfileReq, 9102, new GetProfileReq()))
            .ConfigureAwait(false);
        var okFrame = await TryWaitAsync(
            client, f => f.MsgId == MsgIds.GetProfileRes && f.RequestId == 9102, "GetProfileRes")
            .ConfigureAwait(false);
        SelfTestSuite.Check("[109] 重获归属后请求恢复（闸门是开关，不是一次性熔断）",
            okFrame is not null && GetProfileRes.Parser.ParseFrom(okFrame.Value.Payload.ToArray()).Code == 0);
    }
}
