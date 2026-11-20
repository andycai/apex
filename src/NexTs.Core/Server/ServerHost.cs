using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexTs.Actors;
using NexTs.HotReload;
using NexTs.Protocol;
using NexTs.Routing;
using NexTs.Rpc;
using NexTs.Sessions;
using NexTs.Transport;

namespace NexTs.Server;

public sealed class ServerOptions
{
    public TimeSpan RpcTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public int MaxFrameSize { get; init; } = FrameCodec.DefaultMaxFrameSize;
    public bool AutoPong { get; init; } = true;

    /// <summary>不传则服务端不带 Actor 层（纯无状态转发也能用）。</summary>
    public Func<ActorId, IActor>? ActorFactory { get; init; }

    /// <summary>空闲 Actor 回收时间；到期会先 flush 再移除。</summary>
    public TimeSpan ActorIdleTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>停服时等各连接把已收到的消息处理完的上限；超时后强制拆 Actor。</summary>
    public TimeSpan ShutdownDrainTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>每条连接的入站队列上限；写满说明对端发得比处理快，断链而不是无限缓冲。</summary>
    public int InboundQueueCapacity { get; init; } = 1024;

    /// <summary>同时在线连接上限；超过直接拒连。</summary>
    public int MaxConnections { get; init; } = 1024;
}

/// <summary>把序列化、路由、RPC、中间件、热更、传输层组装起来。</summary>
public sealed class ServerHost : ITransportSink, IAsyncDisposable
{
    private readonly ITransport _transport;
    private readonly ServerOptions _options;
    private readonly ConcurrentDictionary<long, Session> _sessions = new();
    private MiddlewarePipeline _pipeline = null!;

    public SerializerRegistry Serializers { get; } = new();
    public MessageRouter Router { get; }
    public RpcManager Rpc { get; } = new();
    public List<IMessageMiddleware> Middlewares { get; } = new();
    public HotReloadHost HotReload { get; }

    /// <summary>按 ActorId 串行的状态层；未配置 ActorFactory 时为 null。</summary>
    public ActorSystem? Actors { get; }

    /// <summary>uid -> 当前连接，用于推送与断线重连。</summary>
    public PlayerSessionRegistry Players { get; } = new();

    public event Action<Exception>? Error;

    public ServerHost(ITransport transport, ServerOptions? options = null, Func<Type, object>? handlerFactory = null)
    {
        _transport = transport;
        _options = options ?? new ServerOptions();
        Router = new MessageRouter(handlerFactory);
        HotReload = new HotReloadHost(this);
        Actors = _options.ActorFactory is null
            ? null
            : new ActorSystem(_options.ActorFactory, _options.ActorIdleTimeout);
        _transport.Attach(this);
        RebuildPipeline();
    }

    /// <summary>热更模块增删中间件后调用；引用赋值是原子的，运行期切换无锁。</summary>
    public void RebuildPipeline() => _pipeline = new MiddlewarePipeline(Middlewares, TerminalAsync);

    public Task StartAsync(CancellationToken ct = default)
    {
        RebuildPipeline();
        return _transport.StartAsync(ct);
    }

    public async Task StopAsync()
    {
        await _transport.StopAsync().ConfigureAwait(false);

        // 先断输入再排空：transport 停了之后不会再有新帧，但每条连接的消费链
        // 可能还有已收到的消息在跑（handler 正在 Ask Actor / 正在落库）。
        var draining = new List<Task>(_sessions.Count);
        foreach (var session in _sessions.Values)
        {
            session.Complete();
            draining.Add(session.Consumption);
        }

        if (draining.Count > 0)
        {
            var drained = Task.WhenAll(draining);
            // 排空不设上限会让一个卡死的 handler 把进程停不下来；超时后带着未完成项继续关
            if (await Task.WhenAny(drained, Task.Delay(_options.ShutdownDrainTimeout)).ConfigureAwait(false) != drained)
                Error?.Invoke(new TimeoutException(
                    $"停服排空超时（{_options.ShutdownDrainTimeout.TotalSeconds:0.#}s），仍有 {draining.Count} 条连接未处理完"));
            else
                try { await drained.ConfigureAwait(false); }
                catch (Exception ex) { Error?.Invoke(ex); }
        }

        // Complete 后每个 Actor 的邮箱会排空剩余消息，再执行最终一次落库
        if (Actors is not null) await Actors.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _transport.DisposeAsync().ConfigureAwait(false);
        Rpc.Dispose();
    }

