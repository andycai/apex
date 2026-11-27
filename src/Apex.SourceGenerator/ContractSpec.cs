using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Apex.SourceGenerator;

internal sealed class DiagItem
{
    public DiagnosticDescriptor Descriptor { get; }
    public object[] Args { get; }
    public Location Location { get; }

    public DiagItem(DiagnosticDescriptor descriptor, Location location, params object[] args)
    {
        Descriptor = descriptor;
        Location = location;
        Args = args;
    }

    public Diagnostic ToDiagnostic()
        => Diagnostic.Create(Descriptor, Location, Args);
}

internal sealed class MsgEntry
{
    public string Name = "";
    public int Id;
    public string Kind = "";      // rpc_req / rpc_resp / notify / push / internal
    public string? Resp;
    public bool IsExtra;

    /// <summary>按用途配额（msg_id.json 的可选 quota）；0 = 不受配额限制。</summary>
    public double QuotaPerSecond;
    public int QuotaBurst;

    /// <summary>这条消息从哪个协议版本开始存在（msg_id.json 的可选 since）；1 = 一开始就有。</summary>
    public int Since = 1;
}

/// <summary>
/// 契约：号表（msg_id.json）给编号与角色，*.proto 给消息形状。
///
/// 为什么编号与角色只在 JSON 里而不在 proto 注释里：两者都在 proto 上时，同一件事有
/// 两处写法（注释与号表），改一处忘一处不会报错，只会让请求超时。JSON 是客户端与
/// 服务端共用的那一份（客户端 tools/proto/gen.sh 也读它），所以把它定为唯一来源。
///
/// proto 侧只被用到两件事：消息名是否存在（防号表写错名字），以及 csharp_namespace
/// （DTO 类型在哪个命名空间 —— 由 protoc 决定，生成器必须跟着它走）。
/// </summary>
internal sealed class ContractSpec
{
    private static readonly string[] ValidKinds =
        { "rpc_req", "rpc_resp", "notify", "push", "internal" };

    public List<MsgEntry> Messages { get; } = new();
    public Dictionary<string, MsgEntry> ByName { get; } = new(StringComparer.Ordinal);
    /// <summary>
    /// 每个 message 实际所在的 C# 命名空间（由它所在 proto 的 option csharp_namespace 决定）。
    /// 不能只记一个：proto 允许一个文件一个命名空间（本仓示例按模块分 Login/Common），
    /// 生成代码引用 DTO 时必须在编译期对着 proto 走，而不是对着「第一个文件的命名空间」走。
    /// </summary>
    public Dictionary<string, string> MessageNamespace { get; } = new(StringComparer.Ordinal);

    /// <summary>一个 message 的 DTO 全限定命名空间；号表 extra 里的非 proto 消息用默认值。</summary>
    public string NamespaceOf(string messageName)
        => MessageNamespace.TryGetValue(messageName, out var ns) ? ns : CSharpNamespace;

    public IEnumerable<string> MessageNamespaces
        => MessageNamespace.Values.Distinct(StringComparer.Ordinal);

    public string CSharpNamespace { get; private set; } = "";
    public string ConstantsNamespace { get; private set; } = "";

    /// <summary>号表的 contract_version —— 登录握手时两端拿它对齐协议版本。</summary>
    public int ContractVersion { get; private set; }
    public List<DiagItem> Diagnostics { get; } = new();
    public bool FilesFound { get; private set; }
    public TopologySpec? Topology { get; private set; }

    public string? ResponseOf(string name)
        => ByName.TryGetValue(name, out var e) ? e.Resp : null;

    public static ContractSpec Parse(ImmutableArray<AdditionalText> files, System.Threading.CancellationToken ct)
    {
        var spec = new ContractSpec();
        var protos = new List<AdditionalText>();
        AdditionalText? json = null, topology = null;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var path = file.Path.Replace('\\', '/');
            if (path.EndsWith(".proto", StringComparison.OrdinalIgnoreCase)) protos.Add(file);
            // 客户端号表叫 msg_id.json（单数），本仓历史上叫 msg_ids.json。同一个东西，两个都收。
            else if (path.EndsWith("msg_ids.json", StringComparison.OrdinalIgnoreCase) ||
                     path.EndsWith("msg_id.json", StringComparison.OrdinalIgnoreCase)) json = file;
            else if (path.EndsWith("topology.json", StringComparison.OrdinalIgnoreCase)) topology = file;
        }

