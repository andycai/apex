using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NexTs.Protocol;
using NexTs.Sessions;

namespace NexTs.Routing;

/// <summary>
/// 把「消息 ID」绑到处理器上。MsgId 用 int/常量，不用字符串：省带宽、查表 O(1)。
/// ResponseMsgId != 0 时，handler 的返回值会被框架自动封成 RpcResponse。
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class MessageHandlerAttribute : Attribute
{
    public int MsgId { get; }
    public int ResponseMsgId { get; set; } // 0 = 不自动回包（自行 session.NotifyAsync / ReplyAsync）
    public bool Rpc { get; set; }          // 仅作文档/生成期校验用，框架按帧 Flags 判断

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

/// <summary>写业务 handler 时继承它，泛型强转由基类完成（旧版，返回 object?）。</summary>
public abstract class MessageHandlerBase<T> : IMessageHandler<T>
{
    public abstract ValueTask<object?> HandleAsync(Session session, T message, CancellationToken ct);

    ValueTask<object?> IMessageHandler.HandleAsync(Session session, object message, CancellationToken ct)
        => HandleAsync(session, (T)message, ct);
}

/// <summary>
/// 强类型版本：返回类型就是响应类型，配错在编译期就失败。
/// 生成器会校验 TReq/TResp 与 .proto 的 @kind / @resp 是否一致（LGF008）。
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
    private readonly Func<Type, object> _factory;

    /// <param name="factory">不引入 DI 包，默认无参构造；接了容器后传 t => sp.GetRequiredService(t)。</param>
    public MessageRouter(Func<Type, object>? factory = null)
        => _factory = factory ?? (t => Activator.CreateInstance(t)!);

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

    /// <summary>
    /// 兼容接口：仍可用，但 v3 推荐 Router.RegisterGenerated()（编译期显式表）。
    /// 反射只在「确实需要动态装载第三方程序集」时用；AOT / HybridCLR 主路径请走生成表。
    /// </summary>
    [Obsolete("改用生成器产出的 RegisterGenerated()；反射扫描在 Native AOT / 裁剪环境不可靠。")]
    public void RegisterFromAssembly(Assembly assembly, string moduleId = "aot")
    {
        foreach (var type in assembly.GetTypes())
        {
            var attr = type.GetCustomAttribute<MessageHandlerAttribute>();
            if (attr is null) continue;
            if (type.IsAbstract || !typeof(IMessageHandler).IsAssignableFrom(type))
                throw new InvalidOperationException($"{type.FullName} 标注了 MessageHandler 但未实现 IMessageHandler");
            Register(attr.MsgId, (IMessageHandler)_factory(type), attr.ResponseMsgId, moduleId);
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