    void ITransportSink.OnConnected(IConnection connection)
    {
        // 连接数是这里唯一能拦的地方：超限就当场关，不建 session、不入字典
        if (_sessions.Count >= _options.MaxConnections)
        {
            Error?.Invoke(new InvalidOperationException(
                $"连接数已达上限 {_options.MaxConnections}，拒绝连接 {connection.Id}"));
            connection.Close();
            return;
        }

        var session = new Session(
            this, connection, Serializers, Rpc, ProcessAsync,
            _options.MaxFrameSize, _options.RpcTimeout, _options.InboundQueueCapacity);
        session.HandlerError += (_, ex) => Error?.Invoke(ex);
        session.Overflow += s =>
        {
            _sessions.TryRemove(s.Id, out _);
            Error?.Invoke(new InvalidOperationException(
                $"连接 {s.Id} 入站队列已满（{s.InboundCapacity}），判定为慢消费者并断开"));
        };
        _sessions[connection.Id] = session;
    }

    void ITransportSink.OnDisconnected(IConnection connection)
    {
        if (!_sessions.TryRemove(connection.Id, out var session)) return;
        if (session.State.TryGetValue("uid", out var value) && value is long uid)
            Players.Unbind(uid, session); // 比对引用，旧断连不会踢掉重连的新连接
        session.Complete();
    }

    void ITransportSink.OnData(IConnection connection, ReadOnlyMemory<byte> data)
    {
        if (_sessions.TryGetValue(connection.Id, out var session)) session.OnData(data);
    }

    private async ValueTask TerminalAsync(Session session, MessageContext ctx, CancellationToken ct)
    {
        if (ctx.ShortCircuited) return;
        ctx.Reply = await Router.DispatchAsync(session, ctx.MsgId, ctx.Message, ct).ConfigureAwait(false);
    }

    private async ValueTask ProcessAsync(Session session, InboundFrame inbound)
    {
        var flags = inbound.Flags;
        try
        {
            if ((flags & FrameFlags.Heartbeat) != 0)
            {
                if (_options.AutoPong)
                    await session.SendFrameAsync(
                        new Frame(FrameFlags.Heartbeat, 0, 0, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
                return;
            }

            if ((flags & FrameFlags.RpcResponse) != 0)
            {
                if ((flags & FrameFlags.Error) != 0)
                    Rpc.TryFail(inbound.RequestId, new RpcRemoteException(Encoding.UTF8.GetString(inbound.Payload)));
                else
                    Rpc.TryComplete(inbound.RequestId, inbound.MsgId, Serializers.Deserialize(inbound.MsgId, inbound.Payload));
                return;
            }

            var message = Serializers.Deserialize(inbound.MsgId, inbound.Payload);
            var ctx = new MessageContext
            {
                MsgId = inbound.MsgId,
                RequestId = inbound.RequestId,
                Flags = flags,
                Message = message,
            };
            await _pipeline.InvokeAsync(session, ctx, CancellationToken.None).ConfigureAwait(false);

            if ((flags & FrameFlags.RpcRequest) == 0) return;

            if (ctx.ShortCircuited || ctx.Reply is null)
                await session.ReplyErrorAsync(inbound.RequestId, ctx.Error ?? "handler 未返回响应").ConfigureAwait(false);
            else
                await session.ReplyAsync(inbound.RequestId, ctx.Reply.Value.MsgId, ctx.Reply.Value.Body)
                    .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Error?.Invoke(ex);
            if ((flags & FrameFlags.RpcRequest) != 0)
                await session.ReplyErrorAsync(inbound.RequestId, ex.Message).ConfigureAwait(false);
        }
    }
}
