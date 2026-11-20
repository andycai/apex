using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexTs.SourceGenerator;

/// <summary>
/// 把「契约 → 常量 / 元数据 / 解析器注册 / handler 注册 / 发送 API / 热更模块」全部搬到编译期。
/// 运行期不再有 Assembly.GetTypes()、Activator.CreateInstance、反射查特性。
/// analyzer 不引用 NexTs.Core：只按名字识别符号，产出纯文本代码。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class NexTsGenerator : IIncrementalGenerator
{
    private const string HandlerAttribute = "NexTs.Routing.MessageHandlerAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var contract = context.AdditionalTextsProvider
            .Collect()
            .Select(static (texts, ct) => ContractSpec.Parse(texts, ct));

        var handlers = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                HandlerAttribute,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, ct) => ReadHandler(ctx, ct))
            .Where(static x => x is not null)
            .Select(static (x, _) => x!)
            .Collect();

        var modules = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is ClassDeclarationSyntax c && c.BaseList is not null,
                transform: static (ctx, ct) => ReadModule(ctx, ct))
            .Where(static x => x is not null)
            .Select(static (x, _) => x!)
            .Collect();

        context.RegisterSourceOutput(
            contract.Combine(handlers).Combine(modules),
            static (spc, source) => Execute(spc, source));
    }

    private static HandlerInfo? ReadHandler(
        GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ctx.TargetSymbol is not INamedTypeSymbol sym) return null;
        if (ctx.Attributes.Length == 0) return null;

        var attr = ctx.Attributes[0];
        var info = new HandlerInfo
        {
            FullName = sym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            IsSealed = sym.IsSealed,
            Location = attr.ApplicationSyntaxReference?.GetSyntax(ct).GetLocation() ?? Location.None,
        };

        if (attr.ConstructorArguments.Length > 0 &&
            attr.ConstructorArguments[0].Value is int msgId)
        {
            info.MsgId = msgId;
        }
        else if (attr.ApplicationSyntaxReference?.GetSyntax(ct) is AttributeSyntax attrSyntax &&
                 attrSyntax.ArgumentList is { Arguments.Count: > 0 } args)
        {
            // [MessageHandler(MsgIds.LoginReq)]：MsgIds 由本生成器产出，生成期语义模型里还不存在这个类型，
            // 构造参数只有 ErrorType、没有常量值。退回语法读常量名，由契约表还原成编号。
            info.MsgNameHint = LastName(args.Arguments[0].Expression);
        }

        foreach (var named in attr.NamedArguments)
        {
            if (named.Key == "ResponseMsgId" && named.Value.Value is int respId)
                info.WrittenRespId = respId;
        }

        // 沿基类链找 MessageHandlerBase<TReq> / MessageHandlerBase<TReq,TResp>
        for (INamedTypeSymbol? b = sym.BaseType; b is not null; b = b.BaseType)
        {
            if (b.Name != "MessageHandlerBase" || b.TypeArguments.Length < 1) continue;
            info.HasBase = true;
            info.ReqType = b.TypeArguments[0].Name;
            if (b.TypeArguments.Length >= 2) info.RespType = b.TypeArguments[1].Name;
            break;
        }
        return info;
    }

    /// <summary>MsgIds.LoginReq / Proto.MsgIds.LoginReq / nameof(MsgIds.LoginReq) -> LoginReq</summary>
    private static string? LastName(ExpressionSyntax? expr) => expr switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        IdentifierNameSyntax id => id.Identifier.ValueText,
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } inv
            when inv.ArgumentList.Arguments.Count == 1 => LastName(inv.ArgumentList.Arguments[0].Expression),
        _ => null,
    };

    private static ModuleInfo? ReadModule(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cds = (ClassDeclarationSyntax)ctx.Node;
        var sym = ctx.SemanticModel.GetDeclaredSymbol(cds, ct) as INamedTypeSymbol;
        if (sym is null || sym.IsAbstract) return null;
        if (!sym.AllInterfaces.Any(i => i.Name == "IHotReloadModule")) return null;

        return new ModuleInfo
        {
            FullName = sym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            HasParameterlessCtor = sym.InstanceConstructors.Any(c =>
                c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public),
            Location = cds.Identifier.GetLocation(),
        };
    }

    private static void Execute(
        SourceProductionContext spc,
        ((ContractSpec, ImmutableArray<HandlerInfo>), ImmutableArray<ModuleInfo>) source)
    {
        var ((contract, handlers), modules) = source;

        if (!contract.FilesFound)
        {
            spc.ReportDiagnostic(Diagnostic.Create(Diag.ContractFileMissing, Location.None));
            return;
        }

        var diags = new List<DiagItem>(contract.Diagnostics);
        CodeEmitter.EmitAll(spc, contract, handlers, modules, diags);

        foreach (var d in diags) spc.ReportDiagnostic(d.ToDiagnostic());
    }
}
