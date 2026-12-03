// 自测片段 —— 未认证连接与半包的截止时间（[42]）。
//
// 名额是连接建立时就占的，认证发生在之后：没有截止时间，一批「连上就不说话」的半开连接
// 就能把 MaxConnections 吃满，把真玩家挡在门外，而唯一信号是一条 Notice 文本。
// 半包同理：字节上限拦「半包很大」，拦不住「半包很小但永远不补齐」。

using System.Net;
using System.Net.Sockets;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Routing;
using Apex.Server;
using Apex.Sessions;
using Apex.Time;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task ConnectionDeadlinesAsync()
    {
        await UnauthenticatedDeadlineAsync().ConfigureAwait(false);
        await PartialFrameDeadlineAsync().ConfigureAwait(false);
        await SlowSenderAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 未认证截止时间的三面：闲着要断、正在处理首包不能断、豁免必须有界。
    ///
    /// 判据只看 clock，所以整段用 <see cref="ManualClock"/> 推时间 + 显式调
    /// <see cref="ServerHost.SweepDeadlines()"/>：不睡真实时间，也就不会因为机器忙而翻车。
    /// 之前这里用 Task.Delay(1500) 等真实时间，跑三次有两次是 exit=134——不是产品坏了，
    /// 是判据把成败绑在了负载上。
    /// </summary>
    private static async Task UnauthenticatedDeadlineAsync()
    {
        var clock = new ManualClock();
        var notices = new List<string>();
        var gate = new LoginGate();
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var server = new ServerHost(transport, new ServerOptions
        {
            // 一条连接一个名额：第二条能连上，就等于「超时那条把名额还回来了」。
            MaxConnections = 1,
            UnauthenticatedTimeout = TimeSpan.FromMilliseconds(400),
            // 半包与空闲回收各有自己的用例，这一段只验未认证这一条闸。
            PartialFrameTimeout = TimeSpan.Zero,
            IdleTimeout = TimeSpan.Zero,
            // 后台扫描器 10s 才醒一次：整段由测试显式扫描，时序完全可控。
            ConnectionSweepInterval = TimeSpan.FromSeconds(10),
            Clock = clock,
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, actorClock) => new PlayerActor(
                id, new InMemoryStateRepository<PlayerState>(), actorClock),
        });
        server.Error += _ => { };
        if (server.Actors is not null) server.Actors.ActorError += (_, _) => { };
        server.Notice += text => { lock (notices) notices.Add(text); };
        server.Middlewares.Add(gate);
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);
        try
        {
            int port = transport.BoundPort;

            // ── ① 只连不发：推过窗口就该被摘掉，且名额真的还回来 ──
            using (var idle = new TcpClient())
            {
                await idle.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                bool seated = await WaitUntilAsync(() => server.Snapshot().Connections == 1).ConfigureAwait(false);
                Check("[42] 未认证连接先占上了名额", seated, $"({server.Snapshot()})");
                if (!seated) return; // 后面每条判据都以「连接进了在线表」为前提

                clock.Advance(TimeSpan.FromMilliseconds(400));
                server.SweepDeadlines();
                bool dropped = await WaitUntilAsync(() => server.Snapshot().Connections == 0).ConfigureAwait(false);
                Check("[42] 只连不发的连接被服务端断开", dropped, $"({server.Snapshot()})");
                if (!dropped) return; // 名额没还回来，后面的连接会被拒连，报出来的错会误导人

                // 摘表还不够：客户端要看到 FIN 才会停止等待，否则只会一直卡在登录圈圈上。
                bool closedByServer = await ReadEofAsync(idle.GetStream(), TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                Check("[42] 断开时真的关了 socket", closedByServer, "(客户端读到超时 = 只摘了表，没关连接)");

                bool noticed;
                lock (notices) noticed = notices.Any(n => n.Contains("没有完成认证"));
                Check("[42] 断开原因对运维可见", noticed, $"({string.Join(" | ", notices)})");
            }

            // ── ② 首包正在处理：不算「连着不说话」 ──
            // 登录 handler 里有一次真 PBKDF2（DemoAccounts 21 万轮），线上再叠上数据库慢查询、
            // 调度抖动，跨过 400ms 是常态。按连接年龄杀，玩家看到的就是「登录没反应」。
            {
                Task entered = gate.Arm();
                using var real = new FrameClient(port);
                await real.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("slot-back"))).ConfigureAwait(false);
                await entered.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                // 已经远超 400ms 的未认证窗口，但还在 RpcTimeout（默认 5s）之内。
                clock.Advance(TimeSpan.FromSeconds(1));
                server.SweepDeadlines();
                int aliveWhileInFlight = server.Snapshot().Connections;
                gate.Release();
                Check("[42] 首包在飞时不被未认证截止时间误杀", aliveWhileInFlight == 1, $"({server.Snapshot()})");

                long playerId = 0;
                try
                {
                    var login = await real.WaitForAsync(
                        f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "slot-back login")
                        .ConfigureAwait(false);
                    playerId = G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId;
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException)
                {
                    // 连接在放行之前就被关了：上一条判据已经报「还活着」，这里只是没收到回包。
                }
                Check("[42] 超时断开后名额归还", playerId != 0, $"(playerId={playerId})");
                if (playerId == 0) return; // 连都登不进来，后面的判据没有意义

                // ── ③ 已认证之后，未认证窗口不再有约束力 ──
                clock.Advance(TimeSpan.FromSeconds(60));
                server.SweepDeadlines();
                await real.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 3 })).ConfigureAwait(false);
                var reply = await real.WaitForAsync(
                    f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 2, "alive after window").ConfigureAwait(false);
                CheckEq("[42] 已认证连接不会被未认证截止时间误杀",
                    AddCoinsRes.Parser.ParseFrom(reply.Payload.ToArray()).Coins, 3L);
            }

            await WaitUntilAsync(() => server.Snapshot().Connections == 0).ConfigureAwait(false);

            // ── ④ 豁免必须有界 ──
            // 否则无凭据客户端只要不停刷登录、让一帧永远「在飞」，就能白占名额——
            // 这正是这条截止时间本来要防的事。超过 RpcTimeout 还在飞的帧不再受保护。
            {
                Task entered = gate.Arm();
                using var stuck = new FrameClient(port);
                await stuck.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("slot-stuck"))).ConfigureAwait(false);
                await entered.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                clock.Advance(TimeSpan.FromSeconds(6)); // > RpcTimeout（默认 5s）
                server.SweepDeadlines();
                bool killed = await WaitUntilAsync(() => server.Snapshot().Connections == 0).ConfigureAwait(false);
                gate.Release(); // 放行那个卡在中间件里的 handler，别让它拖住停服排空
                Check("[42] 首包在飞超过 RpcTimeout 仍会被断开", killed, $"({server.Snapshot()})");
            }
        }
        finally { await server.DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>
    /// 半包的两面：停住的半包要断，一路推进的慢发送不能断。
    /// 判据只看「最近一次收到字节」的间隔，所以推时钟就能复验。
    /// </summary>
    private static async Task PartialFrameDeadlineAsync()
    {
        var clock = new ManualClock();
        var notices = new List<string>();
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var server = new ServerHost(transport, new ServerOptions
        {
            MaxConnections = 1,
            UnauthenticatedTimeout = TimeSpan.Zero, // 这一段只验半包
            PartialFrameTimeout = TimeSpan.FromMilliseconds(400),
            IdleTimeout = TimeSpan.Zero,
            ConnectionSweepInterval = TimeSpan.FromSeconds(10),
            Clock = clock,
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, actorClock) => new PlayerActor(
                id, new InMemoryStateRepository<PlayerState>(), actorClock),
        });
        server.Error += _ => { };
        if (server.Actors is not null) server.Actors.ActorError += (_, _) => { };
        server.Notice += text => { lock (notices) notices.Add(text); };
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);
        try
        {
            int port = transport.BoundPort;

            // ── ① 半包停住：发到一半就再也不发 ──
            // 不登录也能验：半包计时在解帧之前，未认证连接同样受这条闸管。
            using (var half = new FrameClient(port))
            {
                // 真的前 6 字节（长度前缀 + 标志 + 半个 MsgId）：全 0 的 6 字节是「长度 0」的
                // 畸形帧，会被协议层拒掉，根本进不到半包计时。
                var wire = MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 });
                await half.SendAsync(wire.AsSpan(0, 6).ToArray()).ConfigureAwait(false);
                // 先等它真的进了在线表：否则下面「在线数变 0」一开始就成立，会把
                // 「客户端根本没连上」当成「被扫描器断开了」。
                bool seated = await WaitUntilAsync(() => server.Snapshot().Connections == 1).ConfigureAwait(false);
                Check("[42] 半包连接先占上了名额", seated, $"({server.Snapshot()})");
                bool killed = seated && await CloseAfterAdvancingAsync(server, clock, TimeSpan.FromMilliseconds(200))
                    .ConfigureAwait(false);
                Check("[42] 半包停住的连接被服务端断开", killed, $"({server.Snapshot()})");

                bool noticed;
                lock (notices) noticed = notices.Any(n => n.Contains("半包停留超过"));
                Check("[42] 半包断开原因对运维可见", noticed, $"({string.Join(" | ", notices)})");

                // 告警里的字节数必须是真的半包大小（这里有 6 字节进了拆包器缓冲）。
                // 旧代码印的是 session.QueuedBytes（已入队的完整帧），半包时恒为 0——
                // 运维看到「缓冲区 0 字节」就分不清是半包还是空闲（S0-4 的注释/口径不一致）。
                bool counted;
                lock (notices) counted = notices.Any(n => n.Contains("已收到 6 字节"));
                Check("[42] 半包告警带上了真实半包字节数（不是已入队的队列字节）", counted,
                    $"({string.Join(" | ", notices)})");
            }

        }
        finally { await server.DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>
    /// 慢但一路推进的发送方：每片都让「最近收到字节」往前走。
    ///
    /// 一帧切 10 片、每片之间只推 50ms 时钟：累计超过 400ms 靠的是片数，
    /// 不是每片停多久——所以是「慢」不是「卡」。把这两件事混成一条判据，
    /// 移动网络下的慢客户端就全被误杀。
    ///
    /// 独立一个服务实例是为了不能把上一段那条真的半包告警当成自己的（共一个 notices 列表就会这样）。
    /// </summary>
    private static async Task SlowSenderAsync()
    {
        var clock = new ManualClock();
        var notices = new List<string>();
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var server = new ServerHost(transport, new ServerOptions
        {
            MaxConnections = 1,
            UnauthenticatedTimeout = TimeSpan.Zero,
            PartialFrameTimeout = TimeSpan.FromMilliseconds(400),
            IdleTimeout = TimeSpan.Zero,
            ConnectionSweepInterval = TimeSpan.FromSeconds(10),
            Clock = clock,
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, actorClock) => new PlayerActor(
                id, new InMemoryStateRepository<PlayerState>(), actorClock),
        });
        server.Error += _ => { };
        if (server.Actors is not null) server.Actors.ActorError += (_, _) => { };
        server.Notice += text => { lock (notices) notices.Add(text); };
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);
        try
        {
            int port = transport.BoundPort;
            using (var client = new FrameClient(port))
            {
                await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("slow-sender"))).ConfigureAwait(false);
                await client.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "slow login")
                    .ConfigureAwait(false);

                var wire = MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 4, IdemKey = "slow-1" });
                int chunk = Math.Max(1, wire.Length / 10);
                for (int offset = 0; offset < wire.Length; offset += chunk)
                {
                    await client.SendAsync(wire.AsSpan(offset, Math.Min(chunk, wire.Length - offset)).ToArray())
                        .ConfigureAwait(false);
                    if (offset + chunk < wire.Length)
                    {
                        // 50ms 是窗口的 1/8：要真被误杀，得连续 8 片都投递不上。
                        await Task.Delay(30).ConfigureAwait(false);
                        clock.Advance(TimeSpan.FromMilliseconds(50));
                        server.SweepDeadlines();
                    }
                }
                var reply = await client.WaitForAsync(
                    f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 2, "slow sender reply")
                    .ConfigureAwait(false);
                CheckEq("[42] 每片都推进的慢发送方不被判为半包",
                    AddCoinsRes.Parser.ParseFrom(reply.Payload.ToArray()).Coins, 4L);
                bool falsePositive;
                lock (notices) falsePositive = notices.Any(n => n.Contains("半包停留超过"));
                Check("[42] 慢发送方没有触发半包告警", !falsePositive, $"({string.Join(" | ", notices)})");
            }
        }
        finally { await server.DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>
    /// 等服务端的一个事实出现（如在线数变 0）。这是「最终会」而不是「多久之内会」：
    /// 超时返回 false，由判据去报，不在这里抛——抛出去会把失败伪装成崩溃。
    /// </summary>
    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(10).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>
    /// 推时钟 + 显式扫描，直到服务端把连接摘掉。
    /// 分轮推进是因为「客户端发的字节何时到服务端」观察不到：一轮没到就再推一轮，
    /// 而每轮只前进 step，所以判据仍然是「停顿多久」，不是「等了多少轮」。
    /// </summary>
    private static async Task<bool> CloseAfterAdvancingAsync(
        ServerHost server, ManualClock clock, TimeSpan step, int rounds = 10)
    {
        for (int i = 0; i < rounds; i++)
        {
            clock.Advance(step);
            server.SweepDeadlines();
            if (await WaitUntilAsync(() => server.Snapshot().Connections == 0, 300).ConfigureAwait(false))
                return true;
            await Task.Delay(15).ConfigureAwait(false); // 给还没到的字节一个到达的机会
        }
        return false;
    }

    /// <summary>等对端发 FIN：读到 0 字节就是关了；读到超时说明服务端只摘了表。</summary>
    private static async Task<bool> ReadEofAsync(NetworkStream stream, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var buffer = new byte[64];
        try
        {
            return await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false) == 0;
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return true; } // 对端 reset 也算断了
    }

    /// <summary>
    /// 把「下一条未认证帧」按在中间件里，模拟 handler 还在跑：登录里有真 PBKDF2，
    /// 用它来等「大概这时候还没算完」就是在赌机器负载——这里把时序变成确定的事实。
    /// </summary>
    private sealed class LoginGate : IMessageMiddleware
    {
        private readonly object _lock = new();
        private TaskCompletionSource? _release;
        private TaskCompletionSource? _entered;

        /// <summary>拦住下一条未认证帧；返回的 Task 在该帧进入中间件时完成。</summary>
        public Task Arm()
        {
            lock (_lock)
            {
                _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _entered.Task;
            }
        }

        public void Release()
        {
            TaskCompletionSource? release;
            lock (_lock) { release = _release; _release = null; }
            release?.TrySetResult();
        }

        public async ValueTask InvokeAsync(
            Session session, MessageContext ctx, MessageDelegate next, CancellationToken ct)
        {
            if (!session.IsAuthenticated)
            {
                Task hold;
                TaskCompletionSource? entered;
                lock (_lock)
                {
                    hold = _release?.Task ?? Task.CompletedTask;
                    entered = _entered;
                }
                if (!hold.IsCompleted)
                {
                    entered?.TrySetResult();
                    await hold.WaitAsync(ct).ConfigureAwait(false);
                }
            }
            await next(session, ctx, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// [56] 重连风暴：一批客户端在同一瞬间发起登录，全部要能登进来。
    /// 未认证名额按百分比算、下限为 1 时，这台服务的名额就是 1：第二条连接的登录直接被拒。
    /// 而断网恢复、停服重启之后，几十个真客户端就是这么同时回来的——
    /// 拒绝看起来和「入口坏了」一模一样，客户端只会反复重试、越堵越死。
    /// </summary>
    private static async Task LoginStormAsync()
    {
        const int clients = 8;
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var notices = new List<string>();
        var server = new ServerHost(transport, new ServerOptions
        {
            // 总数足够：要看的是「未认证」那一档，不是 MaxConnections 本身
            MaxConnections = clients + 8,
            UnauthenticatedTimeout = TimeSpan.FromSeconds(30),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, clock) => new PlayerActor(
                id, new InMemoryStateRepository<PlayerState>(), clock),
        });
        server.Error += _ => { };
        if (server.Actors is not null) server.Actors.ActorError += (_, _) => { };
        server.Notice += text => { lock (notices) notices.Add(text); };
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);
        try
        {
            int port = transport.BoundPort;
            var connections = new List<FrameClient>();
            try
            {
                // 先全部连上（此刻全部是未认证），再同时登录：这才是风暴的形状。
                // 一条一条连、一条一条登是测不出来的——那时前一条已经认证完了。
                for (int i = 0; i < clients; i++) connections.Add(new FrameClient(port));

                var logins = new Task<bool>[connections.Count];
                for (int i = 0; i < connections.Count; i++)
                {
                    var conn = connections[i];
                    int n = i;
                    logins[i] = Task.Run(async () =>
                    {
                        try
                        {
                            await conn.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred($"storm-{n}"))).ConfigureAwait(false);
                            var res = await conn.WaitForAsync(
                                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "G2C_LoginResponse").ConfigureAwait(false);
                            return G2C_LoginResponse.Parser.ParseFrom(res.Payload.ToArray()).PlayerId != 0;
                        }
                        catch (Exception) { return false; }
                    });
                }
                var ok = await Task.WhenAll(logins).ConfigureAwait(false);
                Check($"[56] {clients} 条连接同时登录全部成功", ok.All(x => x),
                    $"({ok.Count(x => x)}/{clients})");
                bool rejected;
                lock (notices) rejected = notices.Any(n => n.Contains("未认证连接已达"));
                Check("[56] 没有连接因未认证名额被拒", !rejected, $"({string.Join(" | ", notices)})");
            }
            finally
            {
                foreach (var conn in connections) conn.Dispose();
            }
        }
        finally { await server.DisposeAsync().ConfigureAwait(false); }
    }
}
