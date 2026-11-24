using System.Text.Json;
using NexTs.HotReload;
using NexTs.Routing;
using NexTs.Sessions;
using NexTs.Time;

namespace NexTs.Demo;

public sealed class LoggingMiddleware : IMessageMiddleware
{
    public async ValueTask InvokeAsync(Session session, MessageContext ctx, MessageDelegate next, CancellationToken ct)
    {
        Console.WriteLine($"[mw] conn={session.Id} msgId=0x{ctx.MsgId:X} reqId={ctx.RequestId}");
        await next(session, ctx, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// 演示用的注入服务：证明「依赖真的是注入进来的」而不是 handler 自己 new 的。
/// 它没有任何无参构造可依赖的行为，宿主给的增量会原样出现在回包里。
/// </summary>
public sealed class HotEcho
{
    public HotEcho(int increment) => Increment = increment;

    public int Increment { get; }
}

public sealed class HotPingHandler : MessageHandlerBase<HotPing>
{
    private readonly HotEcho _echo;

    /// <summary>构造参数就是依赖声明：生成器在注册表里按类型从 ServerServices 取它。</summary>
    public HotPingHandler(HotEcho echo) => _echo = echo;

    public override ValueTask<object?> HandleAsync(Session session, HotPing message, CancellationToken ct)
        => ValueTask.FromResult<object?>(new HotPong { Value = message.Value + _echo.Increment });
}

/// <summary>
/// 模拟热更 DLL 入口。注意它用 Json 而非 protobuf —— 信封层对序列化零感知，
/// 所以同一张路由表能同时挂 proto 消息和非 proto 消息。
/// </summary>
public sealed class DemoHotModule : IHotReloadModule
{
    private readonly HotEcho _echo;
    private readonly IClock? _clock;

    /// <summary>
    /// 热更模块的依赖同样走构造注入：<c>HotReloadModules.CreateAll(services)</c> 是生成器产出的
    /// 显式 new 表，模块要什么写在构造参数上，宿主在 LoadModules 之前 Add 进服务表。
    ///
    /// <paramref name="clock"/> 写成可空：这是<b>可选</b>依赖，服务表里没有时得到 null 而不是组装失败。
    /// 仓库里必须至少有一处这样的声明，否则生成器的 <c>GetOptional</c> 分支没人编译、没人跑，
    /// 坏了也要等下一个用到可选依赖的人才发现。
    /// </summary>
    public DemoHotModule(HotEcho echo, IClock? clock)
    {
        _echo = echo;
        _clock = clock;
        LoadedAt = clock?.UtcNow;
    }

    public string ModuleId => "demo.battle.v1";

    /// <summary>可选依赖注入结果：宿主登记了时钟就有值，没登记就是 null。</summary>
    public DateTimeOffset? LoadedAt { get; }

    public void OnLoad(HotReloadContext ctx)
    {
        ctx.Serializers
            .Register<HotPing>(MsgIds.HotPing,
                m => JsonSerializer.SerializeToUtf8Bytes(m, DemoJson.Default.HotPing),
                p => JsonSerializer.Deserialize(p.Span, DemoJson.Default.HotPing)!, ModuleId)
            .Register<HotPong>(MsgIds.HotPong,
                m => JsonSerializer.SerializeToUtf8Bytes(m, DemoJson.Default.HotPong),
                p => JsonSerializer.Deserialize(p.Span, DemoJson.Default.HotPong)!, ModuleId);
        ctx.Router.Register(MsgIds.HotPing, new HotPingHandler(_echo), MsgIds.HotPong, ModuleId);
        Console.WriteLine(_clock is null
            ? "[hot] demo.battle.v1 loaded (Json serializer, 无时钟)"
            : $"[hot] demo.battle.v1 loaded (Json serializer, at {LoadedAt:O})");
    }

    public void OnUnload(HotReloadContext ctx) => Console.WriteLine("[hot] demo.battle.v1 unloaded");
}
