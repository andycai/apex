using System.Diagnostics;
using System.Net;
using NexTs.Demo.Proto;
using NexTs.Protocol;
using NexTs.Push;
using NexTs.Routing;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

/// <summary>
/// 推送分组的语义断言。与 [69] 不同，这里必须走真实连接：分组表键的是
/// <see cref="Session"/>，没有连接就没有被测对象。
/// </summary>
public static partial class SelfTestSuite
{
    private const long PushTestGuild = 9001;

    private static async Task PushAsync()
    {
        PushChannelValidation();
        await PushDeliveryAsync().ConfigureAwait(false);
        await SlowSubscriberDoesNotBlockAsync().ConfigureAwait(false);
    }

    /// <summary>组名/命名空间在构造时就该炸，不能等广播时表现为「0 个成员」。</summary>
    private static void PushChannelValidation()
    {
        bool threw = false;
        try { _ = new PushChannel("guilds", "1"); }
        catch (ArgumentException) { threw = true; }
        Check("[70] 未知推送命名空间在构造时被拒", threw, "(\"guilds\" 被接受了)");

        threw = false;
        try { _ = new PushChannel(PushChannel.GuildNamespace, ""); }
        catch (ArgumentException) { threw = true; }
        Check("[70] 空组名被拒", threw);

        threw = false;
        try { _ = PushChannel.Guild(0); }
        catch (ArgumentOutOfRangeException) { threw = true; }
        Check("[70] 组 id 为 0 被拒", threw);

        CheckEq("[70] 分组键可读回", PushChannel.Alliance(7).ToString(), "alliance:7");
    }

    private static async Task PushDeliveryAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        ServerHost? host = null;
        host = new ServerHost(transport, new ServerOptions
        {
            // 分组与被认证无关：这里只想验订阅表与广播，不想先去登录。
            RequireAuthentication = false,
            PushQueueCapacity = 64,
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.AddCoinsReq, new PushTestHandler(() => host!), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        var port = transport.BoundPort;
        var channel = PushChannel.Guild(PushTestGuild);

        using (var c1 = new FrameClient(port))
        using (var c2 = new FrameClient(port))
        using (var c3 = new FrameClient(port))
        {
            // ── 三人依次加入 ──
            await c1.SendAsync(MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            CheckEq("[70] 加入后组内人数", await ReplyCoinsAsync(c1, 1).ConfigureAwait(false), 1L);

            await c2.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            CheckEq("[70] 第二人加入", await ReplyCoinsAsync(c2, 2).ConfigureAwait(false), 2L);

            await c3.SendAsync(MakeProto(MsgIds.AddCoinsReq, 3, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            CheckEq("[70] 第三人加入", await ReplyCoinsAsync(c3, 3).ConfigureAwait(false), 3L);

            // 重复加入必须幂等：不然一次重连就能让同一个人收到两遍。
            await c1.SendAsync(MakeProto(MsgIds.AddCoinsReq, 4, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
            CheckEq("[70] 重复加入不重复计数", await ReplyCoinsAsync(c1, 4).ConfigureAwait(false), 3L);

            // ── 广播到全体 ──
            await c1.SendAsync(MakeProto(MsgIds.AddCoinsReq, 10, new AddCoinsReq { Delta = 3 })).ConfigureAwait(false);
            var r10 = await ReplyAsync(c1, 10).ConfigureAwait(false);
            CheckEq("[70] 广播覆盖全部成员", r10.Code, 3);
            CheckEq("[70] 广播全部入队（无人掉帧）", r10.Coins, 3L);

            foreach (var (client, label) in new[] { (c1, "c1"), (c2, "c2"), (c3, "c3") })
            {
                var push = await client.WaitForAsync(
                    f => f.MsgId == MsgIds.BroadcastNotify, $"push to {label}").ConfigureAwait(false);
                CheckEq($"[70] {label} 收到广播内容", BroadcastNotify.Parser.ParseFrom(push.Payload.ToArray()).Text, "boom");
            }

            // ── 退组后不再收到 ──
            await c3.SendAsync(MakeProto(MsgIds.AddCoinsReq, 5, new AddCoinsReq { Delta = 2 })).ConfigureAwait(false);
            CheckEq("[70] 退组后组内人数", await ReplyCoinsAsync(c3, 5).ConfigureAwait(false), 2L);

            await c1.SendAsync(MakeProto(MsgIds.AddCoinsReq, 11, new AddCoinsReq { Delta = 3 })).ConfigureAwait(false);
            var r11 = await ReplyAsync(c1, 11).ConfigureAwait(false);
            // 收件人数就是广播真正遍历的那份快照，所以这一条等于断言 c3 不在收件人里。
            CheckEq("[70] 退组后广播只发给剩下的人", r11.Code, 2);

            await c1.WaitForAsync(f => f.MsgId == MsgIds.BroadcastNotify, "push after leave").ConfigureAwait(false);
            await c2.WaitForAsync(f => f.MsgId == MsgIds.BroadcastNotify, "push after leave").ConfigureAwait(false);

            // ── 断连自动摘除订阅 ──
            c2.Dispose();
            bool pruned = await WaitUntilAsync(() => host!.Push.Count(channel) == 1, 5000).ConfigureAwait(false);
            Check("[70] 断连后自动退组", pruned, $"(仍在组内 {host!.Push.Count(channel)} 人)");

            await c1.SendAsync(MakeProto(MsgIds.AddCoinsReq, 12, new AddCoinsReq { Delta = 3 })).ConfigureAwait(false);
            CheckEq("[70] 断连者不再是收件人", (await ReplyAsync(c1, 12).ConfigureAwait(false)).Code, 1);

            // ── 空组广播不能炸 ──
            await c1.SendAsync(MakeProto(MsgIds.AddCoinsReq, 13, new AddCoinsReq { Delta = 4 })).ConfigureAwait(false);
            var empty = await ReplyAsync(c1, 13).ConfigureAwait(false);
            CheckEq("[70] 空组广播返回 0 成员而不是抛错", empty.Code, 0);
        }

        await host.DisposeAsync().ConfigureAwait(false);

        static async Task<AddCoinsRes> ReplyAsync(FrameClient client, int requestId)
        {
            var frame = await client.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == requestId, $"reply {requestId}")
                .ConfigureAwait(false);
            return AddCoinsRes.Parser.ParseFrom(frame.Payload.ToArray());
        }

        static async Task<long> ReplyCoinsAsync(FrameClient client, int requestId)
            => (await ReplyAsync(client, requestId).ConfigureAwait(false)).Coins;
    }

    /// <summary>
    /// 一个从不读的订阅者不能把广播方拖住——这是 #7 的核心判据。
    ///
    /// <para>
    /// 造法：队列容量调到 8，广播 300 条 64 KB 的帧给一个永远不读的连接。
    /// 对端 TCP 窗口很快填满，写出卡住，队列跟着满，后面的帧必须<b>被丢掉</b>。
    /// 如果广播方是 <c>await</c> 每一次写出，这个循环会卡在第一次写超时上（10s），
    /// 所以「整体耗时 < 5s」这条断言就是「广播不阻塞」的可观测形式。
    /// </para>
    /// </summary>
    private static async Task SlowSubscriberDoesNotBlockAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        ServerHost? host = null;
        host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            PushQueueCapacity = 8,
            SendTimeout = TimeSpan.FromSeconds(1),
        });
        host.Error += _ => { };
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.AddCoinsReq, new PushTestHandler(() => host!), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);

        var port = transport.BoundPort;

        using (var silent = new FrameClient(port))
        using (var talker = new FrameClient(port))
        {
            // 这条连接**只发不读**：进组之后再也不 ReadAsync，于是对端窗口很快填满。
            await silent.SendAsync(MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 6 })).ConfigureAwait(false);
            await talker.SendAsync(MakeProto(MsgIds.AddCoinsReq, 3, new AddCoinsReq { Delta = 6 })).ConfigureAwait(false);
            await talker.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 3, "talker join").ConfigureAwait(false);

