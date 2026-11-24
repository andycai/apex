using Microsoft.CodeAnalysis;

namespace NexTs.SourceGenerator;

internal static class Diag
{
    private static readonly DiagnosticDescriptor Make = new(
        "NXT000", "契约文件缺失",
        "未找到 *.proto 与 msg_id.json，请在 csproj 里加 <AdditionalFiles Include=\"...\" />",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor ContractFileMissing = Make;

    internal static readonly DiagnosticDescriptor ProtoMissingKind = new(
        "NXT001", "号表缺 kind 声明",
        "消息 {0} 在号表的 ids 里，但没有 kinds 声明，生成器无法推断路由语义",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor ProtoMissingId = new(
        "NXT002", "proto 消息缺 MsgId",
        "消息 {0} 在 .proto 里存在但 msg_id.json 没有分配编号",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor IdMissingProto = new(
        "NXT003", "MsgId 指向不存在的消息",
        "msg_id.json 的 {0} 在 .proto 里找不到对应 message（非 proto 消息请写进 extra）",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor DuplicateId = new(
        "NXT004", "MsgId 重复",
        "编号 {0} 被 {1} 与 {2} 同时占用",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor MissingResp = new(
        "NXT005", "rpc_req 的响应配对无效",
        "消息 {0} 声明了 rpc_req，但 resp {1} 无效：{2}",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor HandlerUnknownMsgId = new(
        "NXT006", "handler 的 MsgId 未登记",
        "handler {0} 的 MsgId {1} 不在 msg_id.json 里，请先在契约里分配编号",
        "NexTs.Handlers", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor HandlerBadBase = new(
        "NXT007", "handler 必须用泛型基类",
        "handler {0} 未继承 MessageHandlerBase<TReq,TResp>（或旧版 MessageHandlerBase<T>），无法编译期绑定消息类型",
        "NexTs.Handlers", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor HandlerTypeMismatch = new(
        "NXT008", "handler 泛型与契约不符",
        "handler {0} 的 {1} 期望 {2}，实际 {3}（契约由 msg_id.json 的 kinds 推导，不能手改）",
        "NexTs.Handlers", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor DuplicateHandler = new(
        "NXT010", "同一 MsgId 重复注册",
        "MsgId {0} 被 {1} 与 {2} 同时标注，启动期注册表会产生歧义",
        "NexTs.Handlers", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor HandlerNotSealed = new(
        "NXT011", "handler 建议 sealed",
        "handler {0} 未声明 sealed；框架按具体类型生成显式 new，子类不会被注册",
        "NexTs.Handlers", DiagnosticSeverity.Warning, true);

    internal static readonly DiagnosticDescriptor ModuleNoCtor = new(
        "NXT012", "热更模块的构造不可用",
        "热更模块 {0} 的构造无法用于依赖注入：{1}。生成器只按唯一的公开构造产出显式 new",
        "NexTs.HotReload", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor HandlerCtorInvalid = new(
        "NXT021", "handler 的构造不可用",
        "handler {0} 的构造无法用于依赖注入：{1}。生成器只按唯一的公开构造产出显式 new",
        "NexTs.Handlers", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor TopologyInvalid = new(
        "NXT013", "拓扑配置无效",
        "topology.json 解析失败：{0}",
        "NexTs.Topology", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor IdOutOfRange = new(
        "NXT014", "MsgId 不在任何号段内",
        "消息 {0} 的编号 {1} 不属于 msg_id.json 里声明的任何号段",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor RangeOverlap = new(
        "NXT015", "号段重叠",
        "号段 {0} 与 {1} 重叠，同一编号会有两个归属",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor DuplicateMessage = new(
        "NXT016", "message 名重复",
        "message {0} 在多个 .proto 里重复定义（protoc 会拒绝，但报错指向生成物）",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor NamespaceInTable = new(
        "NXT018", "号表不该声明 csharp_namespace",
        "msg_id.json 里写了 csharp_namespace={0}：DTO 的命名空间只由 proto 的 option 决定（protoc 用的就是它），请删掉号表里这份",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor NamespaceMismatch = new(
        "NXT017", "proto 缺 csharp_namespace",
        "{0} 声明了 message 却没有 option csharp_namespace：DTO 的命名空间由 protoc 从它取，缺了就无从引用",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor DtoHasId = new(
        "NXT019", "dto 清单里的消息不该有编号",
        "消息 {0} 同时出现在 ids 与 dto 里：有编号就意味着它会被路由，dto 只用来解释无编号的内嵌结构",
        "NexTs.Contract", DiagnosticSeverity.Error, true);

    internal static readonly DiagnosticDescriptor DtoUnknown = new(
        "NXT020", "dto 清单指向不存在的消息",
        "msg_id.json 的 dto 里写了 {0}，但没有任何 .proto 定义这个 message（笔误的话，内嵌结构会被当成忘编号的路由消息）",
        "NexTs.Contract", DiagnosticSeverity.Error, true);
}
