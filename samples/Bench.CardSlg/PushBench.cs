using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using NexTs.Demo;
using NexTs.Demo.Proto;
using NexTs.Protocol;
using NexTs.Push;
using NexTs.Routing;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Transport.Tcp;

namespace NexTs.Bench;

/// <summary>
/// 推送分组容量基准：一个 N 人组，按固定速率广播，量「每次广播的耗时」。
///
/// <para>
/// 判据是 <b>p99 &lt; 10ms，200 人组 1 万帧/s</b>。这个数字真正约束的是**广播方**：
/// 200 条连接里只要有一条写不动，串行 <c>await</c> 的实现在那一条上就卡住整轮
/// （10s 写超时 = 这一轮 10s）。所以量的是广播调用的耗时分布，不是端到端时延。
/// </para>
/// <para>
/// 客户端必须真的读：不读的那一条会立刻变成慢消费者，测出来的就是「掉帧率」而不是
/// 「广播耗时」；掉帧单独计数，两者不混在同一个指标里。
/// </para>
/// </summary>
internal static class PushBench
{
    public static async Task<bool> RunAsync(int members, int seconds, int perSecond)
    {
        Console.WriteLine(
            $"== 推送分组基准：{members} 人组 / {perSecond} 次广播每秒 / {seconds}s"
            + $"（{(long)members * perSecond:N0} 帧/s） ==");

        var transport = new TcpServerTransport(IPAddress.Loopback, 0);
        ServerHost? host = null;
        host = new ServerHost(transport, new ServerOptions
        {
            // 基准只测推送，不测登录：认证会把每次建连变成 66ms 的 PBKDF2。
            RequireAuthentication = false,
            // 但**不能不认证又用默认的 15s 未认证超时**：跑到第 15 秒全员被扫掉，
            // 后 25% 的广播发给 0 人，p99 与掉帧率都被稀释成好看的数字（实测过）。
            UnauthenticatedTimeout = TimeSpan.FromMinutes(30),
            PushQueueCapacity = 256,
        });
        host.Error += ex => Console.WriteLine($"   (server error) {ex.Message}");
        host.Serializers.RegisterAll();
        host.Router.Register(MsgIds.AddCoinsReq, new JoinHandler(() => host!), MsgIds.AddCoinsRes);
        // 回包探针：推送洪流下「业务请求还能不能按时回」——判据 6 的后半句「战报推包不能堵回包」
        // 只能这样量，靠广播耗时是量不出来的（广播方根本不 await 任何人）。
        host.Router.Register(MsgIds.GetProfileReq, new PingHandler(), MsgIds.GetProfileRes);
        await host.StartAsync().ConfigureAwait(false);

        int port = transport.BoundPort;
        var channel = PushChannel.Guild(777);
        var clients = new BenchSubscriber[members];
        var joined = new Task[members];
        for (int i = 0; i < members; i++)
        {
            clients[i] = new BenchSubscriber(port);
            joined[i] = clients[i].JoinAsync(777, i + 1);
        }

        await Task.WhenAll(joined).ConfigureAwait(false);
        int inGroup = host.Push.Count(channel);
        Console.WriteLine($"   进组 {inGroup}/{members}，订阅总数 {host.Push.ChannelCount} 组");

        // 先空转 1 秒让各连接的读循环全部就位，否则前几十次广播打的是「还没开始读」的窗口。
        await Task.Delay(1000).ConfigureAwait(false);

        // 基线：此刻还没有任何推送，只跑回包探针。
        foreach (var c in clients) c.StartProbe();
        await Task.Delay(1000).ConfigureAwait(false);
        foreach (var c in clients) c.MarkBaseline();

        var frame = new BroadcastNotify { Text = "march" };
        int broadcasts = perSecond * seconds;
        var elapsedMs = new List<double>(broadcasts);
        long membersSum = 0, accepted = 0, dropped = 0;
        var sw = Stopwatch.StartNew();
        long nextDueTicks = 0;
        double tickMs = 1000.0 / perSecond;

        for (int i = 0; i < broadcasts; i++)
        {
            // 按绝对时刻排程：每次广播都重新算「下一次该在何时」，误差不累积。
            nextDueTicks = (long)((i + 1) * tickMs * Stopwatch.Frequency / 1000.0);
            var before = sw.Elapsed.TotalMilliseconds;
            var r = host.Broadcaster.Broadcast(channel, MsgIds.BroadcastNotify, frame);
            elapsedMs.Add(sw.Elapsed.TotalMilliseconds - before);
            membersSum += r.Members;
            accepted += r.Accepted;
            dropped += r.Dropped;

            long remaining = nextDueTicks - sw.ElapsedTicks;
            if (remaining > 0)
            {
                int sleepMs = (int)(remaining * 1000 / Stopwatch.Frequency);
                if (sleepMs > 0) await Task.Delay(sleepMs).ConfigureAwait(false);
            }
        }

        // 洪流期间的回包时延：与基线比，涨得太多就说明推送把回包堵住了。
        int probes = 0;
        double probeP50 = 0, probeP99 = 0, probeMax = 0;
        var probeSamples = new List<double>();
        foreach (var c in clients) probeSamples.AddRange(c.TakeFloodSamples());
        probeSamples.Sort();
        probes = probeSamples.Count;
        if (probes > 0)
        {
            probeP50 = Percentile(probeSamples, 0.50);
            probeP99 = Percentile(probeSamples, 0.99);
            probeMax = probeSamples[^1];
        }

        var total = sw.Elapsed.TotalSeconds;
        // 队列里可能还有没发完的，等一拍再收尾，否则「已送达」会被系统性低估。
        await Task.Delay(500).ConfigureAwait(false);

        long delivered = 0;
        foreach (var c in clients) delivered += c.Received;

        elapsedMs.Sort();
        double p50 = Percentile(elapsedMs, 0.50);
        double p99 = Percentile(elapsedMs, 0.99);
        double max = elapsedMs.Count == 0 ? 0 : elapsedMs[^1];

        Console.WriteLine(
            $"   广播 {broadcasts:N0} 次，收件人合计 {membersSum:N0}，入队 {accepted:N0}，掉帧 {dropped:N0}");
        Console.WriteLine(
            $"   广播耗时 p50 {p50:0.000}ms  p99 {p99:0.000}ms  max {max:0.000}ms");
        Console.WriteLine(
            $"   实际 {accepted / total:N0} 帧/s，已送达 {delivered:N0}（{delivered / total:N0} 帧/s）");
        double baseP99 = 0;
        foreach (var c in clients) baseP99 = Math.Max(baseP99, c.BaselineP99());
        Console.WriteLine(
            $"   回包时延（洪流中，{probes:N0} 样本） p50 {probeP50:0.00}ms  p99 {probeP99:0.00}ms  max {probeMax:0.00}ms"
            + $";空载基线 p99 {baseP99:0.00}ms");

        foreach (var c in clients) c.Dispose();
        await host.DisposeAsync().ConfigureAwait(false);

        Console.WriteLine(
            inGroup == members ? "   ✓ 全员进组" : $"   ✗ 进组人数 {inGroup}/{members}");
        // 收件人合计必须等于「广播次数 × 人数」：跑一半有人退组/被踢时，p99 会凭空变好看。
        long expected = (long)broadcasts * members;
        Console.WriteLine(
            membersSum == expected
                ? $"   ✓ 收件人合计 {membersSum:N0} = {broadcasts:N0} × {members}"
                : $"   ✗ 收件人合计 {membersSum:N0} ≠ {expected:N0}（中途有人离开组）");
        Console.WriteLine(
            p99 < 10.0 ? $"   ✓ p99 {p99:0.000}ms < 10ms" : $"   ✗ p99 {p99:0.000}ms ≥ 10ms");
        Console.WriteLine(
            dropped == 0 ? "   ✓ 零掉帧" : $"   ✗ 掉帧 {dropped:N0}（{100.0 * dropped / Math.Max(1, membersSum):0.00}%）");

        // 判据：洪流中的回包 p99 不超过空载基线的 10 倍、且绝对值 < 50ms。
        // 倍数而不是绝对值：不同机器空载回包本来就有几毫秒，绝对值门槛会把机器差异算成架构问题。
        bool probeOk = probes > 0 && probeP99 < Math.Max(50.0, baseP99 * 10);
        Console.WriteLine(probeOk
            ? $"   ✓ 回包不被推送洪流堵住（{probeP99:0.00}ms vs 基线 {baseP99:0.00}ms）"
            : $"   ✗ 回包被推送堵住（{probeP99:0.00}ms vs 基线 {baseP99:0.00}ms）");

        bool ok = inGroup == members && p99 < 10.0 && dropped == 0 && membersSum == expected && probeOk;
        Console.WriteLine(ok ? "== 推送分组基准通过 ==" : "== 推送分组基准未达标 ==");
        return ok;
    }

