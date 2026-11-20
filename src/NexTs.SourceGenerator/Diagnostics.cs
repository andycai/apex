using Microsoft.CodeAnalysis;

namespace NexTs.SourceGenerator;

internal static class Diag
{
    private static readonly DiagnosticDescriptor Make = new(
        "LGF000", "契约文件缺失",
        "未找到 messages.proto / msg_ids.json，请在 csproj 里加 <AdditionalFiles Include=\"...\" />",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor ContractFileMissing = Make;

    internal static readonly DiagnosticDescriptor ProtoMissingKind = new(
        "LGF001", "proto 消息缺 @kind 注释",
        "消息 {0} 缺少 @kind 注释，生成器无法推断路由语义",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor ProtoMissingId = new(
        "LGF002", "proto 消息缺 MsgId",
        "消息 {0} 在 .proto 里存在但 msg_ids.json 没有分配编号",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor IdMissingProto = new(
        "LGF003", "MsgId 指向不存在的消息",
        "msg_ids.json 的 {0} 在 messages.proto 里找不到对应 message",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor DuplicateId = new(
        "LGF004", "MsgId 重复",
        "编号 {0} 被 {1} 与 {2} 同时占用",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor MissingResp = new(
        "LGF005", "rpc_req 缺响应配对",
        "消息 {0} 标了 rpc_req 但没有 @resp / @resp 指向不存在的消息 {1}",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor HandlerUnknownMsgId = new(
        "LGF006", "handler 的 MsgId 未登记",
        "handler {0} 的 MsgId {1} 不在 msg_ids.json 里，请先在契约里分配编号",
        "NexTs.Handlers", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor HandlerBadBase = new(
        "LGF007", "handler 必须用泛型基类",
        "handler {0} 未继承 MessageHandlerBase<TReq,TResp>（或旧版 MessageHandlerBase<T>），无法编译期绑定消息类型",
        "NexTs.Handlers", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor HandlerTypeMismatch = new(
        "LGF008", "handler 泛型与契约不符",
        "handler {0} 的 {1} 期望 {2}，实际 {3}（契约由 proto @kind / @resp 推导，不能手改）",
        "NexTs.Handlers", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor HandlerRespMismatch = new(
        "LGF009", "ResponseMsgId 与契约不符",
        "handler {0} 手写 ResponseMsgId={1}，但契约要求 {2}；删掉手写值让生成器自动填",
        "NexTs.Handlers", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor DuplicateHandler = new(
        "LGF010", "同一 MsgId 重复注册",
        "MsgId {0} 被 {1} 与 {2} 同时标注，启动期注册表会产生歧义",
        "NexTs.Handlers", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor HandlerNotSealed = new(
        "LGF011", "handler 建议 sealed",
        "handler {0} 未声明 sealed；框架按具体类型生成显式 new，子类不会被注册",
        "NexTs.Handlers", DiagnosticSeverity.Warning, true);

    internal static readonly DiagnosticDescriptor ModuleNoCtor = new(
        "LGF012", "热更模块缺无参构造",
        "热更模块 {0} 没有可访问的无参构造，生成器无法产出显式 new",
        "NexTs.HotReload", DiagnosticSeverity.Error, true);
}
