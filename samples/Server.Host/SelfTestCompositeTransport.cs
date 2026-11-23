using System.Net;
using NexTs.Actors;
using NexTs.Demo.Generated;
using NexTs.Demo.Proto;
using NexTs.Persistence;
using NexTs.Protocol;
using NexTs.Server;
using NexTs.Transport;
using NexTs.Transport.Composite;
using NexTs.Transport.Tcp;
using NexTs.Transport.WebSocket;

namespace NexTs.Demo;

/// <summary>
/// 复合传输：一个宿主管多条传输。
///
/// 两条判据分开测，因为它们坏起来的样子不一样：
/// ① 单元层（假传输）—— id 重映射与 MaxFrameSize 转发。错了的表现是「先连上的人收不到应答」
///    （会话被后一条同号连接覆盖），或者「KCP 上一条大帧在传输层被拒、错误里没有 msgId」；
/// ② 端到端（TCP + WebSocket 各一个真客户端）—— 跨传输推送。错了的表现是世界频道只对
///    同一条传输上的玩家可见，而单传输的自测永远看不到这件事。
/// </summary>
internal static partial class Program
{
    private const int FakeChildFrameSize = 1234;
    private const int FakeChildFrameSize2 = 5678;

    private static async Task CompositeTransportAsync()
    {
        // ── ① 单元层：两个子传输的 id 都从 1 开始，复合层必须把它们区分开 ──
        {
            var first = new FakeChildTransport(FakeChildFrameSize);
            var second = new FakeChildTransport(FakeChildFrameSize2);
            await using var composite = new CompositeTransport(first, second);
            var sink = new RecordingSink();
            composite.Attach(sink);
            await composite.StartAsync(CancellationToken.None).ConfigureAwait(false);

            first.RaiseConnected();
            second.RaiseConnected();

            Check("[58] 两个子传输各自的 #1 在复合层是两个不同的 id",
                sink.Connected.Count == 2 && sink.Connected[0].Id != sink.Connected[1].Id);
            Check("[58] 复合层 id 从 1 开始单调递增",
                sink.Connected.Count == 2 && sink.Connected[0].Id == 1 && sink.Connected[1].Id == 2);
            CheckEq("[58] MaxFrameSize 按子连接原样转发（不被复合层抹成默认值）",
                sink.Connected.Count == 2 ? sink.Connected[1].MaxFrameSize : 0, FakeChildFrameSize2);
            CheckEq("[58] 复合层活连接数", composite.ConnectionCount, 2);

            // 数据与关闭必须认到同一个包装对象上：认错了等于把消息投给另一条会话。
            second.RaiseData(new byte[] { 9, 8, 7 });
            Check("[58] 数据按子连接找到对应的包装对象",
                sink.Data.Count == 1 && ReferenceEquals(sink.Data[0].Conn, sink.Connected[1]));
            Check("[58] 数据内容原样透传", sink.Data.Count == 1 && sink.Data[0].Bytes.Length == 3
                && sink.Data[0].Bytes[0] == 9 && sink.Data[0].Bytes[2] == 7);

            first.RaiseDisconnected();
            Check("[58] 断开按子连接找到对应的包装对象",
                sink.Disconnected.Count == 1 && ReferenceEquals(sink.Disconnected[0], sink.Connected[0]));
            CheckEq("[58] 断开后活连接数", composite.ConnectionCount, 1);

            await composite.StopAsync().ConfigureAwait(false);
        }

        // ── ② 端到端：同一个宿主管 TCP 与 WebSocket，跨传输推送 ──
        {
            var tcp = new TcpServerTransport(IPAddress.Loopback, 0);
            var ws = new WebSocketServerTransport(IPAddress.Loopback, 0);
            // 不 await using：ServerHost.DisposeAsync 已经 dispose 它，外面再 dispose 一次会重复释放
            var composite = new CompositeTransport(tcp, ws);
            await using var host = new ServerHost(composite, new ServerOptions
            {
                RpcTimeout = TimeSpan.FromSeconds(5),
                AnonymousMsgIds = new[] { MsgIds.C2G_LoginRequest },
                // 登录要落一份玩家状态，示例宿主用 PlayerActor；不给工厂时状态类消息直接报错。
                ActorFactory = (id, clock) => new PlayerActor(id, new InMemoryStateRepository<PlayerState>(), clock),
            });
            host.Serializers.RegisterAll();
            host.Router.RegisterGenerated();
            await host.StartAsync().ConfigureAwait(false);

            using var onTcp = FrameClient.For(tcp.BoundPort, FrameTransport.Tcp);
            using var onWs = FrameClient.For(ws.BoundPort, FrameTransport.Ws);

            await onTcp.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 1, Cred("comp-tcp")))
                .ConfigureAwait(false);
            await onTcp.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 1, "tcp login").ConfigureAwait(false);

            await onWs.SendAsync(MakeProto(MsgIds.C2G_LoginRequest, 2, Cred("comp-ws")))
                .ConfigureAwait(false);
            await onWs.WaitForAsync(
                f => f.MsgId == MsgIds.G2C_LoginResponse && f.RequestId == 2, "ws login").ConfigureAwait(false);

            CheckEq("[59] 两条传输上的会话在同一直在线上", host.Players.Count, 2);

            long tcpSessionId = 0, wsSessionId = 0;
            bool foundTcp = host.Players.TryGet(DemoUids.Of("comp-tcp"), out var tcpSession)
                && tcpSession is not null;
            bool foundWs = host.Players.TryGet(DemoUids.Of("comp-ws"), out var wsSession)
                && wsSession is not null;
            if (foundTcp) tcpSessionId = tcpSession!.Id;
            if (foundWs) wsSessionId = wsSession!.Id;

            // 广播被宿主的权限闸门钉成 admin。这里直接在服务端会话上授予，
            // 而不是改 LoginHandler.PermissionsOfUid —— 那是与主自测共用的静态状态。
            if (foundTcp) tcpSession!.GrantPermission(AdminPermission);
            if (foundWs) wsSession!.GrantPermission(AdminPermission);
            Check("[59] 会话 id 跨传输不撞（撞了就是后者覆盖前者）",
                foundTcp && foundWs && tcpSessionId != wsSessionId, $"({tcpSessionId} vs {wsSessionId})");

            // 广播的接收者由 Players.Uids 决定，那是进程内唯一一份——所以这条断言过的其实是
            // 「两个传输共用一套会话表」，而不是「广播函数本身写得对」。
            await onTcp.SendAsync(MakeProto(MsgIds.BroadcastNotify, 0,
                new BroadcastNotify { Text = "cross-transport" })).ConfigureAwait(false);

            var pushedToWs = await TryWaitForAsync(onWs, f => f.MsgId == MsgIds.ChatPush,
                TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Check("[59] 由 TCP 会话触发的广播到达 WebSocket 客户端", pushedToWs is not null);

            var echoedBack = await TryWaitForAsync(onTcp, f => f.MsgId == MsgIds.ChatPush,
                TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Check("[59] 同一个广播也回到发起的传输", echoedBack is not null);

            await host.StopAsync().ConfigureAwait(false);
        }
    }

    /// <summary>假子传输：不起 socket，直接按调用方的指令回调 sink——测的是复合层，不是网络。</summary>
    private sealed class FakeChildTransport(int maxFrameSize) : ITransport
    {
        private ITransportSink? _sink;
        private readonly FakeConnection _connection = new(maxFrameSize);

        public FakeConnection Connection => _connection;

        public void Attach(ITransportSink sink) => _sink = sink;

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void RaiseConnected() => _sink!.OnConnected(_connection);

        public void RaiseDisconnected() => _sink!.OnDisconnected(_connection);

        public void RaiseData(byte[] bytes) => _sink!.OnData(_connection, bytes);
    }

    private sealed class FakeConnection(int maxFrameSize) : IConnection
    {
        // 刻意固定成 1：三个真传输的计数器也都从 1 开始，这正是要复现的撞号条件。
        public long Id => 1;
        public int MaxFrameSize => maxFrameSize;
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => ValueTask.CompletedTask;
        public void Close() { }
    }

    private sealed class RecordingSink : ITransportSink
    {
        public List<IConnection> Connected { get; } = new();
        public List<IConnection> Disconnected { get; } = new();
        public List<(IConnection Conn, byte[] Bytes)> Data { get; } = new();

        public void OnConnected(IConnection connection) => Connected.Add(connection);

        public void OnDisconnected(IConnection connection) => Disconnected.Add(connection);

        public void OnData(IConnection connection, ReadOnlyMemory<byte> data)
            => Data.Add((connection, data.ToArray()));
    }
}
