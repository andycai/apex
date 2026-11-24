// 自测片段 —— 服务端发送的写超时（[53]）。
//
// 只连不读的对端（TCP 窗口满）会让 SendAsync 永远不返回，而这条连接的发送闸
// 一直被它占着：广播、心跳回包、错误回包全排在后面，一条死连接就能拖住整台服务器。
// 判据：写超时开火 → 断开这条连接（死的是对端），并释放发送闸。

using System.Text;
using System.Threading.Channels;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Transport;

namespace NexTs.Demo;

public static partial class SelfTestSuite
{
    private static async Task SendTimeoutAsync()
    {
        var transport = new HangWriteTransport();
        await using var host = new ServerHost(transport, new ServerOptions
        {
            RequireAuthentication = false,
            SendTimeout = TimeSpan.FromMilliseconds(150),
        });
        host.Serializers.Register<string>(71, Encoding.UTF8.GetBytes, p => Encoding.UTF8.GetString(p.Span));
        var captured = Channel.CreateBounded<Session>(1);
        host.Router.Register(71, new RpcProbeHandler((session, _) =>
        {
            captured.Writer.TryWrite(session);
            return ValueTask.FromResult<object?>(null);
        }));
        await host.StartAsync();
        var connection = transport.Connect(1);
        connection.Input(new Frame(FrameFlags.Notify, 71, 0, "capture"u8.ToArray()));
        var session = await captured.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        // 对端不再读：写卡住 → 超时后断开，而不是让调用方（以及排在后面的所有推送方）永远等
        connection.HangSends = true;
        var started = DateTime.UtcNow;
        Exception? refused = null;
        try
        {
            await session.SendFrameAsync(new Frame(FrameFlags.Notify, 71, 0, "x"u8.ToArray()))
                .AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex) { refused = ex; }
        Check("[53] 写卡住超过 SendTimeout 后抛错，而不是永远等",
            refused is IOException && refused.Message.Contains("没有进展", StringComparison.Ordinal),
            $"({refused?.GetType().Name}: {refused?.Message})");
        Check("[53] 断开动作发生在超时之后而不是更晚",
            DateTime.UtcNow - started < TimeSpan.FromSeconds(2), $"({DateTime.UtcNow - started})");
        Check("[53] 写不动的连接被断开（死的是对端，不是服务端）", connection.CloseCalled);

        // 发送闸必须已经释放：否则这条连接虽然断了，后续每一次发送都会排在一个死锁上
        connection.HangSends = false;
        Exception? second = null;
        try
        {
            await session.SendFrameAsync(new Frame(FrameFlags.Notify, 71, 0, "y"u8.ToArray()))
                .AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) { second = ex; }
        Check("[53] 超时之后发送闸已释放（后续发送不再挂住）",
            second is not TimeoutException, $"({second?.GetType().Name}: {second?.Message})");

        // 对照：写超时关掉时，慢但成功的写不会被误判
        var slowTransport = new HangWriteTransport();
        await using var slowHost = new ServerHost(slowTransport, new ServerOptions
        {
            RequireAuthentication = false,
            SendTimeout = TimeSpan.Zero,
        });
        slowHost.Serializers.Register<string>(71, Encoding.UTF8.GetBytes, p => Encoding.UTF8.GetString(p.Span));
        var slowCaptured = Channel.CreateBounded<Session>(1);
        slowHost.Router.Register(71, new RpcProbeHandler((session, _) =>
        {
            slowCaptured.Writer.TryWrite(session);
            return ValueTask.FromResult<object?>(null);
        }));
        await slowHost.StartAsync();
        var slowConnection = slowTransport.Connect(1);
        slowConnection.Input(new Frame(FrameFlags.Notify, 71, 0, "capture"u8.ToArray()));
        var slowSession = await slowCaptured.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        slowConnection.HangSends = true;
        slowConnection.ReleaseSendsAfter = TimeSpan.FromMilliseconds(300);
        await slowSession.SendFrameAsync(new Frame(FrameFlags.Notify, 71, 0, "z"u8.ToArray()))
            .AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Check("[53] SendTimeout=Zero 时慢写照常完成，不误断", !slowConnection.CloseCalled);
    }

    private sealed class HangWriteTransport : ITransport
    {
        private ITransportSink _sink = null!;
        private readonly List<HangWriteConnection> _connections = new();
        public void Attach(ITransportSink sink) => _sink = sink;
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public HangWriteConnection Connect(long id)
        {
            var connection = new HangWriteConnection(id, _sink);
            _connections.Add(connection);
            _sink.OnConnected(connection);
            return connection;
        }
        public Task StopAsync() { foreach (var c in _connections) c.Close(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => new(StopAsync());
    }

    /// <summary>写卡住的连接：HangSends 打开时 SendAsync 一直等到取消（对端不读的样子）。</summary>
    private sealed class HangWriteConnection(long id, ITransportSink sink) : IConnection
    {
        private readonly Channel<Frame> _sent = Channel.CreateBounded<Frame>(16);
        private int _closed;
        public long Id => id;
        public int MaxFrameSize => int.MaxValue;
        public bool HangSends { get; set; }
        public TimeSpan? ReleaseSendsAfter { get; set; }
        public bool CloseCalled { get; private set; }
        public void Input(Frame frame) => sink.OnData(this, FrameCodec.ToArray(frame));
        public Task<Frame> ReadAsync() => _sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (HangSends)
            {
                if (ReleaseSendsAfter is { } delay) await Task.Delay(delay, ct).ConfigureAwait(false);
                else await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            if (FrameCodec.TryRead(data, out var frame, out _))
                _sent.Writer.TryWrite(new Frame(frame.Flags, frame.MsgId, frame.RequestId, frame.Payload.ToArray()));
        }
        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            CloseCalled = true;
            sink.OnDisconnected(this);
        }
    }
}
