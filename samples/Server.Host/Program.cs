using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Sockets;
using System.Text.Json;
using Google.Protobuf;
using NextBattle;
using Apex.Actors;
using Apex.CrossServer;
using Apex.Demo.Generated;
using Apex.Diagnostics;
using Apex.Distribution;
using Apex.Hosting;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Persistence.Mongo;
using Apex.Persistence.MySql;
using Apex.Persistence.Redis;
using Apex.Protocol;
using Apex.Routing;
using Apex.Security;
using Apex.Rpc;
using Apex.Server;
using Apex.Sessions;
using Apex.Time;
using Apex.Timers;
using Apex.Transport;
using Apex.Transport.Kcp;
using Apex.Transport.Tcp;
using Apex.Transport.WebSocket;


namespace Apex.Demo;

/// <summary>
/// 宿主：只负责选传输、装配服务端、起服务或把断言交给自测套件。
/// 演示业务在 samples/Demo.Server，断言在 tests/Apex.SelfTest —— 这里不定义任何业务类型。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // 参数读错必须是「一句话 + 退出码 2」，不是一串栈：脚本判错时只拿得到非 0，
        // 而人看到栈会以为是程序缺陷，去查代码而不是查自己那条命令。
        // 参数解析抛的都是 ArgumentException（含 PositiveLimit 与 --addr），在这一层收口。
        // 服务模式（--serve）不接下面那条库异常兜底：一道 bind 失败、一次到对端的连接被拒
        // 也会是 SocketException/TimeoutException，降级成「[mongo] 连不上库」是贴错标签
        // （实测：网格脚本里端口撞了，日志里出现的却是库连接失败）。
        bool serving = Array.IndexOf(args, "--serve") >= 0;
        try
        {
            return await RunAsync(args).ConfigureAwait(false);
        }
        // 只接自己抛的：参数解析失败用 (message, "args") 抛，程序缺陷抛的 ArgumentException
        // （ParamName 不是 "args"）必须原样带栈冒出去，不能被降级成一句用法提示。
        // 配置写错也走这条：ServerOptions/拓扑校验用 nameof(options) 抛，
        // 那是「你配的东西不对」，不是程序缺陷——带栈冒出去会让人去查代码。
        catch (ArgumentException ex) when (ex.ParamName is "args" or "options")
        {
            // .NET 会把 paramName 拼进 Message（"… (Parameter 'args')"）：运维看到这个
            // 尾巴只会去查参数名，而这里要传达的是「哪一段输入错了」。
            var text = ex.ParamName is null
                ? ex.Message
                : ex.Message.Replace($" (Parameter '{ex.ParamName}')", string.Empty, StringComparison.Ordinal);
            Console.Error.WriteLine($"[args] {text}");
            return 2;
        }
        // 库连不上/读不下去也要一句话 + 2，不能是整栈 + 134：134 在编排眼里是「进程崩了，
        // 拉起来重试」，而这类失败（库没起、连接串写错、DNS 挂了）重试一百次也一样。
        // 这里只在**批处理子命令**上收口：服务进程自己的库故障不该被降级成一句人话就退出。
        // --reset-store 删到一半：它既不是「参数错」也不是「库连不上」，而是要人立刻
        // 手工处理的状态。一行说清楚，退出码用 2（与其它批处理失败同一档）。
        catch (StoreHalfClearedException ex)
        {
            Console.Error.WriteLine($"[reset] 中止：{ex.Message}");
            return 2;
        }
        catch (Exception ex) when (!serving
                                   && (ex is MongoDB.Driver.MongoException
                                       or System.Net.Sockets.SocketException
                                       // 超时必须带 Mongo 的根因才算「连不上库」：普通 TimeoutException
                                       // 是自测里某条等待超时（实测被误标成 [mongo] 连不上库），
                                       // 把它归到库故障会让真正的原因消失在一句错话里。
                                       or TimeoutException { InnerException: MongoDB.Driver.MongoException }
                                       or InvalidOperationException { InnerException: MongoDB.Driver.MongoException }))
        {
            // 驱动那句话本身能印二十行（选择器、拓扑、心跳异常…），运维要的是「连不上哪」：
            // 取第一行，再截断到一段能读完的长度。
            var firstLine = ex.Message.Split('\n')[0].Trim();
            if (firstLine.Length > 220) firstLine = firstLine[..220] + "…";
            Console.Error.WriteLine($"[mongo] 连不上库或读不下去：{firstLine}");
            return 2;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        // 纯开关一律在这里读：下面的参数循环是 `i + 1 < args.Length`（成对参数用），
        // 读不到「放在最后、后面没有值」的开关——B 在 --no-lease 上踩过同一个坑。
        // --reset-store 现在要**带值**（复述库名）：只清「你点名的那一个库」，
        // 因为名字里带 probe 的库不止一种（prod_probe / probe_prod / 团队共享的 apex_probe）。
        string? resetStoreFor = null;
        int resetStoreAt = Array.IndexOf(args, "--reset-store");
        if (resetStoreAt >= 0)
        {
            if (resetStoreAt + 1 >= args.Length)
                throw new ArgumentException("--reset-store 后面要跟库名（复述连接串里的库名），例如 --reset-store apex_probe", "args");
            resetStoreFor = args[resetStoreAt + 1];
        }
        bool resetStore = resetStoreFor is not null;

        // 单用例入口：CI 按片重跑时用。断言在套件里，这里只负责挑一个跑、按失败数退出。
        if (Array.IndexOf(args, "--mongo-cancellation-only") >= 0)
            return await OnlyAsync(SelfTestSuite.MongoCancellationOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--actor-lifecycle-only") >= 0)
            return await OnlyAsync(SelfTestSuite.ActorLifecycleOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--kcp-lifecycle-only") >= 0)
            return await OnlyAsync(SelfTestSuite.KcpLifecycleOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--ask-outcome-only") >= 0)
            return await OnlyAsync(SelfTestSuite.AskOutcomeOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--stop-deadline-only") >= 0)
            return await OnlyAsync(SelfTestSuite.StopDeadlineOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--ws-handshake-only") >= 0)
            return await OnlyAsync(SelfTestSuite.WsHandshakeOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--transport-stop-only") >= 0)
            return await OnlyAsync(SelfTestSuite.TransportStopOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--mongo-shape-only") >= 0)
            return await OnlyAsync(SelfTestSuite.MongoShapeOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--cross-node-stores-only") >= 0)
            return await OnlyAsync(SelfTestSuite.CrossNodeStoresOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--chaos-only") >= 0)
            return await OnlyAsync(SelfTestSuite.ChaosOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--economy-failure-only") >= 0)
            return await OnlyAsync(SelfTestSuite.EconomyOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--frame-ownership-only") >= 0)
            return await OnlyAsync(SelfTestSuite.FrameOwnershipOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--rpc-response-budget-only") >= 0)
            return await OnlyAsync(SelfTestSuite.RpcResponseBudgetOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--deadlines-only") >= 0)
            return await OnlyAsync(SelfTestSuite.DeadlinesOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--notice-only") >= 0)
            return await OnlyAsync(SelfTestSuite.NoticeOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--dedupe-shards-only") >= 0)
            return await OnlyAsync(SelfTestSuite.DedupeShardsOnlyAsync).ConfigureAwait(false);
        if (Array.IndexOf(args, "--write-failures-only") >= 0)
            return await OnlyAsync(SelfTestSuite.WriteFailuresOnlyAsync).ConfigureAwait(false);
        // G1 故障矩阵：真单节点副本集上的 fault/retry/verify 三段。断言自己打印、自己决定退出码，
        // 不进主自测的计数——它要 docker 与 mongod，不能挂在「一键自测」的必过路径上。
        string? g1Fault = ArgValue(args, "--g1-fault");
        if (g1Fault is not null)
        {
            return await FaultMatrixProbe.RunAsync(
                g1Fault,
                ArgValue(args, "--g1-phase") ?? "fault",
                ArgValue(args, "--g1-mongo")
                    ?? throw new ArgumentException("--g1-mongo 要跟副本集连接串，例如 mongodb://127.0.0.1:27018/?replicaSet=rs0", "args"),
                IntValue(args, "--g1-wc"),
                IntValue(args, "--g1-port"),
                ArgValue(args, "--g1-container") ?? "apex-rs0",
                ArgValue(args, "--g1-redis"),
                ArgValue(args, "--g1-redis-key") ?? $"apexg1:{g1Fault}",
                ArgValue(args, "--g1-db") ?? $"apex_g1_{g1Fault.ToLowerInvariant()}",
                ArgValue(args, "--g1-account") ?? $"g1-fault-{g1Fault.ToLowerInvariant()}").ConfigureAwait(false);
        }
        // 先读参数：仓储探针是另一套判据，不能把主自测的表头混进它的输出
        // 联调模式：起服务但不跑自测，等服务端与客户端互通装置来连（见 next/tools/ci/interop.sh）
        bool serve = Array.IndexOf(args, "--serve") >= 0;
        string? mongo = null;
        string? mongoProbe = null;
        string? probeDb = null;
        string? mysql = null;
        string? mongoBackupProbe = null;
        // 运维入口：备份与恢复。备份只有在「装得回去」时才算存在，所以恢复必须是一等命令，
        // 而不是一段只有原作者的 shell 历史里才有的 mongorestore 命令行。
        string? dumpPath = null;
        string? restorePath = null;
        string? backupDb = null;
        string? inspectPath = null;
        bool restoreReplace = Array.IndexOf(args, "--restore-replace") >= 0;
        bool restoreAnyDb = Array.IndexOf(args, "--restore-any-db") >= 0;
        // 恢复上限：两个数字都决定「积压多少时拒绝启动」。不给旋钮的话，
        // 拒绝信息里的「调大上限」就是一句空话——值写在示例宿主的代码里，运维改不到。
        int timerRecoveryLimit = 1_000_000;
        int outboxRecoveryLimit = 100_000;
        int leaseTtlSeconds = 15;
        // 节点名 → 可连接地址。地址是部署事实（哪台机器、哪个端口），拓扑表里没有，
        // 也不应该有：换台机器不该重新生成拓扑代码。
        var nodeAddresses = new Dictionary<string, (string Host, int Port)>(StringComparer.Ordinal);
        // 用「参数出现过」而不是「值不等于 15」判断用户有没有显式给：后者在显式传 `--lease-ttl 15`
        // 时静默，且一旦有人改默认值就会把判断反向。
        bool leaseTtlGiven = Array.IndexOf(args, "--lease-ttl") >= 0;
        // 续租用 PeriodicTimer，它的周期有表示上界；这里给一个远低于上界的天花板，
        // 目的是把「手误多打几个 0」变成一句参数错误，而不是启动路径上的 ArgumentOutOfRangeException。
        const int MaxLeaseTtlSeconds = 3600;
        // 纯开关不能放在按「下一个参数」推进的循环里：落在最后一个位置就永远读不到（读到它时循环已结束）。
        bool leaseDisabled = Array.IndexOf(args, "--no-lease") >= 0;
        string? mysqlProbe = null;
        // 跨实例状态表：配了它，去重/分布/配额才跨节点共享；不配就还是进程内的老行为。
        string? redis = null;
        string? redisProbe = null;
        // 传输由命令行选：默认裸 TCP，--ws 换 WebSocket，--kcp 换 KCP（UDP）。
        // 三者帧格式逐字节相同，换的只是字节怎么搬 —— 这正是 ITransport 想验证的那件事。
        bool ws = Array.IndexOf(args, "--ws") >= 0;
        bool kcp = Array.IndexOf(args, "--kcp") >= 0;
        // --tls 只对裸 TCP 有效：WS 的加密要靠外部代理终止 TLS，
        // KCP 是 UDP，TLS 根本套不上去。两条路的补救办法在下面那处拒绝里写清楚。
        bool tls = Array.IndexOf(args, "--tls") >= 0;
        // 监听形状：默认仍是环回 + 系统分配端口（自测与联调都靠「不占固定端口」）。
        // 绑非环回地址时传输层会问「前面那一跳由谁保密」，而那个事实代码看不见——
        // 所以它只能由启动参数书面确认（--behind-encryption）。
        IPAddress? bindAddress = null;
        int bindPort = 0;
        bool behindEncryption = Array.IndexOf(args, "--behind-encryption") >= 0;
        int soakSeconds = 0;
        int soakClients = 8;
        // 纯客户端压测（分配归因用）：连一个已经在跑的服务端，自己不算服务端那半。
        int loadPort = 0;
        int loadSeconds = 20;
        int loadClients = 8;
        string? loadTokens = null;
        // 跨服网格：不给 --node 就完全不装配（单服部署不付任何代价，也不用配 secret）。
        string? meshNodeName = null;
        // 跨服节点监听地址与游戏端口分开：--addr 同时被用来播自己的端点地址
        // （0.0.0.0 进了表就成了「对端连不上 0.0.0.0」），所以这里单独一个开关。
        IPAddress meshListenAddress = IPAddress.Loopback;
        // 跨服链路是逐帧 HMAC（完整性/认证/防重放，不加密）。绑到非环回必须显式承认，
        // 否则框架的 PlaintextBinding 会拒启动——那个拒绝是对的，不是要绕过的障碍。
        bool meshAllowPlaintext = false;
        // 表结构版本记在哪：默认独立账本表（{prefix}_schema），这个开关让它改记在状态表的一行上。
        // 给「只批了既有表的 DDL 权限」的部署用，代价是表被 DROP 重建时状态与版本一起丢。
        bool mysqlStateVersion = Array.IndexOf(args, "--mysql-state-version") >= 0;
        bool noMeshForward = false;
        string? meshPeers = null;
        string? meshMaster = null;
        string? meshSecret = null;
        int meshPort = 0;
        // 一次性探活：只发一条跨服调用就退出，运维用它回答「这台机器现在能不能打通对端」。
        // 跨节点备份编排：每个节点只导自己名下那部分，再核对「各份之和 = 全库」。
        string? clusterBackupDir = null;
        string? meshPing = null;
        int meshPingCount = 1;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--mongo") mongo = args[i + 1];
            if (args[i] == "--mongo-probe") mongoProbe = args[i + 1];
            if (args[i] == "--mongo-backup-probe") mongoBackupProbe = args[i + 1];
            if (args[i] == "--dump") dumpPath = args[i + 1];
            if (args[i] == "--restore") restorePath = args[i + 1];
            // 只读体检：恢复是破坏性命令，而「先验证一次」如果只能靠恢复本身，
            // 那验证就是一次破坏性操作的彩排。这条分支不连目标库。
            if (args[i] == "--inspect") inspectPath = args[i + 1];
            if (args[i] == "--backup-cluster") clusterBackupDir = args[i + 1];
            // --db 是 --restore-db 的别名：README 与运维习惯都用 --db，而 --restore-db 单独存在时
            // 写错的 --db 会被静默忽略、备份仍然打在默认库 apex 上——那是最坏的一种「参数没人报错」。
            if (args[i] is "--restore-db" or "--db") backupDb = args[i + 1];
            if (args[i] == "--timer-recovery-limit") timerRecoveryLimit = PositiveLimit("--timer-recovery-limit", args[i + 1]);
            if (args[i] == "--outbox-recovery-limit") outboxRecoveryLimit = PositiveLimit("--outbox-recovery-limit", args[i + 1]);
            if (args[i] == "--node-address") RedirectWiring.ParseAddress(nodeAddresses, args[i + 1]);
            if (args[i] == "--lease-ttl")
            {
                leaseTtlSeconds = PositiveLimit("--lease-ttl", args[i + 1]);
                // 上界不是为了拦运维，是为了别让一个手误变成 exit 134：续租用 PeriodicTimer，
                // 周期越界时它在启动路径上同步抛 ArgumentOutOfRangeException，而那不是参数错误形态。
                if (leaseTtlSeconds > MaxLeaseTtlSeconds)
                    throw new ArgumentException(
                        $"--lease-ttl 最长 {MaxLeaseTtlSeconds} 秒（{leaseTtlSeconds} 会超出计时器的表示范围）",
                        nameof(args));
            }
            if (args[i] == "--mongo-probe-db") probeDb = args[i + 1];
            if (args[i] == "--mysql") mysql = args[i + 1];
            // --mysql-state-version 是纯开关，不在成对循环里读（末尾给会被静默忽略，见 --no-lease 那次的教训）。
            if (args[i] == "--mysql-probe") mysqlProbe = args[i + 1];
            if (args[i] == "--redis") redis = args[i + 1];
            if (args[i] == "--redis-probe") redisProbe = args[i + 1];
            if (args[i] == "--soak") soakSeconds = Number(name: "--soak", text: args[i + 1]);
            if (args[i] == "--soak-clients") soakClients = Number(name: "--soak-clients", text: args[i + 1]);
            if (args[i] == "--load") loadPort = Number(name: "--load", text: args[i + 1]);
            if (args[i] == "--load-seconds") loadSeconds = Number(name: "--load-seconds", text: args[i + 1]);
            if (args[i] == "--load-clients") loadClients = Number(name: "--load-clients", text: args[i + 1]);
            if (args[i] == "--load-tokens") loadTokens = args[i + 1];
            if (args[i] == "--addr")
            {
                if (!IPAddress.TryParse(args[i + 1], out IPAddress? parsed))
                    throw new ArgumentException($"--addr 需要 IP 地址：{args[i + 1]}", nameof(args));
                bindAddress = parsed;
            }
            if (args[i] == "--port") bindPort = Number(name: "--port", text: args[i + 1]);
            if (args[i] == "--node")
            {
                // 空/全空白的节点名会让环变成「有 Self 但没节点」——那是归属恒真（fail-open）。
                // 现在这条只是恰好被跨服层的 NodeId 断言挡住，而那是一条无关的断言。
                meshNodeName = args[i + 1].Trim();
                if (meshNodeName.Length == 0)
                    throw new ArgumentException("--node 不能为空或全空白：它是本机的名字，环与 kind 归属都拿它对外比较。", nameof(args));
            }
            if (args[i] == "--node-allow-plaintext") meshAllowPlaintext = true;
            if (args[i] == "--no-mesh-forward") noMeshForward = true;
            if (args[i] == "--node-listen")
            {
                if (!IPAddress.TryParse(args[i + 1], out IPAddress? meshListen))
                    throw new ArgumentException($"--node-listen 需要 IP 地址：{args[i + 1]}", nameof(args));
                meshListenAddress = meshListen;
            }
            if (args[i] == "--peers") meshPeers = args[i + 1];
            if (args[i] == "--master") meshMaster = args[i + 1];
            if (args[i] == "--secret") meshSecret = args[i + 1];
            if (args[i] == "--node-port") meshPort = Number(name: "--node-port", text: args[i + 1]);
            if (args[i] == "--mesh-ping") meshPing = args[i + 1];
            if (args[i] == "--mesh-ping-count") meshPingCount = PositiveLimit("--mesh-ping-count", args[i + 1]);
        }

        // 表结构回滚：读完版本号并把静态校验一次做完（复述库名、≥1、有仓储）。
        // 放在这里是因为它要读 mongo/mysql，那两个是在上面的参数循环里赋值的。
        int? schemaRollbackTo = SchemaRollback.ReadTarget(args, mongo, mysql);
        // 清库 + 回滚同时给没有任何合理语义（清库会把版本账本删掉，回滚就没有起点）：
        // 与其排一个顺序让人猜，不如直接拒绝。
        if (schemaRollbackTo is not null && resetStore)
            throw new ArgumentException(
                "--schema-rollback-to 与 --reset-store 不能一起用：清库会把版本账本表一起删掉，回滚就没有起点。",
                nameof(args));
        if (schemaRollbackTo is not null && (mongoProbe is not null || mysqlProbe is not null || mongoBackupProbe is not null
                          || dumpPath is not null || restorePath is not null || inspectPath is not null
                          || clusterBackupDir is not null || soakSeconds > 0 || loadPort > 0
                          || meshPing is not null || serve
                          || Array.IndexOf(args, "--mongo-cancellation-only") >= 0
                          || Array.IndexOf(args, "--actor-lifecycle-only") >= 0
                          || Array.IndexOf(args, "--kcp-lifecycle-only") >= 0
                          || Array.IndexOf(args, "--ask-outcome-only") >= 0
                          || Array.IndexOf(args, "--stop-deadline-only") >= 0
                          || Array.IndexOf(args, "--ws-handshake-only") >= 0
                          || Array.IndexOf(args, "--transport-stop-only") >= 0
                          || Array.IndexOf(args, "--mongo-shape-only") >= 0))
            throw new ArgumentException(
                "--schema-rollback-to 只在整套自测或服务启动这条路径上生效；和 --*-probe、--dump、--restore、--inspect、"
                + "--backup-cluster、--soak、--load、--mesh-ping、--serve、--*-only 一起用等于没回滚"
                + "（那些入口在它之前就返回了，命令会安静地什么都不做）",
                nameof(args));

        // 没有仓储就没有库可清：静默 no-op 会让人以为清过了（B 与 C 都点到这一条）。
        // 放在参数循环之后：mongo/mysql 是在循环里赋值的。
        if (resetStore && mongo is null && mysql is null)
            throw new ArgumentException(
                "--reset-store 需要配合 --mysql 或 --mongo（这两个开关决定清哪个库；没有它们就没有库可清）",
                nameof(args));
        // 一次性入口在 RunAsync 的后半段之前就返回了，`--reset-store` 在这些入口上是
        // 「接受了但不生效」——那和静默忽略一样坏，所以明确拒绝。
        if (resetStore && (mongoProbe is not null || mysqlProbe is not null || mongoBackupProbe is not null
                          || dumpPath is not null || restorePath is not null || inspectPath is not null
                          || clusterBackupDir is not null || soakSeconds > 0 || loadPort > 0
                          || meshPing is not null))
            throw new ArgumentException(
                "--reset-store 只在整套自测/服务启动这条路径上生效；和 --*-probe、--dump、--restore、--inspect、"
                + "--backup-cluster、--soak、--load、--mesh-ping 一起用等于没清（那些入口在清库之前就返回了）",
                nameof(args));

        // 上限是「积压多少条时拒绝启动」的判据，读不出来的数字绝不能悄悄变成 0 或默认值：
        // 前者会让下一次启动因为一个空库而被判超限，后者会让人以为自己设了。
        static int PositiveLimit(string name, string text)
            => int.TryParse(text, out var value) && value > 0
                ? value
                : throw new ArgumentException($"{name} 需要正整数：{text}", nameof(args));

        // 解析与「有没有漏值」都在 Demo.Server 里（RedirectWiring.ParseAddress 等），
        // 宿主只负责调用。理由写在那个文件开头：解析器写在 Program.cs 里，自测就只能照抄一份。
        RedirectWiring.EnsureAddressArgs(args, nodeAddresses);

        // 非负数的开关（端口、秒数、客户端数）：0 是合法值（端口 0 = 让系统挑），
        // 但读不出来同样不能悄悄变成 0。裸 int.Parse 会在这里抛 FormatException，
        // 而它不在 Main 的 catch 里——运维看到的是栈，还以为程序有缺陷。
        static int Number(string name, string text)
            => int.TryParse(text, out var value) && value >= 0
                ? value
                : throw new ArgumentException($"{name} 需要非负整数：{text}", nameof(args));

        // AOT：仓储的状态快照必须走 source-gen 元数据。反射式 JSON 在 Native AOT 下被关掉，
        // 而它是在 Actor 提交路径上抛的——表现为「所有经济操作提交失败」而不是一句启动错误。
        // 每条持久化路径共用这份元数据：内存仓储、MySQL。MySQL 分区仓储的分区体类型是运行时才知道的，
        // 要的是带 resolver 的 Options 而不是单个 JsonTypeInfo；这个演示的 PlayerState 不分片，
        // 所以宿主不设它，用了分区仓储的宿主（见 Bench.CardSlg）才需要。
        InMemoryStateRepository<PlayerState>.DefaultTypeInfo = DemoJson.Default.PlayerState;
        MySqlStateRepository<PlayerState>.DefaultTypeInfo = DemoJson.Default.PlayerState;

        // 密钥的第二个来源是环境变量：命令行参数会出现在 `ps`、容器 spec 和 CI 日志里，
        // 而密钥是这些东西里最不该留痕的一项。命令行仍优先（本地调试方便），
        // 但两个来源都过一遍 SecretSource 的占位值检查——「配了 changeme」和「没配」一样危险。
        bool secretFromCli = !string.IsNullOrEmpty(meshSecret);
        // SecretSource 抛的是库异常（它不知道「用户把参数写错了」），在这里翻译成参数错误：
        // 宿主对参数问题一律一句话 + exit 2，栈不该出现在运维眼前。
        meshSecret ??= AsArgError(() => SecretSource.Optional("APEX_MESH_SECRET"));
        if (secretFromCli)
            meshSecret = AsArgError(() => SecretSource.Require("--secret", _ => meshSecret)); // 同一套占位值检查


        // 跨服探活：发一条成员表帧（同版本在语义上是幂等的，不会改变对端状态），
        // 打印成败与耗时。它和 --load 一样是纯客户端模式，不建服务端。
        if (meshPing is not null)
        {
            if (string.IsNullOrEmpty(meshSecret))
                throw new ArgumentException("--mesh-ping 需要 --secret：没有密钥连握手都过不去。", nameof(args));

            var peers = ParsePeers(meshPeers, meshNodeName ?? "mesh-ping", 0, bindAddress, Console.Error.WriteLine);
            var table = new NodeTable();
            if (!table.TryApply(1, peers))
                throw new ArgumentException("--mesh-ping 的节点表装不进去（--peers 里有坏项）。", nameof(args));

            await using var probe = new CrossServerClient(
                new CrossServerOptions { NodeId = meshNodeName ?? "mesh-ping", Secret = meshSecret }, table);
            // 探活用专用帧：不带表、不改状态，所以永不会因为「版本不新」被判失败。
            byte[] payload = [];
            bool allOk = true;
            for (int n = 1; n <= meshPingCount; n++)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var reply = await probe.CallAsync(new CrossServerRequest(
                    meshPing, CrossServerWire.PingMsgId, 0L, payload), CancellationToken.None).ConfigureAwait(false);
                clock.Stop();
                allOk &= reply.IsSuccess;

                // --mesh-ping-count > 1 时才打序号：退避是进程内状态，
                // 连打两次是唯一能观察到它的方式（两个进程各打一次永远都看不到）。
                string prefix = meshPingCount > 1 ? $"[mesh] ping#{n} {meshPing}" : $"[mesh] ping {meshPing}";
                string detail = reply.IsSuccess && reply.Payload.Length >= 4
                    ? $"通（对端表 v{System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(reply.Payload.Span)}）"
                    : reply.IsSuccess ? "通" : "失败 " + reply.Error;
                Console.WriteLine($"{prefix}: {detail} 用时 {clock.ElapsedMilliseconds}ms");
            }
            return allOk ? 0 : 1;
        }

        // 纯客户端压测：不建服务端，连已经在跑的 --serve 进程。
        // 凭据从服务端日志里抄，文件每行 account:password（票由服务进程内的随机密钥签出，跨进程造不出来）。
        if (loadPort > 0)
        {
            if (loadTokens is null) throw new ArgumentException("--load 需要 --load-tokens <文件>", nameof(args));
            var creds = new List<(string, string)>();
            foreach (string line in File.ReadAllLines(loadTokens))
            {
                int sep = line.IndexOf(':');
                if (sep > 0) creds.Add((line[..sep], line[(sep + 1)..]));
            }
            if (creds.Count == 0) throw new ArgumentException($"凭据文件里没有可用行：{loadTokens}", nameof(args));
            // 300 条连接同时建、每条都阻塞在 connect 上：线程池从 8 个线程慢慢爬，
            // 爬的过程中有 worker 还没开始干活就撞上 3s 登录窗口——那是测量端排队，不是服务端。
            // 所以把最小线程数一次抬到连接数以上，别让工具自己的饥饿写进被测对象的延迟里。
            ThreadPool.GetMinThreads(out int minWorker, out int minIo);
            ThreadPool.SetMinThreads(Math.Max(minWorker, loadClients + 16), Math.Max(minIo, loadClients + 16));
            await Soak.RunClientAsync(loadPort, loadSeconds, loadClients, creds).ConfigureAwait(false);
            Console.WriteLine(SelfTestSuite.Failures == 0 ? "== load 通过 ==" : $"== load 失败：{SelfTestSuite.Failures} 项 ==");
            return SelfTestSuite.Failures == 0 ? 0 : 1;
        }

        // soak 是时间维度的判据，跑几分钟，所以和主自测分开：它自带一台服务端和一套参数
        if (soakSeconds > 0)
        {
            await Soak.RunAsync(soakSeconds, soakClients).ConfigureAwait(false);
            Console.WriteLine(SelfTestSuite.Failures == 0 ? "== soak 通过 ==" : $"== soak 失败：{SelfTestSuite.Failures} 项 ==");
            return SelfTestSuite.Failures == 0 ? 0 : 1;
        }

        // 备份 / 恢复：运维入口。这两条分支不建 transport，也不跑自测——
        // 它们要回答的是「弄丢之后能不能回来」，不是「代码对不对」。
        if (inspectPath is not null)
        {
            try
            {
                var inspection = await MongoBackup.InspectAsync(inspectPath).ConfigureAwait(false);
                Console.WriteLine($"[inspect] {inspectPath}");
                Console.WriteLine($"[inspect] 来源库 {inspection.SourceDatabase} / 导出于 {inspection.DumpedAtUtc:u} / " +
                                  $"{inspection.Bytes} 字节 / {inspection.Documents} 条文档");
                foreach (var (collection, documents) in inspection.Collections)
                    Console.WriteLine($"[inspect]   {collection}：{documents} 条");
                Console.WriteLine("[inspect] 结构与摘要都对得上。要不要装、装到哪个库，是下一步的决定。");
                return 0;
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException)
            {
                Console.Error.WriteLine($"[inspect] 拒绝：{ex.Message}");
                return 2;
            }
        }

        if (clusterBackupDir is not null)
        {
            if (mongo is null)
            {
                Console.Error.WriteLine("[cluster-backup] 需要 --mongo <连接串>：切分的是库里的状态，不是本地文件。");
                return 2;
            }

            // 连不上库时驱动抛的是 TimeoutException/MongoException：不接住就是整栈 + 退出码 134，
            // 而编排按文档只会去认 2（参数/没法切分）与 3（账对不上）——134 会被当成进程崩了去重启。
            try
            {
                return await ClusterBackup.RunAsync(mongo, clusterBackupDir, backupDb, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is MongoDB.Driver.MongoException or TimeoutException
                                          or System.Net.Sockets.SocketException)
            {
                Console.Error.WriteLine($"[cluster-backup] 连不上库或读不下去：{ex.Message}");
                return 2;
            }
        }

        if (dumpPath is not null || restorePath is not null)
        {
            if (mongo is null)
            {
                Console.Error.WriteLine("[backup] --dump / --restore 需要 --mongo <连接串>：备份的不是文件，是某个库里的事实。");
                return 2;
            }
            if (dumpPath is not null && restorePath is not null)
            {
                Console.Error.WriteLine("[backup] --dump 与 --restore 不能同时给：先备份再恢复，是两条命令两个时刻。");
                return 2;
            }

            try
            {
                if (dumpPath is not null)
                {
                    var dump = await MongoBackup.DumpAsync(mongo, backupDb, dumpPath).ConfigureAwait(false);
                    Console.WriteLine($"[backup] {dumpPath}：{dump.Collections} 个集合 / {dump.Documents} 条文档 / " +
                                      $"{dump.Indexes} 个索引 / {dump.Bytes} 字节 / {dump.Elapsed.TotalMilliseconds:F0}ms");
                    Console.WriteLine($"[backup] 内容摘要 {dump.Sha256}（恢复时逐字节校验）。");
                    Console.WriteLine("[backup] 备份未验证等同于没有备份：先 --inspect 读一遍，再拿它跑一次 --restore 到空库比对。");
                }
                else
                {
                    var restore = await MongoBackup.RestoreAsync(mongo, backupDb, restorePath!,
                        restoreReplace, restoreAnyDb).ConfigureAwait(false);
                    Console.WriteLine($"[backup] {restorePath} → {restore.Documents} 条文档 / {restore.Indexes} 个索引 / " +
                                      $"{restore.Elapsed.TotalMilliseconds:F0}ms");
                    if (restore.SafetyDumpPath is not null)
                        Console.WriteLine($"[backup] 覆盖前已把目标库导出到 {restore.SafetyDumpPath}：" +
                                          "拿错文件时这是唯一的回退点，确认无误后再删。");
                    Console.WriteLine("[backup] 恢复完成。接下来必须让它真跑起来：起服务看 [timers]/[outbox] 的恢复行，" +
                                      "它们为 0 而库里不空，就说明装错了库或表名不对。");
                }
                return 0;
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException
                                           or MongoDB.Driver.MongoException)
            {
                // 恢复拒绝必须是可读的一句话，不能是一串 Mongo 驱动的嵌套异常：
                // 凌晨三点看到的是「目标库已有数据」而不是「Command failed with error 11000」。
                // MongoException 必须在列表里：drop/insert/建索引的失败恰恰发生在写入阶段，
                // 而那正是最需要一句人话的地方。
                Console.Error.WriteLine($"[backup] 拒绝：{ex.Message}");
                return 2;
            }
        }

        // 仓储探针要真 mongod，所以与主自测分开跑；这条分支跑完直接返回，不建 transport
        // 备份恢复演练：需要真 mongod 与可写的临时目录，与仓储探针分开跑。
        // 它与 --mongo-probe 分开的理由：两条判据的失败原因差得很远
        // （一个是乐观锁写错，一个是把半个备份装回了库），挂在一个入口里看不出是哪一条。
        if (mongoBackupProbe is not null)
        {
            await MongoBackupProbe.RunAsync(mongoBackupProbe, probeDb).ConfigureAwait(false);
            Console.WriteLine(SelfTestSuite.Failures == 0
                ? "== 备份恢复演练通过 =="
                : $"== 备份恢复演练失败：{SelfTestSuite.Failures} 项 ==");
            return SelfTestSuite.Failures == 0 ? 0 : 1;
        }

        if (mongoProbe is not null)
        {
            await MongoProbe.RunAsync(mongoProbe, probeDb).ConfigureAwait(false);
            Console.WriteLine(SelfTestSuite.Failures == 0 ? "== 仓储实测通过 ==" : $"== 仓储实测失败：{SelfTestSuite.Failures} 项 ==");
            return SelfTestSuite.Failures == 0 ? 0 : 1;
        }

        // MySQL 探针同样需要真 mysqld，理由与 Mongo 探针相同：仓储的两条写入路径
        // 只经过编译是看不出「冲突被当成成功」的。
        if (mysqlProbe is not null)
        {
            await MySqlProbe.RunAsync(mysqlProbe).ConfigureAwait(false);
            Console.WriteLine(SelfTestSuite.Failures == 0 ? "== 仓储实测通过 ==" : $"== 仓储实测失败：{SelfTestSuite.Failures} 项 ==");
            return SelfTestSuite.Failures == 0 ? 0 : 1;
        }

        // 跨节点三张表的契约实测：需要真 redis-server。Lua 脚本的边界（凭据不符不覆盖、
        // 在途与已完成要分得开）只经过编译是看不出来的。
        if (redisProbe is not null)
        {
            // 连不上是一句话的事，不该让调用者去读 `RedisConnectionException` 的栈：
            // 这里和其他参数错误一样按「配置/环境问题」处置。
            try
            {
                await RedisProbe.RunAsync(redisProbe).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 驱动那句话能印一行 900 多字符的客户端状态转储，运维要的是「连不上哪」：
                // 与上面的 Mongo 探针同一口径——取第一行再截断。
                var firstLine = ex.Message.Split('\n')[0].Trim();
                if (firstLine.Length > 220) firstLine = firstLine[..220] + "…";
                Console.Error.WriteLine($"--redis-probe {redisProbe} 连不上：{firstLine}");
                return 2;
            }

            Console.WriteLine(SelfTestSuite.Failures == 0 ? "== 仓储实测通过 ==" : $"== 仓储实测失败：{SelfTestSuite.Failures} 项 ==");
            return SelfTestSuite.Failures == 0 ? 0 : 1;
        }

        Console.WriteLine("== Apex v3 自测 ==");
        SelfTestSuite.ContractSelfCheck();

        // 默认零外部依赖；--mongo mongodb://localhost:27017 或 --mysql "Server=…;Database=…" 切到真库
        MySqlOptions? mysqlOptions = mysql is null
            ? null
            : new MySqlOptions { ConnectionString = mysql, SchemaVersionOnStateTable = mysqlStateVersion };
        // 表结构变更按"步骤"登记，最后由 SchemaMigrations 统一按版本执行并记账。
        // 以前是每个适配器在建的时候顺手 CREATE TABLE IF NOT EXISTS —— 只有一个版本时没问题，
        // 一旦要加列/改类型/回填，就没有任何地方记得"这个库现在是哪一版"。
        var mysqlSchemaParts = new List<(string Name, Func<CancellationToken, Task> Apply)>();
        var mongoSchemaParts = new List<(string Name, Func<CancellationToken, Task> Apply)>();
        IStateRepository<PlayerState> repository =
            mongo is not null ? MongoStateRepository<PlayerState>.Create(new MongoOptions { ConnectionString = mongo })
            : mysqlOptions is not null
                ? new MySqlStateRepository<PlayerState>(mysqlOptions, typeInfo: DemoJson.Default.PlayerState)
            : new InMemoryStateRepository<PlayerState>();
        // MySQL 不会像 Mongo 那样「第一笔写凭空造出集合」：表不存在时报 Table 'xxx' doesn't exist，
        // 而它在 Actor 提交路径上，表现成「所有经济操作提交失败」。所以建表在装配期做完。
        if (repository is MySqlStateRepository<PlayerState> mySqlStates)
            mysqlSchemaParts.Add(("状态表", ct => mySqlStates.CreateSchemaAsync(ct)));
        // Mongo 的集合是写出来的，但**索引不是**：Create() 只建仓储对象，
        // 索引原来一次都没建过（写放大的查询一直在全表扫）。基线步骤把它补上。
        if (repository is MongoStateRepository<PlayerState> mongoStates)
            mongoSchemaParts.Add(("状态集合索引", ct => mongoStates.EnsureIndexesAsync(ct)));
        // 韧性装在真库外面，内存仓储不装：内存仓储的失败是测试注入出来的，
        // 给它加重试只会让「注入的失败」变成「注入的失败 + 两次退避」。
        if (mongo is not null || mysqlOptions is not null)
        {
            repository = new ResilientStateRepository<PlayerState>(repository);
            Console.WriteLine("[persist] 重试/退避/熔断已启用：3 次尝试，连续 20 次失败熔断 2s");
        }
        string storeName = mongo is not null ? "MongoDB" : mysqlOptions is not null ? "MySQL" : "InMemory";
        Console.WriteLine($"storage = {storeName}");

        // 跨节点共享表是**额外**的一层，不改变上面的存档仓储选型：
        // 它管的是「这条请求在别的节点上执行过没有」「这个账号现在挂在哪」「这台机器还能不能再收」。
        RedisCrossNodeStores? redisStores = null;
        if (redis is not null)
        {
            var redisOptions = new RedisOptions { ConnectionString = redis };
            redisStores = new RedisCrossNodeStores(redisOptions);
            Console.WriteLine(
                $"cross-node stores = Redis（{redis}，去重窗口 {redisOptions.DedupeTtl.TotalSeconds:F0}s）");
        }

        TlsServerOptions? tlsOptions = null;
        if (tls && (ws || kcp))
        {
            // 这两条通道没有进程内加密可用：WS 的 https 前缀要 HTTP.sys + 证书绑定（非 Windows 不成立），
            // KCP 是 UDP，TLS 套不上去。所以不给「加个开关就安全了」的假选项，
            // 而是把可执行的部署办法打印出来——拒绝启动但不给补救办法，结局是被注释掉。
            Console.WriteLine(ws
                ? "[tls] WebSocket 通道的 TLS 由前置代理终止：用 --behind-encryption --addr 0.0.0.0 --port N 启动，\n"
                  + "      让代理把 https://host/ws/ 转发到本机该端口（http://127.0.0.1:N/ws/）"
                : "[tls] KCP 没有内建加密，也没有能套 TLS 的流：把 UDP 放进受控内网或 WireGuard 一类隧道，\n"
                  + "      再用 --behind-encryption --addr 0.0.0.0 --port N；需要公网直连就改用 TCP + --tls");
            return 2;
        }
        if (tls && behindEncryption)
        {
            Console.WriteLine(
                "[tls] --tls 与 --behind-encryption 互斥：前者是本端加密，后者是承认本端明文、由外面那一跳加密");
            return 2;
        }
        if (tls)
        {
            string? pfx = Environment.GetEnvironmentVariable("APEX_TLS_PFX");
            if (!string.IsNullOrEmpty(pfx))
            {
                tlsOptions = ServerTls.FromPfx(pfx, Environment.GetEnvironmentVariable("APEX_TLS_PFX_PASSWORD"));
            }
            else
            {
                // 没有证书时用运行时自签名：只够联调与自测，域名与信任链都不对。
                tlsOptions = ServerTls.Development(SystemClock.Instance, "apex-dev");
                Console.WriteLine(
                    $"[tls] 未给 APEX_TLS_PFX，用临时开发证书 sha256={ServerTls.Fingerprint(tlsOptions.Certificate)}");
            }
        }
        var listen = new IPEndPoint(bindAddress ?? IPAddress.Loopback, bindPort);
        // --peers 的语法与重名在**起监听之前**校验：它原来在 StartAsync 之后才解析，
        // 于是配错时的形状是「监听已绑上、日志打出 listening、然后整栈崩 134」。
        // 这里只做校验（地址表之后要等节点对象建好、端口定下来才算得准）。
        // 解析一次，结果留到下面真用（见赋值处的注释）。
        List<KeyValuePair<string, EndpointAddress>>? seedPeers = null;
        if (serve && meshNodeName is not null)
            // 解析只做一次：ParsePeers 会在「本机名指向别的端口」时吐一行 warn，
            // 校验时解析一次、真用再解析一次，同一句 warn 就会打印两遍（B 验收抓到的）。
            seedPeers = ParsePeers(meshPeers, meshNodeName, meshPort, bindAddress, Console.Error.WriteLine);
        TcpServerTransport? tcpTransport = ws || kcp
            ? null
            : new TcpServerTransport(listen.Address, listen.Port, tlsOptions,
                allowPlaintextPublicBind: behindEncryption);
        WebSocketServerTransport? wsTransport = ws
            ? new WebSocketServerTransport(listen.Address, listen.Port, allowPlaintextPublicBind: behindEncryption)
            : null;
        KcpServerTransport? kcpTransport = kcp
            ? new KcpServerTransport(listen.Address, listen.Port, allowPlaintextPublicBind: behindEncryption)
            : null;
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
        // 每连接限速默认 100 msg/s（生产默认值，防一条连接打满 Actor 邮箱）。
        // 但压测必须能关掉它：不限速时 8 条连接每秒发几十万帧，限速一开就全变成 429，
        // 于是「每帧分配」「吞吐」量到的都是拒绝路径——数字好看且毫无意义（实测踩过）。
        // 所以给一个显式旋钮，并把生效值打进日志，免得下次又要靠猜。
        double messagesPerSecond = double.TryParse(
            Environment.GetEnvironmentVariable("SERVE_RATE"), out double sr) ? sr : 100;
        // 定时器与状态分开存：两者写频率差两个数量级（排一条定时器几十字节，状态 143KB），
        // 合在一张文档里就是 #5 花两周修掉的写放大。
        ITimerStore timerStore =
            mongo is not null ? MongoTimerStore.Create(new MongoOptions { ConnectionString = mongo })
            : mysqlOptions is not null ? new MySqlTimerStore(mysqlOptions)
            : new InMemoryTimerStore();
        if (timerStore is MongoTimerStore mongoTimers)
            mongoSchemaParts.Add(("定时器索引", ct => mongoTimers.EnsureIndexesAsync(ct)));
        if (timerStore is MySqlTimerStore mySqlTimers)
            mysqlSchemaParts.Add(("定时器表", ct => mySqlTimers.CreateSchemaAsync(ct)));
        // 定时器存储也要韧性：ScheduleAsync 的契约是「返回即已持久化」，
        // 一次读超时就能把这句话变成「说好两小时后到，结果永远不到」。
        if (mongo is not null || mysqlOptions is not null)
            timerStore = new ResilientTimerStore(timerStore);

        // 声明在前、赋值在后：Actor 工厂要 scheduler，scheduler 要能往 Actor 投递，直接依赖成环。
        // 闭包捕获的是变量不是值，而工厂只在第一条消息到达时才读它——那时下面已经赋好值了。
        TimerService? timers = null;

        // outbox 与状态分开存：它记录的是「状态落库之后还要做什么」，应用完就删，
        // 读写模式与状态文档完全不同（恢复时是一次全局扫描）。没配 Mongo 时退回内存实现——
        // 那时进程一挂就什么都没了，测试环境可以接受，生产不行。
        IOutboxStore outboxStore =
            mongo is not null ? MongoOutboxStore.Create(new MongoOptions { ConnectionString = mongo })
            : mysqlOptions is not null ? new MySqlOutboxStore(mysqlOptions)
            : new InMemoryOutboxStore();
        if (outboxStore is MongoOutboxStore mongoOutbox)
            mongoSchemaParts.Add(("outbox 索引", ct => mongoOutbox.EnsureIndexesAsync(ct)));
        if (outboxStore is MySqlOutboxStore mySqlOutbox)
            mysqlSchemaParts.Add(("outbox 表", ct => mySqlOutbox.CreateSchemaAsync(ct)));
        // outbox 的登记是「副作用一定送达」链条上的第一环：它失败一次，
        // 调用方却照常落状态，崩溃后那笔副作用就永久丢了。
        if (mongo is not null || mysqlOptions is not null)
            outboxStore = new ResilientOutboxStore(outboxStore);
        var ledgerSink = new DemoLedgerSink();

        // 审计：Mongo 用只追加的集合，没配 Mongo 时退回内存（重启即丢——开发够用，生产不行）。
        MongoAuditSink? mongoAudit = mongo is null
            ? null
            : MongoAuditSink.Create(new MongoOptions { ConnectionString = mongo });
        if (mongoAudit is not null)
            mongoSchemaParts.Add(("审计索引", ct => mongoAudit.EnsureIndexesAsync(ct)));
        MySqlAuditSink? mysqlAudit = mysqlOptions is null ? null : new MySqlAuditSink(mysqlOptions);
        if (mysqlAudit is not null)
            mysqlSchemaParts.Add(("审计表", ct => mysqlAudit.CreateSchemaAsync(ct)));
        IAuditSink auditSink = (IAuditSink?)mongoAudit ?? (IAuditSink?)mysqlAudit ?? new InMemoryAuditSink();

        // 战斗录像：Mongo 用带 TTL 的集合（30 天），没配 Mongo 时退回内存。
        // 退回内存一定要在启动时说出来——「以为有录像、申诉时发现什么都没有」
        // 是这类功能最典型的失败方式。
        MongoBattleRecordingSink? mongoRecordings = mongo is null
            ? null
            : MongoBattleRecordingSink.Create(new MongoOptions { ConnectionString = mongo });
        MySqlBattleRecordingSink? mysqlRecordings =
            mysqlOptions is null ? null : new MySqlBattleRecordingSink(mysqlOptions);
        if (mysqlRecordings is not null)
            mysqlSchemaParts.Add(("录像表", ct => mysqlRecordings.CreateSchemaAsync(ct)));
        IBattleRecordingSink battleRecordings =
            (IBattleRecordingSink?)mongoRecordings ?? (IBattleRecordingSink?)mysqlRecordings
            ?? new InMemoryBattleRecordingSink();
        // MySQL 没有 TTL：过期录像不会自己消失，必须有人定期调 PruneAsync。这台宿主不起那个定时任务，
        // 只把话说清楚——「配了就以为会自动清」是这类功能最典型的失败方式。
        Console.WriteLine(mongoRecordings is not null
            ? "[battle] 录像落地端 = MongoDB battle_recordings（TTL 30 天）"
            : mysqlRecordings is not null
                ? "[battle] 录像落地端 = MySQL recordings（无 TTL，需要外部定时调 PruneAsync）"
                : "[battle] 录像落地端 = 内存（重启即丢，仅开发环境可接受）");

        // 结构变更在所有仓储都登记完之后、任何仓储被真正使用之前执行。
        // 晚于它，第一笔写就会打到不存在的表上（MySQL 报 Table doesn't exist，Mongo 静默建出无索引的集合）。
        // 清库排在迁移之前：清掉版本账本表之后，迁移必须重新从头登记一遍。
        // 代价写在这里而不是文档里：这一次运行里「库比代码新」的检查必然失效
        // （账本被删了，看起来永远比代码旧），探针库若跑过更新的分支会被静默降级重建。
        if (resetStore)
            await StoreReset.RunAsync(mongo, mysqlOptions, resetStoreFor!, CancellationToken.None).ConfigureAwait(false);

        // 回滚排在迁移之前并且**直接返回**：它是一次性动作，跑完这个进程就该退出。
        // 排在迁移之后等于「先迁到最新再退回」——那会在生产上真的跑一遍危险的 Apply。
        if (schemaRollbackTo is { } rollbackTo)
            return await SchemaRollback.RunAsync(
                    rollbackTo, mysqlOptions, mongo, mysqlSchemaParts, mongoSchemaParts, CancellationToken.None)
                .ConfigureAwait(false);

        await SchemaSetup.RunAsync(mysqlOptions, mongo, mysqlSchemaParts, mongoSchemaParts)
            .ConfigureAwait(false);

        // 归属租约：多节点时才需要，也只在多节点时生效。
        // 它回答的是路由答不了的那个问题——「我还算这个节点吗」。没有它，一次分区就能让两台机器
        // 都算出「这批玩家归我」并同时写；有了它，失去租约的一方直接关闸，而不是继续服务到有人发现。
        ClusterLeaseKeeper? lease = null;
        // 跨节点登录占位：与租约同一份共享库。租约回答「本节点还算不算主人」，
        // 占位回答「这个账号此刻在哪个节点上登录着」——两条闸门管的问题不同，所以都要有。
        // 只配到 --mongo 时生效；没有共享库就退化成进程内顶号（旧行为），不假装支持跨节点。
        IStateRepository<LoginClaim>? loginClaims = null;
        // 自测里也要有一条「失去归属时闸门真的关上了」的断言，否则那道闸门就是没人验证过的代码。
        // 自测模式（无 --serve）下挂一个可切换的假闸门；服务模式一律 null（真租约或什么都不挂）。
        IOwnershipGuard? testGuard = serve ? null : SelfTestSuite.OwnershipGuard;
        // 自测模式不建租约：自测进程自己就是唯一主人，而带上租约会让 [109] 的假闸门被真闸门顶掉，
        // 于是「多节点 + --mongo + 自测」这一组合下闸门恒关，整个套件假红。
        if (!serve) leaseDisabled = true;
        if (Topology.Nodes.Length > 1 && !leaseDisabled)
        {
            if (mongo is null)
            {
                // 租约的意义是「两台机器看同一份记录」，没有共享库时它连自己都骗不过。
                // 与其悄悄退回进程内租约（看起来在工作、实际不设防），不如拒绝启动。
                Console.Error.WriteLine(
                    "[lease] 拒绝启动：多节点部署需要共享的 MongoDB 才能持有归属租约（当前没配 --mongo）。");
                Console.Error.WriteLine(
                    "[lease] 配 --mongo，或用 --no-lease 明确接受「没有租约保护」——" +
                    "那样之后别让两个进程顶同一个 --node。");
                await transport.DisposeAsync().ConfigureAwait(false);
                return 2;
            }
            var leaseMongo = new MongoOptions { ConnectionString = mongo, CollectionPrefix = "cluster_lease" };
            loginClaims = MongoStateRepository<LoginClaim>.Create(
                new MongoOptions { ConnectionString = mongo, CollectionPrefix = "login_claim" });
            var leaseStore = MongoStateRepository<LeaseState>.Create(leaseMongo);
            var leaseTtl = TimeSpan.FromSeconds(leaseTtlSeconds);
            // 续租写库自带超时（Mongo 客户端默认 5s）。租约比它还短的话，一次续租会在租约已经到期之后
            // 才返回——「到期必关闸」就成了纸面上的上界。启动时拦住，比在生产里靠日志发现便宜得多。
            if (leaseTtl <= leaseMongo.OperationTimeout)
            {
                Console.Error.WriteLine(
                    $"[lease] 拒绝启动：租约时长 {leaseTtl.TotalSeconds:F0}s 不长于存储单次调用超时 "
                    + $"{leaseMongo.OperationTimeout.TotalSeconds:F0}s——一次续租会在租约到期之后才返回。");
                Console.Error.WriteLine(
                    $"[lease] 用 --lease-ttl {(int)(leaseMongo.OperationTimeout.TotalSeconds * 3)} 或更大。");
                await transport.DisposeAsync().ConfigureAwait(false);
                return 2;
            }

            lease = new ClusterLeaseKeeper(
                leaseStore, Topology.LocalNode,
                $"{Environment.MachineName}:{Environment.ProcessId}",
                leaseTtl,
                SystemClock.Instance,
                Console.WriteLine,
                machineName: Environment.MachineName);
        }
        else if (serve && Topology.Nodes.Length > 1)
        {
            // 关掉租约必须是**看得见**的一行。静默关掉的话，读日志的人会以为自己在保护之下。
            Console.WriteLine(
                "[lease] 已关闭（--no-lease）：本进程不会因为「节点名被别的进程顶着」而拒绝服务，" +
                "也不会因为租约失效而关闸。别让两个进程用同一个 --node。");
        }
        else if (serve)
        {
            // 单节点也要有一行。没有这一行，读日志的人分不清「租约没生效」是因为不需要，
            // 还是因为配错了——而这两种情况的排查方向正好相反。
            Console.WriteLine(
                $"[placement] node={Topology.LocalNode}，拓扑里只有 1 个节点：本进程负责全部 kind 与全部 uid，"
                + "不需要归属租约");
            if (leaseTtlGiven)
                Console.WriteLine(
                    $"[lease] --lease-ttl {leaseTtlSeconds} 被忽略：单节点部署没有租约（TTL 只对多节点有意义）");
        }

        var options = new ServerOptions
        {
            MaxUnauthenticatedConnections = maxUnauthenticated,
            MessagesPerSecondPerConnection = messagesPerSecond,
            RpcTimeout = TimeSpan.FromSeconds(2),
            ActorFactory = (id, clock) => new PlayerActor(
                id, repository, clock, TimeSpan.FromMilliseconds(200), timers: timers,
                outbox: outboxStore, outboxSink: ledgerSink),
            ActorIdleTimeout = TimeSpan.FromSeconds(30),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            // 归属判定以前只存在于测试里：PlayerRouter 建得出来，但没有一个真宿主给它传过节点名，
            // 于是「同一个玩家可能被两台机器写」这条硬约束在实际部署中从来没有被这道闸拦住。
            // 现在名字来自 proto/topology.json 的生成物——配置写错在编译期就红，不是一个运行时开关。
            // 单节点不填：填了会让「未登记的 kind」从「不用管」变成「一律不归本地」。
            // 开了网格（--node）也算多节点：运行期的节点表可能比编译期常量表更长，而「环要不要参与」
            // 不能由常量表单独决定——否则「先单节点上线、之后扩容」这件事根本没有入口，
            // 只能改 proto/topology.json 重新编译所有节点。
            // 名字必须只有一套：环里的名字来自节点表（`--node`/`--peers` 的名字），
            // Self 必须取同一个来源，否则「本机不在环里」→ 全部请求 421。
            // kind 归属用的是另一套名字（proto/topology.json 的 node-1/node-2）：单节点拓扑下
            // 那一层恒真，只在多节点拓扑下才要求两套名字一致（ActorPlacement 构造时校验）。
            NodeId = meshNodeName ?? (Topology.Nodes.Length > 1 ? Topology.LocalNode : null),
            // 网格开着时环的初值取 --peers 里的名字（不是空表）：监听一开始就可能收到请求，
            // 而「环还是空的」在本类里的语义是「归属恒真」——那正是扩容瞬间双写的来源。
            // 之后由 SyncRing 跟着节点表换，这里的初值只负责「第一帧进来时不 fail-open」。
            ClusterNodes = meshNodeName is not null
                ? PeerNamesOf(meshPeers).Append(meshNodeName).Distinct(StringComparer.Ordinal).ToArray()
                : (Topology.Nodes.Length > 1 ? Topology.Nodes : Array.Empty<string>()),
            OwnershipGuard = lease ?? testGuard,
            LoginClaims = loginClaims,
            // 只读类请求并行：SLG 登录后客户端一口气拉主城/部队/邮件/任务，
            // 串行时一个慢查询会把后面全堵住，而它们之间没有顺序依赖。
            ConcurrentLaneMsgIds = new[]
            {
                MsgIds.GetProfileReq, MsgIds.CitySnapshotReq, MsgIds.MailPullReq,
            },
            // 按用途配额同样来自契约，不在这里写死数字。
            MessageQuotas = MsgMeta.Quotas,
            // 三张跨节点共享表：只配了 --redis 才有；不配仍是进程内的老行为
            // （去重表=本进程、配额=按连接、分布=不记录）。
            PlayerDedupe = redisStores?.Dedupe,
            PlayerBindings = redisStores?.Bindings,
            Quotas = redisStores?.Quotas,
            // 灰度区间：最老的那一版到当前契约版本。比它新的客户端（开发版比服务器先发）
            // 会被挡在登录这一步，而不是在每条新消息上各炸一次。
            Protocol = new ProtocolRange(ProtocolRange.Baseline, MsgIds.ContractVersion),
            MessageMinProtocol = MsgMeta.MinProtocols,
            // 广播影响所有在线玩家，属于管理侧操作：只有 admin 能发
            MessagePermissions = new Dictionary<int, string>
            {
                [MsgIds.BroadcastNotify] = DemoAuth.AdminPermission,
                // 运维动作：踢人 = 影响别人能不能玩，普通玩家发出来就是越权。
                // 幂等键与审计都在下面，这两条消息的每一下都会被记下来。
                [MsgIds.AdminKickUserReq] = DemoAuth.AdminPermission,
                [MsgIds.AdminKickDeviceReq] = DemoAuth.AdminPermission,
            },
            // 顶号只发给真在服务的那条：主自测里同一个账号会故意在多条连接上并发压同一个
            // actor（[4] 那几条），打开会把它们互相踢掉，判据就变成在测错误的东西。
            KickDuplicateLogins = serve,
            AuditSink = auditSink,
            DuplicateLoginNotice = _ => new Frame(FrameFlags.Notify, MsgIds.G2C_LoginPush, 0,
                new G2C_LoginPush { Error = ErrorCode.Kicked }.ToByteArray()),
            // 客户端拿到「去哪儿」就不用回登录页重走一遍 DNS。没配 --node-address 时
            // 仍然推这一帧，只是不带地址——节点名本身就能说明「不是你连错了机器」。
            // 映射本身在 Demo.Server 里（RedirectWiring）：自测用的就是这一份，
            // 不然「宿主把 port 写丢」这种错自测永远发现不了。
            ResolveRedirect = node => RedirectWiring.Resolve(nodeAddresses, node),
            RedirectNotice = RedirectWiring.Notice,
        };
        // 地址表要打出来：`--node-address` 拼错/多空格/漏写的表现都是「配了却拿不到地址」，
        // 而这条日志是唯一能在启动时看出「表里到底有什么」的地方。
        Console.WriteLine(nodeAddresses.Count == 0
            ? "[redirect] 没有 --node-address：421 只推节点名，客户端需要自己的寻址方式"
            : $"[redirect] 节点地址表：{string.Join("、", nodeAddresses.Select(kv => $"{kv.Key}={kv.Value.Host}:{kv.Value.Port}"))}"
              + "（表里没有的节点只推节点名）");

        var server = new ServerHost(transport, options);

        // 租约必须在恢复之前拿到：恢复会把「归本节点」的定时器与 outbox 装进来，
        // 而如果自己已经不是那个节点，装进来的东西马上就会被另一个进程重复执行一遍。
        if (lease is not null)
        {
            try
            {
                await lease.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 抓全部而不是只抓 InvalidOperationException：抢不到租约的原因可能是版本冲突耗尽、
                // 存储连不上、时钟差太大。三种都该带一句人话退出 2，而不是让运维去读一段栈——
                // 那是配置/环境问题，不是程序缺陷。
                // 同名的两个进程必须当场停一个：两边都觉得自己是主人，就是租约要防的事。
                Console.Error.WriteLine($"[lease] 拒绝启动：{ex.Message}");
                await lease.DisposeAsync().ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
                return 2;
            }
        }

        // 恢复必须在 StartAsync 之前：先让重启前排下的定时器回到时间轮，
        // 再开门接客。反过来的话，连接已经能登录了而老定时器还没装载，
        // 客户端会先看到一个"家里什么都没有"的状态。
        // 两个维度合起来才是「这个 Actor 归不归我」：kind 归属来自拓扑（粗），uid 归属来自一致性哈希（细）。
        // 单节点时必须用 Local 而不是「构造出来反正恒真」的两层：拓扑表对未登记的 kind 返回 false，
        // 单机下那会让一个漏登记的 kind（比如新加的 mail）的定时器与 outbox 永远堆在库里没人装。
        ActorPlacement placement;
        if (server.Ownership is null)
        {
            placement = ActorPlacement.Local;
        }
        else
        {
            var topology = new TopologyOwnership(Topology.LocalZone, Topology.ZoneOfKind, Topology.NodeOfKind);
            // 两个命名空间，别混：uid 环的名字来自网格（--node/--peers），kind 归属的名字来自
            // proto/topology.json。单节点拓扑下 kind 层本来就恒真，所以网格名不必等于拓扑名；
            // 多节点拓扑下它们必须是同一个名字（否则 kind 归属会指向一个不存在的「本机」）。
            if (meshNodeName is not null && Topology.Nodes.Length > 1 && !string.Equals(meshNodeName.Trim(), Topology.LocalNode, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"--node「{meshNodeName}」与 proto/topology.json 的 local.node「{Topology.LocalNode}」不一致："
                    + "多节点拓扑下两者必须是同一个名字，否则 kind 归属会指向一个不存在的节点。",
                    nameof(args));
            }

            string? placementNode = meshNodeName is not null && Topology.Nodes.Length <= 1 ? null : Topology.LocalNode;
            placement = new ActorPlacement(topology, server.Ownership, localNode: placementNode);
            if (placementNode is null && meshNodeName is not null && !string.Equals(meshNodeName.Trim(), Topology.LocalNode, StringComparison.Ordinal))
            {
                Console.WriteLine($"[placement] 网格名「{meshNodeName}」与拓扑名「{Topology.LocalNode}」不同："
                                  + "uid 环用网格名，kind 归属按拓扑（单节点拓朴下两者等价，所以这里不做绑定）");
            }
            // 把「本机负责哪些 kind」打出来。不打的话，漏登记一个 kind 的唯一症状是
            // 「那类东西的定时器永远不触发」，而那要等到有人问「我的邮件怎么没到」才被发现。
            // 用 placement 而不是 topology 分类：topology 只比 zone，同 zone 的另一个节点
            // 在它眼里也是「我的」；而走环的 kind 完全不能用 kind 层分类。
            var (mine, others, uidRouted, unregistered) = placement.ClassifyKinds(Topology.Kinds);
            Console.WriteLine($"[placement] node={Topology.LocalNode}，整体归本机的 kind：{(mine.Length > 0 ? string.Join("、", mine) : "（无）")}"
                              + (others.Length > 0 ? $"；归别的节点：{string.Join("、", others)}" : string.Empty)
                              + (uidRouted.Length > 0 ? $"；按 uid 环分：{string.Join("、", uidRouted)}" : string.Empty)
                              + (unregistered.Length > 0
                                  ? $"；未登记（谁都不会恢复）：{string.Join("、", unregistered)}——补 proto/topology.json"
                                  : string.Empty));
        }

        timers = new TimerService(
            (owner, message) => server.Actors!.TryTell(owner, message),
            timerStore,
            options.Clock,
            new TimerOptions
            {
                RecoveryLimit = timerRecoveryLimit,
                Placement = placement.IsLocal,
            });
        timers.Error += ex => Console.WriteLine($"[timer-error] {ex.GetType().Name}: {ex.Message}");

        // 恢复的三个数字都打出来：上限只有出现在启动日志里，才会有人在上限真的被撞到时
        // 知道那个异常是什么意思（而不是去看代码里的常量）。
        Console.WriteLine($"[timers] 恢复上限 {timerRecoveryLimit} 条，存储 = {storeName}");
        Console.WriteLine($"[outbox] 恢复上限 {outboxRecoveryLimit} 笔，存储 = {storeName}");
        try
        {
            await timers.RecoverAsync().ConfigureAwait(false);
            // 恢复必须在开门之前，理由与定时器相同：晚于它，同一个玩家可能先处理了新请求，
            // 而上一轮没投完的副作用排在新请求后面。
            var outboxReplay = await OutboxRecovery.ReplayAsync(
                outboxStore, server.Actors!, outboxRecoveryLimit, placement.IsLocal).ConfigureAwait(false);
            Console.WriteLine($"[outbox] 恢复 {outboxReplay.Owners} 个属主，存储 = {storeName}");
            // 隔过多少条必须打出来：它是「这台机器不是那些玩家的主人」的唯一证据。
            // 不打的话，多节点部署下「恢复 0 个属主」和「库本来就是空的」在日志上一模一样。
            if (outboxReplay.Skipped > 0)
                Console.WriteLine($"[outbox] {outboxReplay.Skipped} 笔不归本节点（node={Topology.LocalNode}），留在库里");
        }
        catch (InvalidOperationException ex)
        {
            // 恢复拒绕启动是一个正确的决定，但它的出口必须是人话：
            // 宏大的堆栈不会告诉你该改哪个参数，也不会告诉你「不要为此把上限调大」。
            Console.Error.WriteLine($"[recover] 拒绝启动：{ex.Message}");
            Console.Error.WriteLine("[recover] 先查清为什么积压（投递失败、下游不可用、上一个进程没跑完），" +
                                    "确认是正常峰值再调 --timer-recovery-limit / --outbox-recovery-limit。");
            await transport.DisposeAsync().ConfigureAwait(false);
            return 2;
        }
        Console.WriteLine($"[timers] 恢复 {timers.RecoveredCount} 条，存储 = {storeName}"
                          + (timers.RecoveredSkipped > 0
                              ? $"，{timers.RecoveredSkipped} 条不归本节点（node={Topology.LocalNode}）"
                              : string.Empty));
        // 没配审计时要说出来：否则上线后第一个「谁封的」问题就无人可答。
        Console.WriteLine(mongoAudit is not null
            ? "[audit] 落地端 = MongoDB audit_log（只追加）"
            : mysqlAudit is not null
                ? "[audit] 落地端 = MySQL 审计表（只追加；生产请只给该表 INSERT/SELECT 权限）"
                : "[audit] 落地端 = 内存（重启即丢，仅开发环境可接受）");
        _ = timers.RunAsync();

        // 两条凭据路径都由宿主注入：handler 只认校验出来的 uid，不认客户端自报的账号。
        // 密码路径算 21 万轮 PBKDF2；票路径只验签，为的就是省掉那次哈希。
        LoginHandler.VerifyPassword = DemoAccounts.Verify;
        // 先取一次 Tokens，让密钥来源定下来，再打印：放在赋值之后就不会出现「日志写 random、实际用的 env」
        LoginHandler.VerifyTicket = DemoAuth.Tokens.VerifyClaims;
        Console.WriteLine(DemoAuth.TokenKeySource == "env"
            ? "[token] 签名密钥来自 APEX_TOKEN_KEY（滚动发布不会踢人）"
            : "[token] 签名密钥是进程内随机（仅限开发；生产请注入 APEX_TOKEN_KEY，否则每次重启全员重登）");
        // 恢复码用独立密钥做 HMAC 派生，不复用票据签名器：票据寿命上限 7 天，
        // 而恢复码要活几年；塞进同一个签发器只能靠放松上限，那会把票据的安全边界一起放松。
        LoginHandler.IssueRecoveryCode = RecoveryCodes.Of;
        // 会话票比起登录票活得久：重连要能静默重登，不能让用户每隔十分钟重新授权一次。
        // 票据死会话 id，所以一张泄露的票最多用到下一次登录为止。
        LoginHandler.IssueSession = (uid, sessionId, expiresAt) => DemoAuth.Tokens.IssueSession(uid, expiresAt, sessionId);
        // 角色由 uid 查（uid 来自令牌），默认只把自测里的账号当管理员；
        // 真实部署从这里接运营后台/配置中心，而不是让客户端自报角色
        LoginHandler.PermissionsOfUid = uid =>
            uid == DemoUids.Of("tom") ? new[] { DemoAuth.AdminPermission } : Array.Empty<string>();

        // 不再单独接 server.Error：下面那个 DiagnosticsBridge 已经把 Error 与 Notice 两条通道
        // 都转给了控制台出口。两边都接的结果是每条例外打两行（一行带类型名、一行不带），
        // 而"为什么同一个错出现两次"会花掉排查的一半时间。
        // Notice 是「预期内的拒绝」通道（限速、被顶、跨服断连、重定向推送失败…）。它以前
        // **一条都没有出口**：Error 接了 Console，Notice 全仓只有自测接。于是
        // 「跨服链路断了会进日志」在自测里成立、在这条真实装配上不成立——B 用真 --serve
        // 两节点装配跑出来的结论（links/closes 在 /healthz 上有数，日志零行）。
        // 接 DiagnosticsBridge 而不是直接 `Notice += Console.WriteLine`：前者把两条通道
        // 分别映射成 Error/Notice 级别，语义不会在转接时被抹平。
        var logSink = new ConsoleLogSink(includeFields: false);
        // Notice 要走**有上界的**通道：归属拒绝、限速拒绝这些是热路径，一个被刷的连接
        // 就能每秒写几千行，而 ConsoleLogSink 里那把锁会把整台机器的日志一起拖慢。
        // 超出的部分不丢语义：每秒补一行「已省略 N 行」。
        using var diagnostics = DiagnosticsBridge.Attach(
            server, logSink, noticesPerSecond: 100, clock: SystemClock.Instance);
        if (server.Actors is not null)
        {
            server.Actors.ActorError += (id, ex) => Console.WriteLine($"[actor-error] {id}: {ex.Message}");
            // 落库失败以前是彻底静默的：容器没接上 Actor.PersistError，业务方也没接，
            // 于是「数据在丢」和「一切正常」在日志上长得一模一样。
            // 首次立刻打，之后每 100 次打一次——成片失败时逐条打只会把日志打满。
            // 卡死点名：一个 handler 里的同步等待 / 死循环 / 30s 的慢查询，
            // 症状都是「这批请求不回了」而进程看起来一切正常。这条日志是唯一的现场。
            server.Actors.ActorStuck += (id, message, elapsedMs) =>
                Console.Error.WriteLine($"[actor-stuck] {id} 在 {message} 上已停 {elapsedMs}ms（阈值 {server.Actors.StuckThreshold.TotalSeconds:0}s）");

            long persistFailures = 0;
            server.Actors.PersistError += (id, ex) =>
            {
                long n = Interlocked.Increment(ref persistFailures);
                if (n == 1 || n % 100 == 0)
                    Console.Error.WriteLine(
                        $"[persist-error] 累计 {n} 次，最近一次 {id}: {ex.GetType().Name}: {ex.Message}");
            };
        }

        // ① protobuf 解析器：生成器产出的全量显式注册表（AOT 侧，无反射）
        server.Serializers.RegisterAll();
        // ② 宿主自有服务：框架不认识、但 handler / 热更模块构造参数点名的东西。
        //    必须在这里显式给出——生成器按类型 Require，缺一个就在这里抛，不会等到第一条消息。
        server.Services.Add(new HotEcho(increment: 3));
        // 运维动作的装配点：AdminOps 把「断连接」与「作废票」绑在一起。
        // 不装它会回 503，而不是静默成功——静默成功会让运维以为人已经踢了。
        server.Services.Add(new AdminOps(server, DemoAuth.Tokens, SystemClock.Instance));
        // 战斗录像：生产必须落库——录像丢了，将来的申诉就再也还原不出当时的战斗。
        // 演示环境没有 Mongo 时退回内存，并在启动时明说（不说的后果是
        // 「以为有录像、申诉时发现什么都没有」）。
        server.Services.Add(battleRecordings);
        // ③ handler：生成器产出的显式 new 表，替代 Assembly.GetTypes() 扫描
        server.RegisterGenerated();
        // ④ 中间件 + 热更模块：生成器产出的显式模块实例列表，替代 Activator.CreateInstance
        server.Middlewares.Add(new LoggingMiddleware());
        server.HotReload.LoadModules(HotReloadModules.CreateAll(server.Services));

        // 环的初值就是「这台机器眼中谁是主人」。不打出来的话，名字配错（本机不在环里）
        // 的唯一症状是「所有玩家请求都收到 421」，而那看起来像客户端的问题。
        if (server.Ownership is { Self: { } ringSelf } ring)
        {
            Console.WriteLine($"[placement] 环初值：{string.Join(",", ring.Nodes)}"
                              + $"；本机「{ringSelf}」在环里：{(ring.Nodes.Contains(ringSelf, StringComparer.Ordinal) ? "是" : "否——本节点不拥有任何玩家，请求会全部回 421")}");
        }

        // --peers 的节点名（只要名字，不要地址）：环的初值用它们，和之后同步的节点表同源。
        // --peers 允许只写对端（ParsePeers 会把本机补进去），所以这里也必须补：
        // 少补一次，环初值就不含本机 → 启动窗口内所有玩家请求 421。
        // mesh.sh 的对端只写 master，正好覆盖这个形态；master 与 cluster-mesh.sh 都写了本机。
        static string[] PeerNamesOf(string? peers) => string.IsNullOrWhiteSpace(peers)
            ? []
            : peers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                   .Select(p => p.Split('=', 2)[0].Trim())
                   .Where(n => n.Length > 0)
                   .Distinct(StringComparer.Ordinal)
                   .OrderBy(n => n, StringComparer.Ordinal)
                   .ToArray();

        try
        {
            await server.StartAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            // 明文闸拒绝启动是一句可执行的建议，不是缺陷：让它出现在日志里，而不是埋在堆栈里。
            Console.WriteLine($"[bind] 拒绝启动：{ex.Message}");
            await server.DisposeAsync().ConfigureAwait(false);
            return 2;
        }
        int boundPort = tcpTransport?.BoundPort ?? wsTransport?.BoundPort ?? kcpTransport!.BoundPort;
        Console.WriteLine($"listening {listen.Address}:{boundPort}");
        if (behindEncryption || !IPAddress.IsLoopback(listen.Address))
        {
            // 一行「本机没加密」的实情：运维看的是控制台，不是 README。
            Console.WriteLine(behindEncryption
                ? $"[bind] 明文监听 {listen.Address}:{boundPort}，链路上的机密性由外面那一跳负责（--behind-encryption）"
                : $"[bind] 加密监听 {listen.Address}:{boundPort}");
        }
        // 端点前缀单独一行：联调装置按它拼 tcp:// / ws:// / kcp://，不用去猜传输。
        Console.WriteLine(ws ? "transport ws path=/ws/" : kcp ? "transport kcp" : "transport tcp");
        // 主自测里连「这条主服务器」的客户端必须跟着传输走；其余用例连的是它们自己
        // 新建的 TCP 服务器，客户端就留在 TCP（FrameClient 的默认构造）。
        FrameTransport clientTransport = ws ? FrameTransport.Ws : kcp ? FrameTransport.Kcp : FrameTransport.Tcp;

        if (serve)
        {
            // 票由进程内随机密钥签出，客户端造不出来 —— 只能由这里交出去，所以必须打印。
            // 端口用 0 让系统分配，联调装置从上面的 listening 行里解析。
            // 摘流窗口：给出时间让探针被轮询到、让负载均衡把本节点从池里去掉。
            // 默认 0 = 不等待（本地调试/单机），生产上设 DRAIN_GRACE_MS=5000。
            int graceMs = int.TryParse(Environment.GetEnvironmentVariable("DRAIN_GRACE_MS"), out int g) && g > 0 ? g : 0;
            // 探针端口也在宿主侧决定：框架不该知道部署上有没有一个 HTTP 端口。
            int healthPort = int.TryParse(Environment.GetEnvironmentVariable("HEALTHZ_PORT"), out int hp) && hp > 0
                ? hp
                : 18080;
            // 探针监听地址：默认回环（诊断端点不默认对外开放）。
            // 容器/集群里必须设 HEALTHZ_ADDR=any，否则 kubelet 从节点连 Pod IP 连不上——
            // 现象是「Pod 起来了、探针一直失败、反复重启」，而日志里的地址看起来毫无问题。
            var healthAddr = string.Equals(Environment.GetEnvironmentVariable("HEALTHZ_ADDR"), "any",
                StringComparison.OrdinalIgnoreCase)
                ? System.Net.IPAddress.Any
                : System.Net.IPAddress.Loopback;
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
            // 指标收集器跟探针同一寿命：它在进程内累计分位数，没人看也没关系（固定 512 样本/桶）。
            // 跨服网格。装配顺序是表 → 节点 → 客户端 → 推送器，因为后者的依赖在前者身上：
            // 客户端拿表解析地址，推送器把同一张表推给别人。反过来的话，第一轮调用会解不出地址。
            CrossServerNode? meshNode = null;
            CrossServerClient? meshClient = null;
            MembershipPublisher? meshPublisher = null;
            if (meshNodeName is { } self)
            {
                if (string.IsNullOrEmpty(meshSecret))
                    throw new ArgumentException(
                        "--node 需要 --secret：跨服帧的完整性靠逐帧 HMAC，没有密钥的对端等于任何人都能冒充。",
                        nameof(args));

                var meshOptions = new CrossServerOptions
                {
                    NodeId = self,
                    Secret = meshSecret,
                    Port = meshPort,
                    ListenAddress = meshListenAddress,
                    AllowPlaintextPublicBind = meshAllowPlaintext,
                };
                meshNode = new CrossServerNode(meshOptions) { Log = Console.WriteLine };
                // 表的初值来自命令行，之后由 master 推来的版本覆盖：
                // 编译期常量表在运维换机器时是错的，而错法很安静（连得上但打错机器）。
                // master 的初值用 v2：各节点从 --peers 拿到的都是 v1，若 master 也取 v1，
                // 第一次广播就是「同版本重放」——语义上没错，但接收方不会换表、也不会留日志，
                // 于是「表到底推过去没有」只能靠发送方的计数自证。高一个版本让第一次广播是真实变更。
                int seedVersion = string.Equals(meshMaster, self, StringComparison.Ordinal) ? 2 : 1;
                // seedPeers 一定非空：赋值处的守卫（serve && meshNodeName is not null）与这里
                // 所在的分支完全相同，且 serve/meshNodeName 都是只读局部量。
                // 留一句「再解析一次」的兜底看似无害，但一旦有人把 TryApply 挪到 StartAsync 之后，
                // meshPort == 0 时兜底会拿到系统分配的端口、而 seedPeers 里是 0，两条路就静默分叉了。
                meshNode.Membership.TryApply(seedVersion, seedPeers!);
                meshClient = new CrossServerClient(meshOptions, meshNode.Membership);
                // 客户端连到哪台是负载均衡决定的，玩家归哪台是路由表决定的，两者对不上是常态
                // （扩容/缩容/重连时必然发生）。不装转发就只能回 WrongNode 让客户端重连，
                // 而客户端并不知道该连哪台——表现是「扩容后一部分人登录不了」。
                if (!noMeshForward)
                    server.Forwarder = new CrossServerForwarder(meshClient, self);
                // 观测源是**节点**，不是上面那个转发表：cross-server-forwarder 只包着出站客户端，
                // 断连、验签拒绝、已认证连接数都在节点对象上。早先把两者当同一件事，
                // 于是生产里 /healthz 的跨服段永远是零、日志里一条断连都看不到。
                server.MeshObservability = meshNode;
                await meshNode.StartAsync().ConfigureAwait(false);

                // --node-port 0（默认值）意味着「端口让系统分配」。此时上面那次 TryApply 里的本机条目
                // 端口是 0，而成员表会把地址原样发给对端，对端解码要求 Port > 0 —— 整帧被拒，
                // 表现是 master 反复打「推给 X 失败：成员表帧被拒」、对端永远拿不到表。
                // 本机真实端口要等起监听之后才存在，所以在这里补一次（实测：不补就 100% 被拒）。
                //
                // 位置是硬约束：必须在 StartAsync 之后（才有 meshNode.Port），
                // 且在 Membership.Changed 订阅与 new MembershipPublisher 之前（否则推出去的表还是旧的）。
                // 别把这段往下挪。
                if (meshPort == 0 && seedPeers is not null)
                {
                    // 只换端口，不换主机：seed 里的主机来自 --addr/--node-listen 的解析结果，
                    // 这里若改用监听地址，--node-listen 0.0.0.0 会把 0.0.0.0 广播给对端
                    // （IsValid 放行，对端连一个「任意地址」——错得静默）。
                    var withPort = seedPeers
                        .Select(one => string.Equals(one.Key, self, StringComparison.Ordinal)
                            ? new KeyValuePair<string, EndpointAddress>(
                                one.Key, new EndpointAddress(one.Value.Host, meshNode.Port))
                            : one)
                        .ToList();
                    var own = withPort.First(one => string.Equals(one.Key, self, StringComparison.Ordinal)).Value;
                    if (meshNode.Membership.TryApply(meshNode.Membership.Version + 1, withPort))
                        Console.WriteLine($"[mesh] 本机端口进表：{self}={own}（--node-port 0 由系统分配）");
                    else
                        Console.WriteLine(
                            $"[mesh] 本机端口没能补进成员表（表版本已被别的更新抢先），对端看到的大概是 port=0 的地址。"
                            + "多机部署请用 --node-port 固定端口，避开这套动态分配。");
                }

                // 换环：节点表一变就按新环判归属。没有这一步，扩容/缩容只能靠重启所有节点才生效，
                // 而重启窗口里「两台机器都认为自己负责同一批玩家」正是归属判定要防的事。
                // 开机也同步一次——seed/peer 表可能与编译期常量表不同，那张常量表在运维换机器时是错的。
                void SyncRing(int version)
                {
                    var names = meshNode.Membership.Nodes.ToArray();
                    if (names.Length == 0)
                    {
                        Console.WriteLine($"[placement] 节点表 v{version} 是空的，保留原来那张环（空表不能当「本节点什么都不是」）");
                        return;
                    }

                    // 表里没有本机时不自动摘自己：那会让这台机器把所有请求都回 421，
                    // 而下发表漏写本机是常见的手滑，代价与收益完全不对称。要退役就手工摘。
                    // 比较前 Trim：环在 SetNodes 里做规范化，这里的比较必须与它同源。
                    // 不同源就会「表里明明有本机、却被判成没有」→ 保留旧环 → 两台机器的环不同（实测过）。
                    if (!names.Any(n => string.Equals(n.Trim(), self, StringComparison.Ordinal)))
                    {
                        Console.WriteLine(
                            $"[placement] 节点表 v{version} 里没有本机「{self}」（表：{string.Join(",", names)}），不自动换环；" +
                            "要退役本节点就把它从 --peers/拓扑里去掉后重启，别指望这张表自动摘");
                        return;
                    }

                    server.UpdateCluster(names);
                }

                meshNode.Membership.Changed += SyncRing;
                SyncRing(meshNode.Membership.Version);
                Console.WriteLine($"[mesh] 节点 {self} 监听 {meshNode.Port}，表内 {meshNode.Membership.Count} 个节点，master={meshMaster ?? "无"}");

                if (meshMaster is { } master)
                {
                    // 只有 master 推表：多个人推同一张表会让版本号互相覆盖，
                    // 表现是「有的节点永远慢一拍」，而这种偏差不会报错。
                    if (!string.Equals(master, self, StringComparison.Ordinal))
                        throw new ArgumentException($"本节点是 {self}，却声明 master={master}：--master 要填自己的节点名。", nameof(args));

                    meshPublisher = new MembershipPublisher(
                        meshNode.Membership,
                        async (target, msgId, payload, ct) =>
                        {
                            var reply = await meshClient.CallAsync(
                                new CrossServerRequest(target, msgId, 0L, payload), ct).ConfigureAwait(false);
                            if (!reply.IsSuccess)
                                Console.WriteLine($"[mesh] 推给 {target} 失败：{reply.Error}");
                            return reply.IsSuccess;
                        },
                        node => !string.Equals(node, self, StringComparison.Ordinal),
                        // 容器/多机里对端常常比 master 晚就绪：不重试就等于表永远推不过去，
                        // 而症状出现在对端（解析失败），很容易查错方向。
                        retries: 5,
                        retryDelayMs: 500);
                    await meshPublisher.PublishAsync().ConfigureAwait(false);
                    // 这一行是运维判据：推了没推、推给几个、有几个没送到，全在同一行。
                    Console.WriteLine($"[mesh] 推送 v{meshPublisher.PublishedVersion}：" +
                        $"成功 {meshPublisher.Sends - meshPublisher.Failures}/{meshPublisher.Sends}");
                }
            }

            using var metrics = new MetricsCollector();
            using var health = HealthProbe.Start(server, boundPort, new HealthOptions
            {
                Port = healthPort,
                Address = healthAddr,
                // 失去归属租约就等于「别再把新流量给我」：闸门会让请求回 503，
                // 但只有健康检查变红，负载均衡才会停止往这台机器上分连接。
                Unready = lease is null ? null : () => !lease.IsHeld,
                Log = Console.WriteLine,
                Metrics = metrics,
                // 跨节点健康并进同一个探针：运维只该有一个「这台机器还好吗」的地址。
                // 投影写成这里而不是让 Hosting 依赖集群层——探针只认「通不通」。
                // 诊断端点只在服务真跑起来之后有用；Actors 为 null 时它连 404 都不开。
                Actors = limit => server.Actors?.Describe(limit) ?? Array.Empty<ActorSnapshot>(),
                // 生效配置：只放「排障时真正要看的」那几个。库名、端口、拓扑、节点角色——
                // 而密钥类的键名会被框架的 Redact 打成 ***，哪怕有人手滑放进来也不会泄。
                Config = () =>
                [
                    new("node", Topology.LocalNode is { } local ? local : "(standalone)"),
                    new("gamePort", boundPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new("healthPort", healthPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new("transport", ws ? "ws" : kcp ? "kcp" : "tcp"),
                    new("persistence", storeName),
                    new("clusterNodes", Topology.Nodes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    // 租约是运行时状态，而且是最容易「以为生效了其实没有」的那一项：
                    // 直接把持有者、任期、是否还握着、续租失败次数摆出来。
                    new("lease", lease is null
                        ? (Topology.Nodes.Length > 1 ? "off" : "not-required")
                        : $"held={lease.IsHeld} term={lease.Term} holder={lease.Holder} "
                          + $"renewFailures={lease.RenewFailures} releaseFailures={lease.ReleaseFailures} "
                          + $"logFailures={lease.LogFailures}"),
                    // 别在这里放密钥：ConfigProbe.Redact 会打掉名字里带 conn/secret/password 的键，
                    // 但「靠别人的过滤器保护自己」不该是默认姿势。
                    // 连接串键名里带 conn，会被 ConfigProbe.Redact 打成 ***：
                    // 它能证明「连的是哪个库」，但不该把凭据留在任何人的截图里。
                    // 围栏计数进 config：它是「这个节点正在被拒绝写入」的唯一运行时可观察量，
                    // README 指到这里，那就得真的有。
                    new("fenced", server.FencedWrites.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    // 没配就打 empty：Config 的值类型是 string（不是 string?），
                    // 而「这一项没配」本来就该在探针里看得见，不该靠 null 表达。
                    new("mongoConnection", mongo ?? string.Empty),
                    new("mysqlConnection", mysqlOptions?.ConnectionString ?? string.Empty),
                ],
                Mesh = meshClient is null
                    ? null
                    : () => meshClient.Health()
                        .Select(p => new MeshPeer(p.Node, p.Connected, p.BackoffRemainingMs))
                        .ToArray(),
            });
            // 去重表的两个失效计数也挂到这行：它们是「偶发双扣」唯一的前兆，
            // 而没人 curl 的部署只有日志尾部能看出趋势。
            using var stats = StatsReporter.Start(server, Console.WriteLine, TimeSpan.FromSeconds(10), metrics.Snapshot);
            // 停机编排交给 Hosting：等信号 → 摘流 → 观察窗 → 排空 → 退出码。
            // 放在这里而不是内联，是为了让「支持优雅停机」只有一份实现。
            var gameHost = new GameHost(server, new HostOptions
            {
                GracePeriod = TimeSpan.FromMilliseconds(graceMs),
                Log = Console.WriteLine,
            });
            // 落库被围栏拒绝 = 库里的任期已经比本节点新（租约被别人接手了）。
            // 这时不能只记日志：闸门要到下一轮对账才关，而中间这段时间本节点写什么都写不进去，
            // 内存里的状态却在往前走。走同一套停机编排，退出码同样用 LeaseLost——
            // 对编排器来说「我被接管了」和「我发现我被接管了」是同一件事。
            server.FencedWrite += (id, fenced) => gameHost.RequestShutdown(
                fenced.Determined
                    ? $"写入被围栏拒绝（{id}：任期 {fenced.WriterFence} < 库里的 {fenced.StoredFence}）"
                    : $"写入被拒但读不清库里的任期（{id}：本任期 {fenced.WriterFence}）",
                HostExitCodes.LeaseLost);
            // 失去归属租约就先回 503（闸门），然后走同一套停机编排退出——只回 503 不退出，
            // 等于让一个不该再服务的进程继续占着端口和连接，等人来重启。
            // 退出码用 LeaseLost：被接管的退出不是「滚动重启成功」，编排据此别再按原节奏拉起它。
            if (lease is not null)
            {
                lease.Lost += reason => gameHost.RequestShutdown(
                    $"失去归属租约（{reason}）", HostExitCodes.LeaseLost);
                // 事件只在「发生那一刻」通知，不补发：失去可能发生在订阅之前（拿到租约、续租失败、
                // 我们才走到这一行），那样这个进程会带着一扇关死的闸门一直活着——正是本次要消灭的僵尸。
                // 所以在订阅之后立刻对一次账。
                if (!lease.IsHeld)
                    gameHost.RequestShutdown(
                        $"启动时已经不持有归属租约（{lease.LostReason ?? "续租循环还没给出原因，可能刚到到期时刻"}"
                        + $"，term={lease.Term}，到期 {lease.ExpiresAtUtc:HH:mm:ss}，续租尝试 {lease.RenewAttempts} 次）",
                        HostExitCodes.LeaseLost);
            }
            int exitCode = await gameHost.RunUntilShutdownAsync().ConfigureAwait(false);
            // 先停推（还没人对着一张即将消失的表做决定），再断链，最后关监听：
            // 反过来的话，最后几毫秒里对端会看到「连着但没人应答」，那不是停机信号。
            meshPublisher?.Dispose();
            // 共享表最后关：停机排空期间队列里的请求还会读它（去重/配额都在请求路径上）。
            redisStores?.Dispose();
            if (meshClient is not null) await meshClient.DisposeAsync().ConfigureAwait(false);
            if (meshNode is not null) await meshNode.DisposeAsync().ConfigureAwait(false);
            // 租约在排空之后释放：先让在途写入走完，再告诉别人「这个节点名可以接手了」。
            // 顺序反了的话，新持有者会在旧进程还剩几十毫秒在途写入时就开始接同一批玩家。
            if (lease is not null) await lease.StopAsync().ConfigureAwait(false);
            // 这一行是外部契约：scripts/drain.sh 靠它判断排空是否走完。
            // 三种退出码必须有三句不同的话：scripts/drain.sh 靠这一行判断排空是否走完，
            // 把「失去归属」也打成「排空超时」会让它去查一个并不存在的在途写入。
            Console.WriteLine(exitCode switch
            {
                HostExitCodes.Ok => "== 排空完成 ==",
                HostExitCodes.LeaseLost => "== 已失去归属租约：排空完成，本进程退出 ==",
                _ => "== 排空超时：仍有在途写入未完成 ==",
            });
            return exitCode;
        }

        // 把「玩家归别的节点」时客户端看到什么，跑成一条可以照着抄的命令（见 README「客户端」一节）。
        if (args.Contains("--redirect-demo", StringComparer.Ordinal))
            return await RedirectDemo.RunAsync().ConfigureAwait(false);

        // 宿主只管装配与生命周期；断言、造帧、造登录请求都在 tests/Apex.SelfTest。
        // 传 usingDurableStore 而不是连接串：套件只需知道「落库是不是同步可读」，不该知道怎么连库。
        if (lease is not null) await lease.StopAsync().ConfigureAwait(false);
        int failures = await SelfTestSuite
            .RunAsync(server, boundPort, clientTransport, repository,
                usingDurableStore: mongo is not null || mysqlOptions is not null)
            .ConfigureAwait(false);
        await server.DisposeAsync().ConfigureAwait(false);
        // 跳过数写进结论行：真库模式下少跑的断言不是「通过」，但也不能凭空消失。
        // 跳过条数在**两行都打**：只说在「通过」行上，会让「N 项失败」读不出跳过的算不算失败。
        var skippedNote = SelfTestSuite.Skipped == 0 ? string.Empty : $"（另有 {SelfTestSuite.Skipped} 条 [skip]）";
        Console.WriteLine(failures == 0 ? $"== 自测通过 =={skippedNote}" : $"== 自测失败：{failures} 项 =={skippedNote}");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// 把「库层的配置校验」翻译成「参数错误」：<c>SecretSource</c> 之类不知道自己在处理命令行，
    /// 抛的是 <see cref="InvalidOperationException"/>，宿主不该因此吐栈——它只该说一句话并 exit 2。
    /// </summary>
    private static T AsArgError<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException(ex.Message, "args", ex);
        }
    }

    /// <summary>
    /// 解析 <c>--peers a=127.0.0.1:7001,b=127.0.0.1:7002</c>。本节点自动补进去——
    /// 少了它，master 推表时对端会把自己当未知节点，而「未知节点」表现为调用超时而不是报错。
    /// </summary>
    private static List<KeyValuePair<string, EndpointAddress>> ParsePeers(
        string? text, string self, int selfPort, IPAddress? listen, Action<string> warn)
    {
        var peers = new List<KeyValuePair<string, EndpointAddress>>
        {
            new(self, new EndpointAddress((listen ?? IPAddress.Loopback).ToString(), selfPort)),
        };
        if (string.IsNullOrWhiteSpace(text)) return peers;

        // 同名项只允许一种情况：重复本机名（本机条目在循环前已经兜底加过一次，脚本里也常把本机写进 --peers）。
        // 其它重名会被后一条地址静默覆盖，而两条名字都进环——那正是「两台机器的环不一样」的来源。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = entry.IndexOf('=');
            if (eq <= 0 || !EndpointAddress.TryParse(entry[(eq + 1)..], out var address) || !address.IsValid)
                throw new ArgumentException(
                    $"--peers 的项要写成 名字=主机:端口：{entry}", "args");
            // 名字在这里就 Trim：节点名会在环、节点表、日志、kind 归属里被 Ordinal 比较，
            // 上一层的空格漏进来，症状是「两台机器的环不一样」而两边都不报错（实测过）。
            string name = entry[..eq].Trim();
            // 本机名允许在 --peers 里出现**一次**（脚本惯例：master 的表里带自己），第二次就是手滑，
            // 而且它掩盖的是最坏的一种配置错误：两台机器都叫同一个名字、各自把对方写成自己，
            // 于是地址被丢弃、环退化成单节点、两台都认领全部玩家——无声双写。
            if (!seen.Add(name))
                throw new ArgumentException(
                    $"--peers 里节点名重复：{name}。同名两项只留一条地址，而两条名字都会进环，"
                    + "那正是「两台机器的环不一样」的来源；本机名在这里最多出现一次。",
                    "args");
            if (peers.Any(p => string.Equals(p.Key, name, StringComparison.Ordinal)))
            {
                // 本机条目的地址以监听器为准（上面那条），--peers 里再写一遍只用来占名字，不覆盖地址：
                // 否则「我监听 0.0.0.0:7101、对外报 10.0.0.5:7101」会被一个手写地址默默改掉。
                // 但端口对不上要说话：那通常意味着「另一台机器和我同名」。
                if (selfPort > 0 && address.Port != selfPort)
                    warn(
                        $"[warn] --peers 里「{name}」指向 {address}，与本机监听端口 {selfPort} 不一致；"
                        + "若那是另一台机器，它和你同名了（环里只有这个名字，两台会同时认领同一批玩家）。");
                continue;
            }
            peers.Add(new KeyValuePair<string, EndpointAddress>(name, address));
        }
        return peers;
    }

    /// <summary>跑一个单用例并按失败数取退出码。</summary>
    /// <summary>成对参数取值：没出现或落在末尾没有值都返回 null（与下面参数循环同一套规矩）。</summary>
    private static string? ArgValue(string[] args, string name)
    {
        int at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    private static int IntValue(string[] args, string name)
        => ArgValue(args, name) is { } text && int.TryParse(text, out int value) ? value : 0;

    private static async Task<int> OnlyAsync(Func<Task> body)
    {
        // 单用例入口也要把登录凭据路径装配上：全量路线是在 RunAsync 中段注入这几个委托的，
        // 不装的话「需要登录」的单用例会卡在登录上（回一条 msgId 0 的错误帧），
        // 看起来像用例自己坏了。只装登录需要的这几项，不碰任何服务端配置。
        LoginHandler.VerifyPassword = DemoAccounts.Verify;
        LoginHandler.VerifyTicket = DemoAuth.Tokens.VerifyClaims;
        LoginHandler.IssueRecoveryCode = RecoveryCodes.Of;
        LoginHandler.IssueSession = (uid, sessionId, expiresAt) => DemoAuth.Tokens.IssueSession(uid, expiresAt, sessionId);
        LoginHandler.PermissionsOfUid = uid =>
            uid == DemoUids.Of("tom") ? new[] { DemoAuth.AdminPermission } : Array.Empty<string>();
        await body().ConfigureAwait(false);
        return SelfTestSuite.ExitCodeForOnly();
    }
}
