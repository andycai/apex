using System.Net;
using NexTs.Actors;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Persistence;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

/// <summary>
/// 幂等键（Plan 03 #10）：帧头可选的 8 字节 IdemToken。
///
/// <para>
/// 与 [20]/[21] 的分工：RequestId 的作用域是**一条连接**，重连后从 1 重新编号，
/// 所以「断线重连之后重发」这一类最需要去重的场景，它帮不上忙。IdemToken 的作用域是
/// **一个玩家**，重连、换传输都不变。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task IdemTokenAsync()
    {
        IdemTokenCodecRoundTrip();
        IdemTokenRejectsShortHeader();
        AssemblerWaitsForVariableHeader();
        IdemTokenCounterSkipsAfterRestart();
        await CrossConnectionReplayAsync().ConfigureAwait(false);
    }

    /// <summary>带 token 的帧头多 8 字节；不带的一字节不多。两边编码必须对称。</summary>
    private static void IdemTokenCodecRoundTrip()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5 };

        var withToken = new Frame(FrameFlags.RpcRequest, 18007, 3, payload, idemToken: 42);
        Check("[75] 带幂等键时自动置位标志", withToken.HasIdemToken);
        CheckEq("[75] 带幂等键的帧头多 8 字节", FrameCodec.EnsureFrameSize(withToken), 21 + payload.Length);

        var encoded = new byte[FrameCodec.EnsureFrameSize(withToken)];
        FrameCodec.WriteTo(encoded, withToken);
        Check("[75] 解出的帧带幂等键标志", FrameCodec.TryRead(encoded, out var decoded, out int consumed));
        CheckEq("[75] 幂等键原样往返", decoded.IdemToken, 42L);
        CheckEq("[75] 消费字节数等于编码长度", consumed, encoded.Length);
        Check("[75] 载荷没有被帧头挤掉 8 字节", decoded.Payload.Span.SequenceEqual(payload));
        CheckEq("[75] 带幂等键时 MsgId 不变", decoded.MsgId, 18007);
        CheckEq("[75] 带幂等键时 RequestId 不变", decoded.RequestId, 3);

        var plain = new Frame(FrameFlags.RpcRequest, 18007, 3, payload);
        Check("[75] 不带幂等键时帧头仍是 13 字节",
            FrameCodec.EnsureFrameSize(plain) == 13 + payload.Length && !plain.HasIdemToken);
        var plainBytes = FrameCodec.ToArray(plain);
        Check("[75] 不带幂等键的帧解出 token 为 0",
            FrameCodec.TryRead(plainBytes, out var plainDecoded, out _) && plainDecoded.IdemToken == 0);

        // 标志位与字段同源：手工置了位但 token 为 0，构造期就把位清掉，
        // 否则会出现「同一帧两种写法都成立」而线上字节一致、判断不一致。
        var inconsistent = new Frame(FrameFlags.RpcRequest | FrameFlags.HasIdemToken, 18007, 3, payload);
        Check("[75] 置位但 token 为 0 的帧被规范成不带 token", !inconsistent.HasIdemToken);

        Exception? negative = null;
        try { _ = new Frame(FrameFlags.RpcRequest, 18007, 3, payload, idemToken: -1); }
        catch (Exception ex) { negative = ex; }
        Check("[75] 负的幂等键构造期被拒", negative is ArgumentOutOfRangeException,
            $"({negative?.GetType().Name ?? "没抛"})");
    }

    /// <summary>置了 token 位、长度却塞不下 17 字节帧头：必须按畸形帧拒绝，不能错位解析。</summary>
    private static void IdemTokenRejectsShortHeader()
    {
        var bytes = new byte[4 + 12];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, 12);
        bytes[4] = (byte)FrameFlags.HasIdemToken;

        Exception? error = null;
        try { FrameCodec.TryRead(bytes, out _, out _, FrameCodec.DefaultMaxFrameSize); }
        catch (Exception ex) { error = ex; }
        Check("[75] 帧头长度不足时按畸形帧拒绝", error is InvalidDataException,
            $"({error?.GetType().Name ?? "没抛"}：会以「载荷少 8 字节」的形式在业务反序列化里才炸)");
    }

    /// <summary>
    /// 变长帧头的代价：读完 4 字节长度还不够，必须再读到 Flags 才知道整帧多长。
    /// 少这 1 字节就返回 false 等对端再送——按 9 字节头硬解会把 token 前 8 字节当载荷。
    /// </summary>
    private static void AssemblerWaitsForVariableHeader()
    {
        var frame = new Frame(FrameFlags.RpcRequest, 18007, 4, new byte[] { 9, 9, 9 }, idemToken: 7);
        var wire = FrameCodec.ToArray(frame);
        var assembler = new FrameAssembler();

        assembler.Append(wire.AsSpan(0, 4));            // 只有长度
        Check("[75] 只收到长度前缀时不动", !assembler.TryRead(out _));
        assembler.Append(wire.AsSpan(4, 1));            // 长度 + Flags：能算出整帧多长，但仍不完整
        Check("[75] 收到 Flags 但仍不完整时不动", !assembler.TryRead(out _));
        assembler.Append(wire.AsSpan(5, wire.Length - 6)); // 差最后一字节
        Check("[75] 差最后一字节时不动", !assembler.TryRead(out _));
        assembler.Append(wire.AsSpan(wire.Length - 1, 1));
        Check("[75] 补齐后一次解出整帧", assembler.TryRead(out var decoded) && decoded.IdemToken == 7);
        Check("[75] 解完后缓冲清空（没有残留半包）", assembler.Buffered == 0);
    }

    /// <summary>
    /// 重启后的键不能与重启前重复：内存里的计数丢了，落库的只是「上次 checkpoint」，
    /// 所以要留一段跳跃余量，否则重启后头几条请求会与崩溃前的那几条撞键。
    /// </summary>
    private static void IdemTokenCounterSkipsAfterRestart()
    {
        var counter = IdemTokenCounter.Resume(persistedLastUsed: 100, resumeMargin: 8);
        CheckEq("[75] 恢复后从头一个空档开始", counter.Next(), 109L);
        CheckEq("[75] 之后的键单调递增", counter.Next(), 110L);
        CheckEq("[75] LastUsed 可用于落库", counter.LastUsed, 110L);

        var resumed = IdemTokenCounter.Resume(counter.LastUsed, resumeMargin: 8);
        Check("[75] 再次恢复也不重复（新起点 > 旧起点）", resumed.Next() > counter.LastUsed);

        Exception? bad = null;
        try { _ = IdemTokenCounter.Resume(-1); }
        catch (Exception ex) { bad = ex; }
        Check("[75] 负的持久化值被拒", bad is ArgumentOutOfRangeException, $"({bad?.GetType().Name ?? "没抛"})");
    }

    private static bool HasNoticeOf(List<string> notices, string fragment)
    {
        lock (notices) return notices.Any(n => n.Contains(fragment, StringComparison.Ordinal));
    }

    /// <summary>
    /// 判据 1 的端到端：断线重连后重发同一 IdemToken，业务只生效一次；
    /// 且重放的响应要换成新连接的 RequestId，否则客户端匹配不上、只能等到超时。
    /// </summary>
    private static async Task CrossConnectionReplayAsync()
    {
        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var repo = new InMemoryStateRepository<PlayerState>();
        var server = new ServerHost(transport, new ServerOptions
        {
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            RequestDeduplicationWindow = TimeSpan.FromMinutes(2),
            ActorFactory = (id, clock) => new PlayerActor(id, repo, clock, TimeSpan.FromMilliseconds(60)),
        });
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        var notices = new List<string>();
        server.Notice += n => { lock (notices) notices.Add(n); };
        server.Error += e => { lock (notices) notices.Add("error:" + e.Message); };
        await server.StartAsync().ConfigureAwait(false);

        const long token = 5001;
        long uid;

        // 第一条连接：登录 + 一笔带 token 的加币
        using (var first = new FrameClient(transport.BoundPort))
        {
            await first.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("idem-token")))
                .ConfigureAwait(false);
            var login = await first.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "idem login").ConfigureAwait(false);
            uid = G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId;

            await first.SendAsync(MakeProtoWithToken(
                    MsgIds.AddCoinsReq, 2, new AddCoinsReq { Delta = 1 }, token))
                .ConfigureAwait(false);
            var res = await first.WaitForAsync(
                f => f.RequestId == 2 && f.MsgId == MsgIds.AddCoinsRes, "idem first add").ConfigureAwait(false);
            CheckEq("[75] 第一次带 token 的请求正常执行", AddCoinsRes.Parser.ParseFrom(res.Payload.ToArray()).Coins, 1L);
        }
        await Task.Delay(150).ConfigureAwait(false); // 等断连与落库

        // 第二条连接（模拟断线重连）：RequestId 从新的号开始，token 不变
        using (var second = new FrameClient(transport.BoundPort))
        {
            await second.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("idem-token")))
                .ConfigureAwait(false);
            var login = await second.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "idem relogin").ConfigureAwait(false);
            CheckEq("[75] 重连后是同一个玩家", G2C_LoginResponse.Parser.ParseFrom(login.Payload.ToArray()).PlayerId, uid);

            // 关键：RequestId 换成 9（新连接自己编号），token 仍是 5001
            await second.SendAsync(MakeProtoWithToken(
                    MsgIds.AddCoinsReq, 9, new AddCoinsReq { Delta = 1 }, token))
                .ConfigureAwait(false);
            var replayed = await second.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 9, "idem replay").ConfigureAwait(false);

            CheckEq("[75] 重连重发同一幂等键不再执行（币没变）",
                AddCoinsRes.Parser.ParseFrom(replayed.Payload.ToArray()).Coins, 1L);

            // 换一个 token 才是新请求：去重不能把正常操作吞掉
            await second.SendAsync(MakeProtoWithToken(
                    MsgIds.AddCoinsReq, 10, new AddCoinsReq { Delta = 1 }, token + 1))
                .ConfigureAwait(false);
            var fresh = await second.WaitForAsync(
                f => f.MsgId == MsgIds.AddCoinsRes && f.RequestId == 10, "idem fresh").ConfigureAwait(false);
            CheckEq("[75] 换幂等键是新请求，照常执行",
                AddCoinsRes.Parser.ParseFrom(fresh.Payload.ToArray()).Coins, 2L);

            // 幂等键只对「客户端要求服务端做事」的帧有意义。心跳带 token 走本层的守卫，
            // 响应带 token 更早就被「响应标记非法」拦下——两条都必须报出来，
            // 因为帧背后一定有个客户端实现错了，现在报比上线后查双扣币便宜。
            await second.SendAsync(FrameCodec.ToArray(new Frame(
                    FrameFlags.Heartbeat, 0, 0, ReadOnlyMemory<byte>.Empty, idemToken: 9001)))
                .ConfigureAwait(false);
            Check("[75] 心跳带幂等键被当成协议错误报出来",
                await WaitUntilAsync(() => HasNoticeOf(notices, "幂等键")).ConfigureAwait(false),
                "(没有 Notice，说明这种帧被当成正常帧吞了)");

            await second.SendAsync(FrameCodec.ToArray(new Frame(
                    FrameFlags.RpcResponse, MsgIds.AddCoinsRes, 11, new byte[] { 1, 2, 3 }, idemToken: 9002)))
                .ConfigureAwait(false);
            Check("[75] 响应帧带幂等键被当成协议错误拒掉",
                await WaitUntilAsync(() => HasNoticeOf(notices, "响应标记非法")).ConfigureAwait(false),
                "(没有 Error，说明这种帧被当成正常响应喂进了 RPC 匹配表)");
        }

        await server.DisposeAsync().ConfigureAwait(false);
        await Task.Delay(150).ConfigureAwait(false);
        var final = await repo.LoadAsync(StateKey.Of(ActorId.Player(uid)), CancellationToken.None)
            .ConfigureAwait(false);
        CheckEq("[75] 库里最终只生效两次（重放那次没落库）", final?.State.Coins, 2L);
    }
}
