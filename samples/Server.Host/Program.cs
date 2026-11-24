using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
using NexTs.Transport;
using NexTs.Transport.Kcp;
using NexTs.Transport.Tcp;
using NexTs.Transport.WebSocket;

namespace NexTs.Demo;

internal static partial class Program
{
    internal static int _failures;

    /// <summary>演示用的签名令牌。真实部署里密钥来自 KMS/环境变量，重启即换。</summary>
    /// <summary>管理侧权限名。声明在宿主里，核心不认任何具体权限名。</summary>
    internal const string AdminPermission = "admin";

    internal static readonly SignedToken Tokens = SignedToken.CreateRandom();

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

    private static async Task<int> Main(string[] args)
    {
        if (Array.IndexOf(args, "--mongo-cancellation-only") >= 0)
        {
            await MongoCancellationAsync();
            return _failures == 0 ? 0 : 1;
        }
        if (Array.IndexOf(args, "--actor-lifecycle-only") >= 0)
        {
            await ActorLifecycleAsync();
            return _failures == 0 ? 0 : 1;
        }
        if (Array.IndexOf(args, "--kcp-lifecycle-only") >= 0)
        {
            await KcpLifecycleAsync();
            return _failures == 0 ? 0 : 1;
        }
        // 先读参数：仓储探针是另一套判据，不能把主自测的表头混进它的输出
        // 联调模式：起服务但不跑自测，等服务端与客户端互通装置来连（见 next/tools/ci/interop.sh）
        bool serve = Array.IndexOf(args, "--serve") >= 0;
        string? mongo = null;
        string? mongoProbe = null;
        string? probeDb = null;
        // 传输由命令行选：默认裸 TCP，--ws 换 WebSocket，--kcp 换 KCP（UDP）。
        // 三者帧格式逐字节相同，换的只是字节怎么搬 —— 这正是 ITransport 想验证的那件事。
        bool ws = Array.IndexOf(args, "--ws") >= 0;
        bool kcp = Array.IndexOf(args, "--kcp") >= 0;
        // --tls 只对裸 TCP 有效：WS 的加密要靠 https 前缀 + 系统证书绑定（未实现，见缺口清单），
        // KCP 是 UDP，TLS 根本套不上去。
        bool tls = Array.IndexOf(args, "--tls") >= 0;
        int soakSeconds = 0;
        int soakClients = 8;
        // 纯客户端压测（分配归因用）：连一个已经在跑的服务端，自己不算服务端那半。
        int loadPort = 0;
        int loadSeconds = 20;
        int loadClients = 8;
        string? loadTokens = null;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--mongo") mongo = args[i + 1];
            if (args[i] == "--mongo-probe") mongoProbe = args[i + 1];
            if (args[i] == "--mongo-probe-db") probeDb = args[i + 1];
            if (args[i] == "--soak") soakSeconds = int.Parse(args[i + 1]);
            if (args[i] == "--soak-clients") soakClients = int.Parse(args[i + 1]);
            if (args[i] == "--load") loadPort = int.Parse(args[i + 1]);
            if (args[i] == "--load-seconds") loadSeconds = int.Parse(args[i + 1]);
            if (args[i] == "--load-clients") loadClients = int.Parse(args[i + 1]);
            if (args[i] == "--load-tokens") loadTokens = args[i + 1];
        }

        // AOT：内存仓储的状态快照必须走 source-gen 元数据。反射式 JSON 在 Native AOT 下被关掉，
        // 而它是在 Actor 提交路径上抛的——表现为「所有经济操作提交失败」而不是一句启动错误。
        InMemoryStateRepository<PlayerState>.DefaultTypeInfo = DemoJson.Default.PlayerState;

