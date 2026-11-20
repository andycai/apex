using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NexTs.Protocol;
using NexTs.Routing;
using NexTs.Server;

namespace NexTs.HotReload;

public sealed class HotReloadContext
{
    public ServerHost Server { get; }
    public MessageRouter Router => Server.Router;
    public SerializerRegistry Serializers => Server.Serializers;
    public List<IMessageMiddleware> Middlewares => Server.Middlewares;

    public HotReloadContext(ServerHost server) => Server = server;
}

/// <summary>
/// 每个热更 DLL 提供一个模块入口：注册 handler / 消息编解码 / 中间件，
/// 卸载时把本模块的东西全部摘干净，再加载新版本。
/// </summary>
public interface IHotReloadModule
{
    string ModuleId { get; }
    void OnLoad(HotReloadContext ctx);
    void OnUnload(HotReloadContext ctx);
}

public sealed class HotReloadHost
{
    private readonly ServerHost _server;
    private readonly HotReloadContext _ctx;
    private readonly Dictionary<string, IHotReloadModule> _modules = new();

    public HotReloadHost(ServerHost server)
    {
        _server = server;
        _ctx = new HotReloadContext(server);
    }

    /// <summary>
    /// v3 主路径：接收编译期生成好的模块实例（HotReloadModules.CreateAll()），零反射。
    /// HybridCLR 下 DLL 的加载动作仍留在 AOT 主工程（LoadMetadataForAOTAssembly / Assembly.Load），
    /// 加载完把实例列表交给这里即可。
    ///
    /// 注意：HybridCLR 不能真正卸载程序集，所以「热更」= 反注册旧 handler + 注册新版本，
    /// 旧逻辑不再被路由命中即可；proto 契约只增字段、不改字段编号，避免新旧消息类型冲突。
    /// </summary>
    public void LoadModules(IEnumerable<IHotReloadModule> modules, string? moduleIdOverride = null)
    {
        foreach (var module in modules)
        {
            var id = moduleIdOverride ?? module.ModuleId;
            if (_modules.TryGetValue(id, out var old))
            {
                old.OnUnload(_ctx);
                _server.Router.UnregisterModule(id);
                _server.Serializers.UnregisterModule(id);
                _modules.Remove(id);
            }

            module.OnLoad(_ctx);
            _modules[id] = module;
        }
        _server.RebuildPipeline();
    }

    /// <summary>兼容入口：动态装载第三方 DLL 时才用；AOT 主路径请走 LoadModules。</summary>
    [Obsolete("改用 LoadModules(HotReloadModules.CreateAll())；反射扫描在 Native AOT / 裁剪环境不可靠。")]
    public void LoadFrom(Assembly assembly, string? moduleIdOverride = null)
    {
        var modules = assembly.GetTypes()
            .Where(t => typeof(IHotReloadModule).IsAssignableFrom(t)
                        && !t.IsAbstract
                        && t.GetConstructor(Type.EmptyTypes) != null)
            .Select(t => (IHotReloadModule)Activator.CreateInstance(t)!)
            .ToList();
        LoadModules(modules, moduleIdOverride);
    }

    public void Unload(string moduleId)
    {
        if (!_modules.TryGetValue(moduleId, out var module)) return;
        module.OnUnload(_ctx);
        _server.Router.UnregisterModule(moduleId);
        _server.Serializers.UnregisterModule(moduleId);
        _modules.Remove(moduleId);
        _server.RebuildPipeline();
    }
}