            await talker.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 5 })).ConfigureAwait(false);
            var burst = await talker.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 2, "burst").ConfigureAwait(false);
            var result = AddCoinsRes.Parser.ParseFrom(burst.Payload.ToArray());

            Check("[70] 慢订阅者掉帧被计数而不是无限缓冲", result.Coins > 0, $"(掉帧 {result.Coins})");
            Check("[70] 广播方不被卡死的连接拖住",
                result.Code < 5000, $"(广播 300 帧耗时 {result.Code}ms)");
        }

        await host.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 把「组操作」编成一条消息，省掉为测试新增协议。
    /// <c>Delta</c> 当命令码，回复的 <c>Code</c>/<c>Coins</c> 当两个返回值。
    /// </summary>
    private sealed class PushTestHandler : MessageHandlerBase<AddCoinsReq>
    {
        private readonly Func<ServerHost> _host;

        public PushTestHandler(Func<ServerHost> host) => _host = host;

        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
        {
            var server = _host();
            var channel = PushChannel.Guild(PushTestGuild);
            switch (message.Delta)
            {
                case 1:
                    server.Push.Join(channel, session);
                    return Res(1, server.Push.Count(channel));
                case 2:
                    server.Push.Leave(channel, session);
                    return Res(2, server.Push.Count(channel));
                case 3:
                {
                    var r = server.Broadcaster.Broadcast(PushChannel.Guild(PushTestGuild), MsgIds.BroadcastNotify,
                        new BroadcastNotify { Text = "boom" });
                    return Res(r.Members, r.Accepted);
                }
                // 4 = 广播到一个从没人进过的组：要返回 0 成员，而不是抛错或等到超时。
                case 4:
                {
                    var r = server.Broadcaster.Broadcast(PushChannel.Guild(PushTestGuild + 100),
                        MsgIds.BroadcastNotify, new BroadcastNotify { Text = "nobody" });
                    return Res(r.Members, r.Accepted + r.Dropped);
                }
                // 6 = 加入慢订阅者那条组（不与上面几条共用 9001，否则前面的成员会计进收件人数）。
                case 6:
                    server.Push.Join(PushChannel.Guild(PushTestGuild + 1), session);
                    return Res(6, 0);
                case 5:
                {
                    // 慢订阅者场景：容量 8 的队列 + 300 条 64KB 帧，必然溢出。
                    var text = new string('x', 64 * 1024);
                    var sw = Stopwatch.StartNew();
                    long dropped = 0;
                    for (int i = 0; i < 300; i++)
                    {
                        var r = server.Broadcaster.Broadcast(
                            PushChannel.Guild(PushTestGuild + 1), MsgIds.BroadcastNotify,
                            new BroadcastNotify { Text = text });
                        dropped += r.Dropped;
                    }

                    // Code 借位传毫秒：两个返回值不够用，但这条分支只服务本测试。
                    return Res((int)sw.ElapsedMilliseconds, dropped);
                }
                default:
                    return Res(server.Push.ChannelCount, 0);
            }
        }

        private static ValueTask<object?> Res(int code, long coins)
            => ValueTask.FromResult<object?>(new AddCoinsRes { Code = code, Coins = coins });
    }
}