        // 纯客户端压测：不建服务端，连已经在跑的 --serve 进程。
        // 票据从服务端日志里抄（密钥在那边随机生成，客户端签不出来），文件每行 account:token。
        if (loadPort > 0)
        {
            if (loadTokens is null) throw new ArgumentException("--load 需要 --load-tokens <文件>", nameof(args));
            var creds = new List<(string, string)>();
            foreach (string line in File.ReadAllLines(loadTokens))
            {
                int sep = line.IndexOf(':');
                if (sep > 0) creds.Add((line[..sep], line[(sep + 1)..]));
            }
            if (creds.Count == 0) throw new ArgumentException($"票据文件里没有可用行：{loadTokens}", nameof(args));
            // 300 条连接同时建、每条都阻塞在 connect 上：线程池从 8 个线程慢慢爬，
            // 爬的过程中有 worker 还没开始干活就撞上 3s 登录窗口——那是测量端排队，不是服务端。
            // 所以把最小线程数一次抬到连接数以上，别让工具自己的饥饿写进被测对象的延迟里。
            ThreadPool.GetMinThreads(out int minWorker, out int minIo);
            ThreadPool.SetMinThreads(Math.Max(minWorker, loadClients + 16), Math.Max(minIo, loadClients + 16));
            await Soak.RunClientAsync(loadPort, loadSeconds, loadClients, creds).ConfigureAwait(false);
            Console.WriteLine(_failures == 0 ? "== load 通过 ==" : $"== load 失败：{_failures} 项 ==");
            return _failures == 0 ? 0 : 1;
        }

        // soak 是时间维度的判据，跑几分钟，所以和主自测分开：它自带一台服务端和一套参数
        if (soakSeconds > 0)
        {
            await Soak.RunAsync(soakSeconds, soakClients).ConfigureAwait(false);
            Console.WriteLine(_failures == 0 ? "== soak 通过 ==" : $"== soak 失败：{_failures} 项 ==");
            return _failures == 0 ? 0 : 1;
        }

        // 仓储探针要真 mongod，所以与主自测分开跑；这条分支跑完直接返回，不建 transport
        if (mongoProbe is not null)
        {
            await MongoProbe.RunAsync(mongoProbe, probeDb).ConfigureAwait(false);
            Console.WriteLine(_failures == 0 ? "== 仓储实测通过 ==" : $"== 仓储实测失败：{_failures} 项 ==");
            return _failures == 0 ? 0 : 1;
        }

        Console.WriteLine("== NexTs v3 自测 ==");

        // [0] 契约自检：全部由 msg_id.json 的 kinds / resp 编译期推导，不是手写常量
        CheckEq("[0] ResponseOf(C2G_LoginRequest)", MsgMeta.ResponseOf(MsgIds.C2G_LoginRequest), MsgIds.G2C_LoginResponse);
        CheckEq("[0] KindOf(ChatPush)", MsgMeta.KindOf(MsgIds.ChatPush), MessageKind.Push);
        CheckEq("[0] KindOf(BroadcastNotify)", MsgMeta.KindOf(MsgIds.BroadcastNotify), MessageKind.Notify);

        // 默认零外部依赖；传 --mongo mongodb://localhost:27017 切到 MongoDB
        IStateRepository<PlayerState> repository = mongo is null
            ? new InMemoryStateRepository<PlayerState>()
            : MongoStateRepository<PlayerState>.Create(new MongoOptions { ConnectionString = mongo });
        Console.WriteLine($"storage = {(mongo is null ? "InMemory" : "MongoDB")}");

