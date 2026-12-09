// 自测片段 —— 权限边界与密钥轮换（[38][39]）。
//
// 认证只回答「你是谁」，不回答「你能干什么」。没有权限这一层，任何登录成功的玩家
// 都能调管理侧接口（广播给所有在线玩家、发币、改配置），而这类越权既不报错也不报警。

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Routing;
using Apex.Security;
using Apex.Server;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task PermissionBoundaryAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var notices = new List<string>();
        var server = new ServerHost(transport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, clock) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), clock),
            // 示范宿主里广播与读档本来只该给运营/后台用，这里刻意把两者都钉成 admin
            MessagePermissions = new Dictionary<int, string>
            {
                [MsgIds.BroadcastNotify] = "admin",
                [MsgIds.GetProfileReq] = "admin",
            },
        });
        server.Notice += text => { lock (notices) notices.Add(text); };
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);

        FrameClient? admin = null;
        FrameClient? player = null;
        try
        {
            long adminUid = DemoUids.Of("perm-admin");
            // 角色只按令牌里的 uid 查：account 是客户端自己写的字符串，不能拿它当身份
            LoginHandler.PermissionsOfUid = uid =>
                uid == adminUid ? new[] { "admin" } : Array.Empty<string>();

            admin = new FrameClient(transport.BoundPort);
            await admin.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("perm-admin"))).ConfigureAwait(false);
            await admin.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "admin login")
                .ConfigureAwait(false);

            player = new FrameClient(transport.BoundPort);
            await player.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("perm-player"))).ConfigureAwait(false);
            await player.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "player login")
                .ConfigureAwait(false);

            // ① rpc_req 越权：必须拿到 403，而不是「照做但没人告诉你」
            await player.SendAsync(MakeProto(MsgIds.GetProfileReq, 2,
                new GetProfileReq { Uid = adminUid })).ConfigureAwait(false);
            // 错误帧的 MsgId 固定为 0（见 Session.BuildError），只能按 RequestId + Error 标志配对。
            // 用带超时的探测而不是 WaitForAsync：闸门一旦失效，这里要报「没收到 403」，
            // 而不是抛一个跟权限无关的取消异常。
            var denied = await TryWaitForAsync(player, f => f.IsError && f.RequestId == 2)
                .ConfigureAwait(false);
            Check("[38] 越权请求被 403 拒绝", denied is not null,
                $"(收到 {(denied is null ? "无错误帧" : denied.Value.Flags.ToString())})");
            CheckEq("[38] 403 的错误码就是 Forbidden",
                denied is null ? -1 : RemoteErrorCodeOf(denied.Value.Payload), ErrorCodes.Forbidden);

            // ② 有权限的同一条请求照常成功：闸门只拦该拦的
            await admin.SendAsync(MakeProto(MsgIds.GetProfileReq, 2,
                new GetProfileReq { Uid = adminUid })).ConfigureAwait(false);
            var allowed = await TryWaitForAsync(admin,
                f => f.MsgId == MsgIds.GetProfileRes && f.RequestId == 2).ConfigureAwait(false);
            Check("[38] 有权限的请求照常执行", allowed is not null);

            // ③ notify 越权：回不了包，但必须「不落地」并留下 Notice
            await player.SendAsync(MakeProto(MsgIds.BroadcastNotify, 0,
                new BroadcastNotify { Text = "player-broadcast" })).ConfigureAwait(false);
            await Task.Delay(400).ConfigureAwait(false);
            bool leaked;
            lock (notices) leaked = notices.Any(n => n.Contains("admin") && n.Contains("被拒"));
            Check("[38] 越权广播被拒绝并留下可观测的 Notice", leaked,
                $"({string.Join(" | ", notices)})");

            // ④ 撤权立刻生效：运营撤销管理员后不能等到对方重连
            // 运营后台撤权：Players 里拿到的就是这条连接的会话对象
            Check("[38] 在线会话可以定位到（撤权/踢人的前提）",
                server.Players.TryGet(adminUid, out var adminSession) && adminSession is not null);
            adminSession!.RevokePermission("admin");
            await admin.SendAsync(MakeProto(MsgIds.GetProfileReq, 3,
                new GetProfileReq { Uid = adminUid })).ConfigureAwait(false);
            var revoked = await TryWaitForAsync(admin, f => f.IsError && f.RequestId == 3)
                .ConfigureAwait(false);
            Check("[38] 撤权后同一个连接立即失去权限", revoked is not null);
            adminSession.GrantPermission("admin");

            // ⑤ 带请求号却没有 RpcRequest 标志的帧：既不会回包也不进去重表，
            //    放过去等于把「同号只执行一次」绕掉，所以必须丢
            var forged = new Frame(FrameFlags.Notify, MsgIds.GetProfileReq, 7, Array.Empty<byte>());
            await player.SendAsync(FrameCodec.ToArray(forged)).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);
            bool malformed;
            lock (notices) malformed = notices.Any(n => n.Contains("RpcRequest 标志"));
            Check("[38] 畸形帧（有请求号无 RpcRequest）被丢弃并留 Notice", malformed,
                $"({string.Join(" | ", notices)})");

            // ⑥ 无人等待的响应帧：正常客户端不会发，出现即信号；且不能被拿去当「免费解析」
            await player.SendAsync(FrameCodec.ToArray(new Frame(
                FrameFlags.RpcResponse, MsgIds.GetProfileRes, 9999, Array.Empty<byte>()))).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);
            bool orphan;
            lock (notices) orphan = notices.Any(n => n.Contains("无人等待的响应帧"));
            Check("[38] 无人等待的响应帧留 Notice", orphan, $"({string.Join(" | ", notices)})");
            Check("[38] 伪造响应帧不会把连接搞断",
                await StillConnectedAsync(player).ConfigureAwait(false));

            // ⑦ 管理员广播照常送达：闸门没有把功能一起关掉
            await admin.SendAsync(MakeProto(MsgIds.BroadcastNotify, 0,
                new BroadcastNotify { Text = "admin-broadcast" })).ConfigureAwait(false);
            var push = await player.WaitForAsync(
                f => f.MsgId == MsgIds.ChatPush, "admin broadcast push").ConfigureAwait(false);
            CheckEq("[38] 管理员广播的正文",
                ChatPush.Parser.ParseFrom(push.Payload.ToArray()).Text, "admin-broadcast");
        }
        finally
        {
            LoginHandler.PermissionsOfUid = null;
            player?.Dispose();
            admin?.Dispose();
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>发一条合法请求并等到应答，就说明连接还活着（对端没把它断掉）。</summary>
    private static async Task<bool> StillConnectedAsync(FrameClient client)
    {
        try
        {
            await client.SendAsync(FrameCodec.ToArray(new Frame(
                FrameFlags.Heartbeat, 0, 0, Array.Empty<byte>()))).ConfigureAwait(false);
            var pong = await TryWaitForAsync(client, f => (f.Flags & FrameFlags.Heartbeat) != 0)
                .ConfigureAwait(false);
            return pong is not null;
        }
        catch (Exception) { return false; }
    }

    /// <summary>错误帧的 payload 就是 <c>int32 code + UTF8 文本</c>，见 ServerHost.ReplyErrorAsync。</summary>
    private static int RemoteErrorCodeOf(ReadOnlyMemory<byte> payload) =>
        payload.Length < 4 ? -1 : System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload.Span);

    private static Task KeyRotationAsync()
    {
        // 轮换的意义：换密钥不该把在线玩家全踢下线，否则这件事会被一直往后拖
        var oldKey = new byte[32];
        var newKey = new byte[32];
        for (int i = 0; i < 32; i++) { oldKey[i] = (byte)(i + 1); newKey[i] = (byte)(200 - i); }

        var before = new SignedToken(oldKey);
        var tokenFromOldKey = before.IssueSession(7001, DateTimeOffset.UtcNow.AddHours(1), 5);

        // 轮换的第 1 步：加一把新钥匙，把签发指过去。旧钥匙留在环里，旧票才验得过。
        var ringDuringRotation = new TokenKeyRing("k2", new TokenKey("k1", oldKey), new TokenKey("k2", newKey));
        var duringRotation = new SignedToken(ringDuringRotation);
        CheckEq("[39] 轮换期间旧密钥签的票仍然认",
            duringRotation.VerifyClaims(tokenFromOldKey).Uid, 7001L);
        CheckEq("[39] 签发已经指向新编号", duringRotation.IssuingKid, "k2");

        var tokenFromNewKey = duringRotation.IssueSession(7002, DateTimeOffset.UtcNow.AddHours(1), 6);
        CheckEq("[39] 新密钥签发的票同时生效",
            duringRotation.VerifyClaims(tokenFromNewKey).Uid, 7002L);
        // 编号进令牌：新票必须自己说是 k2 签的，否则「轮换」只是多了一把能验签的钥匙
        CheckEq("[39] 新票里带着新编号", tokenFromNewKey.Split('.')[4], "k2");
        CheckEq("[39] 旧票里带着旧编号", tokenFromOldKey.Split('.')[4], "k1");

        // 旧密钥的那台机器没有新钥匙：它认不出 k2，必须明确拒绝而不是"试试别的钥匙"
        Check("[39] 没有新钥匙的节点认不出新票（不是悄悄放行）",
            new SignedToken(oldKey).VerifyClaims(tokenFromNewKey).Uid == 0);

        // 轮换的第 2 步：旧编号的验签数归零后，把它从环里删掉
        var afterRotation = new SignedToken(new TokenKeyRing("k2", new TokenKey("k2", newKey)));
        CheckEq("[39] 删掉旧编号后旧票立即失效",
            afterRotation.VerifyClaims(tokenFromOldKey).Uid, 0L);
        CheckEq("[39] 新票在轮换结束后继续有效",
            afterRotation.VerifyClaims(tokenFromNewKey).Uid, 7002L);

        // 篡改签名仍是 0：轮换不能顺手把验签放松成「任一密钥算过就算」。
        // 尾巴不能无脑换成 "AA"：原签名本来就有 1/4096 的概率以 "AA" 结尾，那种情况下
        // 「篡改后的票」就是原票，这条断言会变成在验一张合法票——红得随机、也修不掉。
        var tampered = tokenFromNewKey.Substring(0, tokenFromNewKey.Length - 2)
            + (tokenFromNewKey[^2..] == "AA" ? "AB" : "AA");
        Check("[39] 篡改后的票确实与原票不同（否则这条断言在测原票）", tampered != tokenFromNewKey);
        CheckEq("[39] 篡改签名在轮换窗口内同样被拒",
            duringRotation.VerifyClaims(tampered).Uid, 0L);

        // 验签端必须独立再判一次有效期上限：只靠签端守，等于把「别签一张活过撤销机制的票」
        // 交给「签发代码没被改过」。轮换窗口里旧钥匙还在验签，一张 100 年的票能一直用下去。
        // 形状必须是合法六段，否则「被拒」来自段数而不是有效期上限——判据就跑偏了
        var longPayload =
            $"7003.{DateTimeOffset.UtcNow.AddYears(100).ToUnixTimeSeconds()}.7.{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.k1";
        var longMac = Convert.ToBase64String(
                HMACSHA256.HashData(oldKey, Encoding.UTF8.GetBytes(longPayload)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        CheckEq("[39] 有效期超过上限的票即使签名正确也被拒",
            duringRotation.VerifyClaims(longPayload + "." + longMac).Uid, 0L);

        // 五段 = 老格式，没有编号。没有编号就只能把所有钥匙都试一遍，正是 kid 要消除的东西，
        // 而且这种票永远说不清是哪把钥匙签的——于是那把钥匙永远删不掉。
        var six = tokenFromNewKey.Split('.');
        CheckEq("[39] 五段老票被拒（去掉编号，签名保持原样）",
            duringRotation.VerifyClaims($"{six[0]}.{six[1]}.{six[2]}.{six[3]}.{six[5]}").Uid, 0L);
        var fourPartMac = Convert.ToBase64String(
                HMACSHA256.HashData(newKey, Encoding.UTF8.GetBytes("7004.9999999999.8")))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        CheckEq("[39] 签名正确的四段票也按形状拒",
            duringRotation.VerifyClaims($"7004.9999999999.8.{fourPartMac}").Uid, 0L);

        // 未知编号要能被区分出来：它最常见的成因不是伪造，而是轮换后某台机器没收到新配置
        CheckEq("[39] 编号不在环里明确拒绝", afterRotation.VerifyClaims(tokenFromOldKey).Uid, 0L);

        try
        {
            _ = new TokenKeyRing("k2", new TokenKey("k1", oldKey), new TokenKey("k1", newKey));
            Check("[39] 重复编号会被拒绝", false);
        }
        catch (ArgumentException)
        {
            Check("[39] 重复编号会被拒绝", true);
        }

        try
        {
            _ = new TokenKeyRing("k9", new TokenKey("k1", oldKey));
            Check("[39] 签发编号不在环里会被拒绝", false);
        }
        catch (ArgumentException)
        {
            Check("[39] 签发编号不在环里会被拒绝", true);
        }

        return Task.CompletedTask;
    }
}
