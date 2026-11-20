using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexTs.HotReload;
using NexTs.Routing;
using NexTs.Sessions;

namespace NexTs.Demo;

public sealed class LoggingMiddleware : IMessageMiddleware
{
    public async ValueTask InvokeAsync(Session session, MessageContext ctx, MessageDelegate next, CancellationToken ct)
    {
        Console.WriteLine($"[mw] conn={session.Id} msgId=0x{ctx.MsgId:X} reqId={ctx.RequestId}");
        await next(session, ctx, ct).ConfigureAwait(false);
    }
}

public sealed class HotPingHandler : MessageHandlerBase<HotPing>
{
    public override ValueTask<object?> HandleAsync(Session session, HotPing message, CancellationToken ct)
        => ValueTask.FromResult<object?>(new HotPong { Value = message.Value + 1 });
}

/// <summary>
/// 模拟热更 DLL 入口。注意它用 Json 而非 protobuf —— 信封层对序列化零感知，
/// 所以同一张路由表能同时挂 proto 消息和非 proto 消息。
/// </summary>
public sealed class DemoHotModule : IHotReloadModule
{
    public string ModuleId => "demo.battle.v1";

    public void OnLoad(HotReloadContext ctx)
    {
        ctx.Serializers
            .Register<HotPing>(MsgIds.HotPing,
                m => JsonSerializer.SerializeToUtf8Bytes(m),
                p => JsonSerializer.Deserialize<HotPing>(p.Span)!, ModuleId)
            .Register<HotPong>(MsgIds.HotPong,
                m => JsonSerializer.SerializeToUtf8Bytes(m),
                p => JsonSerializer.Deserialize<HotPong>(p.Span)!, ModuleId);
        ctx.Router.Register(MsgIds.HotPing, new HotPingHandler(), MsgIds.HotPong, ModuleId);
        Console.WriteLine("[hot] demo.battle.v1 loaded (Json serializer)");
    }

    public void OnUnload(HotReloadContext ctx) => Console.WriteLine("[hot] demo.battle.v1 unloaded");
}