        TlsServerOptions? tlsOptions = null;
        if (tls && (ws || kcp))
        {
            Console.WriteLine($"[tls] 只支持裸 TCP：当前是 {(ws ? "--ws" : "--kcp")}，未做该通道的加密");
            return 2;
        }
        if (tls)
        {
            string? pfx = Environment.GetEnvironmentVariable("NEXTS_TLS_PFX");
            if (!string.IsNullOrEmpty(pfx))
            {
                tlsOptions = new TlsServerOptions
                {
                    Certificate = new X509Certificate2(
                        pfx, Environment.GetEnvironmentVariable("NEXTS_TLS_PFX_PASSWORD")),
                };
            }
            else
            {
                // 没有证书时用运行时自签名：只够联调与自测，域名与信任链都不对。
                var devCertificate = FrameClient.CreateSelfSigned("nexts-dev");
                Console.WriteLine(
                    $"[tls] 未给 NEXTS_TLS_PFX，用临时开发证书 sha256={devCertificate.GetCertHashString(HashAlgorithmName.SHA256)}");
                tlsOptions = new TlsServerOptions { Certificate = devCertificate };
            }
        }
        TcpServerTransport? tcpTransport = ws || kcp ? null : new TcpServerTransport(IPAddress.Loopback, 0, tlsOptions);
        WebSocketServerTransport? wsTransport = ws ? new WebSocketServerTransport(IPAddress.Loopback, 0) : null;
        KcpServerTransport? kcpTransport = kcp ? new KcpServerTransport(IPAddress.Loopback, 0) : null;
        ITransport transport = tcpTransport is not null
            ? tcpTransport
            : wsTransport is not null ? wsTransport : kcpTransport!;
        // accept 失败不是断链：循环会退避重试，但必须留痕，否则端口在听、没人接连接也看不出来
        if (tcpTransport is not null)
            tcpTransport.AcceptError += ex => Console.WriteLine($"[accept-error] {ex.GetType().Name}: {ex.Message}");
        if (wsTransport is not null)
            wsTransport.AcceptError += ex => Console.WriteLine($"[accept-error] {ex.GetType().Name}: {ex.Message}");
        if (kcpTransport is not null)
            kcpTransport.TransportError += ex => Console.WriteLine($"[transport-error] {ex.GetType().Name}: {ex.Message}");
        // 未认证名额默认是 MaxConnections 的 25%（1024 → 256）。300 个玩家同时重连时，
        // 超出的那些会在登录前就被拒——实测（scripts/soak-split.sh，300 连接）50/300 登录失败，
        // 而拒绝在客户端看起来就是「入口坏了」。容量假设属于部署方，所以留一个显式旋钮：
        // 重连风暴演练与跨进程压测都要把它设到 >= 同时登录的连接数。
        int maxUnauthenticated = int.TryParse(Environment.GetEnvironmentVariable("MAX_UNAUTH"), out int mu) && mu > 0
            ? mu
            : 0;
        var options = new ServerOptions
        {
            MaxUnauthenticatedConnections = maxUnauthenticated,
            RpcTimeout = TimeSpan.FromSeconds(2),
            ActorFactory = (id, clock) => new PlayerActor(id, repository, clock, TimeSpan.FromMilliseconds(200)),
            ActorIdleTimeout = TimeSpan.FromSeconds(30),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            // 广播影响所有在线玩家，属于管理侧操作：只有 admin 能发
            MessagePermissions = new Dictionary<int, string>
            {
                [MsgIds.BroadcastNotify] = AdminPermission,
            },
            // 顶号只发给真在服务的那条：主自测里同一个账号会故意在多条连接上并发压同一个
            // actor（[4] 那几条），打开会把它们互相踢掉，判据就变成在测错误的东西。
            KickDuplicateLogins = serve,
            DuplicateLoginNotice = _ => new Frame(FrameFlags.Notify, MsgIds.G2C_LoginPush, 0,
                new G2C_LoginPush { Error = ErrorCode.Kicked }.ToByteArray()),
        };
        var server = new ServerHost(transport, options);
        // 两条凭据路径都由宿主注入：handler 只认校验出来的 uid，不认客户端自报的账号。
        // 密码路径算 21 万轮 PBKDF2；票路径只验签，为的就是省掉那次哈希。
        LoginHandler.VerifyPassword = DemoAccounts.Verify;
        LoginHandler.VerifyTicket = Tokens.VerifyClaims;
        // 恢复码用独立密钥做 HMAC 派生，不复用票据签名器：票据寿命上限 7 天，
        // 而恢复码要活几年；塞进同一个签发器只能靠放松上限，那会把票据的安全边界一起放松。
        LoginHandler.IssueRecoveryCode = RecoveryCodes.Of;
        // 会话票比起登录票活得久：重连要能静默重登，不能让用户每隔十分钟重新授权一次。
        // 票据死会话 id，所以一张泄露的票最多用到下一次登录为止。
        LoginHandler.IssueSession = (uid, sessionId, expiresAt) => Tokens.IssueSession(uid, expiresAt, sessionId);
        // 角色由 uid 查（uid 来自令牌），默认只把自测里的账号当管理员；
        // 真实部署从这里接运营后台/配置中心，而不是让客户端自报角色
        LoginHandler.PermissionsOfUid = uid =>
            uid == DemoUids.Of("tom") ? new[] { AdminPermission } : Array.Empty<string>();

