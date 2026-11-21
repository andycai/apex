using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Google.Protobuf;
using NexTs.Actors;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Persistence;
using NexTs.Persistence.Mongo;
using NexTs.Protocol;
using NexTs.Routing;
using NexTs.Security;
using NexTs.Rpc;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Time;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

internal static class Program
{
    internal static int _failures;

    /// <summary>演示用的签名令牌。真实部署里密钥来自 KMS/环境变量，重启即换。</summary>
    private static readonly SignedToken Tokens = SignedToken.CreateRandom();

    /// <summary>替某个账号签一张票——只有能调它的人（登录服）才能发身份。</summary>
    private static LoginReq Cred(string account, TimeSpan? ttl = null)
        => new()
        {
            Account = account,
            Token = Tokens.Issue(DemoUids.Of(account), DateTimeOffset.UtcNow.Add(ttl ?? TimeSpan.FromMinutes(10))),
        };

    /// <summary>
    /// 自测的判据在这里：每条检查独立打印 PASS/FAIL，末位有失败就返回非 0。
    /// 没有它时脚本永远 exit 0，改坏任何一项都不会变红，"我跑过了"等于没跑。
    /// </summary>
    internal static void Check(string label, bool ok, string detail = "")
    {
        Console.WriteLine(ok ? $"  PASS {label}" : $"  FAIL {label} {detail}");
        if (!ok) _failures++;
    }

    internal static void CheckEq<T>(string label, T actual, T expected)
        => Check(label, EqualityComparer<T>.Default.Equals(actual, expected),
            $"(预期 {expected}，实际 {actual})");

    private static async Task<int> Main(string[] args)
    {
        // 先读参数：仓储探针是另一套判据，不能把主自测的表头混进它的输出
        string? mongo = null;
        string? mongoProbe = null;
        string? probeDb = null;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--mongo") mongo = args[i + 1];
            if (args[i] == "--mongo-probe") mongoProbe = args[i + 1];
            if (args[i] == "--mongo-probe-db") probeDb = args[i + 1];
        }

        // 仓储探针要真 mongod，所以与主自测分开跑；这条分支跑完直接返回，不建 transport
        if (mongoProbe is not null)
        {
            await MongoProbe.RunAsync(mongoProbe, probeDb).ConfigureAwait(false);
            Console.WriteLine(_failures == 0 ? "== 仓储实测通过 ==" : $"== 仓储实测失败：{_failures} 项 ==");
            return _failures == 0 ? 0 : 1;
        }

        Console.WriteLine("== NexTs v3 自测 ==");

        // [0] 契约自检：全部由 proto 注释 @kind / @resp 编译期推导，不是手写常量
        CheckEq("[0] ResponseOf(LoginReq)", MsgMeta.ResponseOf(MsgIds.LoginReq), MsgIds.LoginResp);
        CheckEq("[0] KindOf(ChatPush)", MsgMeta.KindOf(MsgIds.ChatPush), MessageKind.Push);
        CheckEq("[0] KindOf(BroadcastNotify)", MsgMeta.KindOf(MsgIds.BroadcastNotify), MessageKind.Notify);

