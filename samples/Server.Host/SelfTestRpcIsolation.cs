using System.Threading.Channels;
using NexTs.Protocol;
using NexTs.Routing;
using NexTs.Server;
using NexTs.Sessions;
using NexTs.Transport;

namespace NexTs.Demo;

internal static partial class Program
{
    private static async Task RpcIsolationAsync()
    {
        var transport = new RpcProbeTransport();
        await using var host = new ServerHost(transport, new ServerOptions { RequireAuthentication = false });
        host.Serializers.Register<string>(71, System.Text.Encoding.UTF8.GetBytes,
            p => System.Text.Encoding.UTF8.GetString(p.Span));
        host.Serializers.Register<string>(72, System.Text.Encoding.UTF8.GetBytes,
            p => System.Text.Encoding.UTF8.GetString(p.Span));
        var captured = Channel.CreateBounded<Session>(2);
        host.Router.Register(71, new RpcProbeHandler((s, _) =>
        {
            captured.Writer.TryWrite(s);
            return ValueTask.FromResult<object?>(null);
        }));
        await host.StartAsync();
        var a = transport.Connect(1);
        var b = transport.Connect(2);
        a.Input(new Frame(FrameFlags.Notify, 71, 0, "capture"u8.ToArray()));
        var sessionA = await captured.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        b.Input(new Frame(FrameFlags.Notify, 71, 0, "capture"u8.ToArray()));
        await captured.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        foreach (bool error in new[] { false, true })
        {
            var waiting = sessionA.CallAsync<string>(71, "question", TimeSpan.FromSeconds(2), expectedResponseMsgId: 72).AsTask();
            var request = await a.ReadAsync();
            b.Input(error
                ? new Frame(FrameFlags.RpcResponse | FrameFlags.Error, 0, request.RequestId,
                    new ErrorPayload(500, "forged").Encode())
                : new Frame(FrameFlags.RpcResponse, 72, request.RequestId, "forged"u8.ToArray()));
            await Task.Delay(30);
            Check($"[R3] B 的{(error ? "错误" : "成功")}响应不能完成 A", !waiting.IsCompleted);
            a.Input(new Frame(FrameFlags.RpcResponse, 72, request.RequestId, "legitimate"u8.ToArray()));
            string? result = null;
            try { result = await waiting; } catch (Exception) { }
            CheckEq("[R3] A 的合法响应完成自己的 RPC", result, "legitimate");
        }

        var disconnected = sessionA.CallAsync<string>(71, "question", TimeSpan.FromSeconds(10)).AsTask();
        await a.ReadAsync();
        a.Close();
        var completed = await Task.WhenAny(disconnected, Task.Delay(200));
        Check("[R3] 断链立即清理所属 pending", completed == disconnected && disconnected.IsFaulted);
        if (disconnected.IsCompleted) { try { await disconnected; } catch (Exception) { } }
    }

    private sealed class RpcProbeHandler(Func<Session, object, ValueTask<object?>> action) : IMessageHandler
    {
        public ValueTask<object?> HandleAsync(Session session, object message, CancellationToken ct)
            => action(session, message);
    }

    private sealed class RpcProbeTransport : ITransport
    {
        private ITransportSink _sink = null!;
        private readonly List<RpcProbeConnection> _connections = new();
        public void Attach(ITransportSink sink) => _sink = sink;
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public RpcProbeConnection Connect(long id)
        {
            var connection = new RpcProbeConnection(id, _sink);
            _connections.Add(connection);
            _sink.OnConnected(connection);
            return connection;
        }
        public Task StopAsync() { foreach (var c in _connections) c.Close(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => new(StopAsync());
    }

    private sealed class RpcProbeConnection(long id, ITransportSink sink) : IConnection
    {
        private readonly Channel<Frame> _sent = Channel.CreateBounded<Frame>(16);
        private int _closed;
        public long Id => id;
        public void Input(Frame frame) => sink.OnData(this, FrameCodec.ToArray(frame));
        public Task<Frame> ReadAsync() => _sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (FrameCodec.TryRead(data, out var frame, out _))
                _sent.Writer.TryWrite(new Frame(frame.Flags, frame.MsgId, frame.RequestId, frame.Payload.ToArray()));
            return ValueTask.CompletedTask;
        }
        public void Close() { if (Interlocked.Exchange(ref _closed, 1) == 0) sink.OnDisconnected(this); }
    }
}
