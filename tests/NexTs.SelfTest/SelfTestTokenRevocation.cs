// 自测片段 —— 令牌吊销（[44]）。
//
// 没有吊销时，一张泄露的登录票在它过期前一直是有效身份：封号、改密、丢手机都只能
// 「等它自己过期」。默认寿命是 7 天，等于封号要等 7 天才算数。
//
// 这里的语义是「按账号记一条签发截止线」：截止线之前签的票一律无效，之后签的照常可用
// （解封与新登录需要这个行为）。逐票 jti 是另一个需求，见 TokenRevocations 的注释。

using NexTs.Security;
using NexTs.Time;

namespace NexTs.Demo;

public static partial class SelfTestSuite
{
    private static Task TokenRevocationAsync()
    {
        // 起点必须是真实年份：签发时刻=0 的票会被当成「1970 年签的」按形状拒掉。
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new ManualClock(start);
        var tokens = SignedToken.CreateRandom(clock: clock);
        var revocations = tokens.Revocations;

        long banned = 9001;
        long innocent = 9002;
        var tokenBeforeBan = tokens.Issue(banned, clock.UtcNow.AddHours(1));
        var sessionTicketBeforeBan = tokens.IssueSession(banned, clock.UtcNow.AddHours(1), 4242);
        var innocentToken = tokens.Issue(innocent, clock.UtcNow.AddHours(1));

        CheckEq("[44] 未吊销时票是有效的", tokens.VerifyClaims(tokenBeforeBan).Uid, banned);

        revocations.RevokeNow(banned);

        CheckEq("[44] 封号后同一张票立即失效", tokens.VerifyClaims(tokenBeforeBan).Uid, 0L);
        CheckEq("[44] 封号不影响别的账号", tokens.VerifyClaims(innocentToken).Uid, innocent);

        // 截止线是绝对时刻：吊销之后重新签发的票照常可用（解封/重新登录要这个行为）
        clock.Advance(TimeSpan.FromSeconds(3));
        var tokenAfterBan = tokens.Issue(banned, clock.UtcNow.AddHours(1));
        CheckEq("[44] 吊销之后重新签发的票可用", tokens.VerifyClaims(tokenAfterBan).Uid, banned);

        // 会话票是同一套凭据，所以复用一个「封号前签的」会话票同样要被挡住 ——
        // 只挡登录票的话，被封的客户端直接拿旧会话票重连就绕过去了。
        CheckEq("[44] 封号后旧会话票同样失效",
            tokens.VerifyClaims(sessionTicketBeforeBan).Uid, 0L);

        // 截止线只前进不后退：乱序到达的管理指令不能把窗口重新打开
        revocations.RevokeIssuedBefore(banned, clock.UtcNow.AddSeconds(60));
        revocations.RevokeIssuedBefore(banned, clock.UtcNow);   // 迟到的旧指令
        clock.Advance(TimeSpan.FromSeconds(30));
        var tokenInsideOldWindow = tokens.Issue(banned, clock.UtcNow.AddHours(1));
        CheckEq("[44] 迟到的旧吊销指令不会缩小窗口",
            tokens.VerifyClaims(tokenInsideOldWindow).Uid, 0L);
        clock.Advance(TimeSpan.FromSeconds(40));                // 越过 60 秒那条截止线
        var tokenPastCut = tokens.Issue(banned, clock.UtcNow.AddHours(1));
        CheckEq("[44] 越过截止线后新签的票可用", tokens.VerifyClaims(tokenPastCut).Uid, banned);

        // 轮换期旧密钥验签的票同样要过吊销闸：否则换密钥就成了一条绕开封号的路
        {
            var retiredClock = new ManualClock(start);
            var oldKey = new byte[32];
            for (int i = 0; i < 32; i++) oldKey[i] = (byte)(i + 7);
            var oldSigner = new SignedToken(oldKey, clock: retiredClock);
            var rotated = new SignedToken(
                new TokenKeyRing("k2", new TokenKey("k1", oldKey), new TokenKey("k2", new byte[32])),
                clock: retiredClock, revocations: oldSigner.Revocations);
            var oldToken = oldSigner.Issue(9101, retiredClock.UtcNow.AddHours(1));
            CheckEq("[44] 轮换期旧密钥的票先是通过的", rotated.VerifyClaims(oldToken).Uid, 9101L);
            oldSigner.Revocations.RevokeNow(9101);
            CheckEq("[44] 旧密钥验签的票同样被吊销",
                rotated.VerifyClaims(oldToken).Uid, 0L);
        }

        // 过期条目要能被清掉，否则封号表会随账号数永久增长
        {
            var sweepClock = new ManualClock(start);
            var shortLived = new TokenRevocations(sweepClock, TimeSpan.FromSeconds(1));
            for (int i = 1; i <= 4100; i++) shortLived.RevokeIssuedBefore(i, sweepClock.UtcNow);
            Check("[44] 未到保留期时条目不会被清", shortLived.Count == 4100, $"({shortLived.Count})");
            sweepClock.Advance(TimeSpan.FromSeconds(2));
            shortLived.RevokeIssuedBefore(9999, sweepClock.UtcNow);   // 触发一次清扫
            CheckEq("[44] 过期条目被清掉且新条目保留", shortLived.Count, 1);
        }

        // 形状闸与吊销闸互不代替：iat 在未来（时钟被拨过或伪造）一律拒
        {
            // 单调时钟不能倒退，所以用两台时钟模拟「签发方快两小时」：验签方看到的 iat 在将来。
            var key = new byte[32];
            var issuerClock = new ManualClock(start.AddHours(2));
            var issuer = new SignedToken(key, clock: issuerClock);
            var token = issuer.Issue(9201, issuerClock.UtcNow.AddHours(1));
            var verifier = new SignedToken(key, clock: new ManualClock(start));
            CheckEq("[44] 签发时刻在未来的票被拒", verifier.VerifyClaims(token).Uid, 0L);
        }

        return Task.CompletedTask;
    }
}