        server.Error += ex => Console.WriteLine($"[error] {ex.GetType().Name}: {ex.Message}");
        if (server.Actors is not null)
            server.Actors.ActorError += (id, ex) => Console.WriteLine($"[actor-error] {id}: {ex.Message}");

        // ① protobuf 解析器：生成器产出的全量显式注册表（AOT 侧，无反射）
        server.Serializers.RegisterAll();
        // ② 宿主自有服务：框架不认识、但 handler / 热更模块构造参数点名的东西。
        //    必须在这里显式给出——生成器按类型 Require，缺一个就在这里抛，不会等到第一条消息。
        server.Services.Add(new HotEcho(increment: 3));
        // ③ handler：生成器产出的显式 new 表，替代 Assembly.GetTypes() 扫描
        server.RegisterGenerated();
        // ④ 中间件 + 热更模块：生成器产出的显式模块实例列表，替代 Activator.CreateInstance
        server.Middlewares.Add(new LoggingMiddleware());
        server.HotReload.LoadModules(HotReloadModules.CreateAll(server.Services));

        await server.StartAsync().ConfigureAwait(false);
        int boundPort = tcpTransport?.BoundPort ?? wsTransport?.BoundPort ?? kcpTransport!.BoundPort;
        Console.WriteLine($"listening 127.0.0.1:{boundPort}");
        // 端点前缀单独一行：联调装置按它拼 tcp:// / ws:// / kcp://，不用去猜传输。
        Console.WriteLine(ws ? "transport ws path=/ws/" : kcp ? "transport kcp" : "transport tcp");
        // 主自测里连「这条主服务器」的客户端必须跟着传输走；其余用例连的是它们自己
        // 新建的 TCP 服务器，客户端就留在 TCP（FrameClient 的默认构造）。
        FrameTransport clientTransport = ws ? FrameTransport.Ws : kcp ? FrameTransport.Kcp : FrameTransport.Tcp;

