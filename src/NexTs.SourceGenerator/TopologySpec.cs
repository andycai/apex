using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace NexTs.SourceGenerator;

/// <summary>kind 的归属：哪台机器的哪个 zone 负责这类 Actor。</summary>
internal sealed class OwnerEntry
{
    public string Kind = "";
    public string Zone = "";
    public string Node = "";
}

/// <summary>
/// 拓扑单一数据源：proto/topology.json。
///
/// 格式刻意选成「一行一个 kind 的归属」的扁平列表，而不是
/// zone → nodes → kinds 的嵌套树：路由要回答的问题只有一个——给定 kind，
/// 谁负责它。嵌套结构除了让 analyzer 里的正则解析变脆（analyzer 不能引
/// System.Text.Json），没有多提供任何信息。
///
/// 每个 `{...}` 块单独取值，所以字段顺序、空格、换行都不影响解析；
/// 唯一的结构约束是「块里不能再嵌块」。
/// </summary>
internal sealed class TopologySpec
{
    public string LocalZone = "";
    public string LocalNode = "";
    public List<OwnerEntry> Owners { get; } = new();
    public bool Found { get; private set; }

    private static readonly Regex IdField = new(@"[\w.-]+", RegexOptions.Compiled);

    private static readonly Regex LocalBlock = new(
        @"""local""\s*:\s*\{([^{}]*)\}", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex AnyBlock = new(@"\{([^{}]*)\}", RegexOptions.Compiled | RegexOptions.Singleline);

    public static TopologySpec Parse(AdditionalText file, List<DiagItem> diags)
    {
        var spec = new TopologySpec { Found = true };
        var text = file.GetText(System.Threading.CancellationToken.None)?.ToString() ?? "";

        var local = LocalBlock.Match(text);
        if (!local.Success)
        {
            diags.Add(new DiagItem(Diag.TopologyInvalid, Location.None,
                "缺少 \"local\": { \"zone\": ..., \"node\": ... }"));
            return spec;
        }
        spec.LocalZone = Field(local.Groups[1].Value, "zone") ?? "";
        spec.LocalNode = Field(local.Groups[1].Value, "node") ?? "";
        if (spec.LocalZone.Length == 0 || spec.LocalNode.Length == 0)
        {
            diags.Add(new DiagItem(Diag.TopologyInvalid, Location.None,
                "local 里的 zone / node 为空"));
            return spec;
        }

        var seen = new Dictionary<string, OwnerEntry>(StringComparer.Ordinal);
        foreach (Match block in AnyBlock.Matches(text))
        {
            var body = block.Groups[1].Value;
            var kind = Field(body, "kind");
            if (kind is null) continue; // local 块与其它非归属块

            var owner = new OwnerEntry
            {
                Kind = kind,
                Zone = Field(body, "zone") ?? "",
                Node = Field(body, "node") ?? "",
            };
            if (owner.Zone.Length == 0 || owner.Node.Length == 0)
            {
                diags.Add(new DiagItem(Diag.TopologyInvalid, Location.None,
                    "kind " + owner.Kind + " 的 zone / node 为空"));
                continue;
            }

            // 同一个 kind 归两个 node 属于静默歧义：路由会按文件里的先后顺序
            // 决定去哪台机器，而看代码的人无从判断哪条生效。
            if (seen.TryGetValue(owner.Kind, out var other))
            {
                diags.Add(new DiagItem(Diag.TopologyInvalid, Location.None,
                    "kind " + owner.Kind + " 同时归属 " + other.Zone + "/" + other.Node +
                    " 与 " + owner.Zone + "/" + owner.Node));
                continue;
            }
            seen[owner.Kind] = owner;
            spec.Owners.Add(owner);
        }

        if (spec.Owners.Count == 0)
        {
            diags.Add(new DiagItem(Diag.TopologyInvalid, Location.None, "没有任何 kind 归属条目"));
            return spec;
        }

        spec.Owners.Sort((a, b) => string.CompareOrdinal(a.Kind, b.Kind));

        bool localZoneKnown = false;
        foreach (var o in spec.Owners)
            if (string.Equals(o.Zone, spec.LocalZone, StringComparison.Ordinal)) localZoneKnown = true;

        if (!localZoneKnown)
            diags.Add(new DiagItem(Diag.TopologyInvalid, Location.None,
                "local.zone=" + spec.LocalZone + " 不在任何归属条目里"));

        return spec;
    }

    /// <summary>取块内某个字符串字段的值；字段不存在返回 null。顺序无关。</summary>
    private static string? Field(string blockBody, string name)
    {
        var m = Regex.Match(blockBody, "\"" + name + "\"\\s*:\\s*\"([^\"]*)\"");
        if (!m.Success) return null;
        var value = m.Groups[1].Value.Trim();
        // kind 要与 ActorId.Kind 逐字相等，其余 id 只要求非空且不含引号
        return IdField.IsMatch(value) && IdField.Match(value).Value == value ? value : null;
    }
}
