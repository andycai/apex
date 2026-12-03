using System.Diagnostics;
using System.Net;
using Apex.Actors;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Persistence;
using Apex.Persistence.Mongo;
using Apex.Persistence.Redis;
using Apex.Protocol;
using Apex.Server;
using Apex.Sessions;
using Apex.Time;
using Apex.Transport.Tcp;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Apex.Demo;

/// <summary>
/// D1 的「过线证据」：真单节点副本集（mongo:7，127.0.0.1:27018，replSet=rs0）上的三次故障。
///
/// <para>
/// 为什么必须分三个进程跑（fault → retry → verify）：判据之一是「进程重启后从库里读还是自洽的」。
/// 同一个进程里读第二次只能证明内存没坏，证明不了落库。三个 phase 由一个 shell 脚本串起来，
/// 每个 phase 只做一件事，输出直接贴进报告。
/// </para>
/// <para>
/// 故障注入用 mongod 的 <c>failCommand</c>（<c>blockConnection</c>）把写请求卡住，
/// 让 stepDown / pause 真的发生在「写在途」的时刻；容器启动时因此带
/// <c>--setParameter enableTestCommands=1</c>。故障本身（切主、写关注不足、网络中断）
/// 都是真的，failpoint 只负责计时。
/// </para>
/// <para>
/// 不静默：每个断言自己打印 PASS/FAIL，失败数决定退出码。宿主不把它并进主自测，
/// 也就不会动 expected-assertions.txt 的条数。
/// </para>
/// </summary>
public static class FaultMatrixProbe
{
    private const long Token = 770_001;
    private const long NewToken = 770_002;

