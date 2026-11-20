using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexTs.Protocol;
using NexTs.Sessions;

namespace NexTs.Routing;

/// <summary>
/// 把「消息 ID」绑到处理器上。MsgId 用 int/常量，不用字符串：省带宽、查表 O(1)。
///
/// 只有 MsgId 一个参数：响应 MsgId 完全由 proto 的 @resp 推导（MsgMeta.ResponseOf）。
/// 以前还能手写 ResponseMsgId / Rpc，两个属性除了让生成器报「你写错了」没有任何作用，
/// 于是被删掉了——手写它现在根本编译不过，比编译期诊断更早拦住。
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class MessageHandlerAttribute : Attribute
{
    public int MsgId { get; }

    public MessageHandlerAttribute(int msgId) => MsgId = msgId;
}

/// <summary>非泛型桥接接口，路由表只认这个。</summary>
public interface IMessageHandler
{
    ValueTask<object?> HandleAsync(Session session, object message, CancellationToken ct);
}

public interface IMessageHandler<in T> : IMessageHandler
{
    ValueTask<object?> HandleAsync(Session session, T message, CancellationToken ct);
}

/// <summary>
/// 不自动回包的 handler 用这个（返回 object? 由业务自己决定）；
/// 需要框架自动封 RpcResponse 的用下面的 <see cref="MessageHandlerBase{TReq,TResp}"/>。
/// </summary>
public abstract class MessageHandlerBase<T> : IMessageHandler<T>
{
    public abstract ValueTask<object?> HandleAsync(Session session, T message, CancellationToken ct);

    ValueTask<object?> IMessageHandler.HandleAsync(Session session, object message, CancellationToken ct)
        => HandleAsync(session, (T)message, ct);
}

/// <summary>
/// 强类型版本：返回类型就是响应类型，配错在编译期就失败。
/// 生成器会校验 TReq/TResp 与 .proto 的 @kind / @resp 是否一致（NXT008）。
/// </summary>
public interface IMessageHandler<in TReq, TResp> : IMessageHandler
{
    ValueTask<TResp> HandleAsync(Session session, TReq message, CancellationToken ct);
}

public abstract class MessageHandlerBase<TReq, TResp> : IMessageHandler<TReq, TResp>
{
    public abstract ValueTask<TResp> HandleAsync(Session session, TReq message, CancellationToken ct);

    async ValueTask<object?> IMessageHandler.HandleAsync(
        Session session, object message, CancellationToken ct)
        => await HandleAsync(session, (TReq)message, ct).ConfigureAwait(false);
}

public readonly record struct RpcReply(int MsgId, object Body);

public sealed class MessageRouter
{
    private sealed class HandlerEntry
    {
        public required IMessageHandler Handler { get; init; }
        public required int ResponseMsgId { get; init; }
        public required string ModuleId { get; init; }
    }

    private readonly Dictionary<int, HandlerEntry> _handlers = new();
    private readonly object _gate = new();

    public void Register(int msgId, IMessageHandler handler, int responseMsgId = 0, string moduleId = "aot")
    {
        lock (_gate)
        {
            _handlers[msgId] = new HandlerEntry
            {
                Handler = handler,
                ResponseMsgId = responseMsgId,
                ModuleId = moduleId,
            };
        }
    }

    /// <summary>热更反注册：按模块批量摘掉旧 handler，旧逻辑不再被命中。</summary>
    public void UnregisterModule(string moduleId)
    {
        lock (_gate)
        {
            var keys = _handlers.Where(kv => kv.Value.ModuleId == moduleId).Select(kv => kv.Key).ToList();
            foreach (var key in keys) _handlers.Remove(key);
        }
    }

    public async ValueTask<RpcReply?> DispatchAsync(
        Session session, int msgId, object message, CancellationToken ct)
    {
        HandlerEntry? entry = null;
        lock (_gate)
        {
            if (_handlers.TryGetValue(msgId, out var found)) entry = found;
        }
        if (entry is null) throw new UnknownMessageException(msgId);

        var result = await entry.Handler.HandleAsync(session, message, ct).ConfigureAwait(false);
        if (entry.ResponseMsgId == 0 || result is null) return null;
        return new RpcReply(entry.ResponseMsgId, result);
    }
}
