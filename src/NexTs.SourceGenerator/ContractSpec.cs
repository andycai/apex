using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace NexTs.SourceGenerator;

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
}

internal sealed class ContractSpec
{
    private static readonly string[] ValidKinds =
        { "rpc_req", "rpc_resp", "notify", "push", "internal" };

    public List<MsgEntry> Messages { get; } = new();
    public Dictionary<string, MsgEntry> ByName { get; } = new(StringComparer.Ordinal);
    public string CSharpNamespace { get; private set; } = "NexTs.Demo.Proto";
    public string ConstantsNamespace { get; private set; } = "NexTs.Demo";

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
        AdditionalText? proto = null, json = null, topology = null;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var path = file.Path.Replace('\\', '/');
            if (path.EndsWith("messages.proto", StringComparison.OrdinalIgnoreCase)) proto = file;
            else if (path.EndsWith("msg_ids.json", StringComparison.OrdinalIgnoreCase)) json = file;
            else if (path.EndsWith("topology.json", StringComparison.OrdinalIgnoreCase)) topology = file;
        }

        if (proto is null || json is null)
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

        var protoKinds = ParseProto(proto.GetText(ct)?.ToString() ?? "", spec.Diagnostics);
        var idEntries = ParseJson(json.GetText(ct)?.ToString() ?? "", spec);

        // proto -> json：每条 message 都要有编号
        foreach (var kv in protoKinds)
        {
            if (!idEntries.TryGetValue(kv.Key, out var entry))
            {
                spec.Diagnostics.Add(new DiagItem(Diag.ProtoMissingId, Location.None, kv.Key));
                continue;
            }
            entry.Kind = kv.Value.Kind;
            entry.Resp = kv.Value.Resp;
            entry.IsExtra = false;
            spec.Messages.Add(entry);
            spec.ByName[entry.Name] = entry;

            if (Array.IndexOf(ValidKinds, kv.Value.Kind) < 0)
                spec.Diagnostics.Add(new DiagItem(Diag.ProtoMissingKind, Location.None,
                    kv.Key + "（@kind=" + kv.Value.Kind + " 非法）"));

            if (kv.Value.Kind == "rpc_req")
            {
                var resp = kv.Value.Resp;
                // @resp 必须指向一条真实存在、且 @kind 为 rpc_resp 的消息。
                // 只查存在性会放过「rpc_req 指向 notify/push」这种静默错配：
                // 没有 handler 兜底时它一路编译通过，运行期才在路由上炸。
                if (string.IsNullOrEmpty(resp))
                    spec.Diagnostics.Add(new DiagItem(Diag.MissingResp, Location.None,
                        kv.Key, "<未填写>", "标了 rpc_req 却没写 @resp"));
                else if (!protoKinds.TryGetValue(resp!, out var respProto))
                    spec.Diagnostics.Add(new DiagItem(Diag.MissingResp, Location.None,
                        kv.Key, resp!, "proto 里没有这条 message"));
                else if (respProto.Kind != "rpc_resp")
                    spec.Diagnostics.Add(new DiagItem(Diag.MissingResp, Location.None,
                        kv.Key, resp!, "@kind=" + respProto.Kind + "，不是 rpc_resp"));
            }
        }

        // json -> proto：proto_messages 里不能凭空多出消息；extra_ids 允许
        foreach (var kv in idEntries)
        {
            if (!kv.Value.IsExtra) continue;
            if (protoKinds.ContainsKey(kv.Key)) continue;
            spec.Messages.Add(kv.Value);
            spec.ByName[kv.Value.Name] = kv.Value;
        }
        foreach (var kv in idEntries)
        {
            if (kv.Value.IsExtra || protoKinds.ContainsKey(kv.Key)) continue;
            spec.Diagnostics.Add(new DiagItem(Diag.IdMissingProto, Location.None, kv.Key));
        }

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

    private sealed class ProtoMeta
    {
        public string Kind = "";
        public string? Resp;
    }

    private static Dictionary<string, ProtoMeta> ParseProto(string text, List<DiagItem> diags)
    {
        var result = new Dictionary<string, ProtoMeta>(StringComparer.Ordinal);
        string? pendingKind = null, pendingResp = null;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("//", StringComparison.Ordinal))
            {
                int k = line.IndexOf("@kind", StringComparison.Ordinal);
                if (k >= 0) pendingKind = NextToken(line, k + 5);
                int r = line.IndexOf("@resp", StringComparison.Ordinal);
                if (r >= 0) pendingResp = NextToken(line, r + 5);
                continue;
            }

            var match = Regex.Match(line, @"^message\s+(\w+)\s*\{");
            if (!match.Success) continue;

            string name = match.Groups[1].Value;
            if (pendingKind is null)
            {
                diags.Add(new DiagItem(Diag.ProtoMissingKind, Location.None, name));
                pendingResp = null;
                continue;
            }
            result[name] = new ProtoMeta { Kind = pendingKind, Resp = pendingResp };
            pendingKind = null;
            pendingResp = null;
        }
        return result;
    }

    private static string NextToken(string line, int from)
    {
        int i = from;
        while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        int start = i;
        while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_')) i++;
        return line.Substring(start, i - start);
    }

    // 编号接受十进制与 0x 十六进制两种写法：业务号段是十进制语义（11001 = Login 段的 1 号），
    // 强逼所有人把 11001 写成 0x2AF9 只会让人用计算器去改号表。
    private static readonly Regex EntryRegex = new(
        @"\{\s*""id""\s*:\s*""(0x[0-9A-Fa-f]+|[0-9]+)""\s*,\s*""name""\s*:\s*""(\w+)""(?:\s*,\s*""kind""\s*:\s*""(\w+)"")?(?:\s*,\s*""resp""\s*:\s*""(\w+)"")?\s*\}",
        RegexOptions.Compiled);

    private static readonly Regex BlockRegex = new(
        @"""(\w+)""\s*:\s*\[(.*?)\]",
        RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// 刻意用轻量提取而不是引 JSON 库：analyzer 不能把 System.Text.Json 带进宿主进程。
    /// 格式由仓库自己约束，tools/check_contract.py 用真 JSON 解析做严格兜底。
    /// </summary>
    private static Dictionary<string, MsgEntry> ParseJson(string text, ContractSpec spec)
    {
        var result = new Dictionary<string, MsgEntry>(StringComparer.Ordinal);

        var ns = Regex.Match(text, @"""csharp_namespace""\s*:\s*""([\w.]+)""");
        if (ns.Success) spec.CSharpNamespace = ns.Groups[1].Value;
        var cs = Regex.Match(text, @"""constants_namespace""\s*:\s*""([\w.]+)""");
        if (cs.Success) spec.ConstantsNamespace = cs.Groups[1].Value;
        // 缺这个字段就不知道本端认哪一版号表，登录握手会一致地拒绝所有客户端；
        // 与其静默按 0 处理，不如要求号表里写清楚。
        var cv = Regex.Match(text, @"""contract_version""\s*:\s*([0-9]+)");
        if (cv.Success) spec.ContractVersion = int.Parse(cv.Groups[1].Value, CultureInfo.InvariantCulture);

        foreach (Match block in BlockRegex.Matches(text))
        {
            bool isExtra = block.Groups[1].Value == "extra_ids";
            foreach (Match m in EntryRegex.Matches(block.Groups[2].Value))
            {
                var name = m.Groups[2].Value;
                var rawId = m.Groups[1].Value;
                int id = rawId.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? int.Parse(rawId.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : int.Parse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture);
                result[name] = new MsgEntry
                {
                    Name = name,
                    Id = id,
                    Kind = m.Groups[3].Success ? m.Groups[3].Value : "",
                    Resp = m.Groups[4].Success && m.Groups[4].Value.Length > 0 ? m.Groups[4].Value : null,
                    IsExtra = isExtra,
                };
            }
        }
        return result;
    }
}
