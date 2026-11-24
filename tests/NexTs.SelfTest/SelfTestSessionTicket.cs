// 自测片段 —— [30] 会话票绑在「账号的第几次登录」上，而不是绑在连接上。
//
// 为什么必须钉住：会话票比登录票活得久（重连要静默重登），所以它在有效期内
// 等价于一张能登录的票。没有这一层，一张泄露的票能用满 7 天，且服务端没有任何
// 手段让它提前作废。绑会话 id 之后，撤销 = 换一代，一个整数足够，不需要撤销表。

using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Protocol;

namespace NexTs.Demo;

public static partial class SelfTestSuite
{
    private static async Task SessionTicketIsBoundToSessionAsync()
    {
        // 独立一台服务器：本用例会连续换几代会话 id，混进主流程的账号状态里会互相干扰。
        var ticketRepo = new NexTs.Persistence.InMemoryStateRepository<PlayerState>();
        var ticketTransport = new NexTs.Transport.Tcp.TcpServerTransport(System.Net.IPAddress.Loopback, 0);
        await using var ticketServer = new NexTs.Server.ServerHost(ticketTransport, new NexTs.Server.ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorIdleTimeout = TimeSpan.FromSeconds(30),
            ActorFactory = (id, clock) => new PlayerActor(id, ticketRepo, clock, TimeSpan.FromMilliseconds(60)),
        });
        ticketServer.Serializers.RegisterAll();
        ticketServer.RegisterGenerated();
        await ticketServer.StartAsync().ConfigureAwait(false);

        int port = ticketTransport.BoundPort;
        const string account = "ticket";

        // ① 登录票换第一代会话票
        string loginTicket = SelfTestSuite.Tokens.Issue(DemoUids.Of(account), DateTimeOffset.UtcNow.AddMinutes(10));
        var first = await LoginWithAsync(port, account, loginTicket).ConfigureAwait(false);
        CheckEq("[30] 登录成功", first.Error, ErrorCode.Unspecified);
        Check("[30] 登录发会话票", !string.IsNullOrEmpty(first.Ticket), $"(实际 {first.Ticket})");

        var firstClaims = SelfTestSuite.Tokens.VerifyClaims(first.Ticket);
        Check("[30] 会话票带会话 id", firstClaims.IsResumable, $"(session={firstClaims.SessionId})");
        CheckEq("[30] 会话票的 uid 与登录结果一致", firstClaims.Uid, first.Uid);

        // ② 会话票可以续会话，且续出来的票仍是同一代（否则每次重连都得重签一张）
        var resumed = await LoginWithAsync(port, account, first.Ticket).ConfigureAwait(false);
        CheckEq("[30] 会话票续会话成功", resumed.Error, ErrorCode.Unspecified);
        CheckEq("[30] 续会话认回同一个账号", resumed.Uid, first.Uid);
        CheckEq("[30] 续会话沿用同一代会话 id",
            SelfTestSuite.Tokens.VerifyClaims(resumed.Ticket).SessionId, firstClaims.SessionId);

        // ③ 再来一张登录票（换设备 / 重新授权）：换一代，旧会话票当场作废
        string secondLoginTicket = SelfTestSuite.Tokens.Issue(DemoUids.Of(account), DateTimeOffset.UtcNow.AddMinutes(10));
        var second = await LoginWithAsync(port, account, secondLoginTicket).ConfigureAwait(false);
        CheckEq("[30] 第二次登录成功", second.Error, ErrorCode.Unspecified);
        var secondClaims = SelfTestSuite.Tokens.VerifyClaims(second.Ticket);
        Check("[30] 新登录换了一代会话 id", secondClaims.SessionId != firstClaims.SessionId,
            $"(旧 {firstClaims.SessionId}，新 {secondClaims.SessionId})");

        var stale = await LoginWithAsync(port, account, first.Ticket).ConfigureAwait(false);
        CheckEq("[30] 旧会话票作废", stale.Error, ErrorCode.TokenExpired);

        // ④ 新票不受影响：撤销旧票不等于把自己也撤了
        var stillValid = await LoginWithAsync(port, account, second.Ticket).ConfigureAwait(false);
        CheckEq("[30] 新会话票仍可续会话", stillValid.Error, ErrorCode.Unspecified);

        // ⑤ 形状不对的一律不认。四段是「没有签发时刻的票」，三段还会顺带绕过会话 id 校验
        CheckEq("[30] 四段老票被拒", SelfTestSuite.Tokens.VerifyClaims("1.9999999999.1.AAAA").Uid, 0L);
        var tamperedParts = first.Ticket.Split('.');
        tamperedParts[2] = "999999";   // 换掉会话 id，签名保持原样
        CheckEq("[30] 篡改会话 id 被拒", SelfTestSuite.Tokens.VerifyClaims(string.Join('.', tamperedParts)).Uid, 0L);
    }

    private static async Task<(long Uid, string Ticket, ErrorCode Error)> LoginWithAsync(
        int port, string account, string ticket)
    {
        // 每次登录用一条新连接：服务端按连接做认证，复用连接会掩盖「新连接认不回来」这类问题
        using var client = new FrameClient(port);
        await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, new C2G_LoginRequest
        {
            Account = account,
            Ticket = ticket,
            ProtocolVersion = MsgIds.ContractVersion,
        })).ConfigureAwait(false);

        var frame = await client.WaitForAsync(
            f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "G2C_LoginResponse").ConfigureAwait(false);
        var response = G2C_LoginResponse.Parser.ParseFrom(frame.Payload.ToArray());
        return (response.PlayerId, response.Session, response.Error);
    }
}
