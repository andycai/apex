// 自测片段 —— 入站字节预算必须也管住 RpcResponse（[37] 的补充）。
//
// 响应帧不走入站队列（它在 OnData 里当场完成等待，不交给 handler），当初就被当成
// 「不需要排队，也就不需要计字节」漏在闸外。后果不是队列涨，而是：一条连接可以只发
// RpcResponse 帧无限灌——每一帧都要反序列化 + 派发，而 QueuedBytes 恒为 0，
// 「字节超限」告警永远不会响，运维那边看到的是一条安静的正常连接。
//
// 判据用「单帧就超过预算」：响应是同步处理的，没有积压可计，能证明闸门生效的只有这一种。

using System.Net;
using Apex.Demo.Generated;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Server;
using Apex.Transport.Tcp;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task RpcResponseCountsAgainstByteBudgetAsync()
    {
        const int byteBudget = 2048;
        const int responseBytes = 8192;   // 是预算的 4 倍：一帧就得撞闸

        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var notices = new List<string>();
        await using var server = new ServerHost(transport, new ServerOptions
        {
            InboundQueueCapacity = 64,
            InboundQueueBytes = byteBudget,
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, clock) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), clock),
        });
        server.Notice += text => { lock (notices) notices.Add(text); };
        server.Error += ex => { lock (notices) notices.Add($"{ex.GetType().Name}: {ex.Message}"); };
        server.Serializers.RegisterAll();
        server.RegisterGenerated();
        await server.StartAsync().ConfigureAwait(false);

        using var client = new FrameClient(transport.BoundPort);
        await client.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("rpc-response-budget")))
            .ConfigureAwait(false);
        await client.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "response-budget login")
            .ConfigureAwait(false);

        // 一条没人在等的响应帧（请求号 9001 从未发出）：服务端不需要解析它，
        // 但它照样占入站字节——「不需要解析」不等于「不计字节」。
        bool sendFailed = false;
        try
        {
            await client.SendAsync(FrameCodec.ToArray(new Frame(
                FrameFlags.RpcResponse, MsgIds.AddCoinsRes, 9001, new byte[responseBytes]))).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            sendFailed = true;
        }

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            lock (notices) if (notices.Any(n => n.Contains("字节超限"))) break;
            await Task.Delay(20).ConfigureAwait(false);
        }
        bool byteOverflow;
        lock (notices) byteOverflow = notices.Any(n => n.Contains("字节超限"));
        Check("[37] 只发 RpcResponse 也会撞入站字节预算（响应不是闸外通道）", byteOverflow,
            $"({string.Join(" | ", notices)})");

        bool closedByServer = sendFailed;
        if (!closedByServer)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                while (true) await client.ReadAsync(cts.Token).ConfigureAwait(false);
            }
            catch (EndOfStreamException) { closedByServer = true; }
            catch (IOException) { closedByServer = true; }
            catch (System.Net.Sockets.SocketException) { closedByServer = true; }
            catch (OperationCanceledException) { }
        }
        Check("[37] 响应帧超预算后连接被断开（不是「忽略这一帧继续服务」）", closedByServer,
            "(客户端仍可读 = 连接还活着)");
    }
}