    private static int _failures;

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")} {name}{(detail.Length == 0 ? string.Empty : " " + detail)}");
        if (!ok) _failures++;
    }

    public static async Task<int> RunAsync(
        string fault, string phase, string mongoUri, int writeConcern, int port,
        string container, string? redisUri, string redisKey, string database, string account)
    {
        Console.WriteLine($"== G1 故障矩阵：故障={fault} phase={phase} db={database} "
            + $"mongo={mongoUri} wc={(phase == "fault" && writeConcern > 0 ? writeConcern.ToString() : "majority")} "
            + $"redis={redisUri ?? "(进程内去重表)"} ==");

        var ct = CancellationToken.None;
        // 写关注不足只在故障 phase 生效：retry/verify 必须能用正常写关注往前走，
        // 否则测到的就不是「故障后能不能恢复」，而是「配置一直坏着」。
        var repo = CreateRepository(mongoUri, database, phase == "fault" ? writeConcern : 0);

        switch (phase)
        {
            case "fault":
                await RunFaultAsync(fault, repo, port, container, mongoUri, account, ct).ConfigureAwait(false);
                break;
            case "retry":
                await RunRetryAsync(fault, repo, port, redisUri, redisKey, account, ct).ConfigureAwait(false);
                break;
            case "verify":
                await VerifyAsync(repo, ct).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentException($"未知 phase：{phase}（只支持 fault/retry/verify）");
        }

        Console.WriteLine(_failures == 0 ? "== 本 phase 通过 ==" : $"== 本 phase 失败：{_failures} 项 ==");
        return _failures == 0 ? 0 : 1;
    }

    private static MongoStateRepository<PlayerState> CreateRepository(string uri, string database, int writeConcern)
    {
        var options = new MongoOptions
        {
            ConnectionString = uri,
            Database = database,
            // 3s：故障注入要求「写超时先于 RpcTimeout 发生」，否则客户端看到的是 504 而不是库错误。
            OperationTimeout = TimeSpan.FromSeconds(3),
            WriteConcern = writeConcern > 0
                ? new WriteConcern(writeConcern, wTimeout: TimeSpan.FromMilliseconds(800))
                : MongoOptions.DefaultWriteConcern,
        };

        // 索引先用默认写关注建：w:2 在单节点副本集上连建索引都会失败（Not enough data-bearing nodes），
        // 那是「测试装置先自己坏了」，不是要测的故障。
        var bootstrap = MongoStateRepository<PlayerState>.Create(new MongoOptions
        {
            ConnectionString = uri,
            Database = database,
            OperationTimeout = TimeSpan.FromSeconds(3),
        });
        bootstrap.EnsureIndexesAsync().GetAwaiter().GetResult();

        var repo = MongoStateRepository<PlayerState>.Create(options);
        return repo;
    }

    /// <summary>
    /// 故障 phase：一条 AddCoins 在途时把库打断，断言「回错误、不回成功」。
    /// 打完故障后把库恢复、等写落定，再把这个 phase 末尾的库状态打出来（retry 的基线）。
    /// </summary>
    private static async Task RunFaultAsync(
        string fault, MongoStateRepository<PlayerState> repo, int port, string container, string mongoUri,
        string account, CancellationToken ct)
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, port);
        var server = new ServerHost(transport, new ServerOptions
        {
            Clock = SystemClock.Instance,
            // 比库单次调用超时（3s）宽：库先失败，客户端才不会把「写失败」误读成「RPC 超时」。
            RpcTimeout = TimeSpan.FromSeconds(15),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            // 5s：retry phase 要在同一窗口内做重放、窗口外做拒绝，等 6s 就够。
            RequestDeduplicationWindow = TimeSpan.FromSeconds(5),
            ActorFactory = (id, c) => new PlayerActor(id, repo, c, TimeSpan.FromMilliseconds(50)),
        });
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        // 登录走真 PBKDF2 + 真签名票（与 samples/Server.Host 的 --serve 路径同一处接线）。
        LoginHandler.VerifyPassword = DemoAccounts.Verify;
        LoginHandler.IssueSession = (uid, sessionId, expiresAt) =>
            DemoAuth.Tokens.IssueSession(uid, expiresAt, sessionId);
        // 不静默：handler 抛什么要看得见，否则只剩一句「服务端内部错误」。
        server.Error += ex => Console.WriteLine($"  [server.Error] {ex.GetType().Name}: {ex.Message}");
        await server.StartAsync().ConfigureAwait(false);

        try
        {
            using var client = new FrameClient(transport.BoundPort);
            long uid = await LoginAsync(client, account, ct).ConfigureAwait(false);
            Console.WriteLine($"  uid={uid}（account={account}）");

            bool blockWrite = fault is "A" or "C";
            if (blockWrite)
            {
                var armed = await MongoshAsync(container,
                    "db.getSiblingDB('admin').runCommand({configureFailPoint:'failCommand',"
                    + "mode:{times:1},data:{failCommands:['update','insert'],"
                    + "blockConnection:true,blockTimeMS:4000}})", ct).ConfigureAwait(false);
                Check("failpoint 已布好（下一次 update/insert 卡 4s，故障才能落在写在途时）",
                    armed.Code == 0, $"({OneLine(armed.Output)})");
            }

            var reply = Task.Run(async () =>
            {
                await client.SendAsync(SelfTestSuite.MakeProtoWithToken(
                    MsgIds.AddCoinsReq, 1, Coins(token: Token), Token), ct).ConfigureAwait(false);
                return await client.WaitForAsync(
                    f => (f.Flags & FrameFlags.RpcResponse) != 0 && f.RequestId == 1, "fault reply", ct)
                    .ConfigureAwait(false);
            }, ct);

            // 等写真的进到库调用里再打故障：不卡 700ms 的话，stepDown 可能发生在请求还没到服务端时。
            await Task.Delay(700, ct).ConfigureAwait(false);

            switch (fault)
            {
                case "A":
                    // 单节点副本集没有「可选的备节点」，不带 force 的 stepDown 会被拒——
                    // 那样测到的就不是切主了。force 让它真的下台，20s 后自己重新当选。
                    const string stepDown =
                        "db.adminCommand({replSetStepDown:20, secondaryCatchUpPeriodSecs:5, force:true})";
                    var stepped = await MongoshAsync(container, stepDown, ct).ConfigureAwait(false);
                    Console.WriteLine($"  [故障 A] {stepDown} → {OneLine(stepped.Output)}");
                    Console.WriteLine($"  [故障 A] 切主后 hello().isWritablePrimary="
                        + OneLine((await MongoshAsync(container, "db.hello().isWritablePrimary", ct)
                            .ConfigureAwait(false)).Output));
                    break;
                case "B":
                    Console.WriteLine("  [故障 B] 不注入：写关注本身是 w:2（单节点副本集上不可满足）");
                    break;
                case "C":
                    var paused = await DockerAsync(["pause", container], ct).ConfigureAwait(false);
                    Console.WriteLine($"  [故障 C] docker pause {container} → {OneLine(paused.Output)}");
                    // 6s > 库操作超时 3s：客户端一定在被冻住期间就拿到错误，而不是等解冻后成功。
                    await Task.Delay(6000, ct).ConfigureAwait(false);
                    break;
                default:
                    throw new ArgumentException($"未知故障：{fault}");
            }

            Frame? response = null;
            try
            {
                response = await reply.WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                Check("请求在 60s 内返回（不许挂死）", false, $"({ex.GetType().Name}: {ex.Message})");
            }

            if (fault == "C")
            {
                var unpaused = await DockerAsync(["unpause", container], ct).ConfigureAwait(false);
                Console.WriteLine($"  [恢复 C] docker unpause {container} → {OneLine(unpaused.Output)}");
            }
            if (blockWrite)
            {
                await MongoshAsync(container,
                    "db.getSiblingDB('admin').runCommand({configureFailPoint:'failCommand',mode:'off'})", ct)
                    .ConfigureAwait(false);
            }

            if (response is { } replyFrame)
            {
                int code = replyFrame.IsError ? ErrorPayload.Decode(replyFrame.Payload.Span).Code : 0;
                Console.WriteLine($"  [应答] isError={replyFrame.IsError} code={code} msg=0x{replyFrame.MsgId:X} "
                    + $"payload={Convert.ToHexString(replyFrame.Payload.Span)}");
                Check("① 故障中的请求回错误、不回成功", replyFrame.IsError,
                    $"(isError={replyFrame.IsError}, code={code})");
            }

            // 等故障窗口过去 + 让「已经进了库但客户端没收到确认」的那一笔落定（B/C 都可能发生）。
            await WaitForPrimaryAsync(mongoUri, ct).ConfigureAwait(false);
            await Task.Delay(4000, ct).ConfigureAwait(false);

            var beforeRetry = await LoadAsync(repo, uid, ct).ConfigureAwait(false);
            Console.WriteLine($"  [故障后库状态] coins={beforeRetry.Coins} applied={beforeRetry.Applied.Count} "
                + $"tokens=[{string.Join(",", beforeRetry.Applied.Keys)}]");
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// retry phase：故障恢复、进程重启后的客户端可见行为——同令牌窗口内 = 同一结果；
    /// 窗口外 = 可重试错误且余额不变；换新令牌 = 只成功一次。
    /// </summary>
    private static async Task RunRetryAsync(
        string fault, MongoStateRepository<PlayerState> repo, int port, string? redisUri, string redisKey,
        string account, CancellationToken ct)
    {
        RedisCrossNodeStores? stores = null;
        if (redisUri is not null)
        {
            stores = new RedisCrossNodeStores(new RedisOptions
            {
                ConnectionString = redisUri,
                KeyPrefix = redisKey,
                // 5s 窗口 + 5min 墓碑：窗口外拒绝要在库里/Redis 里都留得下证据。
                DedupeTtl = TimeSpan.FromSeconds(5),
                DedupeExpiryRetention = TimeSpan.FromMinutes(5),
            });
        }
        var options = new ServerOptions
        {
            Clock = SystemClock.Instance,
            RpcTimeout = TimeSpan.FromSeconds(10),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            RequestDeduplicationWindow = TimeSpan.FromSeconds(5),
            PlayerDedupe = stores?.Dedupe,
            ActorFactory = (id, c) => new PlayerActor(id, repo, c, TimeSpan.FromMilliseconds(50)),
        };

        var transport = new TcpServerTransport(IPAddress.Loopback, port);
        var server = new ServerHost(transport, options);
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        // 登录走真 PBKDF2 + 真签名票（与 samples/Server.Host 的 --serve 路径同一处接线）。
        LoginHandler.VerifyPassword = DemoAccounts.Verify;
        LoginHandler.IssueSession = (uid, sessionId, expiresAt) =>
            DemoAuth.Tokens.IssueSession(uid, expiresAt, sessionId);
        // 不静默：handler 抛什么要看得见，否则只剩一句「服务端内部错误」。
        server.Error += ex => Console.WriteLine($"  [server.Error] {ex.GetType().Name}: {ex.Message}");
        await server.StartAsync().ConfigureAwait(false);

        try
        {
            using var client = new FrameClient(transport.BoundPort);
            long uid = await LoginAsync(client, account, ct).ConfigureAwait(false);
            Console.WriteLine($"  uid={uid}（account={account}）");

            var before = await LoadAsync(repo, uid, ct).ConfigureAwait(false);
            bool alreadyApplied = before.Applied.ContainsKey(Token.ToString());
            Console.WriteLine($"  [重试前库状态] coins={before.Coins} applied={before.Applied.Count} "
                + $"旧令牌已应用={alreadyApplied}");

            // ① 同一个令牌（窗口内）再发两次。故障那一笔的结果可能是「已落库的未知」，
            //    也可能是「已缓存的错误帧」——两种都行，但两次必须给出**同一个**结果。
            var retry1 = await SendAddCoinsAsync(client, 1, Token, ct).ConfigureAwait(false);
            var retry2 = await SendAddCoinsAsync(client, 2, Token, ct).ConfigureAwait(false);
            bool sameFlags = retry1.IsError == retry2.IsError;
            bool samePayload = Convert.ToHexString(retry1.Payload.Span) == Convert.ToHexString(retry2.Payload.Span);
            Check("① 窗口内同令牌两次重发是同一个结果（重放，不是又执行一次）",
                sameFlags && samePayload, $"(isError={retry1.IsError}/{retry2.IsError}, payload相同={samePayload})");
            var afterRetry = await LoadAsync(repo, uid, ct).ConfigureAwait(false);
            Console.WriteLine($"  [同令牌重试后] isError={retry1.IsError} coins={afterRetry.Coins} "
                + $"applied={afterRetry.Applied.Count}");
            CheckEq("① 同令牌重试没有二次扣/二次发（余额只可能因那一笔变化一次）",
                afterRetry.Coins, before.Coins + (alreadyApplied ? 0 : (retry1.IsError ? 0 : 1)));
            Check("① 同令牌重试的余额变化不超过 1", Math.Abs(afterRetry.Coins - before.Coins) <= 1);
            long coinsAfterRetry = afterRetry.Coins;

            // ② 等出窗口，同一个令牌：必须被拒（可重试错误），余额不变。
            await Task.Delay(TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
            var expired = await SendAddCoinsAsync(client, 3, Token, ct).ConfigureAwait(false);
            int expiredCode = expired.IsError ? ErrorPayload.Decode(expired.Payload.Span).Code : 0;
            Check("② 窗口外同一令牌被拒（错误帧，不是重放成功帧）", expired.IsError, $"(code={expiredCode})");
            CheckEq("② 拒绝码是可重试的 503（客户端换新键可成功）", expiredCode, ErrorCodes.Unavailable);
            var afterExpired = await LoadAsync(repo, uid, ct).ConfigureAwait(false);
            CheckEq("② 窗口外被拒后余额不变", afterExpired.Coins, coinsAfterRetry);

            // ③ 窗口外再发一次：墓碑还在，仍然被拒（不是「拒一次之后又放行」）。
            var expiredAgain = await SendAddCoinsAsync(client, 4, Token, ct).ConfigureAwait(false);
            Check("③ 墓碑期间反复重发一直被拒", expiredAgain.IsError,
                $"(code={(expiredAgain.IsError ? ErrorPayload.Decode(expiredAgain.Payload.Span).Code : 0)})");
            var afterExpiredAgain = await LoadAsync(repo, uid, ct).ConfigureAwait(false);
            CheckEq("③ 反复被拒后余额不变", afterExpiredAgain.Coins, coinsAfterRetry);

            // ④ 换新令牌：成功，且只成功一次（窗口内重放同一帧）。
            var fresh = await SendAddCoinsAsync(client, 5, NewToken, ct).ConfigureAwait(false);
            Check("④ 换新令牌只成功这一次", !fresh.IsError && Coins(fresh) == coinsAfterRetry + 1,
                $"(coins={Coins(fresh)}, expected={coinsAfterRetry + 1})");
            var freshReplay = await SendAddCoinsAsync(client, 6, NewToken, ct).ConfigureAwait(false);
            Check("④ 新令牌在窗口内重发是重放（余额不再增加）",
                !freshReplay.IsError && Coins(freshReplay) == Coins(fresh), $"(coins={Coins(freshReplay)})");

            var final = await LoadAsync(repo, uid, ct).ConfigureAwait(false);
            Console.WriteLine($"  [retry 后库状态] coins={final.Coins} applied={final.Applied.Count} "
                + $"tokens=[{string.Join(",", final.Applied.Keys)}]");
            CheckEq("⑤ 最终余额 = 重试阶段的余额 + 新令牌那一笔", final.Coins, coinsAfterRetry + 1);
            // 到这里旧令牌一定已经「恰好执行过一次」（故障里落了库，或刚才这次重试落的），
            // 加上新令牌，账本里就该只有这两条——多一条就是重复执行。
            Check("⑤ 账本里恰好是旧令牌与新令牌各一条（没有第三次执行）",
                final.Applied.Count == 2
                && final.Applied.ContainsKey(Token.ToString())
                && final.Applied.ContainsKey(NewToken.ToString()),
                $"({final.Applied.Count}: {string.Join(",", final.Applied.Keys)})");
            CheckEq("⑤ 余额 == 账本条数（每笔 +1）", final.Coins, final.Applied.Count);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
            stores?.Dispose();
        }
    }

    /// <summary>
    /// verify phase：另一个进程、只读书。三条对账判据的最终形态。
    /// </summary>
    private static async Task VerifyAsync(MongoStateRepository<PlayerState> repo, CancellationToken ct)
    {
        var docs = await repo.Collection.Find(FilterDefinition<StateDocument<PlayerState>>.Empty)
            .ToListAsync(ct).ConfigureAwait(false);

        Console.WriteLine($"  [库里原文] {docs.Count} 个玩家文档");
        foreach (var doc in docs)
            Console.WriteLine($"    {doc.ToBsonDocument().ToJson()}");

        CheckEq("① 每个玩家只有一份状态文档（幂等账本不会被写成多份）", docs.Count, 1);
        if (docs.Count != 1) return;

        var player = docs[0].State;
        var applied = player.AppliedOps;
        // 每一笔都是 Delta=+1，所以「金额之和」= 账本条数。这是本故障矩阵里唯一的业务假设。
        long sum = applied.Count;
        CheckEq("① 余额 == 账本里所有已应用请求的金额之和", player.Coins, sum,
            $"(coins={player.Coins}, applied={applied.Count})");
        Check("② 账本里每个 (uid,msgId,token) 最多一条（键唯一，且没有重复令牌）",
            applied.Keys.Distinct(StringComparer.Ordinal).Count() == applied.Count,
            $"({string.Join(",", applied.Keys)})");
        CheckEq("② 没有「标记为已应用但钱没到」：最后一条已应用结果 == 余额",
            applied.Values.Select(a => a.Result).DefaultIfEmpty(0).Max(), player.Coins);
        Check("② 没有一条已应用结果的金额超过余额",
            applied.Values.All(a => a.Result <= player.Coins),
            $"({string.Join(",", applied.Values.Select(a => a.Result))})");
    }

    private sealed record Snapshot(long Coins, Dictionary<string, object> Applied);

    private static async Task<Snapshot> LoadAsync(
        MongoStateRepository<PlayerState> repo, long uid, CancellationToken ct)
    {
        var envelope = await repo.LoadAsync(StateKey.Of(ActorId.Player(uid)), ct).ConfigureAwait(false);
        if (envelope is not { } loaded) return new Snapshot(0, new Dictionary<string, object>());
        return new Snapshot(loaded.State.Coins,
            loaded.State.AppliedOps.ToDictionary(kv => kv.Key, kv => (object)kv.Value, StringComparer.Ordinal));
    }

    private static async Task<long> LoginAsync(FrameClient client, string account, CancellationToken ct)
    {
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.C2G_LoginRequest, 1, SelfTestSuite.Cred(account)), ct)
            .ConfigureAwait(false);
        // 错误帧的 MsgId 是 0（框架错误不带业务消息号），所以判据只能看 RpcResponse + RequestId。
        var login = await client.WaitForAsync(
            f => (f.Flags & FrameFlags.RpcResponse) != 0 && f.RequestId == 1, "login", ct).ConfigureAwait(false);
        if (login.IsError)
        {
            var error = ErrorPayload.Decode(login.Payload.Span);
            throw new InvalidOperationException(
                $"login 被拒：code={error.Code} message={error.Message} payload={Convert.ToHexString(login.Payload.Span)}");
        }
        return G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId;
    }

    private static async Task<Frame> SendAddCoinsAsync(FrameClient client, int requestId, long token, CancellationToken ct)
    {
        await client.SendAsync(
            SelfTestSuite.MakeProtoWithToken(MsgIds.AddCoinsReq, requestId, Coins(token), token), ct)
            .ConfigureAwait(false);
        return await client.WaitForAsync(
            f => (f.Flags & FrameFlags.RpcResponse) != 0 && f.RequestId == requestId, $"add-coins {requestId}", ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 两套幂等一起用：帧头上的幂等令牌走会话去重表（D1 窗口在这里），
    /// AddCoinsReq.idem_key 走业务账本（PlayerState.AppliedOps，120s 窗口）。
    /// 两者都带上，「余额 == 账本之和」才有账本可对。
    /// </summary>
    private static AddCoinsReq Coins(long token) => new() { Delta = 1, IdemKey = token.ToString() };

    private static long Coins(Frame frame) =>
        frame.IsError ? -1 : AddCoinsRes.Parser.ParseFrom(frame.Payload.ToArray()).Coins;

    private static void CheckEq(string name, long actual, long expected, string detail = "")
    {
        Check(name, actual == expected, $"实际={actual} 期望={expected}{(detail.Length == 0 ? string.Empty : " " + detail)}");
    }

    private static string OneLine(string text) =>
        text.Replace('\n', ' ').Replace('\r', ' ').Trim() is { Length: > 0 } s ? s : "(无输出)";

    private static async Task<(int Code, string Output)> DockerAsync(string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("docker 起不来");
        string output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        string error = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return (process.ExitCode, (output + error).Trim());
    }

    private static async Task<(int Code, string Output)> MongoshAsync(string container, string script, CancellationToken ct)
        => await DockerAsync(
            ["exec", container, "mongosh", "--port", "27018", "--quiet", "--eval", script], ct)
            .ConfigureAwait(false);

    /// <summary>切主之后要等它自己回到 primary：不等就重试，测到的是「还没选举完」而不是我们的语义。</summary>
    private static async Task WaitForPrimaryAsync(string replicaSetUri, CancellationToken ct)
    {
        // 副本集连接串在「唯一的节点下台」时选不出主（这是正确行为），所以这里要的是直连：
        // 只问这一个节点「你现在是主吗」，而不是问副本集「谁是主」。
        int schemeEnd = replicaSetUri.IndexOf("://", StringComparison.Ordinal) + 3;
        int slash = replicaSetUri.IndexOf('/', schemeEnd);
        string authority = slash < 0 ? replicaSetUri[schemeEnd..] : replicaSetUri[schemeEnd..slash];
        var client = new MongoClient($"mongodb://{authority}/?directConnection=true");
        var admin = client.GetDatabase("admin");
        for (int i = 0; i < 60; i++)
        {
            try
            {
                var hello = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: ct)
                    .ConfigureAwait(false);
                if (hello.TryGetValue("isWritablePrimary", out var primary) && primary.ToBoolean()) return;
            }
            catch (Exception ex) when (ex is MongoException or TimeoutException)
            {
                // 切主过程中选不到节点是正常的，继续等。
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"等了 30s 副本集仍然没有 primary：{replicaSetUri}");
    }
}
