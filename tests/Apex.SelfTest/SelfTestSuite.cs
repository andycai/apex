using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Apex.Actors;
using Apex.Demo.Generated;
using Apex.Hosting;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Routing;
using Apex.Security;
using Apex.Rpc;
using Apex.Server;
using Apex.Sessions;
using Apex.Time;
using Apex.Transport;
using Apex.Transport.Kcp;
using Apex.Transport.Tcp;
using Apex.Transport.WebSocket;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Apex.Demo;

/// <summary>
/// 自测套件：判据、造帧、造登录请求、以及 300 多条断言本身。
/// 从 <c>samples/Server.Host/Program.cs</c> 搬出来，是因为宿主只该管「装配 + 生命周期」；
/// 断言跟着宿主一起长，会把「示例」变成一个 7000 行的测试程序，脚本里五个入口也再没人看得懂。
/// 仍在同一进程里跑（不是 xUnit）：判据是控制台行 + 退出码，脚本直接 grep。
/// </summary>
public static partial class SelfTestSuite
{
    internal static int _failures;

    /// <summary>管理与签名都来自 DemoAuth：宿主和自测必须是同一个实例。</summary>
    internal const string AdminPermission = DemoAuth.AdminPermission;

    internal static SignedToken Tokens => DemoAuth.Tokens;

    /// <summary>
    /// 造一条密码登录请求。密码取 <see cref="DemoAccounts.DemoPassword"/>（演示账号表按需建档）。
    /// 自测里绝大多数登录都该走这条：它经过真正的 PBKDF2 校验，测的是生产路径。
    /// </summary>
    internal static C2G_LoginRequest Cred(string account, string? password = null)
        => new()
        {
            Account = account,
            Password = password ?? DemoAccounts.DemoPassword,
            // 协议版本对齐是登录的一部分：缺了就回 INVALID_REQUEST，所以每个造登录请求的地方都要带上
            ProtocolVersion = MsgIds.ContractVersion,
        };