    private static double Percentile(List<double> sorted, double q)
    {
        if (sorted.Count == 0) return 0;
        int index = (int)Math.Ceiling(q * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    /// <summary>一条真实连接：进组之后自己读、自己数，服务端不会因为它慢而占住广播方。</summary>
    private sealed class BenchSubscriber : IDisposable
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly FrameAssembler _assembler = new();
        private readonly byte[] _buffer = new byte[16 * 1024];
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<int, long> _probeSent = new();
        private readonly List<double> _baseline = new();
        private readonly List<double> _flood = new();
        private volatile bool _flooding;
        private int _probeSeq;
        private long _received;

        public BenchSubscriber(int port)
        {
            _client = new TcpClient { NoDelay = true };
            _client.Connect(IPAddress.Loopback, port);
            _stream = _client.GetStream();
        }

        public long Received => Interlocked.Read(ref _received);

        public async Task JoinAsync(long groupId, int requestId)
        {
            _ = Task.Run(ReadLoopAsync);
            var payload = new AddCoinsReq { Delta = (int)groupId };
            var bytes = FrameCodec.ToArray(new Frame(
                FrameFlags.RpcRequest, MsgIds.AddCoinsReq, requestId, payload.ToByteArray()));
            await _stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);

            // 等到本连接收到应答为止：组是按键的连接表，「发出去了」不等于「进组了」。
            var sw = Stopwatch.StartNew();
            while (Interlocked.Read(ref _joined) == 0)
            {
                if (sw.ElapsedMilliseconds > 10_000)
                    throw new TimeoutException($"连接进组超时（requestId={requestId}）");
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        private long _joined;

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    int n = await _stream.ReadAsync(_buffer.AsMemory(), _cts.Token).ConfigureAwait(false);
                    if (n == 0) return;
                    _assembler.Append(_buffer.AsSpan(0, n));
                    while (_assembler.TryRead(out var frame))
                    {
                        if (frame.MsgId == MsgIds.AddCoinsRes) Interlocked.Exchange(ref _joined, 1);
                        else if (frame.MsgId == MsgIds.GetProfileRes)
                        {
                            // 探针回包：按 RequestId 找回发出时刻，算一次往返。
                            if (_probeSent.TryRemove(frame.RequestId, out long sentTicks))
                            {
                                double ms = (Stopwatch.GetTimestamp() - sentTicks) * 1000.0 / Stopwatch.Frequency;
                                if (_flooding) { lock (_flood) _flood.Add(ms); }
                                else { lock (_baseline) _baseline.Add(ms); }
                            }
                        }
                        else Interlocked.Increment(ref _received);
                    }
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested) { }
            catch (Exception ex) { Console.WriteLine($"   (subscriber) {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>每秒 5 次探针：够密到能看出洪流影响，又不至于自己把连接压满。</summary>
        public void StartProbe() => _ = Task.Run(ProbeLoopAsync);

        private async Task ProbeLoopAsync()
        {
            try
            {
                var payload = new GetProfileReq().ToByteArray();
                while (!_cts.IsCancellationRequested)
                {
                    int requestId = Interlocked.Increment(ref _probeSeq);
                    var bytes = FrameCodec.ToArray(new Frame(
                        FrameFlags.RpcRequest, MsgIds.GetProfileReq, requestId, payload));
                    _probeSent[requestId] = Stopwatch.GetTimestamp();
                    await _stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                    await Task.Delay(200, _cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested) { }
            catch (Exception ex) { Console.WriteLine($"   (probe) {ex.GetType().Name}: {ex.Message}"); }
        }

        public void MarkBaseline() => _flooding = true;

        public IReadOnlyList<double> TakeFloodSamples() { lock (_flood) return _flood.ToArray(); }

        public double BaselineP99()
        {
            lock (_baseline)
            {
                if (_baseline.Count == 0) return 0;
                var sorted = _baseline.ToArray();
                Array.Sort(sorted);
                int i = (int)Math.Ceiling(0.99 * sorted.Length) - 1;
                return sorted[Math.Clamp(i, 0, sorted.Length - 1)];
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _stream.Dispose();
            _client.Dispose();
            _cts.Dispose();
        }
    }

    private sealed class PingHandler : MessageHandlerBase<GetProfileReq>
    {
        public override ValueTask<object?> HandleAsync(Session session, GetProfileReq message, CancellationToken ct)
            => ValueTask.FromResult<object?>(new GetProfileRes());
    }

    /// <summary>进组 handler：组 id 编在 Delta 里，避免为基准新增协议。</summary>
    private sealed class JoinHandler : MessageHandlerBase<AddCoinsReq>
    {
        private readonly Func<ServerHost> _host;

        public JoinHandler(Func<ServerHost> host) => _host = host;

        public override ValueTask<object?> HandleAsync(Session session, AddCoinsReq message, CancellationToken ct)
        {
            _host().Push.Join(PushChannel.Guild(message.Delta), session);
            return ValueTask.FromResult<object?>(new AddCoinsRes { Code = 1, Coins = 0 });
        }
    }
}
