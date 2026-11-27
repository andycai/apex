// 自测片段 —— [61] 登录的两条凭据路径：密码校验，与凭票重连。
//
// 为什么必须钉住：这两条路走的是同一段处理器但完全不同的分支，而混起来的状态恰恰是
// 最难靠人工 review 发现的一类 —— 密码错却拿到票、票错却触发一次 21 万轮哈希，
// 两种都「登录失败」了，只有耗时和错误码能区分。所以这里断言的是错误码与「票能不能复用」。

using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Server;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task LoginCredentialPathsAsync()
    {
        var repo = new InMemoryStateRepository<PlayerState>();
        var transport = new TcpServerTransport(System.Net.IPAddress.Loopback, 0);
        await using var host = new ServerHost(transport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            // 版本闸是「区间」：比本端新的客户端在握手这一步就该被拒，
            // 而不是等到每条新消息各炸一次（宿主装配同一条规则，这里必须一致）。
            Protocol = new ProtocolRange(ProtocolRange.Baseline, MsgIds.ContractVersion),
            ActorIdleTimeout = TimeSpan.FromSeconds(30),
            ActorFactory = (id, clock) => new PlayerActor(id, repo, clock, TimeSpan.FromMilliseconds(60)),
        });
        host.Serializers.RegisterAll();
        host.RegisterGenerated();

        // 处理器上的注入点是静态的：本用例要自己定两条路径，跑完必须还原，
        // 否则后面串行执行的自测会拿到「密码永远是错的」这类被污染的校验器。
        var savedPassword = LoginHandler.VerifyPassword;
        var savedTicket = LoginHandler.VerifyTicket;
        var savedRecovery = LoginHandler.IssueRecoveryCode;
        LoginHandler.VerifyPassword = DemoAccounts.Verify;
        LoginHandler.VerifyTicket = SelfTestSuite.Tokens.VerifyClaims;
        LoginHandler.IssueRecoveryCode = RecoveryCodes.Of;
        try
        {
            await host.StartAsync().ConfigureAwait(false);
            int port = transport.BoundPort;
            const string account = "credpath";
            long uid = DemoUids.Of(DemoAccounts.Normalize(account));

            // ① 密码正确 → 成功，且回包里带恢复码
            var pwd = await LoginAsync(port,
                new C2G_LoginRequest
                {
                    Account = account,
                    Password = DemoAccounts.DemoPassword,
                    ProtocolVersion = MsgIds.ContractVersion,
                }).ConfigureAwait(false);
            CheckEq("[61] 密码登录成功", pwd.Error, ErrorCode.Unspecified);
            CheckEq("[61] 玩家 id 由账号推出", pwd.PlayerId, uid);
            Check("[61] 登录回包带会话票", !string.IsNullOrEmpty(pwd.Session));
            CheckEq("[61] 登录回包带恢复码", pwd.RecoveryCode, RecoveryCodes.Of(uid));

            // ② 密码错误 → LOGIN_WRONG_PASSWORD，且不回票
            var wrong = await LoginAsync(port,
                new C2G_LoginRequest
                {
                    Account = account,
                    Password = "not-the-password",
                    ProtocolVersion = MsgIds.ContractVersion,
                }).ConfigureAwait(false);
            CheckEq("[61] 密码错误回专用码", wrong.Error, ErrorCode.LoginWrongPassword);
            Check("[61] 密码错误不回会话票", string.IsNullOrEmpty(wrong.Session));

            // ③ 拿上一步的票重连 → 成功，且不需要密码
            var resumed = await LoginAsync(port,
                new C2G_LoginRequest
                {
                    Account = account,
                    Ticket = pwd.Session,
                    ProtocolVersion = MsgIds.ContractVersion,
                }).ConfigureAwait(false);
            CheckEq("[61] 凭票重连成功", resumed.Error, ErrorCode.Unspecified);
            CheckEq("[61] 凭票重连认回同一个 uid", resumed.PlayerId, uid);

            // ④ 票被改过一个字符 → 归到「票失效」而不是「密码错」：
            //    两者的界面处置不同（重新登录 vs 重输密码），合成一个码总有一半场景提示错。
            var tampered = pwd.Session.Length > 0
                ? pwd.Session.Substring(0, pwd.Session.Length - 1) +
                  (pwd.Session[pwd.Session.Length - 1] == 'a' ? 'b' : 'a')
                : "x";
            var badTicket = await LoginAsync(port,
                new C2G_LoginRequest
                {
                    Account = account,
                    Ticket = tampered,
                    ProtocolVersion = MsgIds.ContractVersion,
                }).ConfigureAwait(false);
            CheckEq("[61] 篡改的票回「票失效」", badTicket.Error, ErrorCode.TokenExpired);

            // ⑤ 版本闸在鉴权之前：旧版本不该走到哈希，也不该泄露「密码对不对」
            var oldClient = await LoginAsync(port,
                new C2G_LoginRequest
                {
                    Account = account,
                    Password = DemoAccounts.DemoPassword,
                    ProtocolVersion = MsgIds.ContractVersion + 1,
                }).ConfigureAwait(false);
            CheckEq("[61] 版本不符回 INVALID_REQUEST", oldClient.Error, ErrorCode.InvalidRequest);
        }
        finally
        {
            LoginHandler.VerifyPassword = savedPassword;
            LoginHandler.VerifyTicket = savedTicket;
            LoginHandler.IssueRecoveryCode = savedRecovery;
        }
    }

    /// <summary>发一条登录请求并读回包。每次都用新连接：服务端按连接记身份，复用会掩盖问题。</summary>
    private static async Task<G2C_LoginResponse> LoginAsync(int port, C2G_LoginRequest request)
    {
        using var client = new FrameClient(port);
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.C2G_LoginRequest, 1, request)).ConfigureAwait(false);
        var frame = await client.WaitForAsync(
            f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "G2C_LoginResponse").ConfigureAwait(false);
        return G2C_LoginResponse.Parser.ParseFrom(frame.Payload.ToArray());
    }
}
