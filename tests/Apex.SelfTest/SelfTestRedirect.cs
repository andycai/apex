using System.Net;
using Apex.Demo.Generated;
using Apex.Demo.Proto;
using Apex.Protocol;
using Apex.Routing;
using Apex.Server;
using Apex.Sessions;
using Apex.Transport.Tcp;
using Google.Protobuf;

namespace Apex.Demo;

/// <summary>
/// [114] 「该玩家归别的节点」得说清去哪儿。
///
/// <para>
/// 之前这条拒绝只有一句人话，客户端能做的只有回登录页重新走一遍 DNS——它不知道 node-a
/// 在哪，甚至不知道它是不是另一个进程。现在多推一帧结构化的目标，但**只回文本时行为必须
/// 一字不变**：老客户端不认新号，421 照样得原样到达。
/// </para>
/// </summary>
public static class SelfTestRedirect
{
    private static readonly string[] Nodes = ["node-a", "node-b"];
    private const string Self = "node-b";
    private const int PeerPort = 7101;
    private const string PeerHost = "10.0.0.1";

    /// <summary>运维会写进 --node-address 的那种表。生产路径与自测共用 <see cref="RedirectWiring"/>。</summary>
    private static readonly Dictionary<string, (string Host, int Port)> Addresses =
        new(StringComparer.Ordinal) { ["node-a"] = (PeerHost, PeerPort) };

    public static async Task RunAsync()
    {
        await TextOnlyAsync().ConfigureAwait(false);
        await StructuredAsync().ConfigureAwait(false);
        await NoAddressAsync().ConfigureAwait(false);
        await BrokenNoticeAsync().ConfigureAwait(false);
        await BrokenResolveAsync().ConfigureAwait(false);
        await CanceledResolveAsync().ConfigureAwait(false);
        await ForwardFailureAsync().ConfigureAwait(false);
        await ResolveOnlyAsync().ConfigureAwait(false);
        await NonRpcDoesNotPushAsync().ConfigureAwait(false);
        WiringAsync();
        HookLosesNodeNameAsync().GetAwaiter().GetResult();
        PortBoundAsync();
    }

    /// <summary>没配钩子：仍然只有那句文本，且前端不会凭空多出一帧。</summary>
    private static async Task TextOnlyAsync()
    {
        long uid = UidOwnedBy("node-a");
        var (host, port) = await StartAsync(uid, resolve: null, notice: null).ConfigureAwait(false);
        await using var _scope = host;
        using var client = new FrameClient(port);
        await LoginAsync(client).ConfigureAwait(false);

        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);