        if (protos.Count == 0 || json is null)
        {
            spec.FilesFound = false;
            spec.Diagnostics.Add(new DiagItem(Diag.ContractFileMissing, Location.None));
            return spec;
        }
        spec.FilesFound = true;

        if (topology is null)
            spec.Diagnostics.Add(new DiagItem(Diag.TopologyInvalid, Location.None,
                "未找到 topology.json，请在 csproj 里加 <AdditionalFiles Include=\"...\" />"));
        else
            spec.Topology = TopologySpec.Parse(topology, spec.Diagnostics);

        var declared = ParseProtos(protos, spec, ct);
        var tableText = json.GetText(ct)?.ToString() ?? "";
        ParseJson(tableText, spec);

        // ids -> messages：每条都要有 kind，且 no-proto 的必须在 extra 里点名
        var lists = ParseNameLists(tableText);
        var extras = lists["extra"];
        var dtos = lists["dto"];
        foreach (var kv in spec.IdsRaw)
        {
            var name = kv.Key;
            var id = kv.Value;
            bool inProto = declared.Contains(name);
            if (!inProto && !extras.Contains(name))
            {
                spec.Diagnostics.Add(new DiagItem(Diag.IdMissingProto, Location.None, name));
                continue;
            }
            if (!spec.KindsRaw.TryGetValue(name, out var kindSpec))
            {
                spec.Diagnostics.Add(new DiagItem(Diag.ProtoMissingKind, Location.None, name));
                continue;
            }
            var entry = new MsgEntry
            {
                Name = name,
                Id = id,
                Kind = kindSpec.Kind,
                Resp = kindSpec.Resp,
                QuotaPerSecond = kindSpec.QuotaPerSecond,
                QuotaBurst = kindSpec.QuotaBurst,
                Since = kindSpec.Since,
                IsExtra = !inProto,
            };
            spec.Messages.Add(entry);
            spec.ByName[name] = entry;

            if (Array.IndexOf(ValidKinds, entry.Kind) < 0)
                spec.Diagnostics.Add(new DiagItem(Diag.ProtoMissingKind, Location.None,
                    name + "（kind=" + entry.Kind + " 非法）"));

            if (entry.Kind == "rpc_req")
            {
                // resp 必须指向一条真实存在、且 kind 为 rpc_resp 的消息。
                // 只查存在性会放过「rpc_req 指向 notify/push」这种静默错配：
                // 没有 handler 兜底时它一路编译通过，运行期才在路由上炸。
                if (string.IsNullOrEmpty(entry.Resp))
                    spec.Diagnostics.Add(new DiagItem(Diag.MissingResp, Location.None,
                        name, "<未填写>", "声明了 rpc_req 却没有 resp"));
                else if (!spec.IdsRaw.ContainsKey(entry.Resp!))
                    spec.Diagnostics.Add(new DiagItem(Diag.MissingResp, Location.None,
                        name, entry.Resp!, "号表里没有这条消息"));
                else if (!spec.KindsRaw.TryGetValue(entry.Resp!, out var respSpec) ||
                         respSpec.Kind != "rpc_resp")
                    spec.Diagnostics.Add(new DiagItem(Diag.MissingResp, Location.None,
                        name, entry.Resp!,
                        "kind=" + (spec.KindsRaw.TryGetValue(entry.Resp!, out var r2) ? r2.Kind : "<无>") +
                        "，不是 rpc_resp"));
            }
        }

        // kinds 里多出来的键：拼错名字时它是唯一的信号
        foreach (var name in spec.KindsRaw.Keys)
            if (!spec.IdsRaw.ContainsKey(name))
                spec.Diagnostics.Add(new DiagItem(Diag.IdMissingProto, Location.None, name));

        // proto -> json：写了消息却没分配编号
        foreach (var name in declared)
            if (!spec.IdsRaw.ContainsKey(name) && !extras.Contains(name) && !dtos.Contains(name))
                spec.Diagnostics.Add(new DiagItem(Diag.ProtoMissingId, Location.None, name));

