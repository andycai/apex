using Microsoft.CodeAnalysis;

namespace NexTs.SourceGenerator;

/// <summary>
/// 一个构造参数的取用方式。生成器把它翻译成 <c>services.Require&lt;T&gt;()</c> /
/// <c>services.GetOptional&lt;T&gt;()</c>，不再让 handler 从 <c>session.Server</c> 现取。
/// </summary>
internal sealed class CtorParamInfo
{
    /// <summary>全限定类型名（带 global::），直接写进泛型实参。</summary>
    public string TypeName = "";

    /// <summary>参数声明成 <c>T?</c>：可选依赖，没登记就是 null。</summary>
    public bool IsOptional;

    /// <summary>值类型参数不能做服务（ServerServices 只收引用类型）。</summary>
    public bool IsValueType;
}

/// <summary>构造形态：生成器只认「唯一的公开构造」，多个就等于没指定怎么组装。</summary>
internal sealed class CtorInfo
{
    public int PublicCount;
    public bool HasParameterless;
    public readonly System.Collections.Generic.List<CtorParamInfo> Params = new();

    /// <summary>能不能按参数表把它 new 出来。</summary>
    public bool Usable => PublicCount == 1;

    public bool Ambiguous => PublicCount > 1;
}

internal static class CtorReader
{
    /// <summary>
    /// 只允许「装配期就拿得到、且不属于某一条连接」的类型做依赖。
    /// ServerHost / Session / IConnection 是运行期上下文，不是依赖：
    /// 把它们塞进构造参数等于把 session.Server 那条后门换了个门牌重新开出来。
    /// </summary>
    private static readonly string[] Forbidden =
    {
        "global::NexTs.Server.ServerHost",
        "global::NexTs.Sessions.Session",
        "global::NexTs.Sessions.IConnection",
        // 服务表本身也不能当依赖：注入了它，handler 就能在**运行期**任意 Require<T>，
        // 构造签名再次失去意义，等于把服务定位器原样装回来。
        "global::NexTs.Server.ServerServices",
    };

    public static CtorInfo Read(INamedTypeSymbol sym)
    {
        var ctor = new CtorInfo();
        var publicCtors = new System.Collections.Generic.List<IMethodSymbol>();
        foreach (var c in sym.InstanceConstructors)
        {
            if (c.IsStatic || c.DeclaredAccessibility != Accessibility.Public) continue;
            publicCtors.Add(c);
        }
        ctor.PublicCount = publicCtors.Count;
        if (publicCtors.Count != 1) return ctor;

        var only = publicCtors[0];
        ctor.HasParameterless = only.Parameters.Length == 0;
        foreach (var p in only.Parameters)
        {
            var type = p.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            ctor.Params.Add(new CtorParamInfo
            {
                TypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                IsOptional = p.Type.NullableAnnotation == NullableAnnotation.Annotated && p.Type.IsReferenceType,
                IsValueType = p.Type.IsValueType,
            });
        }
        return ctor;
    }

    /// <summary>
    /// 这个构造能不能用来做注入；能返回 null，不能返回给人看的原因。
    /// 报错落在生成期而不是运行期：构造写坏了，编译就该失败。
    /// </summary>
    public static string? Problem(CtorInfo ctor)
    {
        if (ctor.PublicCount == 0) return "没有 public 构造";
        if (ctor.Ambiguous) return $"有 {ctor.PublicCount} 个 public 构造，无法确定按哪个注入（只允许留一个）";
        if (Invalid(ctor) is { } bad) return $"参数 {bad.Param.TypeName} 不能当依赖：{bad.Reason}";
        return null;
    }

    /// <summary>返回第一个不能当依赖的参数；全部合法返回 null。</summary>
    public static (CtorParamInfo Param, string Reason)? Invalid(CtorInfo ctor)
    {
        foreach (var p in ctor.Params)
        {
            if (System.Array.IndexOf(Forbidden, p.TypeName) >= 0)
                return (p, "它是运行期上下文，不是装配期依赖；要这个能力请注入更窄的接口");
            if (p.IsValueType)
                return (p, "ServerServices 只收引用类型：值类型请改成传入持有它的服务");
        }
        return null;
    }

    /// <summary>把参数表翻译成实参列表：<c>services.Require&lt;T&gt;(), services.GetOptional&lt;U&gt;()</c>。</summary>
    public static string Args(CtorInfo ctor, string services)
    {
        if (ctor.Params.Count == 0) return "";
        var args = new System.Collections.Generic.List<string>(ctor.Params.Count);
        foreach (var p in ctor.Params)
        {
            args.Add(p.IsOptional
                ? $"{services}.GetOptional<{p.TypeName}>()"
                : $"{services}.Require<{p.TypeName}>()");
        }
        return string.Join(", ", args);
    }
}