        // 第一帧就必须是那条拒绝本身：多出来的推送会说明「没配钩子也发了帧」。
        var frame = await ReadFrameAsync(client).ConfigureAwait(false);
        var error = ErrorPayload.Decode(frame.Payload.Span);
        Check("[114] 没配重定向钩子时第一帧就是拒绝本身（不多发帧）",
            frame.IsError && frame.RequestId == 2, $"(error={frame.IsError}, req={frame.RequestId})");
        Check("[114] 只回文本时的错码仍是 421", error.Code == ErrorCodes.WrongNode, $"(code={error.Code})");
        Check("[114] 只回文本时的文案与改动前一字不差",
            error.Message == "该玩家归节点 node-a，请重连", $"（实际「{error.Message}」）");
    }

    /// <summary>配了钩子：先推目标，再回 421；文案里带上地址。</summary>
    private static async Task StructuredAsync()
    {
        long uid = UidOwnedBy("node-a");
        var (host, port) = await StartAsync(
                uid,
                resolve: node => RedirectWiring.Resolve(Addresses, node),
                notice: RedirectWiring.Notice)
            .ConfigureAwait(false);
        await using var _scope = host;
        using var client = new FrameClient(port);
        await LoginAsync(client).ConfigureAwait(false);

        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 3, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);

        var redirect = await ReadFrameAsync(client).ConfigureAwait(false);
        Check("[114] 拒绝之前先推一帧可解析的重定向",
            redirect.MsgId == MsgIds.G2C_RedirectPush && !redirect.IsError, $"(msgId={redirect.MsgId})");
        var target = G2C_RedirectPush.Parser.ParseFrom(redirect.Payload.ToArray());
        Check("[114] 重定向里带目标节点名", target.Node == "node-a", $"(node={target.Node})");
        Check("[114] 重定向里带可直接连接的地址",
            target.Host == PeerHost && target.Port == PeerPort, $"({target.Host}:{target.Port})");

        var frame = await ReadFrameAsync(client).ConfigureAwait(false);
        var error = ErrorPayload.Decode(frame.Payload.Span);
        Check("[114] 重定向之后仍然回 421（不是替换掉拒绝）",
            frame.IsError && error.Code == ErrorCodes.WrongNode, $"(code={error.Code})");
        Check("[114] 文案里带上地址，人能照着连",
            error.Message.Contains("node-a（10.0.0.1:7101）", StringComparison.Ordinal), $"（实际「{error.Message}」）");
    }

    /// <summary>起一台带两节点拓扑的 host（本机是 node-b），并返回端口。</summary>
    private static async Task<(ServerHost Host, int Port)> StartAsync(
        long uid, Func<string, RedirectTarget?>? resolve, Func<RedirectTarget, Frame>? notice)
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var host = new ServerHost(transport, new ServerOptions
        {
            // 只验重定向：登录由测试处理器直接调 CompleteLogin。
            RequireAuthentication = false,
            NodeId = Self,
            ClusterNodes = Nodes,
            ResolveRedirect = resolve,
            RedirectNotice = notice,
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.AddCoinsReq, new LoginHandler(host, uid), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);
        return (host, transport.BoundPort);
    }

    /// <summary>配了钩子但解析不到地址：帧照推、host 为空，文案退回原样。</summary>
    private static async Task NoAddressAsync()
    {
        long uid = UidOwnedBy("node-a");
        var (host, port) = await StartAsync(
                uid,
                // 解析不到地址的节点：返回的就是「只知道节点名」的目标。
                resolve: node => new RedirectTarget(node),
                notice: target => new Frame(FrameFlags.Notify, MsgIds.G2C_RedirectPush, 0,
                    new G2C_RedirectPush
                    {
                        Node = target.Node,
                        Host = target.Host ?? string.Empty,
                        Port = (uint)Math.Max(0, target.Port),
                    }.ToByteArray()))
            .ConfigureAwait(false);
        await using var _scope = host;
        using var client = new FrameClient(port);
        await LoginAsync(client).ConfigureAwait(false);

        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 4, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);

        var redirect = await ReadFrameAsync(client).ConfigureAwait(false);
        var target = G2C_RedirectPush.Parser.ParseFrom(redirect.Payload.ToArray());
        Check("[114] 解析不到地址时仍推这一帧，只是 host 为空",
            redirect.MsgId == MsgIds.G2C_RedirectPush && target.Host.Length == 0 && target.Port == 0,
            $"(msgId={redirect.MsgId}, host=「{target.Host}」, port={target.Port})");

        var frame = await ReadFrameAsync(client).ConfigureAwait(false);
        var error = ErrorPayload.Decode(frame.Payload.Span);
        Check("[114] 没有地址时文案退回改动前那一句",
            error.Code == ErrorCodes.WrongNode && error.Message == "该玩家归节点 node-a，请重连",
            $"（实际「{error.Message}」）");
    }

    /// <summary>推送钩子自己抛：421 仍必须到达（框架不能让宿主的钩子改掉拒绝语义）。</summary>
    private static async Task BrokenNoticeAsync()
    {
        long uid = UidOwnedBy("node-a");
        var (host, port) = await StartAsync(
                uid,
                resolve: node => RedirectWiring.Resolve(Addresses, node),
                notice: _ => throw new InvalidOperationException("模拟：客户端编解码器炸了"))
            .ConfigureAwait(false);
        await using var _scope = host;
        var notices = new List<string>();
        host.Notice += text => notices.Add(text);
        using var client = new FrameClient(port);
        await LoginAsync(client).ConfigureAwait(false);

        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 5, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);

        var frame = await ReadFrameAsync(client).ConfigureAwait(false);
        var error = ErrorPayload.Decode(frame.Payload.Span);
        Check("[114] 推送钩子抛异常时 421 仍然到达",
            frame.IsError && error.Code == ErrorCodes.WrongNode && error.Message.Contains("10.0.0.1:7101", StringComparison.Ordinal),
            $"(code={error.Code}, msg=「{error.Message}」)");
        Check("[114] 推送失败在服务端留下可见的一行",
            notices.Any(n => n.Contains("重定向通知没发出去", StringComparison.Ordinal)),
            $"（notice={string.Join(" | ", notices)}）");
    }

    /// <summary>解析钩子自己抛：421 与它的原样文案都得照旧（这是「拒绝」而不是「内部错误」）。</summary>
    private static async Task BrokenResolveAsync()
    {
        long uid = UidOwnedBy("node-a");
        var (host, port) = await StartAsync(
                uid,
                resolve: _ => throw new InvalidOperationException("模拟：服务发现挂了"),
                notice: null)
            .ConfigureAwait(false);
        await using var _scope = host;
        var notices = new List<string>();
        host.Notice += text => notices.Add(text);
        using var client = new FrameClient(port);
        await LoginAsync(client).ConfigureAwait(false);

        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 6, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);

        var frame = await ReadFrameAsync(client).ConfigureAwait(false);
        var error = ErrorPayload.Decode(frame.Payload.Span);
        Check("[114] 解析钩子抛异常时不把 421 换成 500",
            frame.IsError && error.Code == ErrorCodes.WrongNode, $"(code={error.Code})");
        Check("[114] 解析失败时文案退回只有节点名",
            error.Message == "该玩家归节点 node-a，请重连", $"（实际「{error.Message}」）");
        Check("[114] 解析失败在服务端留下可见的一行",
            notices.Any(n => n.Contains("解析节点", StringComparison.Ordinal)),
            $"（notice={string.Join(" | ", notices)}）");
    }

    /// <summary>
    /// 单向帧不推：一条停在错误节点上的连接，每发一条单向帧就多收一帧推送，
    /// 出站缓冲会被自己的错误放大。用**计数**判，不靠超时。
    /// </summary>
    private static async Task NonRpcDoesNotPushAsync()
    {
        long uid = UidOwnedBy("node-a");
        int pushes = 0;
        var (host, port) = await StartAsync(
                uid,
                resolve: node => RedirectWiring.Resolve(Addresses, node),
                notice: target =>
                {
                    // 服务端线程写、测试线程读：靠 Interlocked 而不是「TCP 有序所以看得见」。
                    Interlocked.Increment(ref pushes);
                    return RedirectWiring.Notice(target);
                })
            .ConfigureAwait(false);
        await using var _scope = host;
        using var client = new FrameClient(port);
        await LoginAsync(client).ConfigureAwait(false);

        // 三条没有请求号的单向帧：都撞归属闸，按承诺只记账、不推送。
        int rejected = 0;
        int otherNotices = 0;
        host.Notice += line =>
        {
            if (line.Contains("被拒", StringComparison.Ordinal) && line.Contains("uid=", StringComparison.Ordinal))
                Interlocked.Increment(ref rejected);
            else
                Interlocked.Increment(ref otherNotices);
        };
        for (int i = 0; i < 3; i++)
            await client.SendAsync(
                    FrameCodec.ToArray(new Frame(FrameFlags.Notify, 71, 0, Array.Empty<byte>())))
                .ConfigureAwait(false);

        // 最后一条是 RPC：TCP 有序，它被处理时前三条一定已经处理完了。
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 9, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);
        var push = await ReadFrameAsync(client).ConfigureAwait(false);
        Check("[114] 只有 RPC 才推：三条单向帧之后第一帧推送来自那条 RPC",
            push.MsgId == MsgIds.G2C_RedirectPush, $"(msgId={push.MsgId})");
        var frame = await ReadFrameAsync(client).ConfigureAwait(false);
        Check("[114] 单向帧不产生额外推送（推送数等于 RPC 数）", Volatile.Read(ref pushes) == 1, $"（实际 {pushes} 次）");
        Check("[114] 单向帧仍然被拒绝（只是不走推送）",
            frame.IsError && ErrorPayload.Decode(frame.Payload.Span).Code == ErrorCodes.WrongNode,
            $"(error={frame.IsError})");
        // 上面那条看的是 RPC 的 421；三条单向帧是否真的进了归属闸，只能看服务端留下的记录。
        Check("[114] 三条单向帧都进了归属闸（各自留了一行被拒记录）", Volatile.Read(ref rejected) == 3,
            $"（实际 {Volatile.Read(ref rejected)} 条，另有 {Volatile.Read(ref otherNotices)} 条其它记录）");
    }

    /// <summary>只配解析、不配推送：421 带地址，但不发帧（两个钩子是独立的）。</summary>
    private static async Task ResolveOnlyAsync()
    {
        long uid = UidOwnedBy("node-a");
        var (host, port) = await StartAsync(
                uid,
                resolve: node => RedirectWiring.Resolve(Addresses, node),
                notice: null)
            .ConfigureAwait(false);
        await using var _scope = host;
        using var client = new FrameClient(port);
        await LoginAsync(client).ConfigureAwait(false);

        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 8, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);

        var frame = await ReadFrameAsync(client).ConfigureAwait(false);
        var error = ErrorPayload.Decode(frame.Payload.Span);
        Check("[114] 只配解析时第一帧就是拒绝（不发帧）", frame.IsError && frame.RequestId == 8,
            $"(error={frame.IsError}, req={frame.RequestId})");
        Check("[114] 只配解析时 421 文案也带地址（两个钩子互不依赖）",
            error.Message.Contains("node-a（10.0.0.1:7101）", StringComparison.Ordinal), $"（实际「{error.Message}」）");
    }

    /// <summary>解析钩子抛的是 TaskCanceledException（OCE 子类）时，421 也必须照发。</summary>
    private static async Task CanceledResolveAsync()
    {
        long uid = UidOwnedBy("node-a");
        // 不配推送钩子：这样流里只有那一条 421，读到的第一帧就是它。
        var (engine, port) = await StartAsync(
                uid,
                resolve: _ => throw new TaskCanceledException("模拟：服务发现调用被取消"),
                notice: null)
            .ConfigureAwait(false);
        await using var _scope = engine;
        using var client = new FrameClient(port);
        await LoginAsync(client).ConfigureAwait(false);

        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 10, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);

        var frame = await ReadFrameAsync(client).ConfigureAwait(false);
        var error = ErrorPayload.Decode(frame.Payload.Span);
        Check("[114] 解析钩子抛取消类异常时仍然回 421（不豁免 OperationCanceledException）",
            error.Code == ErrorCodes.WrongNode, $"(code={error.Code})");
        Check("[114] 取消类异常下文案退回只有节点名",
            error.Message == "该玩家归节点 node-a，请重连", $"（实际「{error.Message}」）");
    }

    /// <summary>配了转发器的部署：转发失败的 503 也得告诉客户端去哪儿。</summary>
    private static async Task ForwardFailureAsync()
    {
        long uid = UidOwnedBy("node-a");
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        await using var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            NodeId = Self,
            ClusterNodes = Nodes,
            Forwarder = new FailingForwarder(),
            ResolveRedirect = node => new RedirectTarget(node, PeerHost, PeerPort),
            RedirectNotice = target => new Frame(FrameFlags.Notify, MsgIds.G2C_RedirectPush, 0,
                new G2C_RedirectPush
                {
                    Node = target.Node,
                    Host = target.Host ?? string.Empty,
                    Port = (uint)Math.Max(0, target.Port),
                }.ToByteArray()),
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.AddCoinsReq, new LoginHandler(host, uid), MsgIds.AddCoinsRes);
        await host.StartAsync().ConfigureAwait(false);
        using var client = new FrameClient(transport.BoundPort);
        await LoginAsync(client).ConfigureAwait(false);

        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 7, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);

        var redirect = await ReadFrameAsync(client).ConfigureAwait(false);
        Check("[114] 转发失败的 503 之前也推了目标（503 的文案正是「重连到其它节点」）",
            redirect.MsgId == MsgIds.G2C_RedirectPush, $"(msgId={redirect.MsgId})");

        var frame = await ReadFrameAsync(client).ConfigureAwait(false);
        var error = ErrorPayload.Decode(frame.Payload.Span);
        Check("[114] 转发失败仍然是 503，没有被重定向顶掉",
            error.Code == ErrorCodes.Unavailable, $"(code={error.Code})");
    }

    /// <summary>端口上界与「有地址」的判定：越界端口不许被当成可连地址。</summary>
    private static void PortBoundAsync()
    {
        Check("[114] 端口越界不算有地址（70000 推给客户端只会让它连一个不存在的端口）",
            !new RedirectTarget("node-a", PeerHost, 70000).HasAddress);
        Check("[114] 没有 host 时不算有地址", !new RedirectTarget("node-a").HasAddress);
        Check("[114] 正常端口才算有地址", new RedirectTarget("node-a", PeerHost, PeerPort).HasAddress);
    }

    /// <summary>
    /// 节点名只信路由：钩子漏填时空名字不能发出去，钩子填了别的名字也不能盖过 owner
    /// （421 是这条链路上唯一保证带节点名的通道，指错节点比指不出更糟）。
    /// </summary>
    private static async Task HookLosesNodeNameAsync()
    {
        long uid = UidOwnedBy("node-a");
        var (host, port) = await StartAsync(
                uid,
                resolve: _ => new RedirectTarget(string.Empty, PeerHost, PeerPort),
                notice: RedirectWiring.Notice)
            .ConfigureAwait(false);
        await using var _scope = host;
        using var client = new FrameClient(port);
        await LoginAsync(client).ConfigureAwait(false);

        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 11, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);
        var push = await ReadFrameAsync(client).ConfigureAwait(false);
        var target = G2C_RedirectPush.Parser.ParseFrom(push.Payload.ToArray());
        Check("[114] 钩子漏填节点名时推送里仍带 owner", target.Node == "node-a", $"(node=「{target.Node}」)");
        Check("[114] 钩子漏填节点名时地址仍生效", target.Host == PeerHost && target.Port == PeerPort,
            $"({target.Host}:{target.Port})");
        var frame = await ReadFrameAsync(client).ConfigureAwait(false);
        var error = ErrorPayload.Decode(frame.Payload.Span);
        Check("[114] 钩子漏填节点名时 421 文案仍带 owner 而不是空名字",
            error.Message == "该玩家归节点 node-a（10.0.0.1:7101），请重连", $"（实际「{error.Message}」）");

        // 钩子返回一个**别的**节点名：路由算出来的 owner 才是权威，不能被钩子改写。
        var (host2, port2) = await StartAsync(
                uid,
                resolve: _ => new RedirectTarget("node-b", PeerHost, PeerPort),
                notice: RedirectWiring.Notice)
            .ConfigureAwait(false);
        await using var _scope2 = host2;
        using var client2 = new FrameClient(port2);
        await LoginAsync(client2).ConfigureAwait(false);
        await client2.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 12, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);
        var push2 = await ReadFrameAsync(client2).ConfigureAwait(false);
        var target2 = G2C_RedirectPush.Parser.ParseFrom(push2.Payload.ToArray());
        Check("[114] 钩子填了别的节点名也盖不过 owner", target2.Node == "node-a", $"(node=「{target2.Node}」)");
        var frame2 = await ReadFrameAsync(client2).ConfigureAwait(false);
        var error2 = ErrorPayload.Decode(frame2.Payload.Span);
        Check("[114] 钩子填了别的节点名时 421 文案仍是 owner",
            error2.Message == "该玩家归节点 node-a（10.0.0.1:7101），请重连", $"（实际「{error2.Message}」）");
    }

    /// <summary>
    /// 生产用的那份映射（<see cref="RedirectWiring"/>）本身：宿主与自测共用它，
    /// 所以「宿主把 port 写丢」这种错在这里就会红。
    /// </summary>
    private static void WiringAsync()
    {
        var resolved = RedirectWiring.Resolve(Addresses, "node-a");
        Check("[114] 地址表命中的节点带地址", resolved.HasAddress && resolved.Host == PeerHost,
            $"({resolved.Host}:{resolved.Port})");
        var unknown = RedirectWiring.Resolve(Addresses, "node-z");
        Check("[114] 地址表里没有的节点只带节点名", !unknown.HasAddress && unknown.Node == "node-z",
            $"({unknown.Node}/{unknown.Host})");

        var frame = RedirectWiring.Notice(resolved);
        Check("[114] 推送帧的号与角色是 notify", frame.MsgId == MsgIds.G2C_RedirectPush
            && (frame.Flags & FrameFlags.Notify) != 0, $"(msgId={frame.MsgId}, flags={frame.Flags})");
        var decoded = G2C_RedirectPush.Parser.ParseFrom(frame.Payload.ToArray());
        Check("[114] 推送帧里的 host/port 原样过一遍 protobuf",
            decoded.Host == PeerHost && decoded.Port == PeerPort, $"({decoded.Host}:{decoded.Port})");

        var noAddress = G2C_RedirectPush.Parser.ParseFrom(RedirectWiring.Notice(unknown).Payload.ToArray());
        Check("[114] 没有地址时两个字段是空值而不是 null（protobuf 拒绝 null 字符串）",
            noAddress.Host.Length == 0 && noAddress.Port == 0 && noAddress.Node == "node-z",
            $"({noAddress.Host}/{noAddress.Port})");
        var outOfRange = G2C_RedirectPush.Parser.ParseFrom(
            RedirectWiring.Notice(new RedirectTarget("node-a", PeerHost, 70000)).Payload.ToArray());
        Check("[114] 端口越界时按「没有地址」下发，不把连不上的端口推给客户端",
            outOfRange.Host.Length == 0 && outOfRange.Port == 0, $"({outOfRange.Host}:{outOfRange.Port})");

        Check("[114] IPv6 地址在人话里补方括号",
            new RedirectTarget("node-a", "::1", 7101).ToString() == "node-a（[::1]:7101）",
            new RedirectTarget("node-a", "::1", 7101).ToString());
        ParserAsync();
        Check("[114] 节点名为空时不抛，只留括号里那截",
            new RedirectTarget(null).ToString().Length == 0,
            new RedirectTarget(null).ToString());
    }

    /// <summary>
    /// <c>--node-address</c> 解析器本身（在 <see cref="RedirectWiring"/> 里，所以自测能直接测它）。
    /// 写错的表现是「配了地址却只推节点名」，没有信号，所以这几条必须钉住。
    /// </summary>
    private static void ParserAsync()
    {
        var table = new Dictionary<string, (string Host, int Port)>(StringComparer.Ordinal);
        RedirectWiring.ParseAddress(table, "n1=[::1]:7101");
        Check("[114] IPv6 字面量剥掉方括号", table["n1"] == ("::1", 7101), $"({table["n1"].Host}:{table["n1"].Port})");
        RedirectWiring.ParseAddress(table, " n2 = 10.0.0.2 : 7102 ");
        Check("[114] 节点名与主机两侧的空白被去掉", table["n2"] == ("10.0.0.2", 7102),
            $"({table["n2"].Host}:{table["n2"].Port})");

        CheckThrows("[114] 裸 IPv6 缺端口要报错（不能猜成 host=fe80:）", "n3=fe80::1", "缺端口");
        CheckThrows("[114] 端口 0 要报错", "n3=10.0.0.3:0", "1..65535");
        CheckThrows("[114] 缺冒号要报错", "n3=10.0.0.3", "要写成");
        CheckThrows("[114] 缺节点名要报错", "=10.0.0.3:7103", "要写成");
        var dup = new Dictionary<string, (string Host, int Port)>(StringComparer.Ordinal);
        RedirectWiring.ParseAddress(dup, "n4=10.0.0.4:7104");
        bool thrown = false;
        try { RedirectWiring.ParseAddress(dup, "n4=10.0.0.5:7105"); }
        catch (ArgumentException ex) { thrown = ex.Message.Contains("给了两次", StringComparison.Ordinal); }
        Check("[114] 同一节点给两次要报错（不能静默覆盖）", thrown);

        // 只给了一条地址却出现了两次开关：末尾那个孤立（循环读不到它的值）。
        var lonely = new Dictionary<string, (string Host, int Port)>(StringComparer.Ordinal)
        {
            ["n5"] = ("10.0.0.5", 7105),
        };
        bool missed = false;
        try { RedirectWiring.EnsureAddressArgs(["--node-address", "n5=10.0.0.5:7105", "--node-address"], lonely); }
        catch (ArgumentException ex) { missed = ex.Message.Contains("缺少值", StringComparison.Ordinal) && ex.ParamName == "args"; }
        Check("[114] 末尾孤立的 --node-address 要报错", missed);

        bool equalsForm = false;
        try { RedirectWiring.EnsureAddressArgs(["--node-address=n1=10.0.0.1:7101"], table); }
        catch (ArgumentException ex) { equalsForm = ex.Message.Contains("空格分隔", StringComparison.Ordinal); }
        Check("[114] 带等号的 --node-address=… 写法要报错（那样表会是空的）", equalsForm);

        void CheckThrows(string label, string text, string expected)
        {
            bool ok = false;
            try { RedirectWiring.ParseAddress(new Dictionary<string, (string, int)>(), text); }
            catch (ArgumentException ex) { ok = ex.Message.Contains(expected, StringComparison.Ordinal) && ex.ParamName == "args"; }
            Check(label, ok, $"（输入「{text}」）");
        }
    }

    /// <summary>读一帧，但带超时：推送被短路时应当变红，而不是把整套自测挂住。</summary>
    private static Task<Frame> ReadFrameAsync(FrameClient client)
        => client.ReadAsync().WaitAsync(TimeSpan.FromSeconds(15));

    /// <summary>找第一个归 node-a 的 uid：环是算出来的，不写死。</summary>
    private static long UidOwnedBy(string node)
    {
        var router = new PlayerRouter(Nodes, Self);
        for (long uid = 1; uid < 5_000; uid++)
            if (router.OwnerOf(uid) == node)
                return uid;
        throw new InvalidOperationException($"找不到归 {node} 的 uid（环配置有问题）");
    }

    private static async Task LoginAsync(FrameClient client)
    {
        await client.SendAsync(SelfTestSuite.MakeProto(MsgIds.AddCoinsReq, 1, new AddCoinsReq { Delta = 1 }))
            .ConfigureAwait(false);
        var reply = await ReadFrameAsync(client).ConfigureAwait(false);
        Check("[114] 登录成功（后续请求才会撞归属闸）", !reply.IsError, $"(msgId={reply.MsgId})");
    }

    private sealed class FailingForwarder : Apex.Distribution.ICrossServerForwarder
    {
        public Task<Apex.Distribution.ForwardedReply> ForwardAsync(
            string targetNode, int msgId, long idemToken, ReadOnlyMemory<byte> payload, long uid,
            CancellationToken ct)
            => Task.FromResult(Apex.Distribution.ForwardedReply.Failure("对端在超时内没有应答"));
    }

    private sealed class LoginHandler : MessageHandlerBase<AddCoinsReq>
    {
        private readonly ServerHost _host;
        private readonly long _uid;

        public LoginHandler(ServerHost host, long uid)
        {
            _host = host;
            _uid = uid;
        }

        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
        {
            _host.CompleteLogin(session, _uid);
            return new ValueTask<object?>(new AddCoinsRes { Coins = 1 });
        }
    }

    private static void Check(string label, bool ok, string detail = "") => SelfTestSuite.Check(label, ok, detail);
}