        if (serve)
        {
            // 票由进程内随机密钥签出，客户端造不出来 —— 只能由这里交出去，所以必须打印。
            // 端口用 0 让系统分配，联调装置从上面的 listening 行里解析。
            using var stop = new CancellationTokenSource();
            // SIGTERM 必须自己接：走 ProcessExit 时运行时只给很短的窗口就终止进程，排空被拦腰截断，
            // 而且退出码仍是 0——部署系统发的正是 SIGTERM，这正是「支持优雅停机」最容易假成的地方。
            // SIGINT（Ctrl-C）留给 Console.CancelKeyPress：.NET 的 Console 自己装了 SIGINT 处理，
            // 再注册一条 PosixSignal 会被它吞掉（实测：注册了也不再回调，进程停在那里不动）。
            void BeginShutdown(string reason)
            {
                Console.WriteLine($"== 收到 {reason}，开始摘流 ==");
                stop.Cancel();
            }
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; BeginShutdown("SIGINT"); };
            using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                BeginShutdown("SIGTERM");
            });
            // 摘流窗口：给出时间让探针被轮询到、让负载均衡把本节点从池里去掉。
            // 默认 0 = 不等待（本地调试/单机），生产上设 DRAIN_GRACE_MS=5000。
            int graceMs = int.TryParse(Environment.GetEnvironmentVariable("DRAIN_GRACE_MS"), out int g) && g > 0 ? g : 0;
            // 默认只发一组账号密码（联调装置用）。跨进程压测需要多条连接，每条一个账号——
            // 同一 uid 再登录会把上一条连接踢掉，所以账号数必须 >= 连接数。
            //
            // 这里给的是账号+密码而不是签好的票：联调要打的是生产路径（PBKDF2 校验），
            // 给票等于把被测的那一段绕过去了。演示账号表按需建档，密码是常量。
            string[] accounts = (Environment.GetEnvironmentVariable("SERVE_ACCOUNTS") ?? "interop")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var accountName in accounts)
            {
                Console.WriteLine($"interop-cred={accountName}:{DemoAccounts.DemoPassword}");
            }

            Console.WriteLine("== serve 模式：等待联调，Ctrl-C 结束 ==");
            // 单进程是硬前提，不是「暂时够用」：去重表、Players、ActorSystem 都在进程内，
            // 再起一个实例会静默地各跑一份。写在这里而不是只写进 README：运维看的是控制台。
            Console.WriteLine("单进程假设：去重表/Players/Actor 均在进程内，不要同机再起第二个实例（见 README 多实例部署）");
            Console.WriteLine($"停机：SIGINT/SIGTERM → 摘流（/healthz 回 503）→ 等 {graceMs}ms → 停传输并排空在途");
            // 运维面：只读探针 + 每 10 秒一行统计。
            // 探针起不来（端口被占）只打一行日志——卫生检查坏了不该让游戏服起不来。
            using var health = HealthProbe.Start(server, boundPort, Console.WriteLine);
            using var stats = StatsReporter.Start(server, Console.WriteLine);
            try
            {
                await Task.Delay(Timeout.Infinite, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 收到信号，正常退出
            }

            // 先摘流（探针立刻 503），再等负载均衡观察到，最后才停传输。
            server.BeginDraining();
            if (graceMs > 0) await Task.Delay(graceMs).ConfigureAwait(false);
            try
            {
                await server.StopAsync().ConfigureAwait(false);
                Console.WriteLine("== 排空完成 ==");
                return 0;
            }
            catch (TimeoutException)
            {
                // 排空有界：超时不是「再等一会儿」，是有在途写入没落库。退出码必须让编排看得见，
                // 否则滚动重启会在丢数据的同时报成功。
                Console.WriteLine("== 排空超时：仍有在途写入未完成 ==");
                return 2;
            }
        }

        const string account = "tom";
        long uid = 0;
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
        await ConnectionDeadlinesAsync().ConfigureAwait(false);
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
        await InjectionAsync().ConfigureAwait(false);
        await KcpLifecycleAsync().ConfigureAwait(false);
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

        await StateKeyIsContractAsync().ConfigureAwait(false);

        await TopologyIsCompileTimeAsync().ConfigureAwait(false);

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

            // ①' 容量是硬上限：表里全在执行中时，放弃登记新请求而不是顶掉执行中的条目。
            // 顶掉执行中的条目 = 同号重试会真的再执行一次，双扣币比少一次重放保护严重得多。
            var full = new RequestDeduplicator(capacity: 2, window: TimeSpan.FromSeconds(30), clock: clock);
            RequestDeduplicator.Key KeyOf(int requestId) => new(Uid: 1, ConnectionId: 1, MsgId: MsgIds.AddCoinsReq, RequestId: requestId);
            Check("[50] 三条执行中的请求都能登记（前两条）",
                full.TryBegin(KeyOf(1), out _) && full.TryBegin(KeyOf(2), out _));
            Check("[50] 表满且全在执行中时，新请求照常执行", full.TryBegin(KeyOf(3), out var thirdCached) && thirdCached is null);
            CheckEq("[50] 容量没有被撑破", full.Count, 2);
            full.Complete(KeyOf(3), new byte[] { 3 });
            CheckEq("[50] 放弃登记的请求完成后不会偷偷回到表里", full.Count, 2);
            Check("[50] 执行中的条目仍在表里（重试仍被拦）",
                !full.TryBegin(KeyOf(1), out _) && !full.TryBegin(KeyOf(2), out _));
            full.Complete(KeyOf(1), new byte[] { 1 });
            Check("[50] 腾出可淘汰的条目后，新请求才重新登记",
                full.TryBegin(KeyOf(4), out _) && full.Count == 2);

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
        await DrainAsync().ConfigureAwait(false);
        await HostStopAsync();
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
        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => throw new InvalidOperationException("仓储不可用（自测注入）");

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, CancellationToken ct)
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

        public Task<long> SaveAsync(StateKey key, PlayerState state, long expectedVersion, CancellationToken ct)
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
