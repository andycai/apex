// 自测片段 —— [54] 顶号：同账号重新登录时，旧连接必须先收到 G2C_LoginPush(Kicked) 再断。
//
// 为什么是这个次序：直接关连接，客户端只会看到一次断线，把它当成网络抖动自动重连，
// 于是两台设备来回互踢，而玩家看到的现象只是「一直在重连」。先推后断，客户端才知道
// 这次断线是「别连了」，而不是「再连一次」。
//
// 另一半在客户端：收到 Kicked 必须不自动重连。本仓库没有登录消息（登录属于游戏端契约），
// 所以客户端那一半只能在游戏端验收；这里钉住服务端的次序与「旧连接确实被摘出」。

using System.Net;
using Google.Protobuf;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Persistence;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

internal static partial class Program
{
    private static async Task DuplicateLoginAsync()
    {
        const string account = "dup";
        long uid = DemoUids.Of(account);
        var repo = new InMemoryStateRepository<PlayerState>();
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var notices = new List<string>();
        await using var host = new ServerHost(transport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorIdleTimeout = TimeSpan.FromSeconds(30),
            ActorFactory = (id, clock) => new PlayerActor(id, repo, clock, TimeSpan.FromMilliseconds(60)),
            KickDuplicateLogins = true,
            // core 不认识 G2C_LoginPush（契约层），这一帧由宿主给出
            DuplicateLoginNotice = _ => new Frame(FrameFlags.Notify, MsgIds.G2C_LoginPush, 0,
                new G2C_LoginPush { Error = ErrorCode.Kicked }.ToByteArray()),
        });
        host.Notice += text => notices.Add(text);
        host.Serializers.RegisterAll();
        host.Router.RegisterGenerated();
        await host.StartAsync().ConfigureAwait(false);
        int port = transport.BoundPort;

        using var laptop = new FrameClient(port);
        Check("[54] 第一条连接登录成功", (await LoginOnAsync(laptop, account, uid)).Error == ErrorCode.Unspecified);

        // 第二台设备用同一账号登录（换设备 / 清缓存重登）
        using var phone = new FrameClient(port);
        Check("[54] 第二条连接登录成功", (await LoginOnAsync(phone, account, uid)).Error == ErrorCode.Unspecified);

        // 旧连接：先拿到顶号通知
        Frame? kick = null;
        try
        {
            kick = await laptop.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginPush, "G2C_LoginPush").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is EndOfStreamException or OperationCanceledException) { }

        Check("[54] 旧连接先收到 G2C_LoginPush 而不是直接断",
            kick is not null, $"({kick?.MsgId.ToString() ?? "没有收到推送"})");
        if (kick is { } notice)
            CheckEq("[54] 顶号原因是被踢下线",
                G2C_LoginPush.Parser.ParseFrom(notice.Payload.ToArray()).Error, ErrorCode.Kicked);

        // 然后才断开：读到 0 字节（先断的话上面的推送永远到不了）
        Exception? after = null;
        try { await laptop.ReadAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token); }
        catch (Exception ex) { after = ex; }
        Check("[54] 推送之后旧连接才断开", after is EndOfStreamException, $"({after?.GetType().Name}: {after?.Message})");

        // 旧连接被摘出会话表：不摘的话两条连接都活着、都能过鉴权，只是 Players 指向新的
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (host.Players.Count != 1 && DateTime.UtcNow < deadline) await Task.Delay(20).ConfigureAwait(false);
        CheckEq("[54] 账号只留一条活着的连接", host.Players.Count, 1);
        Check("[54] 断开的原因写进了 Notice",
            notices.Exists(t => t.Contains("重新登录", StringComparison.Ordinal)), $"({string.Join(" | ", notices)})");

        // 新连接接管：业务照常，账号状态跟着新连接走
        await phone.SendAsync(MakeProto(MsgIds.AddCoinsReq, 7, new AddCoinsReq { Delta = 5 })).ConfigureAwait(false);
        var coins = AddCoinsRes.Parser.ParseFrom((await phone.WaitForAsync(
            f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 7, "AddCoinsRes")).Payload.ToArray());
        CheckEq("[54] 新连接拿到业务结果", coins.Coins, 5L);

        // 宿主没配 DuplicateLoginNotice 时：只断不推，但绝不能「两条都活着」
        var quietTransport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var quiet = new ServerHost(quietTransport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorIdleTimeout = TimeSpan.FromSeconds(30),
            ActorFactory = (id, clock) => new PlayerActor(id, repo, clock, TimeSpan.FromMilliseconds(60)),
            KickDuplicateLogins = true,
        });
        quiet.Serializers.RegisterAll();
        quiet.Router.RegisterGenerated();
        await quiet.StartAsync().ConfigureAwait(false);
        using var quietOld = new FrameClient(quietTransport.BoundPort);
        Check("[54] 未配通知时旧连接也能登录", (await LoginOnAsync(quietOld, account, uid)).Error == ErrorCode.Unspecified);
        using var quietNew = new FrameClient(quietTransport.BoundPort);
        Check("[54] 未配通知时新连接能登录", (await LoginOnAsync(quietNew, account, uid)).Error == ErrorCode.Unspecified);
        Exception? quietAfter = null;
        try { await quietOld.ReadAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token); }
        catch (Exception ex) { quietAfter = ex; }
        Check("[54] 未配通知时旧连接照样被断开", quietAfter is EndOfStreamException, $"({quietAfter?.GetType().Name})");
        CheckEq("[54] 未配通知时账号同样只留一条连接", quiet.Players.Count, 1);
    }

    /// <summary>用一条已有连接登录，返回 G2C_LoginResponse。登录票当场签发：本用例只关心连接归属。</summary>
    private static async Task<G2C_LoginResponse> LoginOnAsync(FrameClient client, string account, long uid)
    {
        long requestId = Interlocked.Increment(ref _duplicateLoginRequestId);
        await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, (int)requestId, new C2G_LoginRequest
        {
            Account = account,
            Token = Tokens.Issue(uid, DateTimeOffset.UtcNow.AddMinutes(10)),
            ProtocolVersion = MsgIds.ContractVersion,
        })).ConfigureAwait(false);
        var frame = await client.WaitForAsync(
            f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == requestId, "G2C_LoginResponse").ConfigureAwait(false);
        return G2C_LoginResponse.Parser.ParseFrom(frame.Payload.ToArray());
    }

    private static long _duplicateLoginRequestId;
}
