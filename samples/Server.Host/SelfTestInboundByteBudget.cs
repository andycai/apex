// 自测片段 —— 入站队列的字节预算（[37]）。
// 帧数上限拦不住「少量大帧」：容量 1024、MaxFrameSize 1MB 时，一条连接就能让服务端
// 为它留 1GB。这里把容量放宽到 64 帧、字节上限压到 32KB，只有字节闸会开火。

using System.Net;
using System.Net.Sockets;
using System.Text;
using NexTs.Actors;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Persistence;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Transport.Tcp;

namespace NexTs.Demo;

internal static partial class Program
{
    private static async Task InboundByteBudgetAsync()
    {
        // 拆包器先单独验一遍：跨帧残渣 + 大帧是它最容易越界的位置
        // （EnsureSpace 曾按剩余量而不是写入点判断，第二帧大包直接把连接拆掉）。
        {
            const int size = 10 * 1024;
            var asm = new FrameAssembler(FrameCodec.DefaultMaxFrameSize, initialCapacity: 4096);
            var wire = new List<byte>();
            for (int i = 0; i < 3; i++)
                wire.AddRange(FrameCodec.ToArray(new Frame(FrameFlags.RpcRequest, 72, 100 + i,
                    new byte[size])));
            var requestIds = new List<int>();
            var payloadSizes = new List<int>();
            for (int offset = 0; offset < wire.Count; offset += 1448)
            {
                asm.Append(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(wire)
                    .Slice(offset, Math.Min(1448, wire.Count - offset)));
                while (asm.TryRead(out var parsedFrame))
                {
                    requestIds.Add(parsedFrame.RequestId);
                    payloadSizes.Add(parsedFrame.Payload.Length);
                }
            }
            CheckEq("[37] 拆包器连续拆出三个大帧", requestIds.Count, 3);
            Check("[37] 配对号与载荷长度都没被串位",
                requestIds.SequenceEqual(new[] { 100, 101, 102 }) && payloadSizes.All(n => n == size),
                $"({string.Join(",", requestIds)} / {string.Join(",", payloadSizes)})");
        }

        const int bigMsgId = 72;
        const int frameBytes = 10 * 1024;
        const int frames = 6;                       // 60KB > 32KB，但远小于 64 帧的容量
        const long byteBudget = 32 * 1024;

        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        var notices = new List<string>();
        var server = new ServerHost(transport, new ServerOptions
        {
            // 容量刻意放宽：帧数闸一定不会先开火，红/绿只由字节闸决定
            InboundQueueCapacity = 64,
            InboundQueueBytes = byteBudget,
            RpcTimeout = TimeSpan.FromSeconds(2),
            AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
            ActorFactory = (id, clock) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), clock),
        });
        server.Notice += text => { lock (notices) notices.Add(text); };
        server.Error += ex => { lock (notices) notices.Add("ERR:" + ex.GetType().Name + ":" + ex.Message); };
        server.Serializers.Register(bigMsgId, Encoding.UTF8.GetBytes, p => Encoding.UTF8.GetString(p.Span));
        server.Serializers.RegisterAll();
        server.Router.Register(bigMsgId, new RpcProbeHandler((_, _) => ValueTask.FromResult<object?>(null)));
        server.Router.RegisterGenerated();
        // 每个大帧都卡 300ms：积压是确定性的，不依赖线程调度谁先跑
        server.Middlewares.Add(new SlowMiddleware(bigMsgId, TimeSpan.FromMilliseconds(300)));
        await server.StartAsync().ConfigureAwait(false);

        FrameClient? flooder = null;
        try
        {
            flooder = new FrameClient(transport.BoundPort);
            await flooder.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("byte-budget"))).ConfigureAwait(false);
            await flooder.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "byte budget login")
                .ConfigureAwait(false);

            var big = Encoding.UTF8.GetBytes(new string('x', frameBytes));
            bool closedDuringFlood = false;
            try
            {
                for (int i = 0; i < frames; i++)
                    await flooder.SendAsync(FrameCodec.ToArray(new Frame(FrameFlags.RpcRequest, bigMsgId, 100 + i, big)))
                        .ConfigureAwait(false);
            }
            catch (IOException) { closedDuringFlood = true; }
            catch (SocketException) { closedDuringFlood = true; }

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                lock (notices) if (notices.Any(n => n.Contains("字节超限"))) break;
                await Task.Delay(20).ConfigureAwait(false);
            }
            bool byteOverflow;
            lock (notices) byteOverflow = notices.Any(n => n.Contains("字节超限"));
            Check("[37] 字节超限判定为慢消费者并报错", byteOverflow,
                $"({string.Join(" | ", notices)})");

            bool closedByServer = closedDuringFlood;
            if (!closedByServer)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    while (true) await flooder.ReadAsync(cts.Token).ConfigureAwait(false);
                }
                catch (EndOfStreamException) { closedByServer = true; }
                catch (IOException) { closedByServer = true; }
                catch (SocketException) { closedByServer = true; }
                catch (OperationCanceledException) { }
            }
            Check("[37] 字节超限后连接被服务端关闭", closedByServer, "(客户端仍可读 = 半死连接)");

            // 字节预算管的是**队列占用**，出队后额度就还回来了，所以「一共执行了几帧」不是判据。
            // 真正的判据是：那一帧如果连入队都不该发生，它就一次都不能被执行。
            // 把预算压到一帧装不下，超限就落在唯一那一帧上，结论可与调度无关。
            var tightTransport = new TcpServerTransport(IPAddress.Loopback, 0);
            int tightExecuted = 0;
            var tight = new ServerHost(tightTransport, new ServerOptions
            {
                InboundQueueCapacity = 64,
                InboundQueueBytes = frameBytes / 2,     // 小于一帧：任何一帧都会撞闸
                RpcTimeout = TimeSpan.FromSeconds(2),
                AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
                ActorFactory = (id, clock) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), clock),
            });
            var tightNotices = new List<string>();
            tight.Notice += text => { lock (tightNotices) tightNotices.Add(text); };
            tight.Serializers.Register(bigMsgId, Encoding.UTF8.GetBytes, p => Encoding.UTF8.GetString(p.Span));
            tight.Serializers.RegisterAll();
            tight.Router.Register(bigMsgId, new RpcProbeHandler((_, _) =>
            {
                Interlocked.Increment(ref tightExecuted);
                return ValueTask.FromResult<object?>(null);
            }));
            tight.Router.RegisterGenerated();
            await tight.StartAsync().ConfigureAwait(false);
            try
            {
                using var solo = new FrameClient(tightTransport.BoundPort);
                await solo.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("tight-budget"))).ConfigureAwait(false);
                await solo.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "tight login")
                    .ConfigureAwait(false);
                await solo.SendAsync(FrameCodec.ToArray(new Frame(FrameFlags.RpcRequest, bigMsgId, 300, big)))
                    .ConfigureAwait(false);
                var tightDeadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < tightDeadline)
                {
                    lock (tightNotices) if (tightNotices.Any(n => n.Contains("字节超限"))) break;
                    await Task.Delay(20).ConfigureAwait(false);
                }
                await Task.Delay(300).ConfigureAwait(false);
                Check("[37] 一撞闸的那一帧从未被执行", Volatile.Read(ref tightExecuted) == 0,
                    $"(已执行 {Volatile.Read(ref tightExecuted)} 帧)");
                bool tightOverflow;
                lock (tightNotices) tightOverflow = tightNotices.Any(n => n.Contains("字节超限"));
                Check("[37] 一帧就超预算时同样判定为慢消费者", tightOverflow,
                    $"({string.Join(" | ", tightNotices)})");
            }
            finally { await tight.DisposeAsync().ConfigureAwait(false); }

            // 同一台服务器不能被一条超限连接拖垮：新连接照常登录并做业务
            using (var next = new FrameClient(transport.BoundPort))
            {
                bool usable = true;
                try
                {
                    await next.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 2, Cred("after-budget"))).ConfigureAwait(false);
                    await next.WaitForAsync(f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 2, "after budget login")
                        .ConfigureAwait(false);
                }
                catch (Exception) { usable = false; }
                Check("[37] 一条连接超限不影响其他连接", usable);
            }
        }
        finally
        {
            flooder?.Dispose();
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }
}
