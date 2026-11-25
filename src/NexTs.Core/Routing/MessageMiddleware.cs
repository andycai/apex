using NexTs.Protocol;
using NexTs.Sessions;

namespace NexTs.Routing;

/// <summary>横切上下文：鉴权、限流、日志、埋点都在这里拿数据。</summary>
public sealed class MessageContext
{
    public int MsgId { get; init; }
    public int RequestId { get; init; }
    public FrameFlags Flags { get; init; }
    public object Message { get; init; } = null!;

    /// <summary>中间件之间传递数据（如 uid、traceId）。惰性创建：绝大多数消息一条都不用，
    /// 而随构造无条件 new 一个空字典等于每帧白付 80B。</summary>
    public IDictionary<string, object?> Items => _items ??= new Dictionary<string, object?>();

    private Dictionary<string, object?>? _items;

    /// <summary>置 true 可短路，不再调用 handler；RpcRequest 会收到 Error 响应。</summary>
    public bool ShortCircuited { get; set; }
    public string? Error { get; set; }

    /// <summary>短路的错误码（见 <see cref="ErrorCodes"/>）。置 0 按 Internal 处理。</summary>
    public int ErrorCode { get; set; }

    /// <summary>由 terminal 写入：handler 的自动回包。</summary>
    public RpcReply? Reply { get; set; }
}

public delegate ValueTask MessageDelegate(Session session, MessageContext ctx, CancellationToken ct);

public interface IMessageMiddleware
{
    ValueTask InvokeAsync(Session session, MessageContext ctx, MessageDelegate next, CancellationToken ct);
}

/// <summary>
/// 启动期把中间件数组压成一条委托链：运行期没有数组遍历、没有反射、没有类型查找。
/// 注意这里只承诺「不查表」——每帧仍然会 new 一个 <see cref="MessageContext"/>
/// （它的 <see cref="MessageContext.Items"/> 已改为惰性创建，不用就不分配），
/// 解码本身也分配字节数组。要真做到零分配是另一件事，
/// 别把这句话当成性能结论去引用。
/// </summary>
public sealed class MiddlewarePipeline
{
    private readonly MessageDelegate _entry;

    public MiddlewarePipeline(IReadOnlyList<IMessageMiddleware> middlewares, MessageDelegate terminal)
    {
        MessageDelegate next = terminal;
        for (int i = middlewares.Count - 1; i >= 0; i--)
        {
            var mw = middlewares[i];
            var downstream = next;
            next = (s, c, ct) => mw.InvokeAsync(s, c, downstream, ct);
        }
        _entry = next;
    }

    public ValueTask InvokeAsync(Session session, MessageContext ctx, CancellationToken ct)
        => _entry(session, ctx, ct);
}
