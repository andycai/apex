using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace NexTs.Server;

/// <summary>
/// 组装期服务表：生成器产出的注册代码按 handler / 热更模块的**构造参数类型**从这里取依赖。
///
/// 存在的理由是「依赖从哪来」必须有唯一答案。之前 handler 通过 <c>session.Server</c> 现取：
/// 那条路径没有签名，读一遍构造函数看不出它需要什么，删掉一个服务要等第一条消息进来才炸；
/// 而且它把整个宿主塞给了每个 handler —— 能认证、能踢人、能停服。
///
/// 只有泛型入口、只用 <see cref="Type"/> 作键：没有字符串 key，没有反射，没有 <c>Activator</c>，
/// AOT 侧照样能内联。表在 <see cref="ServerHost"/> 构造时填好，之后读多写少，用并发字典免掉锁。
/// </summary>
public sealed class ServerServices
{
    private readonly ConcurrentDictionary<Type, object> _services = new();

    /// <summary>
    /// 登记一个服务。后写覆盖先写：宿主想在自测里换掉某个服务，不必先删。
    /// 只接受引用类型 —— 值类型做服务键意味着每次取都要装箱，也意味着「同一个实例」这件事消失了。
    /// </summary>
    public ServerServices Add<T>(T service) where T : class
    {
        ArgumentNullException.ThrowIfNull(service);
        _services[typeof(T)] = service;
        return this;
    }

    /// <summary>按类型取服务；没登记返回 false。</summary>
    public bool TryGet<T>([NotNullWhen(true)] out T? service) where T : class
    {
        if (_services.TryGetValue(typeof(T), out var instance))
        {
            service = (T)instance;
            return true;
        }
        service = null;
        return false;
    }

    /// <summary>可选依赖（构造参数声明成 <c>T?</c>）：没登记就得到 null。</summary>
    public T? GetOptional<T>() where T : class => TryGet<T>(out var service) ? service : null;

    /// <summary>
    /// 必需依赖（构造参数声明成 <c>T</c>）：没登记直接抛，报错里带类型全名与补救动作。
    /// 抛在组装期而不是第一条消息进来时 —— 后者会变成「服务端能起来、某个玩法一按就 500」。
    /// </summary>
    public T Require<T>() where T : class
        => TryGet<T>(out var service)
            ? service
            : throw new InvalidOperationException(
                $"未注册服务 {typeof(T).FullName}：生成器按构造参数取它，但 ServerServices 里没有。"
                + $"在构造 ServerHost 之后、调用 RegisterGenerated()/LoadModules() 之前执行 "
                + $"server.Services.Add<{typeof(T).Name}>(实例)。");

    /// <summary>已登记的服务数。只用于启动日志与自测核对。</summary>
    public int Count => _services.Count;
}