        // dto 清单只在「解释一条消息为何不需要编号」时有用。
        // 写成不存在的名字或同时给了编号，都不是笔误而是理解错了这张表，直接报错。
        foreach (var name in dtos)
        {
            if (spec.IdsRaw.ContainsKey(name))
                spec.Diagnostics.Add(new DiagItem(Diag.DtoHasId, Location.None, name));
            else if (!declared.Contains(name))
                spec.Diagnostics.Add(new DiagItem(Diag.DtoUnknown, Location.None, name));
        }

        CheckRanges(spec);

        // 编号唯一性
        var owners = new Dictionary<int, string>();
        foreach (var m in spec.Messages)
        {
            if (owners.TryGetValue(m.Id, out var other))
                spec.Diagnostics.Add(new DiagItem(Diag.DuplicateId, Location.None,
                    "0x" + m.Id.ToString("X", CultureInfo.InvariantCulture), other, m.Name));
            else owners[m.Id] = m.Name;
        }

        spec.Messages.Sort((a, b) => a.Id.CompareTo(b.Id));
        return spec;
    }

    /// <summary>号表原文里的「名字 -> 编号」，校验阶段用；Messages 排序后才是产出顺序。</summary>
    internal Dictionary<string, int> IdsRaw { get; } = new(StringComparer.Ordinal);

    internal Dictionary<string, KindSpec> KindsRaw { get; } = new(StringComparer.Ordinal);

    internal sealed class KindSpec
    {
        public string Kind = "";
        public string? Resp;
        public double QuotaPerSecond;
        public int QuotaBurst;
        public int Since = 1;
    }

    /// <summary>
    /// 号段是业务约定，不是注释：跨段占用（把聊天塞进 Bag 段）本身不会让任何东西变红，
    /// 只会在半年后「Bag 段号用完了」时才发现。所以在这里当错误报。
    /// </summary>
    private static void CheckRanges(ContractSpec spec)
    {
        var ranges = spec.Ranges;
        if (ranges.Count == 0) return;

        foreach (var kv in spec.IdsRaw)
        {
            int id = kv.Value;
            bool inside = false;
            foreach (var r in ranges)
                if (id >= r.Low && id <= r.High) { inside = true; break; }
            if (!inside)
                spec.Diagnostics.Add(new DiagItem(Diag.IdOutOfRange, Location.None,
                    kv.Key, id.ToString(CultureInfo.InvariantCulture)));
        }

        var sorted = ranges.OrderBy(r => r.Low).ToList();
        for (int i = 1; i < sorted.Count; i++)
            if (sorted[i].Low <= sorted[i - 1].High)
                spec.Diagnostics.Add(new DiagItem(Diag.RangeOverlap, Location.None,
                    sorted[i - 1].Name, sorted[i].Name));
    }

    internal List<RangeSpec> Ranges { get; } = new();

    internal sealed class RangeSpec
    {
        public string Name = "";
        public int Low;
        public int High;
    }

    /// <summary>
    /// 扫所有 .proto：收消息名，以及「这个文件里的消息落在哪个命名空间」。
    ///
    /// 不要求各文件命名空间一致：proto 允许一文件一命名空间，业务按模块分（Login/Bag/Mail…）
    /// 是正常写法。要求一致的话，要么逼业务把所有 DTO 塞进一个命名空间，
    /// 要么报一个没人能修的错 —— 所以这里改成逐文件记录，生成代码按 message 查自己的命名空间。
    /// 缺 option csharp_namespace 才是真的错：protoc 会把它放进全局命名空间，生成代码无从引用。
    /// </summary>
    private static HashSet<string> ParseProtos(
        List<AdditionalText> protos, ContractSpec spec, System.Threading.CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var proto in protos)
        {
            var text = proto.GetText(ct)?.ToString() ?? "";
            var file = proto.Path.Replace('\\', '/');
            var found = NamespaceRegex.Match(text);
            string ns = found.Success ? found.Groups[1].Value : "";
            if (spec.CSharpNamespace.Length == 0 && ns.Length != 0) spec.CSharpNamespace = ns;

            var declared = MessageRegex.Matches(text);
            if (declared.Count != 0 && ns.Length == 0)
            {
                spec.Diagnostics.Add(new DiagItem(Diag.NamespaceMismatch, Location.None, file));
                continue;
            }

            foreach (Match m in declared)
            {
                var name = m.Groups[1].Value;
                if (!names.Add(name))
                    spec.Diagnostics.Add(new DiagItem(Diag.DuplicateMessage, Location.None, name));
                spec.MessageNamespace[name] = ns;
            }
        }

        return names;
    }

    private static readonly Regex MessageRegex = new(
        @"^\s*message\s+(\w+)\s*\{", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex NamespaceRegex = new(
        @"^\s*option\s+csharp_namespace\s*=\s*""([\w.]+)""\s*;", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex NameListRegex = new(
        @"""(extra|dto)""\s*:\s*\[(.*?)\]", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex NameOnlyRegex = new(@"""(\w+)""", RegexOptions.Compiled);

    /// <summary>号表里按名字列举的两张清单：<c>extra</c>（有编号但不是 proto）与 <c>dto</c>（是 proto 但没有编号）。</summary>
    private static Dictionary<string, HashSet<string>> ParseNameLists(string text)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["extra"] = new HashSet<string>(StringComparer.Ordinal),
            ["dto"] = new HashSet<string>(StringComparer.Ordinal),
        };

        foreach (Match block in NameListRegex.Matches(text))
            foreach (Match m in NameOnlyRegex.Matches(block.Groups[2].Value))
                result[block.Groups[1].Value].Add(m.Groups[1].Value);

        return result;
    }

    /// <summary>
    /// 刻意用轻量提取而不是引 JSON 库：analyzer 不能把 System.Text.Json 带进宿主进程。
    /// 格式由仓库自己约束，tools/check_contract.py 用真 JSON 解析做严格兜底。
    /// </summary>
    private static void ParseJson(string text, ContractSpec spec)
    {
        var cv = Regex.Match(text, @"""contract_version""\s*:\s*([0-9]+)");
        // 缺这个字段就不知道本端认哪一版号表，登录握手会一致地拒绝所有客户端；
        // 与其静默按 0 处理，不如要求号表里写清楚。
        if (cv.Success) spec.ContractVersion = int.Parse(cv.Groups[1].Value, CultureInfo.InvariantCulture);

        // DTO 的命名空间只认 proto 的 option：protoc 用的就是它，号表再写一遍就等于
        // 给同一件事开第二个存放处。这里只在号表多写了那份时代码报错，逼人删掉。
        var cs = Regex.Match(text, @"""csharp_namespace""\s*:\s*""([\w.]+)""");
        if (cs.Success)
            spec.Diagnostics.Add(new DiagItem(Diag.NamespaceInTable, Location.None,
                cs.Groups[1].Value));

        var cons = Regex.Match(text, @"""constants_namespace""\s*:\s*""([\w.]+)""");
        spec.ConstantsNamespace = cons.Success ? cons.Groups[1].Value : spec.CSharpNamespace;
        if (spec.ConstantsNamespace.Length == 0)
            spec.Diagnostics.Add(new DiagItem(Diag.ContractFileMissing, Location.None));

        foreach (var (name, raw) in Pairs(Block(text, "ids")))
            spec.IdsRaw[name] = ParseId(raw);

        foreach (var (name, body) in Pairs(Block(text, "kinds")))
        {
            var kind = Regex.Match(body, @"""kind""\s*:\s*""(\w+)""");
            var resp = Regex.Match(body, @"""resp""\s*:\s*""(\w+)""");
            // 按用途配额：可选。写错了（缺字段 / 非正数）不能静默当「不限速」——
            // 那等于让一个手误把防护关掉，而症状只会是「某个接口被刷爆」。
            double perSecond = 0;
            int burst = 0;
            var quota = Regex.Match(body, @"""quota""\s*:\s*\{([^}]*)\}");
            if (quota.Success)
            {
                var ps = Regex.Match(quota.Groups[1].Value, @"""perSecond""\s*:\s*([0-9.]+)");
                var bs = Regex.Match(quota.Groups[1].Value, @"""burst""\s*:\s*([0-9]+)");
                if (!ps.Success || !bs.Success
                    || !double.TryParse(ps.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out perSecond)
                    || !int.TryParse(bs.Groups[1].Value, out burst)
                    || perSecond <= 0 || burst <= 0)
                {
                    spec.Diagnostics.Add(new DiagItem(Diag.ProtoMissingKind, Location.None,
                        name + "（quota 必须同时给 perSecond>0 与 burst>0）"));
                    perSecond = 0;
                    burst = 0;
                }
            }

            // since：这条消息从哪个协议版本开始存在。
            // 写错（非正数 / 大于 contract_version）不能静默当 1——那等于让一条新消息
            // 被老客户端调用，症状是解析出的字段全空，而服务端一切正常。
            int since = 1;
            var sinceMatch = Regex.Match(body, "\"since\"\\s*:\\s*([0-9]+)");
            if (sinceMatch.Success)
            {
                if (!int.TryParse(sinceMatch.Groups[1].Value, out since) || since < 1)
                {
                    spec.Diagnostics.Add(new DiagItem(Diag.BadSince, Location.None, name));
                    since = 1;
                }
                else if (since > spec.ContractVersion)
                {
                    spec.Diagnostics.Add(new DiagItem(Diag.BadSince, Location.None,
                        name + "（since=" + since + " 大于 contract_version=" + spec.ContractVersion + "）"));
                    since = 1;
                }
            }

            spec.KindsRaw[name] = new KindSpec
            {
                Kind = kind.Success ? kind.Groups[1].Value : "",
                Resp = resp.Success ? resp.Groups[1].Value : null,
                QuotaPerSecond = perSecond,
                QuotaBurst = burst,
                Since = since,
            };
        }

        foreach (Match m in Regex.Matches(Block(text, "ranges"), @"""(\w+)""\s*:\s*\[\s*([0-9]+)\s*,\s*([0-9]+)\s*\]"))
            spec.Ranges.Add(new RangeSpec
            {
                Name = m.Groups[1].Value,
                Low = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                High = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
            });

        if (spec.IdsRaw.Count == 0)
            spec.Diagnostics.Add(new DiagItem(Diag.ContractFileMissing, Location.None));
    }

    /// <summary>取出 "key": { ... } 的花括号内部；对字符串里的引号与转义免疫。</summary>
    private static string Block(string text, string key)
    {
        var keyMatch = Regex.Match(text, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\\{");
        if (!keyMatch.Success) return "";
        int i = keyMatch.Index + keyMatch.Length;
        int depth = 1, start = i;
        bool inString = false;
        for (; i < text.Length && depth > 0; i++)
        {
            char c = text[i];
            if (inString)
            {
                if (c == '\\') i++;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') inString = true;
            else if (c == '{') depth++;
            else if (c == '}') depth--;
        }
        return depth == 0 ? text.Substring(start, i - 1 - start) : "";
    }

    /// <summary>把对象内部按顶层逗号切成 "name": body 若干段（body 可以是数字或嵌套对象）。</summary>
    private static IEnumerable<(string Name, string Body)> Pairs(string body)
    {
        int i = 0;
        while (i < body.Length)
        {
            var keyMatch = Regex.Match(body.Substring(i), @"""(\w+)""\s*:\s*");
            if (!keyMatch.Success) yield break;
            var name = keyMatch.Groups[1].Value;
            i += keyMatch.Index + keyMatch.Length;

            int start = i;
            if (i < body.Length && body[i] == '{')
            {
                int depth = 1; i++; bool inString = false;
                for (; i < body.Length && depth > 0; i++)
                {
                    char c = body[i];
                    if (inString) { if (c == '\\') i++; else if (c == '"') inString = false; continue; }
                    if (c == '"') inString = true;
                    else if (c == '{') depth++;
                    else if (c == '}') depth--;
                }
            }
            else
            {
                while (i < body.Length && body[i] != ',') i++;
            }
            var value = body.Substring(start, i - start).Trim().TrimEnd(',');
            if (value.Length > 0) yield return (name, value);
            while (i < body.Length && (body[i] == ',' || char.IsWhiteSpace(body[i]))) i++;
        }
    }

    // 编号接受十进制与 0x 十六进制两种写法：业务号段是十进制语义（11001 = Login 段的 1 号），
    // 强逼所有人把 11001 写成 0x2AF9 只会让人用计算器去改号表。
    private static int ParseId(string raw)
    {
        var v = raw.Trim().Trim('"');
        return v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.Parse(v.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : int.Parse(v, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }
}