    /// <summary>
    /// 造一条带票（跳过密码）的登录请求。票据相关的自测用这个：
    /// 票就是上一次登录回给客户端的 session，所以「重连」在这里等价于把 session 再发一次。
    /// </summary>
    internal static C2G_LoginRequest CredWithTicket(string account, string ticket)
        => new()
        {
            Account = account,
            Ticket = ticket,
            ProtocolVersion = MsgIds.ContractVersion,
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

    /// <summary>
    /// 表驱动断言：一张表就是一组判据，一行一条，标签 = <paramref name="tag"/> + 行名。
    /// 它只压行数，不新增判据：标签文字、失败明细与打印顺序都与逐条写 <see cref="Check"/> 一致
    /// （行按书写顺序求值、按序打印）。单条断言留在原处，不包成一行表。
    /// </summary>
    internal static void Rows(string tag, params (string Name, bool Ok)[] rows)
    {
        foreach (var (name, ok) in rows) Check($"{tag} {name}", ok);
    }

    /// <summary>带失败明细的表驱动断言：明细只在 FAIL 时打印，与 <see cref="Check"/> 同一个出口。</summary>
    internal static void Rows(string tag, params (string Name, bool Ok, string Detail)[] rows)
    {
        foreach (var (name, ok, detail) in rows) Check($"{tag} {name}", ok, detail);
    }

    /// <summary>等值表的行只收 long：同一张表里 int/long 混排，<see cref="CheckEq{T}"/> 就推不出 T。</summary>
    internal static void Rows(string tag, params (string Name, long Actual, long Expected)[] rows)
    {
        foreach (var (name, actual, expected) in rows) CheckEq($"{tag} {name}", actual, expected);
    }

    /// <summary>
    /// 跑完整自测并返回退出码。宿主只负责把一台已启动的 ServerHost 交进来。
    /// <paramref name="usingDurableStore"/> 为 true 时跳过「内存仓储快照」那几条断言——
    /// 接真库（Mongo / MySQL）时落库不是进程内的字典，时序上不可能在这里同步断言。
    /// </summary>
    /// <summary>失败条数。宿主用它决定退出码，测试套件自己不返回退出码。</summary>
    public static int Failures => _failures;

    private static int _skipped;

    /// <summary>
    /// 因为「换了存储实现」而没跑的断言数。它不是通过，也不是失败——但必须能被数出来：
    /// 真库模式下少跑几条，只印 PASS 数的话没人会发现少的是哪几条。
    /// </summary>
    public static int Skipped => _skipped;

    /// <summary>记一条跳过（带标签与理由），并立刻打出来。</summary>
    public static void Skip(string label, string reason)
    {
        Interlocked.Increment(ref _skipped);
        Console.WriteLine($"  [skip] {label}：{reason}");
    }

    /// <summary>宿主交给自测的归属闸门（自测模式下是一枚可切换的假闸门，见 SelfTestLease）。</summary>
    public static SwitchableOwnershipGuard OwnershipGuard { get; } = new();

    /// <summary>本次自测服务端监听的端口；[88] 要自己连上来验一道闸门。</summary>
    public static int BoundPort { get; private set; }

    /// <summary>[0] 契约自检：由 msg_id.json 的 kinds/resp 编译期推导，不是手写常量。</summary>
    public static void ContractSelfCheck()
    {
        CheckEq("[0] ResponseOf(C2G_LoginRequest)", MsgMeta.ResponseOf(MsgIds.C2G_LoginRequest), MsgIds.G2C_LoginResponse);
        CheckEq("[0] KindOf(ChatPush)", MsgMeta.KindOf(MsgIds.ChatPush), MessageKind.Push);
        CheckEq("[0] KindOf(BroadcastNotify)", MsgMeta.KindOf(MsgIds.BroadcastNotify), MessageKind.Notify);
        CheckEq("[0] KindOf(G2C_RedirectPush)", MsgMeta.KindOf(MsgIds.G2C_RedirectPush), MessageKind.Notify);
    }

    /// <summary>三个 --*-only 入口的共同实现：跑单条用例后按失败数退出。</summary>
    public static int ExitCodeForOnly() => _failures == 0 ? 0 : 1;

    public static Task MongoCancellationOnlyAsync() => MongoCancellationAsync();
    public static Task ActorLifecycleOnlyAsync() => ActorLifecycleAsync();
    public static Task KcpLifecycleOnlyAsync() => KcpLifecycleAsync();
    public static Task AskOutcomeOnlyAsync() => AskOutcomeActorOnlyAsync();
    public static Task StopDeadlineOnlyAsync() => StopDeadlineCoversAllWaitsAsync();
    public static Task MongoShapeOnlyAsync()
    {
        MongoShapeChecks();
        return Task.CompletedTask;
    }

    public static Task WsHandshakeOnlyAsync() => WsHandshakeAsync();
    public static Task TransportStopOnlyAsync() => TransportStopAsync();
    // 故障注入两条自证要在「旧行为」上单独跑给别人看：全套跑一次十几分钟，
    // 而这里只需要那几条断言，红/绿都得能在一次分钟级的运行里看见。
    public static Task ChaosOnlyAsync() => ChaosAsync();
    public static Task EconomyOnlyAsync() => CommitFailureIsNotSuccessAsync();
    public static Task FrameOwnershipOnlyAsync() => CrossServerEnqueueCopiesPayloadAsync();
    public static Task RpcResponseBudgetOnlyAsync() => RpcResponseCountsAgainstByteBudgetAsync();
    public static Task DeadlinesOnlyAsync() => ConnectionDeadlinesAsync();
    public static Task NoticeOnlyAsync() => UnsubscribedNoticeIsNotSilentAsync();

    public static async Task DedupeShardsOnlyAsync()
    {
        await DedupeShardsAsync();
        await DedupeExpiryAndGenerationAsync();
        await ExpiredIdemTokenIsRejectedAsync();
        await ExpiredRequestIdIsRejectedAsync();
    }
    public static Task WriteFailuresOnlyAsync() => WriteFailuresAreCountedAsync();

    public static async Task<int> RunAsync(ServerHost server, int boundPort, FrameTransport clientTransport,
        IStateRepository<PlayerState> repository, bool usingDurableStore)
    {
        const string account = "tom";
        long uid = 0;
        BoundPort = boundPort;
        // 计数器**不能**在这里清零：`[0]` 契约自检（Program.cs 的 ContractSelfCheck）在
        // 本方法之前就跑完了，它的 FAIL 已经记进 `_failures`；清零等于把「proto 元数据对不上」
        // 这种真失败从退出码里抹掉（B 注入一条 `[0]` 失败实测：清零后在 c614933 上是
        // `FAIL [0] …` + `== 自测通过 ==` + EXIT=0）。进程只走一条路径，计数器本来也不会累加。
        using (var c1 = FrameClient.For(boundPort, clientTransport))
        {
            // ── 粘包：C2G_LoginRequest + Heartbeat 一次写入 ──
            var login = MakeProto(MsgIds.C2G_LoginRequest, 1,
                Cred(account));
            var hb = FrameCodec.ToArray(
                new Frame(FrameFlags.Heartbeat, 0, 0, ReadOnlyMemory<byte>.Empty));
            await c1.SendAsync(Concat(login, hb)).ConfigureAwait(false);

            var loginResp = await c1.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "G2C_LoginResponse").ConfigureAwait(false);
            var lr = G2C_LoginResponse.Parser.ParseFrom(loginResp.Payload.ToArray());
            uid = lr.PlayerId;
            CheckEq("[1] 粘包 G2C_LoginResponse.error", lr.Error, ErrorCode.Unspecified);
            Check("[1] 粘包 G2C_LoginResponse.player_id 非 0", uid != 0, $"(实际 {uid})");

            await c1.WaitForAsync(f => f.IsHeartbeat, "Heartbeat pong").ConfigureAwait(false);
            Check("[1] 心跳 pong 收到", true);

            // ── 等待超时不能弄坏连接 ──
            // ClientWebSocket 的 ReceiveAsync 一看到取消令牌就 Abort 整条连接，所以客户端的
            // 取消只能落在「等」这一层。故意等一个永远不来的包，再确认这条连接还能继续收帧。
            bool timedOut = false;
            try
            {
                await c1.WaitForAsync(_ => false, "永不匹配的包").ConfigureAwait(false);
            }
            catch (OperationCanceledException) { timedOut = true; }
            Check("[1] 等待超时以取消结束而不是崩连接", timedOut);
            await c1.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 21, Cred(account))).ConfigureAwait(false);
            await c1.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 21, "超时后仍能收帧").ConfigureAwait(false);
            Check("[1] 超时后连接仍可继续收帧", true);

            // ── 半包：第二条请求拆成两段发 ──
            var login2 = MakeProto(MsgIds.C2G_LoginRequest, 2,
                Cred(account));
            await c1.SendAsync(login2.AsMemory(0, 5).ToArray()).ConfigureAwait(false);
            await Task.Delay(30).ConfigureAwait(false);
            await c1.SendAsync(login2.AsMemory(5).ToArray()).ConfigureAwait(false);
            await c1.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 2, "半包 G2C_LoginResponse").ConfigureAwait(false);
            Check("[2] 半包拆帧正常", true);

            // ── 推送：kind=notify 不回包，服务端按 uid 推 kind=push 消息 ──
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
                var client = FrameClient.For(boundPort, clientTransport);
                await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 300 + k,
                    Cred(account))).ConfigureAwait(false);
                await client.WaitForAsync(
                    f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 300 + k, "burst login")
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
        using (var c2 = FrameClient.For(boundPort, clientTransport))
        {
            await c2.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 3,
                Cred(account))).ConfigureAwait(false);
            await c2.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 3, "重连 G2C_LoginResponse")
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
                JsonSerializer.SerializeToUtf8Bytes(new HotPing { Value = 5 }, DemoJson.Default.HotPing)));
            await c2.SendAsync(hot).ConfigureAwait(false);
            var hotPong = await c2.WaitForAsync(f => f.MsgId == MsgIds.HotPong, "HotPong").ConfigureAwait(false);
            CheckEq("[7] 热更模块响应 reqId", hotPong.RequestId, 9);
            CheckEq("[7] 热更模块响应 MsgId", hotPong.MsgId, MsgIds.HotPong);
            // 回包值走的是「注入进来的 HotEcho」：模块构造参数拿到它，handler 再从模块转交。
            // 绑成 5+3 才对得上；如果哪天退回 new HotEcho(...) 自建，这里会先红。
            var hotBody = JsonSerializer.Deserialize(hotPong.Payload.Span, DemoJson.Default.HotPong)!;
            CheckEq("[67] 注入服务参与热更回包", hotBody.Value, 8);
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
                expectedMsgId: MsgIds.AddCoinsRes);
            bool rejected = false;
            try { rpc.TryComplete(reqId, MsgIds.G2C_LoginResponse, new object()); }
            catch (RpcProtocolException) { rejected = true; }
            bool stillWaits = false;
            try { await waiting.ConfigureAwait(false); }
            catch (TimeoutException) { stillWaits = true; }
            Check("[11] 错 MsgId 的响应不能完成挂起调用", rejected && stillWaits,
                $"(拒绝={rejected}，仍等到超时={stillWaits})");

            int okId = rpc.NextRequestId();
            var ok = rpc.Register(okId, TimeSpan.FromSeconds(2), CancellationToken.None,
                expectedMsgId: MsgIds.AddCoinsRes);
            rpc.TryComplete(okId, MsgIds.AddCoinsRes, "done");
            CheckEq("[11] 正确 MsgId 的响应正常完成", (string?)await ok.ConfigureAwait(false), "done");
        }

        // ── 停服排空：handler 在途时停服，已接的写入不能丢 ──
        {
            var drainRepo = new InMemoryStateRepository<PlayerState>();
            var drainTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            var drainServer = new ServerHost(drainTransport, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(5),
                AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
                ActorFactory = (id, clock) => new PlayerActor(id, drainRepo, clock, TimeSpan.FromMilliseconds(100)),
            });
            drainServer.Serializers.RegisterAll();
            drainServer.RegisterGenerated();
            // 只拖慢 AddCoins：制造「帧已经到了、handler 还在跑」的窗口
            var slow = new SlowMiddleware(MsgIds.AddCoinsReq, TimeSpan.FromMilliseconds(300));
            drainServer.Middlewares.Add(slow);
            await drainServer.StartAsync().ConfigureAwait(false);

            using (var drainClient = new FrameClient(drainTransport.BoundPort))
            {
                long duid = DemoUids.Of("drain");
                await drainClient.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 901, Cred("drain")))
                    .ConfigureAwait(false);
                await drainClient.WaitForAsync(
                    f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 901, "G2C_LoginResponse").ConfigureAwait(false);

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
                AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
                ActorFactory = (id2, clock) => new PlayerActor(id2, new InMemoryStateRepository<PlayerState>(), clock),
            });
            slowServer.Error += ex => { lock (slowErrors) slowErrors.Add(ex.Message); };
            // 慢消费者是预期内的拒绝，走 Notice 通道（Error 只留内部异常）
            slowServer.Notice += text => { lock (slowErrors) slowErrors.Add(text); };
            slowServer.Serializers.RegisterAll();
            slowServer.RegisterGenerated();
            slowServer.Middlewares.Add(new SlowMiddleware(MsgIds.AddCoinsReq, TimeSpan.FromMilliseconds(300)));
            await slowServer.StartAsync().ConfigureAwait(false);

            long floodUid;
            FrameClient? flooder = null;
            try
            {
                flooder = new FrameClient(slowTransport.BoundPort);
                await flooder.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 21, Cred("flood")))
                    .ConfigureAwait(false);
                await flooder.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 21, "flood login")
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
                    await next.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 22, Cred("next")))
                        .ConfigureAwait(false);
                    await next.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 22, "next login")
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
                AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
                ActorFactory = (id2, clock) => new PlayerActor(id2, new InMemoryStateRepository<PlayerState>(), clock),
            });
            capServer.Error += ex => { lock (capErrors) capErrors.Add(ex.Message); };
            capServer.Notice += text => { lock (capErrors) capErrors.Add(text); };
            capServer.Serializers.RegisterAll();
            capServer.RegisterGenerated();
            await capServer.StartAsync().ConfigureAwait(false);

            using (var first = new FrameClient(capTransport.BoundPort))
            {
                await first.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 11, Cred("cap1")))
                    .ConfigureAwait(false);
                await first.WaitForAsync(
                    f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 11, "cap login").ConfigureAwait(false);

                using (var second = new FrameClient(capTransport.BoundPort))
                {
                    bool rejected = false;
                    try
                    {
                        await second.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 12, Cred("cap2")))
                            .ConfigureAwait(false);
                        await second.WaitForAsync(
                            f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 12, "cap2 login")
                            .ConfigureAwait(false);
                    }
                    catch (Exception) { rejected = true; }
                    lock (capErrors)
                        Check("[14] 超过 MaxConnections 的连接被拒", rejected && capErrors.Any(e => e.Contains("连接数已达上限")),
                            $"(被断开={rejected}，报错={string.Join(" | ", capErrors)})");
                }

                // 拒连不能影响已有的连接
                await first.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 13,
                    Cred("cap1"))).ConfigureAwait(false);
                await first.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 13, "cap still alive")
                    .ConfigureAwait(false);
                Check("[14] 拒连不影响已连上的连接", true);
            }
            await capServer.DisposeAsync().ConfigureAwait(false);
        }

        await SpamIsRateLimitedAsync().ConfigureAwait(false);

        await ResentRequestRunsOnceAsync().ConfigureAwait(false);

        await TokenBoundariesAsync().ConfigureAwait(false);

        await ConnectionCapSurvivesEvictionAsync().ConfigureAwait(false);

        await ThrowingHandlerCanBeRetriedAsync().ConfigureAwait(false);

        await HeartbeatDoesNotBypassRateLimitAsync().ConfigureAwait(false);

        await ReconnectResetsRequestIdsAsync().ConfigureAwait(false);

        await InboundByteBudgetAsync().ConfigureAwait(false);
        await CrossServerEnqueueCopiesPayloadAsync().ConfigureAwait(false);
        await RpcResponseCountsAgainstByteBudgetAsync().ConfigureAwait(false);
        await ConnectionDeadlinesAsync().ConfigureAwait(false);
        await UnsubscribedNoticeIsNotSilentAsync().ConfigureAwait(false);
        await WriteFailuresAreCountedAsync().ConfigureAwait(false);
        await LoginStormAsync().ConfigureAwait(false);

        await IdleAndBudgetAsync().ConfigureAwait(false);

        await SendTimeoutAsync().ConfigureAwait(false);

        await DuplicateLoginAsync().ConfigureAwait(false);
        await TokenRevocationAsync().ConfigureAwait(false);
        await TlsTransportAsync().ConfigureAwait(false);
        await PermissionBoundaryAsync().ConfigureAwait(false);
        await KeyRotationAsync().ConfigureAwait(false);

        await DurableCommitBeforeReplyAsync().ConfigureAwait(false);
        await CommitFailureIsNotSuccessAsync().ConfigureAwait(false);
        await IdempotencySurvivesReconnectAsync().ConfigureAwait(false);
        await IdempotencySurvivesRestartAsync().ConfigureAwait(false);
        await IdempotencyLedgerIsOptInAndBoundedAsync().ConfigureAwait(false);
        await IdempotencyLedgerCoversRetryWindowAsync().ConfigureAwait(false);
        await IdemKeyValidationAsync().ConfigureAwait(false);

        await StaleVersionCannotOverwriteAsync().ConfigureAwait(false);

        await SessionTicketIsBoundToSessionAsync().ConfigureAwait(false);
        await ActorLifecycleAsync().ConfigureAwait(false);
        await FlushConflictSealsInstanceAsync().ConfigureAwait(false);
        await InjectionAsync().ConfigureAwait(false);
        await KcpLifecycleAsync().ConfigureAwait(false);
        await KcpPumpAsync().ConfigureAwait(false);
        await KcpConnectionCapAsync().ConfigureAwait(false);
        await PlayerRoutingAsync().ConfigureAwait(false);

        // ── [17] 身份来自服务端签发的令牌，不来自客户端自报的账号 ──
        {
            long authUid;
            // ① 未认证就发业务消息：必须被闸门拦下，handler 一次都不执行
            var before = ServerHostProbe.CoinsOf(server, DemoUids.Of(account));
            using (var anon = FrameClient.For(boundPort, clientTransport))
            {
                await anon.SendAsync(MakeProto(MsgIds.AddCoinsReq, 41, new AddCoinsReq { Delta = 99 }))
                    .ConfigureAwait(false);
                var denied = await TryWaitForAsync(anon,
                    f => f.RequestId == 41 && (f.Flags & FrameFlags.Error) != 0).ConfigureAwait(false);
                CheckEq("[17] 未认证的业务请求回 401",
                    denied is null ? -1 : ErrorPayload.Decode(denied.Value.Payload.Span).Code, (int)ErrorCodes.Unauthorized);

                // ② 伪造令牌：签名不对，登录本身被拒
                await anon.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 42,
                    new C2G_LoginRequest { Account = account, Ticket = "22473.9999999999.AAAA", ProtocolVersion = MsgIds.ContractVersion })).ConfigureAwait(false);
                var forged = await TryWaitForAsync(anon,
                    f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 42).ConfigureAwait(false);
                CheckEq("[17] 伪造令牌登录被拒",
                    forged is null ? -1 : (int)G2C_LoginResponse.Parser.ParseFrom(forged.Value.Payload.ToArray()).Error,
                    (int)ErrorCode.TokenExpired);

                // ③ 冒名：拿自己的合法票，但把 account 改成别人。
                //    身份只认票里的 uid，账号字段不参与鉴权。
                var mine = Tokens.Issue(9001, DateTimeOffset.UtcNow.AddMinutes(5));
                await anon.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 43,
                    new C2G_LoginRequest { Account = account, Ticket = mine, ProtocolVersion = MsgIds.ContractVersion })).ConfigureAwait(false);
                var spoof = await TryWaitForAsync(anon,
                    f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 43).ConfigureAwait(false);
                authUid = spoof is null ? 0 : G2C_LoginResponse.Parser.ParseFrom(spoof.Value.Payload.ToArray()).PlayerId;
                CheckEq("[17] 登录身份取自令牌而非 account 字段", authUid, 9001L);

                // ④ 已认证的连接不能换成另一个 uid
                await anon.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 44,
                    Cred(account))).ConfigureAwait(false);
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
            leakServer.Router.Register(MsgIds.AddCoinsReq, new ExplodingHandler(), MsgIds.AddCoinsRes);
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

        if (!usingDurableStore)
        {
            var saved = await repository.LoadAsync(StateKey.Of(ActorId.Player(uid)), CancellationToken.None).ConfigureAwait(false);
            CheckEq("[9] 仓储快照 coins", saved?.State.Coins, 10L);
            Check("[9] 仓储快照 loginCount > 0", saved?.State.LoginCount > 0, $"(实际 {saved?.State.LoginCount})");
            Check("[9] 落库版本号 > 0", saved?.Version > 0, $"(version={saved?.Version})");
        }
        else
        {
            // 跳过必须看得见：durable store 下这三条不跑，自测条数随之少 3 条。不写这一行，
            // 「MySQL 模式全绿」与「那 3 条压根没跑」在输出上长得一模一样。
            // 这三条由仓储实测（verify_mysql.sh / verify_mongo.sh）用真库覆盖——那里能直接
            // 读到 version 与落库内容，而且不依赖自测持有的那份仓储引用。
            // 一条断言一行：verify.sh 的 6b 步用 `PASS + [skip] == tcp 的条数` 做等价检查，
            // 三合一写成一行会让这个等式永远差 2，然后被当成噪音忽略。
            Skip("[9] 仓储快照 coins", "durable store 模式下由仓储实测覆盖");
            Skip("[9] 仓储快照 loginCount", "durable store 模式下由仓储实测覆盖");
            Skip("[9] 仓储快照 版本号", "durable store 模式下由仓储实测覆盖");
        }

        await StateKeyIsContractAsync().ConfigureAwait(false);

        await TopologyIsCompileTimeAsync().ConfigureAwait(false);
        await DedupeShardsAsync().ConfigureAwait(false);
        await DedupeExpiryAndGenerationAsync().ConfigureAwait(false);
        await ExpiredIdemTokenIsRejectedAsync().ConfigureAwait(false);
        await ExpiredRequestIdIsRejectedAsync().ConfigureAwait(false);

        // ── [26] 时钟注入：窗口、宽限、空闲都从同一个 IClock 读，时间可整段推进 ──
        {
            var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

            // ① 去重窗口：同一键在窗口内回放原帧，推进过窗口后是全新请求
            var dedupe = new RequestDeduplicator(capacity: 8, window: TimeSpan.FromSeconds(30), clock: clock);
            var dupKey = RequestDeduplicator.Key.OfRequest(uid: 1, connectionId: 1, msgId: MsgIds.AddCoinsReq, requestId: 7);
            Check("[26] 首次请求进入执行", dedupe.TryBegin(dupKey, out _, out _, out var dupLease));
            dedupe.Complete(dupKey, dupLease, new byte[] { 1 });
            Check("[26] 窗口内重放命中原帧",
                !dedupe.TryBegin(dupKey, out var cached, out _, out _) && cached is { Length: 1 },
                $"(cached={(cached is null ? "null" : cached.Length.ToString())})");
            clock.Advance(TimeSpan.FromSeconds(31));
            // D1（S0-6）：窗口外的同键重发既不能重放（结果可能已被后续请求改过），
            // 也不能重新执行（那正是双扣）——拒绝，让客户端换个幂等键重来。
            Check("[26] 窗口过期后同键重发被拒（D1：不重新执行）",
                !dedupe.TryBegin(dupKey, out var afterWindow, out var windowOutcome, out _)
                && windowOutcome == DedupeOutcome.Expired && afterWindow is null,
                $"(outcome={windowOutcome})");

            // ①' 容量是硬上限：表里全在执行中时，放弃登记新请求而不是顶掉执行中的条目。
            // 顶掉执行中的条目 = 同号重试会真的再执行一次，双扣币比少一次重放保护严重得多。
            var full = new RequestDeduplicator(capacity: 2, window: TimeSpan.FromSeconds(30), clock: clock);
            RequestDeduplicator.Key KeyOf(int requestId) => RequestDeduplicator.Key.OfRequest(
                uid: 1, connectionId: 1, msgId: MsgIds.AddCoinsReq, requestId: requestId);
            Check("[50] 三条执行中的请求都能登记（前两条）",
                full.TryBegin(KeyOf(1), out _, out _, out var fullLease1)
                && full.TryBegin(KeyOf(2), out _, out _, out _));
            Check("[50] 表满且全在执行中时，新请求照常执行",
                full.TryBegin(KeyOf(3), out var thirdCached, out _, out var thirdLease) && thirdCached is null);
            CheckEq("[50] 容量没有被撑破", full.Count, 2);
            full.Complete(KeyOf(3), thirdLease, new byte[] { 3 });
            CheckEq("[50] 放弃登记的请求完成后不会偷偷回到表里", full.Count, 2);
            Check("[50] 执行中的条目仍在表里（重试仍被拦）",
                !full.TryBegin(KeyOf(1), out _, out _, out _) && !full.TryBegin(KeyOf(2), out _, out _, out _));
            full.Complete(KeyOf(1), fullLease1, new byte[] { 1 });
            Check("[50] 已完成但未过墓碑期也不挤掉：新请求放弃登记",
                full.TryBegin(KeyOf(4), out _, out var stillFull, out _)
                && stillFull == DedupeOutcome.Unregistered && full.Count == 2,
                $"(outcome={stillFull}, count={full.Count})");
            clock.Advance(TimeSpan.FromSeconds(31) + RequestDeduplicator.DefaultExpiryRetention);
            Check("[50] 过了 window + retain 才允许回收/重新登记",
                full.TryBegin(KeyOf(4), out _, out var afterRetain, out _)
                && afterRetain == DedupeOutcome.First && full.Count == 1,
                $"(outcome={afterRetain}, count={full.Count})");

            // ①'' 两种静默失效必须可数：它们是运维唯一能看见「幂等保护已经不如配置」的通道。
            // 只断言行为不够——行为对、但数字没出来，等于下一次偶发双扣时仍然无从查起。
            CheckEq("[50] 放弃登记计入 Dropped", full.Dropped, 2L);
            CheckEq("[50] 容量上限可从实例读到（Dropped/Evicted 是否异常要对着它看）", full.Capacity, 2);
            // 真过期才允许容量淘汰：先让队头（A）比队尾（B）晚过期，再走到 B 刚过 retain、A 还没过，
            // 这样 Sweep 停在队头，容量扫描才能在队尾找到唯一可淘汰的那一条。
            var evictClock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var evicting = new RequestDeduplicator(capacity: 2, window: TimeSpan.FromSeconds(30), clock: evictClock);
            evicting.TryBegin(KeyOf(1), out _, out _, out var evictLease1);
            evicting.TryBegin(KeyOf(2), out _, out _, out var evictLease2);
            evictClock.Advance(TimeSpan.FromSeconds(5));
            evicting.Complete(KeyOf(2), evictLease2, new byte[] { 2 });   // B 的 expires = 35
            evictClock.Advance(TimeSpan.FromSeconds(24));
            evicting.Complete(KeyOf(1), evictLease1, new byte[] { 1 });   // A 的 expires = 59
            evictClock.Advance(TimeSpan.FromSeconds(606));                // t=635：B 过 retain，A 未过
            Check("[50] 表满时只挤掉真过期的条目，队头未过 retain 就不动它",
                evicting.TryBegin(KeyOf(3), out _, out var evictOutcome, out _)
                && evictOutcome == DedupeOutcome.First && evicting.Count == 2,
                $"(outcome={evictOutcome}, count={evicting.Count})");
            CheckEq("[50] 挤掉真过期条目计入 Evicted（重放窗口被容量压缩）", evicting.Evicted, 1L);
            CheckEq("[50] 挤掉不是丢弃：Dropped 仍为 0", evicting.Dropped, 0L);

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

        await RpcIsolationAsync();
        await FrameSizeLimitAsync();
        await MetricsSnapshotAsync();
        await RpcNestedCallAsync();
        await RpcResponseBoundariesAsync();
        await TicketSweepAsync();
        await CompositeTransportAsync();
        await LoginCredentialPathsAsync();
        await TelemetryAsync();
        await TimersAsync();
        await LanesAsync();
        await QuotasAsync();
        await PersistFailuresAsync();
        await PersistenceResilienceAsync();
        await WaitCycleAsync();
        await IdempotencyLedgerAsync();
        await HotMessageAsync();
        await ProtocolVersionAsync();
        await ForwardingAsync();
        await MeshHealthAsync();
        await PrometheusAsync();
        await DebugActorsAsync();
        await StateBytesAsync();
        await TimerChunkedRecoveryAsync();
        await ConfigProbeAsync();
        await ProbeAddressAsync();
        await SecretsAsync();
        await SchemaMigrationsAsync();
        await StoreResilienceAsync();
        await CrossBackoffAsync();
        NodeTableAsync();
        await MembershipWireAsync();
        await OutboxAsync();
        await HotMessageAsync();
        await PushAsync();
        await DistributionAsync();
        await IdemTokenAsync();
        await SharedCrossNodeStoresAsync();
        await ChaosAsync();
        await BattleAsync();
        await BattleVerifyAsync();
        await CrossBattleAsync();
        await CrossServerAsync();
        await PlaintextBindingAsync();
        await SelfTestPlacement.RunAsync();
        await SelfTestLease.RunAsync(clientTransport);
        await SelfTestLoginClaims.RunAsync();
        await SelfTestRedirect.RunAsync();
        await SelfTestMeshObservability.RunAsync();
        await SelfTestRingChange.RunAsync();
        await SelfTestFencing.RunAsync();
        await SelfTestClusterBackup.RunAsync();
        await DeviceKickAsync();
        await AdminMessagesAsync();
        PartitionContractAsync();
        MongoShapeChecks();
        await WriteBatchAsync();
        await DrainAsync().ConfigureAwait(false);
        await HostStopAsync();
        await AskOutcomeAsync();
        await MessageBoundaryAsync();
        await WsHandshakeAsync();
        await TransportStopAsync();
        return _failures;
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
                "MongoCommandException: connect failed mongodb://admin:hunter2@10.0.0.7:27017/apex");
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
        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => throw new InvalidOperationException("仓储不可用（自测注入）");

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, long? fence, CancellationToken ct)
            => Task.FromResult(expectedVersion + 1);

        public Task DeleteAsync(StateKey key, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// 模拟「另一个进程抢先写了同一条状态」：第一次写入正常，之后借别人的手把版本推高，
    /// 让本 Actor 的下一次落库撞上版本冲突。
    /// </summary>
    private sealed class ConflictRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();
        public int Interferences { get; private set; }

        public void InterfereWith(StateKey key, long expectedVersion, PlayerState state)
        {
            _inner.SaveAsync(key, state, expectedVersion, CancellationToken.None).GetAwaiter().GetResult();
            Interferences++;
        }

        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, long? fence, CancellationToken ct)
            => _inner.SaveAsync(key, state, expectedVersion, ct);

        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);
    }

    private static async Task<long> CollectMaxCoinsAsync(FrameClient client, int count)
    {
        long max = 0;
        for (int i = 0; i < count; i++)
        {
            var frame = await client.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes, "AddCoinsRes").ConfigureAwait(false);
            max = Math.Max(max, AddCoinsRes.Parser.ParseFrom(frame.Payload.ToArray()).Coins);
        }
        return max;
    }

    private static async Task<long> QueryCoinsAsync(FrameClient client, long uid, int reqId)
    {
        await client.SendAsync(MakeProto(MsgIds.GetProfileReq, reqId,
            new GetProfileReq { Uid = uid })).ConfigureAwait(false);
        var frame = await client.WaitForAsync(
            f => f.MsgId == MsgIds.GetProfileRes && f.RequestId == reqId, "GetProfileRes")
            .ConfigureAwait(false);
        return GetProfileRes.Parser.ParseFrom(frame.Payload.ToArray()).Coins;
    }

    /// <summary>客户端侧也用 MsgMeta.DefaultFlags：FrameFlags 不再手写，由号表的 kind 推导。</summary>
    internal static byte[] MakeProto<T>(int msgId, int reqId, T body) where T : IMessage
        => FrameCodec.ToArray(new Frame(MsgMeta.DefaultFlags(msgId), msgId, reqId, body.ToByteArray()));

    /// <summary>带幂等键的请求帧（Plan 03 #10）：帧头多 8 字节，重连重发也只执行一次。</summary>
    internal static byte[] MakeProtoWithToken<T>(int msgId, int reqId, T body, long idemToken)
        where T : IMessage
        => FrameCodec.ToArray(
            new Frame(MsgMeta.DefaultFlags(msgId), msgId, reqId, body.ToByteArray(), idemToken));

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