        // 默认零外部依赖；传 --mongo mongodb://localhost:27017 切到 MongoDB
        IStateRepository<PlayerState> repository = mongo is null
            ? new InMemoryStateRepository<PlayerState>()
            : MongoStateRepository<PlayerState>.Create(new MongoOptions { ConnectionString = mongo });
        Console.WriteLine($"storage = {(mongo is null ? "InMemory" : "MongoDB")}");

        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        // accept 失败不是断链：循环会退避重试，但必须留痕，否则端口在听、没人接连接也看不出来
        transport.AcceptError += ex => Console.WriteLine($"[accept-error] {ex.GetType().Name}: {ex.Message}");
        var options = new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            ActorFactory = (id, clock) => new PlayerActor(id, repository, clock, TimeSpan.FromMilliseconds(200)),
            ActorIdleTimeout = TimeSpan.FromSeconds(30),
            AnonymousMsgIds = new[] { MsgIds.LoginReq },
        };
        var server = new ServerHost(transport, options);
        // 凭据校验器由宿主注入：handler 只认「令牌里的 uid」，不认客户端自报的账号
        LoginHandler.VerifyCredential = Tokens.Verify;

        server.Error += ex => Console.WriteLine($"[error] {ex.GetType().Name}: {ex.Message}");
        if (server.Actors is not null)
            server.Actors.ActorError += (id, ex) => Console.WriteLine($"[actor-error] {id}: {ex.Message}");

        // ① protobuf 解析器：生成器产出的全量显式注册表（AOT 侧，无反射）
        server.Serializers.RegisterAll();
        // ② handler：生成器产出的显式 new 表，替代 Assembly.GetTypes() 扫描
        server.Router.RegisterGenerated();
        // ③ 中间件 + 热更模块：生成器产出的显式模块实例列表，替代 Activator.CreateInstance
        server.Middlewares.Add(new LoggingMiddleware());
        server.HotReload.LoadModules(HotReloadModules.CreateAll());

        await server.StartAsync().ConfigureAwait(false);
        Console.WriteLine($"listening 127.0.0.1:{transport.BoundPort}");

        const string account = "tom";
        long uid = 0;
        using (var c1 = new FrameClient(transport.BoundPort))
        {
            // ── 粘包：LoginReq + Heartbeat 一次写入 ──
            var login = MakeProto(MsgIds.LoginReq, 1,
                Cred(account));
            var hb = FrameCodec.ToArray(
                new Frame(FrameFlags.Heartbeat, 0, 0, ReadOnlyMemory<byte>.Empty));
            await c1.SendAsync(Concat(login, hb)).ConfigureAwait(false);

            var loginResp = await c1.WaitForAsync(
                f => f.MsgId == MsgIds.LoginResp && f.RequestId == 1, "LoginResp").ConfigureAwait(false);
            var lr = LoginResp.Parser.ParseFrom(loginResp.Payload.ToArray());
            uid = lr.Uid;
            CheckEq("[1] 粘包 LoginResp.Code", lr.Code, 0);
            Check("[1] 粘包 LoginResp.Uid 非 0", uid != 0, $"(实际 {uid})");

            await c1.WaitForAsync(f => f.IsHeartbeat, "Heartbeat pong").ConfigureAwait(false);
            Check("[1] 心跳 pong 收到", true);

            // ── 半包：第二条请求拆成两段发 ──
            var login2 = MakeProto(MsgIds.LoginReq, 2,
                Cred(account));
            await c1.SendAsync(login2.AsMemory(0, 5).ToArray()).ConfigureAwait(false);
            await Task.Delay(30).ConfigureAwait(false);
            await c1.SendAsync(login2.AsMemory(5).ToArray()).ConfigureAwait(false);
            await c1.WaitForAsync(
                f => f.MsgId == MsgIds.LoginResp && f.RequestId == 2, "半包 LoginResp").ConfigureAwait(false);
            Check("[2] 半包拆帧正常", true);

            // ── 推送：@kind notify 不回包，服务端按 uid 推 @kind push 消息 ──
            await c1.SendAsync(MakeProto(MsgIds.BroadcastNotify, 0,
                new BroadcastNotify { Text = "hello" })).ConfigureAwait(false);
            var push = await c1.WaitForAsync(f => f.MsgId == MsgIds.ChatPush, "ChatPush").ConfigureAwait(false);
            var chat = ChatPush.Parser.ParseFrom(push.Payload.ToArray());
            CheckEq("[3] 推送 text", chat.Text, "hello");
            CheckEq("[3] 推送 fromUid", chat.FromUid, uid);
        } // c1 断开 -> OnDisconnected 按引用解绑

        // ── 3 条连接并发写同一 uid，共 10 次 +1 ──
        // 单连接内消息本来就是串行的，只有多连接才能真正压到「同一 Actor 邮箱串行」
        var burstClients = new List<FrameClient>();
        try
        {
            for (int k = 0; k < 3; k++)
            {
                var client = new FrameClient(transport.BoundPort);
                await client.SendAsync(MakeProto(MsgIds.LoginReq, 300 + k,
                    Cred(account))).ConfigureAwait(false);
                await client.WaitForAsync(
                    f => f.MsgId == MsgIds.LoginResp && f.RequestId == 300 + k, "burst login")
                    .ConfigureAwait(false);
                burstClients.Add(client);
            }

            int[] counts = { 4, 3, 3 };
            int nextReqId = 100;
            var collectTasks = new List<Task<long>>();
            for (int k = 0; k < burstClients.Count; k++)
            {
                var parts = new List<byte[]>();
                for (int j = 0; j < counts[k]; j++)
                    parts.Add(MakeProto(MsgIds.AddCoinsReq, nextReqId++,
                        new AddCoinsReq { Delta = 1 }));
                await burstClients[k].SendAsync(Concat(parts.ToArray())).ConfigureAwait(false);
                collectTasks.Add(CollectMaxCoinsAsync(burstClients[k], counts[k]));
            }
            long maxCoins = (await Task.WhenAll(collectTasks).ConfigureAwait(false)).Max();
            CheckEq("[4] 3 连接并发 10 次 +1 => coins", maxCoins, 10L);
        }
        finally
        {
            foreach (var client in burstClients) client.Dispose();
        }

        await Task.Delay(100).ConfigureAwait(false);

        // ── 断线重连：新连接登录同账号，Actor 状态还在 ──
        using (var c2 = new FrameClient(transport.BoundPort))
        {
            await c2.SendAsync(MakeProto(MsgIds.LoginReq, 3,
                Cred(account))).ConfigureAwait(false);
            await c2.WaitForAsync(f => f.MsgId == MsgIds.LoginResp && f.RequestId == 3, "重连 LoginResp")
                .ConfigureAwait(false);
            var after = await QueryCoinsAsync(c2, uid, 201).ConfigureAwait(false);
            CheckEq("[5] 重连后 coins", after, 10L);

            // ── 强制回收全部 Actor：flush -> 移除 -> 再查时从仓储重新加载 ──
            await server.Actors!.StopAllAsync().ConfigureAwait(false);
            var reloaded = await QueryCoinsAsync(c2, uid, 202).ConfigureAwait(false);
            CheckEq("[6] Actor 回收重建后 coins", reloaded, 10L);

            // ── 热更模块（Json 序列化，与 proto 消息共存于同一张路由表）──
            var hot = FrameCodec.ToArray(new Frame(
                MsgMeta.DefaultFlags(MsgIds.HotPing), MsgIds.HotPing, 9,
                JsonSerializer.SerializeToUtf8Bytes(new HotPing { Value = 5 })));
            await c2.SendAsync(hot).ConfigureAwait(false);
            var hotPong = await c2.WaitForAsync(f => f.MsgId == MsgIds.HotPong, "HotPong").ConfigureAwait(false);
            CheckEq("[7] 热更模块响应 reqId", hotPong.RequestId, 9);
            CheckEq("[7] 热更模块响应 MsgId", hotPong.MsgId, MsgIds.HotPong);
            server.HotReload.Unload("demo.battle.v1");
        }

        // ── RPC 超时单测 ──
        using (var rpc = new RpcManager())
        {
            int reqId = rpc.NextRequestId();
            var waiting = rpc.Register(reqId, TimeSpan.FromMilliseconds(60), CancellationToken.None);
            bool timedOut = false;
            try { await waiting.ConfigureAwait(false); }
            catch (TimeoutException) { timedOut = true; }
            Check("[8] RPC 超时生效", timedOut, "(等待超时却拿到了正常结果)");
        }

        // ── 激活失败：必须当场失败，而不是让调用方等到 Ask 超时 ──
        {
            var actor = new PlayerActor(
                ActorId.Player(-1), new BrokenRepository(), SystemClock.Instance, TimeSpan.FromSeconds(30));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Exception? caught = null;
            try
            {
                await actor.AskAsync<ProfileDto>(new GetProfile(), TimeSpan.FromSeconds(3), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) { caught = ex; }
            sw.Stop();
            Check("[10] 激活失败不挂到超时",
                caught is not null && caught is not TimeoutException && sw.ElapsedMilliseconds < 1000,
                $"(耗时 {sw.ElapsedMilliseconds}ms，异常={caught?.GetType().Name ?? "无"})");

            // Tell 是没返回值的那一半：原来它一直「成功」，消息进了一个没人读的邮箱
            Exception? tellError = null;
            try { await actor.TellAsync(new GetProfile(), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { tellError = ex; }
            Check("[10] 激活失败的 Actor 不接受 Tell", tellError is not null,
                "(Tell 静默成功 = 消息进了没人读的邮箱)");
            await actor.StopAsync().ConfigureAwait(false);

            // 容器必须把这个废实例换掉，否则这个 uid 从此再也用不了
            var retryRepo = new BrokenRepository();
            await using var retryActors = new ActorSystem(
                (id, clock) => new PlayerActor(id, retryRepo, clock, TimeSpan.FromSeconds(30)),
                TimeSpan.FromSeconds(30));
            var key = ActorId.Player(-2);
            try { await retryActors.AskAsync<ProfileDto>(key, new GetProfile(), TimeSpan.FromSeconds(2),
                CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
            Check("[10] 激活失败后容器淘汰该实例，可重试", retryActors.Count == 0,
                $"(容器里还剩 {retryActors.Count} 个)");
        }

        // ── 响应 MsgId 校验：类型不对的响应不能提前完成别人的调用 ──
        using (var rpc = new RpcManager())
        {
            int reqId = rpc.NextRequestId();
            var waiting = rpc.Register(reqId, TimeSpan.FromMilliseconds(150), CancellationToken.None,
                expectedMsgId: MsgIds.AddCoinsResp);
            bool rejected = false;
            try { rpc.TryComplete(reqId, MsgIds.LoginResp, new object()); }
            catch (RpcProtocolException) { rejected = true; }
            bool stillWaits = false;
            try { await waiting.ConfigureAwait(false); }
            catch (TimeoutException) { stillWaits = true; }
            Check("[11] 错 MsgId 的响应不能完成挂起调用", rejected && stillWaits,
                $"(拒绝={rejected}，仍等到超时={stillWaits})");

            int okId = rpc.NextRequestId();
            var ok = rpc.Register(okId, TimeSpan.FromSeconds(2), CancellationToken.None,
                expectedMsgId: MsgIds.AddCoinsResp);
            rpc.TryComplete(okId, MsgIds.AddCoinsResp, "done");
            CheckEq("[11] 正确 MsgId 的响应正常完成", (string?)await ok.ConfigureAwait(false), "done");
        }

        // ── 停服排空：handler 在途时停服，已接的写入不能丢 ──
        {
            var drainRepo = new InMemoryStateRepository<PlayerState>();
            var drainTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            var drainServer = new ServerHost(drainTransport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(5),
                AnonymousMsgIds = new[] { MsgIds.LoginReq },
                ActorFactory = (id, clock) => new PlayerActor(id, drainRepo, clock, TimeSpan.FromMilliseconds(100)),
            });
            drainServer.Serializers.RegisterAll();
            drainServer.Router.RegisterGenerated();
            // 只拖慢 AddCoins：制造「帧已经到了、handler 还在跑」的窗口
            var slow = new SlowMiddleware(MsgIds.AddCoinsReq, TimeSpan.FromMilliseconds(300));
            drainServer.Middlewares.Add(slow);
            await drainServer.StartAsync().ConfigureAwait(false);

            using (var drainClient = new FrameClient(drainTransport.BoundPort))
            {
                long duid = DemoUids.Of("drain");
                await drainClient.SendAsync(MakeProto(MsgIds.LoginReq, 901, Cred("drain")))
                    .ConfigureAwait(false);
                await drainClient.WaitForAsync(
                    f => f.MsgId == MsgIds.LoginResp && f.RequestId == 901, "LoginResp").ConfigureAwait(false);

                await drainClient.SendAsync(MakeProto(MsgIds.AddCoinsReq, 902, new AddCoinsReq { Delta = 5 }))
                    .ConfigureAwait(false);
                // 等中间件自己报告「AddCoins 已进入 handler」，不赌墙钟：
                // 上一版用 Task.Delay(120) 赶窗口，帧还没被读线程取走就停服，
                // 3 次里红 2 次。
                await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await drainServer.StopAsync().ConfigureAwait(false);

                var persisted = await drainRepo.LoadAsync(StateKey.Of(ActorId.Player(duid)), CancellationToken.None)
                    .ConfigureAwait(false);
                CheckEq("[12] 停服排空：在途写入已落库", persisted?.State.Coins, 5L);
            }
            await drainServer.DisposeAsync().ConfigureAwait(false);
        }

        // ── 慢消费者：入站队列写满必须断它自己，且把连接名额与 uid 绑定的账目还回去 ──
        {
            var slowTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            var slowErrors = new List<string>();
            var slowServer = new ServerHost(slowTransport, new ServerOptions
            {
                MaxConnections = 1,
                InboundQueueCapacity = 1,
                RpcTimeout = TimeSpan.FromSeconds(2),
                AnonymousMsgIds = new[] { MsgIds.LoginReq },
                ActorFactory = (id2, clock) => new PlayerActor(id2, new InMemoryStateRepository<PlayerState>(), clock),
            });
            slowServer.Error += ex => { lock (slowErrors) slowErrors.Add(ex.Message); };
            // 慢消费者是预期内的拒绝，走 Notice 通道（Error 只留内部异常）
            slowServer.Notice += text => { lock (slowErrors) slowErrors.Add(text); };
            slowServer.Serializers.RegisterAll();
            slowServer.Router.RegisterGenerated();
            slowServer.Middlewares.Add(new SlowMiddleware(MsgIds.AddCoinsReq, TimeSpan.FromMilliseconds(300)));
            await slowServer.StartAsync().ConfigureAwait(false);

            long floodUid;
            FrameClient? flooder = null;
            try
            {
                flooder = new FrameClient(slowTransport.BoundPort);
                await flooder.SendAsync(MakeProto(MsgIds.LoginReq, 21, Cred("flood")))
                    .ConfigureAwait(false);
                await flooder.WaitForAsync(f => f.MsgId == MsgIds.LoginResp && f.RequestId == 21, "flood login")
                    .ConfigureAwait(false);
                floodUid = DemoUids.Of("flood");
                lock (slowErrors)
                    Check("[15] 登录后 uid 已绑定", slowServer.Players.Count == 1,
                        $"(Players={slowServer.Players.Count})");

                // 不读响应，一口气灌 60 帧：容量 1 + 300ms 的 handler 必然溢出。
                // 服务端可能在写完之前就按预期断开，那一下写会抛 Broken pipe——
                // 那是本用例想看到的结果，不是失败；不包起来就是未捕获异常把整个自测 abort。
                bool closedDuringFlood = false;
                try
                {
                    for (int i = 0; i < 60; i++)
                        await flooder.SendAsync(MakeProto(MsgIds.AddCoinsReq, 100 + i, new AddCoinsReq { Delta = 1 }))
                            .ConfigureAwait(false);
                }
                catch (IOException) { closedDuringFlood = true; }
                catch (SocketException) { closedDuringFlood = true; }

            // 溢出后在 5s 内应报出慢消费者；不等它判定就无法区分「还没处理」与「永远不会处理」
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                lock (slowErrors) if (slowErrors.Any(e => e.Contains("慢消费者"))) break;
                await Task.Delay(50).ConfigureAwait(false);
            }
            bool overflowed;
            lock (slowErrors) overflowed = slowErrors.Any(e => e.Contains("慢消费者"));
            Check("[15] 入站队列写满判定为慢消费者并报错", overflowed,
                $"({string.Join(" | ", slowErrors)})");

            // 报错但不断链 = 客户端留在一个永远没人读的半死连接上。服务端必须主动关掉它。
            // 灌包中途已被断开也算「已关闭」：同一个事实的早到版本。
            bool closedByServer = closedDuringFlood;
            if (!closedByServer)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    // 必须读到 EOF，不能只读一帧：灌包期间服务端已经回了若干响应，
                    // 第一帧一定是数据帧——读一帧就下结论会让这条检查假红。
                    while (true) await flooder.ReadAsync(cts.Token).ConfigureAwait(false);
                }
                catch (EndOfStreamException) { closedByServer = true; }
                catch (IOException) { closedByServer = true; }
                catch (SocketException) { closedByServer = true; }
                catch (OperationCanceledException) { }  // 3s 内没读到 EOF：连接还在
            }
            Check("[15] 慢消费者连接被服务端关闭", closedByServer, "(客户端仍可读 = 半死连接)");
            flooder.Dispose();
            flooder = null;

            // 断链账目必须还回去：连接名额不还，服务器从此拒掉所有新连接；
            // uid 不解绑，注册表里留着一个永远不会断的会话
            var reclaimDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < reclaimDeadline && (slowServer.Players.Count > 0))
                await Task.Delay(50).ConfigureAwait(false);
            Check("[15] 慢消费者断开后解绑 uid", slowServer.Players.Count == 0,
                $"(Players={slowServer.Players.Count}，uid={floodUid})");

            using (var next = new FrameClient(slowTransport.BoundPort))
            {
                bool rejoined = true;
                try
                {
                    await next.SendAsync(MakeProto(MsgIds.LoginReq, 22, Cred("next")))
                        .ConfigureAwait(false);
                    await next.WaitForAsync(f => f.MsgId == MsgIds.LoginResp && f.RequestId == 22, "next login")
                        .ConfigureAwait(false);
                }
                catch (Exception) { rejoined = false; }
                Check("[15] 慢消费者断开后连接名额已归还", rejoined,
                    "(MaxConnections=1，名额没还就会一直拒连)");
            }
            await slowServer.DisposeAsync().ConfigureAwait(false);
            }
            finally { flooder?.Dispose(); }
        }

        // ── 邮箱背压：容量 2 + 慢 handler，8 个并发 Tell 必须全部送达，不丢也不炸 ──
        {
            var bpRepo = new InMemoryStateRepository<PlayerState>();
            await using var actors = new ActorSystem(
                // 容量 2 是自测的重点：默认 4096 的话这条检查永远碰不到边界
                (id, clock) => new SlowActor(id, bpRepo, clock, TimeSpan.FromMilliseconds(100), mailboxCapacity: 2),
                TimeSpan.FromSeconds(30));
            var id = ActorId.Player(DemoUids.Of("mailbox"));
            var tells = Enumerable.Range(0, 8)
                .Select(_ => actors.TellAsync(id, new AddCoins(1), CancellationToken.None).AsTask())
                .ToArray();
            Exception? tellError = null;
            try { await Task.WhenAll(tells).ConfigureAwait(false); }
            catch (Exception ex) { tellError = ex; }
            var coins = await actors.AskAsync<CoinsDto>(id, new AddCoins(0), TimeSpan.FromSeconds(10),
                CancellationToken.None).ConfigureAwait(false);
            Check("[13] 邮箱满时 Tell 等而不是丢/炸", tellError is null,
                $"({tellError?.GetType().Name}: {tellError?.Message})");
            CheckEq("[13] 8 次 +1 全部落到 State", coins.Coins, 8L);
        }

        // ── 连接上限：超过 MaxConnections 当场拒连，已连上的不受影响 ──
        {
            var capTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            var capErrors = new List<string>();
            var capServer = new ServerHost(capTransport, new ServerOptions
            {
                MaxConnections = 1,
                RpcTimeout = TimeSpan.FromSeconds(2),
                AnonymousMsgIds = new[] { MsgIds.LoginReq },
                ActorFactory = (id2, clock) => new PlayerActor(id2, new InMemoryStateRepository<PlayerState>(), clock),
            });
            capServer.Error += ex => { lock (capErrors) capErrors.Add(ex.Message); };
            capServer.Notice += text => { lock (capErrors) capErrors.Add(text); };
            capServer.Serializers.RegisterAll();
            capServer.Router.RegisterGenerated();
            await capServer.StartAsync().ConfigureAwait(false);

            using (var first = new FrameClient(capTransport.BoundPort))
            {
                await first.SendAsync(MakeProto(MsgIds.LoginReq, 11, Cred("cap1")))
                    .ConfigureAwait(false);
                await first.WaitForAsync(
                    f => f.MsgId == MsgIds.LoginResp && f.RequestId == 11, "cap login").ConfigureAwait(false);

                using (var second = new FrameClient(capTransport.BoundPort))
                {
                    bool rejected = false;
                    try
                    {
                        await second.SendAsync(MakeProto(MsgIds.LoginReq, 12, Cred("cap2")))
                            .ConfigureAwait(false);
                        await second.WaitForAsync(
                            f => f.MsgId == MsgIds.LoginResp && f.RequestId == 12, "cap2 login")
                            .ConfigureAwait(false);
                    }
                    catch (Exception) { rejected = true; }
                    lock (capErrors)
                        Check("[14] 超过 MaxConnections 的连接被拒", rejected && capErrors.Any(e => e.Contains("连接数已达上限")),
                            $"(被断开={rejected}，报错={string.Join(" | ", capErrors)})");
                }

                // 拒连不能影响已有的连接
                await first.SendAsync(MakeProto(MsgIds.LoginReq, 13,
                    Cred("cap1"))).ConfigureAwait(false);
                await first.WaitForAsync(f => f.MsgId == MsgIds.LoginResp && f.RequestId == 13, "cap still alive")
                    .ConfigureAwait(false);
                Check("[14] 拒连不影响已连上的连接", true);
            }
            await capServer.DisposeAsync().ConfigureAwait(false);
        }

        // ── [19] 单连接刷消息必须被限速，而不是把 Actor/数据库打满 ──
        {
            var rateTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            var rateServer = new ServerHost(rateTransport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(2),
                AnonymousMsgIds = new[] { MsgIds.LoginReq },
                MessagesPerSecondPerConnection = 2,
                MessageBurst = 2,
                ActorFactory = (id2, clock) => new PlayerActor(id2, new InMemoryStateRepository<PlayerState>(), clock),
            });
            rateServer.Serializers.RegisterAll();
            rateServer.Router.RegisterGenerated();
            await rateServer.StartAsync().ConfigureAwait(false);

            using (var spam = new FrameClient(rateTransport.BoundPort))
            {
                // 登录本身也吃一个令牌（桶容量 2）
                await spam.SendAsync(MakeProto(MsgIds.LoginReq, 50, Cred("spam"))).ConfigureAwait(false);
                await spam.WaitForAsync(
                    f => f.MsgId == MsgIds.LoginResp && f.RequestId == 50, "rate login").ConfigureAwait(false);

                int throttled = 0, answered = 0;
                for (int i = 0; i < 8; i++)
                {
                    int reqId = 51 + i;
                    await spam.SendAsync(MakeProto(MsgIds.GetProfileReq, reqId, new GetProfileReq()))
                        .ConfigureAwait(false);
                    var resp = await TryWaitForAsync(spam, f => f.RequestId == reqId).ConfigureAwait(false);
                    if (resp is null) continue;
                    answered++;
                    if ((resp.Value.Flags & FrameFlags.Error) != 0 &&
                        ErrorPayload.Decode(resp.Value.Payload.Span).Code == ErrorCodes.RateLimited)
                        throttled++;
                }

                Check("[19] 突发消息被限速（回 429）", throttled > 0, $"(throttled={throttled}, answered={answered})");
                Check("[19] 每个请求都有回应，不是直接吞掉", answered == 8, $"(answered={answered}/8)");

                // 限速是令牌桶不是封号：等额度恢复后必须能正常用，否则就是把正常玩家也打死
                await Task.Delay(1200).ConfigureAwait(false);
                await spam.SendAsync(MakeProto(MsgIds.GetProfileReq, 60, new GetProfileReq()))
                    .ConfigureAwait(false);
                var recovered = await TryWaitForAsync(spam, f => f.RequestId == 60).ConfigureAwait(false);
                Check("[19] 额度恢复后连接可正常使用",
                    recovered is not null && (recovered.Value.Flags & FrameFlags.Error) == 0,
                    recovered is null ? "(没回应)" : $"(flags={recovered.Value.Flags})");
            }
            await rateServer.DisposeAsync().ConfigureAwait(false);
        }

        // ── [20] 客户端超时重发同一条请求，业务只能生效一次 ──
        {
            // 同一个 (uid, MsgId, RequestId) 发两遍：第二次必须拿到第一次的响应字节，
            // 而不是再执行一次。移动端「没收到响应就重发」是常态，缺这一层就是加两次币。
            async Task<long> ReplayCoins(TimeSpan window, bool sameRequestId)
            {
                var dupTransport = new TcpServerTransport(IPAddress.Loopback, 0);
                var dupRepo = new InMemoryStateRepository<PlayerState>();
                var dupServer = new ServerHost(dupTransport, new ServerOptions
                {
                    RpcTimeout = TimeSpan.FromSeconds(2),
                    AnonymousMsgIds = new[] { MsgIds.LoginReq },
                    RequestDeduplicationWindow = window,
                    ActorFactory = (id3, clock) => new PlayerActor(id3, dupRepo, clock, TimeSpan.FromMilliseconds(60)),
                });
                dupServer.Serializers.RegisterAll();
                dupServer.Router.RegisterGenerated();
                await dupServer.StartAsync().ConfigureAwait(false);

                long replayUid;
                using (var dup = new FrameClient(dupTransport.BoundPort))
                {
                    await dup.SendAsync(MakeProto(MsgIds.LoginReq, 70, Cred("replay"))).ConfigureAwait(false);
                    var login = await dup.WaitForAsync(
                        f => f.MsgId == MsgIds.LoginResp && f.RequestId == 70, "replay login").ConfigureAwait(false);
                    replayUid = LoginResp.Parser.ParseFrom(login.Payload.ToArray()).Uid;

                    var payload = new AddCoinsReq { Delta = 1 };
                    await dup.SendAsync(MakeProto(MsgIds.AddCoinsReq, 71, payload)).ConfigureAwait(false);
                    var first = await dup.WaitForAsync(f => f.RequestId == 71, "first add").ConfigureAwait(false);

                    // 重发：RequestId 相同 = 同一次请求；换一个号才是另一次请求
                    int secondReqId = sameRequestId ? 71 : 72;
                    await dup.SendAsync(MakeProto(MsgIds.AddCoinsReq, secondReqId, payload)).ConfigureAwait(false);
                    var second = await dup.WaitForAsync(
                        f => f.RequestId == secondReqId && f.MsgId == MsgIds.AddCoinsResp, "second add").ConfigureAwait(false);

                    // 只有去重开着时「两次响应相同」才成立；关掉去重那条是负向对照
                    if (sameRequestId && window > TimeSpan.Zero)
                        Check("[20] 重发拿到的是第一次的响应字节",
                            first.Payload.Span.SequenceEqual(second.Payload.Span),
                            $"(first={AddCoinsResp.Parser.ParseFrom(first.Payload.ToArray()).Coins}, " +
                            $"second={AddCoinsResp.Parser.ParseFrom(second.Payload.ToArray()).Coins})");
                }
                await dupServer.DisposeAsync().ConfigureAwait(false);
                await Task.Delay(150).ConfigureAwait(false); // 等最后一次落库
                var final = await dupRepo.LoadAsync(StateKey.Of(ActorId.Player(replayUid)), CancellationToken.None).ConfigureAwait(false);
                return final?.State.Coins ?? -1;
            }

            // 去重开着：两次重发只加一次
            CheckEq("[20] 重发同一条请求只执行一次", await ReplayCoins(TimeSpan.FromMinutes(2), true).ConfigureAwait(false), 1L);
            // 换个 RequestId：是新请求，必须真的执行——去重不能把正常重复操作也吞掉
            CheckEq("[20] 换 RequestId 是另一次请求", await ReplayCoins(TimeSpan.FromMinutes(2), false).ConfigureAwait(false), 2L);
            // 关掉去重：同一请求会执行两遍（证明这条检查本身是有牙的）
            CheckEq("[20] 关掉去重后重发会执行两次", await ReplayCoins(TimeSpan.Zero, true).ConfigureAwait(false), 2L);
        }

        // ── [25] 令牌的三个边界：宽限期、有效期上限、密钥强度 ──
        {
            var now = DateTimeOffset.UtcNow;

            // 宽限期只该覆盖时钟漂移，不该是「过期后还能用一分钟」
            CheckEq("[25] 过期 30 秒的令牌被拒",
                Tokens.Verify(Tokens.Issue(101, now.AddSeconds(-30))), 0L);
            CheckEq("[25] 刚过期 3 秒仍在宽限内",
                Tokens.Verify(Tokens.Issue(102, now.AddSeconds(-3))), 102L);

            // 有效期上限：签不出「永不过期」的令牌
            Exception? tooLong = null;
            try { Tokens.Issue(103, now.AddYears(100)); }
            catch (Exception ex) { tooLong = ex; }
            Check("[25] 有效期超过上限时拒绝签发", tooLong is ArgumentOutOfRangeException,
                $"({tooLong?.GetType().Name ?? "没拒绝"})");

            // 弱密钥：16 字节能算出 HMAC，但强度不够，构造时就该拒绝
            Exception? weakKey = null;
            try { _ = new SignedToken(new byte[16]); }
            catch (Exception ex) { weakKey = ex; }
            Check("[25] 16 字节密钥被拒绝", weakKey is ArgumentException,
                $"({weakKey?.GetType().Name ?? "接受了"})");
        }

        // ── [22] 慢消费者被踢不能凭空多出连接名额（上限是唯一的内存闸门） ──
        {
            var cap2Transport = new TcpServerTransport(IPAddress.Loopback, 0);
            var cap2Errors = new List<Exception>();
            var cap2Notices = new List<string>();
            var cap2Server = new ServerHost(cap2Transport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(2),
                RequireAuthentication = false,   // 这里只测连接计数，不掺认证
                MaxConnections = 1,
                InboundQueueCapacity = 2,
                MessagesPerSecondPerConnection = 0, // 也别让限速抢先把它断掉
                ActorFactory = (id5, clock) => new PlayerActor(id5, new InMemoryStateRepository<PlayerState>(), clock),
            });
            cap2Server.Error += ex => { lock (cap2Errors) cap2Errors.Add(ex); };
            cap2Server.Notice += text => { lock (cap2Notices) cap2Notices.Add(text); };
            // 每个请求都慢：入站队列只有 2 格，客户端刷 8 帧必然写满
            cap2Server.Middlewares.Add(new SlowMiddleware(MsgIds.GetProfileReq, TimeSpan.FromMilliseconds(200)));
            cap2Server.RebuildPipeline();
            cap2Server.Serializers.RegisterAll();
            cap2Server.Router.RegisterGenerated();
            await cap2Server.StartAsync().ConfigureAwait(false);

            // 真能连上并拿到回应，才算「这条连接被接受」。调用方负责持有 FrameClient，
            // 名额只有在这一条还开着的时候才有意义。
            async Task<bool> SurvivesAsync(FrameClient probe, int reqId)
            {
                try
                {
                    await probe.SendAsync(MakeProto(MsgIds.GetProfileReq, reqId, new GetProfileReq()))
                        .ConfigureAwait(false);
                    var r = await TryWaitForAsync(probe, f => f.RequestId == reqId, TimeSpan.FromMilliseconds(600))
                        .ConfigureAwait(false);
                    return r is not null;
                }
                catch (Exception) { return false; }
            }

            // 踢自己 3 次：每次都是「连上 -> 刷满队列 -> 被判定慢消费者断开」
            for (int round = 0; round < 3; round++)
            {
                try
                {
                    using var flood = new FrameClient(cap2Transport.BoundPort);
                    for (int i = 0; i < 8; i++)
                        await flood.SendAsync(MakeProto(MsgIds.GetProfileReq, 910 + i, new GetProfileReq()))
                            .ConfigureAwait(false);
                    await Task.Delay(400).ConfigureAwait(false);
                }
                catch (Exception) { /* 被踢是预期结果 */ }
                await Task.Delay(150).ConfigureAwait(false);
            }

            // 名额必须回到 0：一条连接能进（说明踢掉的那 3 条都归还了名额），
            // 而它开着的时候第二条必须被拒（说明上限仍然是 1，没被踢成负数）
            using var hold = new FrameClient(cap2Transport.BoundPort);
            bool firstOk = await SurvivesAsync(hold, 900).ConfigureAwait(false);
            bool secondOk;
            try
            {
                using var other = new FrameClient(cap2Transport.BoundPort);
                secondOk = await SurvivesAsync(other, 901).ConfigureAwait(false);
            }
            catch (Exception) { secondOk = false; } // 连上就被关 = 被拒
            Check("[22] 踢掉慢消费者后名额已归还", firstOk);
            Check("[22] 连续踢 3 次后连接上限仍然有效", firstOk && !secondOk,
                $"(第一条={firstOk}, 第二条={secondOk})");

            // 断开之后仍在排队的回包不该把错误通道刷爆
            bool disposedStorm;
            lock (cap2Errors)
                disposedStorm = cap2Errors.Any(e => e is ObjectDisposedException ||
                    e.ToString().Contains("ObjectDisposedException", StringComparison.Ordinal) ||
                    e.Message.Contains("disposed object", StringComparison.Ordinal));
            Check("[22] 断开后回包失败不进错误通道", !disposedStorm,
                $"({cap2Errors.Count} 条错误)");

            // 限流/拒连是预期内事件：运维要看得见，但不该和内部异常混成一个通道
            bool limitInError;
            lock (cap2Errors)
                limitInError = cap2Errors.Any(e => e.Message.Contains("慢消费者", StringComparison.Ordinal) ||
                                                   e.Message.Contains("连接数已达上限", StringComparison.Ordinal));
            int noticeCount;
            lock (cap2Notices) noticeCount = cap2Notices.Count;
            Check("[22] 限流事件走 Notice 而不是 Error", !limitInError && noticeCount > 0,
                $"(notice={noticeCount}, 混进 error={limitInError})");

            await cap2Server.DisposeAsync().ConfigureAwait(false);
        }

        // ── [23] handler 抛异常之后，同一条请求还能重发（不能永久静默） ──
        {
            var exTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            var exServer = new ServerHost(exTransport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(2),
                AnonymousMsgIds = new[] { MsgIds.LoginReq },
                ActorFactory = (id7, clock) => new PlayerActor(id7, new InMemoryStateRepository<PlayerState>(), clock),
            });
            exServer.Error += _ => { };
            exServer.Serializers.RegisterAll();
            exServer.Router.RegisterGenerated();
            // 在生成注册之后覆盖：AddCoinsReq 必定炸
            exServer.Router.Register(MsgIds.AddCoinsReq, new ExplodingHandler(), MsgIds.AddCoinsResp);
            await exServer.StartAsync().ConfigureAwait(false);

            using (var exClient = new FrameClient(exTransport.BoundPort))
            {
                await exClient.SendAsync(MakeProto(MsgIds.LoginReq, 80, Cred("explode"))).ConfigureAwait(false);
                await exClient.WaitForAsync(
                    f => f.MsgId == MsgIds.LoginResp && f.RequestId == 80, "ex login").ConfigureAwait(false);

                await exClient.SendAsync(MakeProto(MsgIds.AddCoinsReq, 81, new AddCoinsReq { Delta = 1 }))
                    .ConfigureAwait(false);
                var first = await TryWaitForAsync(exClient, f => f.RequestId == 81).ConfigureAwait(false);

                // 原样重发：如果异常路径没把去重表里的条目放掉，这里一个字节都不会回来
                await exClient.SendAsync(MakeProto(MsgIds.AddCoinsReq, 81, new AddCoinsReq { Delta = 1 }))
                    .ConfigureAwait(false);
                var second = await TryWaitForAsync(exClient, f => f.RequestId == 81).ConfigureAwait(false);

                Check("[23] 异常后重发仍然拿到响应", first is not null && second is not null,
                    $"(first={(first is null ? "无" : "有")}, second={(second is null ? "无" : "有")})");
                CheckEq("[23] 重发拿到的仍是同一个错误码",
                    second is null ? -1 : ErrorPayload.Decode(second.Value.Payload.Span).Code,
                    (int)ErrorCodes.Internal);
            }
            await exServer.DisposeAsync().ConfigureAwait(false);
        }

        // ── [24] 心跳不能绕开限速；组合帧不能吞掉请求 ──
        {
            var hbTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            var hbServer = new ServerHost(hbTransport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(2),
                RequireAuthentication = false,
                MessagesPerSecondPerConnection = 2,
                MessageBurst = 2,
                ActorFactory = (id6, clock) => new PlayerActor(id6, new InMemoryStateRepository<PlayerState>(), clock),
            });
            hbServer.Serializers.RegisterAll();
            hbServer.Router.RegisterGenerated();
            await hbServer.StartAsync().ConfigureAwait(false);

            using (var hb = new FrameClient(hbTransport.BoundPort))
            {
                // 先把 2 个额度用掉
                for (int i = 0; i < 2; i++)
                    await hb.SendAsync(MakeProto(MsgIds.GetProfileReq, 950 + i, new GetProfileReq()))
                        .ConfigureAwait(false);
                await Task.Delay(250).ConfigureAwait(false);

                // 额度已耗尽：连发 10 条心跳，能出去的 pong 只能来自这段时间里补回的额度
                // （2/s × 0.3s ≈ 0.6 个），不可能 10 条全回。全回就说明心跳在限速之外。
                for (int i = 0; i < 10; i++)
                    await hb.SendAsync(FrameCodec.ToArray(
                        new Frame(FrameFlags.Heartbeat, 0, 0, ReadOnlyMemory<byte>.Empty))).ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);

                int pongs = 0;
                while (await TryWaitForAsync(hb, f => (f.Flags & FrameFlags.Heartbeat) != 0,
                           TimeSpan.FromMilliseconds(150)).ConfigureAwait(false) is not null)
                {
                    if (++pongs > 10) break;
                }
                Check("[24] 额度耗尽后心跳也被限速", pongs <= 2, $"(pong={pongs}/10)");

                // 组合帧：既回 pong，也必须真的处理那个请求
                await Task.Delay(1200).ConfigureAwait(false);
                var combo = new Frame(FrameFlags.Heartbeat | FrameFlags.RpcRequest,
                    MsgIds.GetProfileReq, 960,
                    new GetProfileReq { }.ToByteArray());
                await hb.SendAsync(FrameCodec.ToArray(combo)).ConfigureAwait(false);
                var comboReply = await TryWaitForAsync(hb, f => f.RequestId == 960).ConfigureAwait(false);
                Check("[24] Heartbeat|RpcRequest 组合帧的请求不被吞掉", comboReply is not null,
                    comboReply is null ? "(请求消失了)" : "(有回包)");
            }
            await hbServer.DisposeAsync().ConfigureAwait(false);
        }

        // ── [21] 重连后 RequestId 从 1 重新编号，不能命中上一条连接的缓存 ──
        {
            // RequestId 是客户端按连接分配的。玩家断线重连后从 1 重新数，
            // 如果去重表只按 uid 记，新连接的第 1 号请求会回放旧连接的一份毫不相干的响应。
            var rcTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            var rcRepo = new InMemoryStateRepository<PlayerState>();
            var rcServer = new ServerHost(rcTransport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(2),
                AnonymousMsgIds = new[] { MsgIds.LoginReq },
                ActorFactory = (id4, clock) => new PlayerActor(id4, rcRepo, clock, TimeSpan.FromMilliseconds(60)),
            });
            rcServer.Serializers.RegisterAll();
            rcServer.Router.RegisterGenerated();
            await rcServer.StartAsync().ConfigureAwait(false);

            long rcUid = 0;
            for (int round = 0; round < 2; round++)
            {
                using var rc = new FrameClient(rcTransport.BoundPort);
                await rc.SendAsync(MakeProto(MsgIds.LoginReq, 1, Cred("reconnect"))).ConfigureAwait(false);
                var login = await rc.WaitForAsync(
                    f => f.MsgId == MsgIds.LoginResp && f.RequestId == 1, "rc login").ConfigureAwait(false);
                rcUid = LoginResp.Parser.ParseFrom(login.Payload.ToArray()).Uid;

                // 两条连接都用 RequestId = 2 发同一条 +1：这是两次真实的加币
                await rc.SendAsync(MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
                await rc.WaitForAsync(f => f.RequestId == 2 && f.MsgId == MsgIds.AddCoinsResp, "rc add").ConfigureAwait(false);
            }

            await rcServer.DisposeAsync().ConfigureAwait(false);
            await Task.Delay(150).ConfigureAwait(false);
            var rcFinal = await rcRepo.LoadAsync(StateKey.Of(ActorId.Player(rcUid)), CancellationToken.None).ConfigureAwait(false);
            CheckEq("[21] 重连后同号 RequestId 照常执行", rcFinal?.State.Coins, 2L);
        }

        // ── [18] 落库必须带版本：别人先写过就不能覆盖 ──
        {
            var conflictRepo = new ConflictRepository();
            var conflictActor = new PlayerActor(ActorId.Player(7001), conflictRepo,
                SystemClock.Instance, persistInterval: TimeSpan.FromMilliseconds(80));
            var persistErrors = new List<Exception>();
            conflictActor.PersistError += (_, ex) => { lock (persistErrors) persistErrors.Add(ex); };

            var key = ActorId.Player(7001);
            await conflictActor.TellAsync(new AddCoins(3), CancellationToken.None).ConfigureAwait(false);

            // 等第一次落库成功（版本 0 -> 1）
            var firstDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < firstDeadline && conflictActor.Version == 0)
                await Task.Delay(20).ConfigureAwait(false);
            Check("[18] 首次落库拿到版本 1", conflictActor.Version == 1, $"(version={conflictActor.Version})");

            // 另一个进程抢先写了同一条状态：版本被推到 2
            conflictRepo.InterfereWith(StateKey.Of(key), 1, new PlayerState { Uid = 7001, Coins = 999 });

            // 本 Actor 再改一次，下一次落库必须撞冲突而不是把 999 覆盖成 3
            await conflictActor.TellAsync(new AddCoins(4), CancellationToken.None).ConfigureAwait(false);
            var conflictDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < conflictDeadline)
            {
                lock (persistErrors) if (persistErrors.Any(e => e is StateConflictException)) break;
                await Task.Delay(20).ConfigureAwait(false);
            }
            bool sawConflict;
            lock (persistErrors) sawConflict = persistErrors.Any(e => e is StateConflictException);
            Check("[18] 版本冲突被报出而不是静默覆盖", sawConflict,
                $"({string.Join(" | ", persistErrors.Select(e => e.GetType().Name))})");

            // 库里必须还是别人写的那份，没被覆盖
            var afterConflict = await conflictRepo.LoadAsync(StateKey.Of(key), CancellationToken.None)
                .ConfigureAwait(false);
            CheckEq("[18] 冲突时没有覆盖别人的数据", afterConflict?.State.Coins, 999L);
            await conflictActor.StopAsync().ConfigureAwait(false);

            // 版本号自身也要能挡住并发写：直接对仓储做两次同版本写入
            var rawRepo = new InMemoryStateRepository<PlayerState>();
            var rawKey = StateKey.Of(ActorId.Player(7002));
            await rawRepo.SaveAsync(rawKey, new PlayerState { Coins = 1 }, 0, CancellationToken.None)
                .ConfigureAwait(false);
            Exception? directConflict = null;
            try
            {
                await rawRepo.SaveAsync(rawKey, new PlayerState { Coins = 2 }, 0, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) { directConflict = ex; }
            Check("[18] 同版本重复写被拒", directConflict is StateConflictException,
                $"({directConflict?.GetType().Name ?? "无异常"})");
        }

        // ── [17] 身份来自服务端签发的令牌，不来自客户端自报的账号 ──
        {
            long authUid;
            // ① 未认证就发业务消息：必须被闸门拦下，handler 一次都不执行
            var before = ServerHostProbe.CoinsOf(server, DemoUids.Of(account));
            using (var anon = new FrameClient(transport.BoundPort))
            {
                await anon.SendAsync(MakeProto(MsgIds.AddCoinsReq, 41, new AddCoinsReq { Delta = 99 }))
                    .ConfigureAwait(false);
                var denied = await TryWaitForAsync(anon,
                    f => f.RequestId == 41 && (f.Flags & FrameFlags.Error) != 0).ConfigureAwait(false);
                CheckEq("[17] 未认证的业务请求回 401",
                    denied is null ? -1 : ErrorPayload.Decode(denied.Value.Payload.Span).Code, (int)ErrorCodes.Unauthorized);

                // ② 伪造令牌：签名不对，登录本身被拒
                await anon.SendAsync(MakeProto(MsgIds.LoginReq, 42,
                    new LoginReq { Account = account, Token = "22473.9999999999.AAAA" })).ConfigureAwait(false);
                var forged = await TryWaitForAsync(anon,
                    f => f.MsgId == MsgIds.LoginResp && f.RequestId == 42).ConfigureAwait(false);
                CheckEq("[17] 伪造令牌登录被拒",
                    forged is null ? -1 : LoginResp.Parser.ParseFrom(forged.Value.Payload.ToArray()).Code,
                    (int)ErrorCodes.Unauthorized);

                // ③ 冒名：拿自己的合法令牌，但把 account 改成别人。
                //    身份只认令牌里的 uid，账号字段不参与鉴权。
                var mine = Tokens.Issue(9001, DateTimeOffset.UtcNow.AddMinutes(5));
                await anon.SendAsync(MakeProto(MsgIds.LoginReq, 43,
                    new LoginReq { Account = account, Token = mine })).ConfigureAwait(false);
                var spoof = await TryWaitForAsync(anon,
                    f => f.MsgId == MsgIds.LoginResp && f.RequestId == 43).ConfigureAwait(false);
                authUid = spoof is null ? 0 : LoginResp.Parser.ParseFrom(spoof.Value.Payload.ToArray()).Uid;
                CheckEq("[17] 登录身份取自令牌而非 account 字段", authUid, 9001L);

                // ④ 已认证的连接不能换成另一个 uid
                await anon.SendAsync(MakeProto(MsgIds.LoginReq, 44,
                    new LoginReq { Account = account, Token = Cred(account).Token })).ConfigureAwait(false);
                var swap = await TryWaitForAsync(anon,
                    f => f.RequestId == 44 && (f.Flags & FrameFlags.Error) != 0).ConfigureAwait(false);
                Check("[17] 已认证连接不能换 uid", swap is not null,
                    swap is null ? "(换 uid 后还能继续当新身份用)" : "(错误回包被拒收)");
            }

            // 未认证那 99 币绝不能落库：闸门必须在 handler 之前
            var after = ServerHostProbe.CoinsOf(server, DemoUids.Of(account));
            Check("[17] 未认证请求未产生副作用", before == after, $"({before} -> {after})");
        }

        // ── [16] 内部异常只进服务端日志，不回灌客户端 ──
        {
            var leakTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            var serverSide = new List<string>();
            // 这个 server 只注册了一个故意炸的 handler，没有登录通道：
            // 认证闸门在这里关掉，否则测到的是 401 而不是异常回灌
            var leakServer = new ServerHost(leakTransport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(2),
                RequireAuthentication = false,
            });
            leakServer.Error += ex => { lock (serverSide) serverSide.Add(ex.ToString()); };
            leakServer.Serializers.RegisterAll();
            // 故意注册一个抛异常的 handler：模拟仓储/驱动炸掉，异常文本里有连接串与口令
            leakServer.Router.Register(MsgIds.AddCoinsReq, new ExplodingHandler(), MsgIds.AddCoinsResp);
            await leakServer.StartAsync().ConfigureAwait(false);

            using (var leakClient = new FrameClient(leakTransport.BoundPort))
            {
                await leakClient.SendAsync(
                    MakeProto(MsgIds.AddCoinsReq, 31, new AddCoinsReq { Delta = 1 })).ConfigureAwait(false);
                var err = await leakClient.WaitForAsync(
                    f => f.RequestId == 31 && (f.Flags & FrameFlags.Error) != 0, "error reply").ConfigureAwait(false);
                var payload = ErrorPayload.Decode(err.Payload.Span);
                CheckEq("[16] 内部错误回 500", payload.Code, (int)ErrorCodes.Internal);
                Check("[16] 响应不含内部异常文本",
                    !payload.Message.Contains("hunter2", StringComparison.Ordinal) &&
                    !payload.Message.Contains("mongodb://", StringComparison.Ordinal),
                    $"(实际「{payload.Message}」)");
                lock (serverSide)
                    Check("[16] 完整异常留在服务端", serverSide.Any(t => t.Contains("hunter2", StringComparison.Ordinal)),
                        $"({serverSide.Count} 条服务端日志)");
            }

            using (var unknownClient = new FrameClient(leakTransport.BoundPort))
            {
                // 契约里没有的 MsgId：客户端可据此行动，所以回 404 而不是 500。
                // 手写 Flags 而不是 MsgMeta.DefaultFlags——没注册的号只会落到默认的 Notify，
                // 那样服务端连「这是请求」都不知道，自然不会回错误码。
                await unknownClient.SendAsync(FrameCodec.ToArray(
                    new Frame(FrameFlags.RpcRequest, 0x2FFF, 32, new byte[] { 0x08, 0x01 }))).ConfigureAwait(false);
                var err = await unknownClient.WaitForAsync(
                    f => f.RequestId == 32 && (f.Flags & FrameFlags.Error) != 0, "unknown msg error").ConfigureAwait(false);
                CheckEq("[16] 未注册消息回 404", ErrorPayload.Decode(err.Payload.Span).Code, (int)ErrorCodes.NotFound);
            }
            await leakServer.DisposeAsync().ConfigureAwait(false);
        }

        if (mongo is null)
        {
            var saved = await repository.LoadAsync(StateKey.Of(ActorId.Player(uid)), CancellationToken.None).ConfigureAwait(false);
            CheckEq("[9] 仓储快照 coins", saved?.State.Coins, 10L);
            Check("[9] 仓储快照 loginCount > 0", saved?.State.LoginCount > 0, $"(实际 {saved?.State.LoginCount})");
            Check("[9] 落库版本号 > 0", saved?.Version > 0, $"(version={saved?.Version})");
        }
        else
        {
            Console.WriteLine("[9] Mongo 模式：请查看 actor_state_playerstate 集合");
        }

        // ── [27] 落库键是契约：格式变了就是数据迁移，所以钉在这里 ──
        CheckEq("[27] 落库键格式", StateKey.Of(ActorId.Player(1)), "player:1");
        CheckEq("[27] 落库键与其他 kind", StateKey.Of(ActorId.Room(7)), "room:7");

        // ── [28] 拓扑常量：kind 的归属与本地身份来自 proto/topology.json，编译期固定 ──
        // 这两条检查钉的是「已登记 kind 的归属被删掉/改错」：那时它们变红，
        // 而不是让 ZoneOfKind 静默返回 null（路由会把它当「不归我管」而丢掉消息）。
        // 新增 ActorKind 仍需手工把它加进这两条——未登记的 kind 编译期无法枚举。
        CheckEq("[28] 拓扑：player 归属的 zone", Topology.ZoneOfKind(ActorId.Player(1).Kind), Topology.LocalZone);
        CheckEq("[28] 拓扑：room 归属的 node", Topology.NodeOfKind(ActorId.Room(1).Kind), Topology.LocalNode);
        Check("[28] 拓扑：未登记的 kind 不静默当本地",
            Topology.ZoneOfKind("battle") is null && !Topology.IsLocalKind("battle"),
            $"(zone={Topology.ZoneOfKind("battle") ?? "null"})");
        Check("[28] 拓扑：已登记 ActorKind 且归属正确",
            Topology.Kinds.Contains(ActorId.Player(1).Kind) && Topology.Kinds.Contains(ActorId.Room(1).Kind),
            $"(kinds={string.Join(",", Topology.Kinds)})");

        // ── [26] 时钟注入：窗口、宽限、空闲都从同一个 IClock 读，时间可整段推进 ──
        {
            var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

            // ① 去重窗口：同一键在窗口内回放原帧，推进过窗口后是全新请求
            var dedupe = new RequestDeduplicator(capacity: 8, window: TimeSpan.FromSeconds(30), clock: clock);
            var dupKey = new RequestDeduplicator.Key(Uid: 1, ConnectionId: 1, MsgId: MsgIds.AddCoinsReq, RequestId: 7);
            Check("[26] 首次请求进入执行", dedupe.TryBegin(dupKey, out _));
            dedupe.Complete(dupKey, new byte[] { 1 });
            Check("[26] 窗口内重放命中原帧",
                !dedupe.TryBegin(dupKey, out var cached) && cached is { Length: 1 },
                $"(cached={(cached is null ? "null" : cached.Length.ToString())})");
            clock.Advance(TimeSpan.FromSeconds(31));
            Check("[26] 窗口过期后重新执行",
                dedupe.TryBegin(dupKey, out var afterWindow) && afterWindow is null);

            // ② 令牌：过期后仍有 clockSkew 宽限，超过宽限才失效
            var token = new SignedToken(new byte[32], clockSkew: TimeSpan.FromSeconds(10), clock: clock);
            var issued = token.Issue(42, clock.UtcNow.AddSeconds(30));
            CheckEq("[26] 令牌未到期可验", token.Verify(issued), 42L);
            clock.Advance(TimeSpan.FromSeconds(25));
            CheckEq("[26] 过期但在宽限内仍可验", token.Verify(issued), 42L);
            clock.Advance(TimeSpan.FromSeconds(16));
            CheckEq("[26] 超过宽限后失效", token.Verify(issued), 0L);

            // ③ Actor 的时间戳来自注入的时钟，而不是进程时钟
            var actorClock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var actor = new PlayerActor(
                ActorId.Player(7101), new InMemoryStateRepository<PlayerState>(), actorClock);
            CheckEq("[26] Actor 时间戳来自注入时钟", actor.LastActiveUtc, actorClock.UtcNow.UtcDateTime);
            actorClock.Advance(TimeSpan.FromMinutes(5));
            Check("[26] 推进时钟不影响已记录的时间戳",
                actor.LastActiveUtc < actorClock.UtcNow.UtcDateTime);
            await actor.StopAsync().ConfigureAwait(false);

            // ④ 容器 → Actor 这条缝。sweeper 用注入钟读「现在」，Actor 用注入钟盖戳；
            // 两边不同源时，ManualClock 落后的那几个小时会让空闲回收永远不到点——
            // 而默认 SystemClock 下完全看不出来。现在时钟是工厂的必填参数，宿主无从「忘了传」。
            var containerClock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            PlayerActor? viaContainer = null;
            await using (var sys = new ActorSystem(
                (id, clock) =>
                {
                    viaContainer = new PlayerActor(
                        id, new InMemoryStateRepository<PlayerState>(), clock);
                    return viaContainer;
                },
                clock: containerClock))
            {
                await sys.AskAsync<ProfileDto>(ActorId.Player(7201), new GetProfile()).ConfigureAwait(false);
            }
            CheckEq("[26] 容器建出的 Actor 时间戳来自同一个注入时钟",
                viaContainer!.LastActiveUtc, containerClock.UtcNow.UtcDateTime);
        }

        await server.DisposeAsync().ConfigureAwait(false);
        Console.WriteLine(_failures == 0 ? "== 自测通过 ==" : $"== 自测失败：{_failures} 项 ==");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// 等一帧但超时不算崩溃：负向断言（「应该收到错误」）超时时必须是 FAIL 一行，
    /// 不能变成未捕获异常把整个自测的其余检查一起吞掉。
    /// </summary>
    private static async Task<Frame?> TryWaitForAsync(FrameClient client, Func<Frame, bool> predicate,
        TimeSpan? timeout = null)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(3));
            return await client.WaitForAsync(predicate, "try", cts.Token).ConfigureAwait(false);
        }
        catch (Exception) { return null; }
    }

    /// <summary>从服务端侧读某个玩家的金币：用来断言「副作用发生了没有」。</summary>
    private static class ServerHostProbe
    {
        public static long CoinsOf(ServerHost server, long uid)
        {
            if (server.Actors is null) return -1;
            try
            {
                return server.Actors
                    .AskAsync<ProfileDto>(ActorId.Player(uid), new GetProfile(), TimeSpan.FromSeconds(2),
                        CancellationToken.None).GetAwaiter().GetResult()
                    .Coins;
            }
            catch (Exception) { return -1; }
        }
    }

    /// <summary>抛异常时把连接串和口令写进异常文本：用来验证这些字不会漏给对端。</summary>
    private sealed class ExplodingHandler : MessageHandlerBase<AddCoinsReq>
    {
        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
            => throw new InvalidOperationException(
                "MongoCommandException: connect failed mongodb://admin:hunter2@10.0.0.7:27017/nexts");
    }

    /// <summary>每帧慢 delay，用来把邮箱/队列压满；只出现在自测里。</summary>
    private sealed class SlowActor : ActorBase<PlayerState>
    {
        private readonly TimeSpan _delay;

        public SlowActor(ActorId id, IStateRepository<PlayerState> repository, IClock clock,
            TimeSpan delay, int mailboxCapacity = DefaultMailboxCapacity)
            : base(id, repository, clock, mailboxCapacity: mailboxCapacity) => _delay = delay;

        protected override async ValueTask<object?> HandleAsync(object message, CancellationToken ct)
        {
            await Task.Delay(_delay, ct).ConfigureAwait(false);
            if (message is AddCoins add)
            {
                State.Coins += add.Delta;
                MarkDirty();
            }
            return new CoinsDto(State.Coins);
        }
    }

    /// <summary>只拖慢指定 MsgId，用来构造「停服时 handler 在途」的场景。</summary>
    private sealed class SlowMiddleware : IMessageMiddleware
    {
        private readonly int _msgId;
        private readonly TimeSpan _delay;

        public SlowMiddleware(int msgId, TimeSpan delay)
        {
            _msgId = msgId;
            _delay = delay;
        }

        /// <summary>目标 MsgId 的帧进入中间件时完成，用来消除停服测试里的时序赌注。</summary>
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask InvokeAsync(
            Session session, MessageContext ctx, MessageDelegate next, CancellationToken ct)
        {
            if (ctx.MsgId == _msgId)
            {
                Entered.TrySetResult();
                await Task.Delay(_delay, ct).ConfigureAwait(false);
            }
            await next(session, ctx, ct).ConfigureAwait(false);
        }
    }

    private sealed class BrokenRepository : IStateRepository<PlayerState>
    {
        public Task<StateEnvelope<PlayerState>?> LoadAsync(string id, CancellationToken ct)
            => throw new InvalidOperationException("仓储不可用（自测注入）");

        public Task<long> SaveAsync(string id, PlayerState state, long expectedVersion, CancellationToken ct)
            => Task.FromResult(expectedVersion + 1);

        public Task DeleteAsync(string id, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// 模拟「另一个进程抢先写了同一条状态」：第一次写入正常，之后借别人的手把版本推高，
    /// 让本 Actor 的下一次落库撞上版本冲突。
    /// </summary>
    private sealed class ConflictRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();
        public int Interferences { get; private set; }

        public void InterfereWith(string id, long expectedVersion, PlayerState state)
        {
            _inner.SaveAsync(id, state, expectedVersion, CancellationToken.None).GetAwaiter().GetResult();
            Interferences++;
        }

        public Task<StateEnvelope<PlayerState>?> LoadAsync(string id, CancellationToken ct)
            => _inner.LoadAsync(id, ct);

        public Task<long> SaveAsync(string id, PlayerState state, long expectedVersion, CancellationToken ct)
            => _inner.SaveAsync(id, state, expectedVersion, ct);

        public Task DeleteAsync(string id, CancellationToken ct) => _inner.DeleteAsync(id, ct);
    }

    private static async Task<long> CollectMaxCoinsAsync(FrameClient client, int count)
    {
        long max = 0;
        for (int i = 0; i < count; i++)
        {
            var frame = await client.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsResp, "AddCoinsResp").ConfigureAwait(false);
            max = Math.Max(max, AddCoinsResp.Parser.ParseFrom(frame.Payload.ToArray()).Coins);
        }
        return max;
    }

    private static async Task<long> QueryCoinsAsync(FrameClient client, long uid, int reqId)
    {
        await client.SendAsync(MakeProto(MsgIds.GetProfileReq, reqId,
            new GetProfileReq { Uid = uid })).ConfigureAwait(false);
        var frame = await client.WaitForAsync(
            f => f.MsgId == MsgIds.GetProfileResp && f.RequestId == reqId, "GetProfileResp")
            .ConfigureAwait(false);
        return GetProfileResp.Parser.ParseFrom(frame.Payload.ToArray()).Coins;
    }

    /// <summary>客户端侧也用 MsgMeta.DefaultFlags：FrameFlags 不再手写，由 @kind 推导。</summary>
    private static byte[] MakeProto<T>(int msgId, int reqId, T body) where T : IMessage
        => FrameCodec.ToArray(new Frame(MsgMeta.DefaultFlags(msgId), msgId, reqId, body.ToByteArray()));

    private static byte[] Concat(params byte[][] parts)
    {
        var total = parts.Sum(p => p.Length);
        var result = new byte[total];
        int offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        return result;
    }
}
