// 自测片段 —— 写入侧的帧长度上限（[46][47][48][49]）。
//
// 读侧一直有上限（FrameAssembler 按 ServerOptions.MaxFrameSize 判畸形帧），写侧没有：
// 调用方把一条超限的帧交给传输，本端照样发出去，对端按非法帧长度断连 ——
// 症状是「推一条大消息，连接莫名断了」，而服务端日志里没有任何一条能指到那次发送。
// KCP 更近：可靠消息上限（reliableMax，约 148 KB）远小于 1 MB 的默认帧上限，
// 超过它的帧会在传输层被拒，而那条错误里既没有 msgId 也没有「差多少」。
//
// 判据：超限帧在本端就被拒，报文带 msgId 与两个数字；正好等于上限的帧必须放过。

using System.Text;
using System.Threading.Channels;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Transport;

namespace NexTs.Demo;

internal static partial class Program
{
    private static async Task FrameSizeLimitAsync()
    {
        // ── ① 编码层：超过上限当场拒绝，报文给出 msgId 与两个数字 ──
        Exception? refused = null;
        try { FrameCodec.ToArray(new Frame(FrameFlags.Notify, 71, 0, new byte[2000]), 1024); }
        catch (Exception ex) { refused = ex; }
        Check("[46] 超过上限的帧在编码时被拒，报文含 msgId 与两个数字",
            refused is InvalidOperationException
            && refused.Message.Contains("71", StringComparison.Ordinal)
            && refused.Message.Contains("2013", StringComparison.Ordinal)
            && refused.Message.Contains("1024", StringComparison.Ordinal),
            $"({refused?.Message})");

        // 差一字节就是合法与非法两个世界：正好等于上限必须放过，
        // 否则上限调小之后，满尺寸的合法帧会连自己一起被拒。
        var exactPayload = new byte[1024 - FrameCodec.HeaderSize];
        var accepted = false;
        try { accepted = FrameCodec.ToArray(new Frame(FrameFlags.Notify, 71, 0, exactPayload), 1024).Length == 1024; }
        catch (Exception ex) { refused = ex; }
        Check("[46] 正好等于上限的帧照常编码", accepted, $"({refused?.Message})");

        // ── ② 会话层：上限取「选项」与「连接声明」的较小者 ──
        const int connectionLimit = 256;
        var transport = new FrameLimitTransport(connectionLimit);
        await using var host = new ServerHost(transport, new ServerOptions { RequireAuthentication = false });
        host.Serializers.Register<string>(71, Encoding.UTF8.GetBytes, p => Encoding.UTF8.GetString(p.Span));
        host.Serializers.Register<string>(72, Encoding.UTF8.GetBytes, p => Encoding.UTF8.GetString(p.Span));
        var errors = new List<Exception>();
        host.Error += ex => { lock (errors) errors.Add(ex); };
        var captured = Channel.CreateBounded<Session>(1);
        host.Router.Register(71, new RpcProbeHandler(async (session, message) =>
        {
            if (message is string text && text == "push")
            {
                // 服务端主动推送超过连接承载能力的消息（PushLoginPushAsync 之类的事件推送走的就是这条路）
                await session.NotifyAsync(72, new string('x', 4000));
                return null;
            }
            captured.Writer.TryWrite(session);
            return null;
        }));
        await host.StartAsync();
        var connection = transport.Connect(1);
        connection.Input(new Frame(FrameFlags.Notify, 71, 0, "capture"u8.ToArray()));
        var session = await captured.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        refused = null;
        try { await session.SendFrameAsync(new Frame(FrameFlags.Notify, 72, 0, new byte[1000])); }
        catch (Exception ex) { refused = ex; }
        Check($"[47] 超过连接声明的上限在本端拒发，报文含 msgId 与两个数字",
            refused is InvalidOperationException
            && refused.Message.Contains("72", StringComparison.Ordinal)
            && refused.Message.Contains("1013", StringComparison.Ordinal)
            && refused.Message.Contains("256", StringComparison.Ordinal),
            $"({refused?.Message})");

        // ── ③ 真实推送路径：handler 里的超限推送同样在本端失败，而不是「发出去、对端断连」 ──
        connection.Input(new Frame(FrameFlags.Notify, 71, 0, "push"u8.ToArray()));
        Exception? pushError = null;
        for (int i = 0; i < 200 && pushError is null; i++)
        {
            await Task.Delay(10);
            lock (errors)
                pushError = errors.FirstOrDefault(e => e.Message.Contains("4013", StringComparison.Ordinal));
        }
        Check("[48] handler 里超限的推送在本端失败，报文含 msgId 与两个数字",
            pushError is InvalidOperationException
            && pushError.Message.Contains("72", StringComparison.Ordinal)
            && pushError.Message.Contains("256", StringComparison.Ordinal),
            $"({pushError?.Message ?? "没有错误"})");

        // ── ④ 上限之内照常发，且线上从未出现超过声明上限的帧 ──
        await session.SendFrameAsync(
            new Frame(FrameFlags.Notify, 72, 0, new byte[connectionLimit - FrameCodec.HeaderSize]));
        var sent = await connection.ReadAsync();
        Check("[49] 正好等于上限的帧照常发出", sent.MsgId == 72);
        Check("[49] 连接上从未出现超过声明上限的帧",
            connection.MaxSentBytes <= connectionLimit, $"({connection.MaxSentBytes} 字节)");
    }

    private sealed class FrameLimitTransport(int maxFrameSize) : ITransport
    {
        private ITransportSink _sink = null!;
        private readonly List<FrameLimitConnection> _connections = new();
        public void Attach(ITransportSink sink) => _sink = sink;
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public FrameLimitConnection Connect(long id)
        {
            var connection = new FrameLimitConnection(id, maxFrameSize, _sink);
            _connections.Add(connection);
            _sink.OnConnected(connection);
            return connection;
        }
        public Task StopAsync() { foreach (var c in _connections) c.Close(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => new(StopAsync());
    }

    /// <summary>数据报式连接：声明一个远小于默认帧上限的 MaxFrameSize，模拟 KCP 的 reliableMax。</summary>
    private sealed class FrameLimitConnection(long id, int maxFrameSize, ITransportSink sink) : IConnection
    {
        private readonly Channel<Frame> _sent = Channel.CreateBounded<Frame>(16);
        private int _closed;
        public long Id => id;
        public int MaxFrameSize => maxFrameSize;
        public int MaxSentBytes { get; private set; }
        public void Input(Frame frame) => sink.OnData(this, FrameCodec.ToArray(frame));
        public Task<Frame> ReadAsync() => _sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (data.Length > MaxSentBytes) MaxSentBytes = data.Length;
            if (FrameCodec.TryRead(data, out var frame, out _))
                _sent.Writer.TryWrite(new Frame(frame.Flags, frame.MsgId, frame.RequestId, frame.Payload.ToArray()));
            return ValueTask.CompletedTask;
        }
        public void Close() { if (Interlocked.Exchange(ref _closed, 1) == 0) sink.OnDisconnected(this); }
    }
}
