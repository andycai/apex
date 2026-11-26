// 生效配置的只读投影（`/debug/config`）。
//
// 为什么不是「反射 ServerOptions 打出来」：
// ① 框架不知道宿主还配了什么（连接串、拓扑文件名、灰度开关），反射只能覆盖框架自己那几个字段；
// ② 反射会把未来新增的字段自动曝光——包括某天有人加进来的 secret。
// 所以这里只输出宿主显式交上来的键值对，并且每个值都过一遍 Redact。
//
// 为什么不是「让宿主自己保证别放密码」：这条约束没有任何检查会变红。
// 一旦有人写 Config("mongo", connString)，泄的是一个还活着的凭据，而且是长期留在日志/截图里。

using System.Text;

namespace Apex.Hosting;

/// <summary>配置投影的取值与脱敏。纯函数，无状态。</summary>
public static class ConfigProbe
{
    /// <summary>
    /// 键名里出现这些词就打成 <c>***</c>（大小写不敏感）。
    /// 覆盖的是「常见命名」而不是「全部」：拦不住的仍然要靠人在写投影时别把凭据放进去，
    /// 但最常见的三种（连接串、密钥、口令）在这里就断了。
    /// </summary>
    private static readonly string[] Secretish =
    [
        "secret", "password", "passwd", "pwd", "token", "credential",
        "conn", "connectionstring", "apikey", "api_key", "privatekey",
    ];

    /// <summary>按键名判断要不要脱敏；脱敏后的值统一是 <c>***</c>，连长度都不透露。</summary>
    public static bool IsSecret(string key)
    {
        foreach (var word in Secretish)
            if (key.Contains(word, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>取值：敏感键一律 <c>***</c>，其余原样（只把换行换成空格，避免破坏一行一条的可读性）。</summary>
    public static string Redact(string key, string? value)
    {
        if (IsSecret(key)) return "***";
        if (value is null) return "";
        return value.Replace('\r', ' ').Replace('\n', ' ');
    }

    /// <summary>
    /// 一行一个键：<c>{"key":"value"}</c> 组成的对象。顺序保持宿主给的顺序——
    /// 排序会让「我加的那个键去哪了」变成一次二分查找。
    /// </summary>
    public static string Json(IReadOnlyList<KeyValuePair<string, string>> entries)
    {
        var sb = new StringBuilder(64 + entries.Count * 32);
        sb.Append('{');
        for (int i = 0; i < entries.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var (key, value) = (entries[i].Key, entries[i].Value);
            sb.Append('"').Append(Escape(key)).Append("\":\"").Append(Escape(Redact(key, value))).Append('"');
        }
        return sb.Append('}').ToString();
    }

    private static string Escape(string text)
    {
        if (text.IndexOfAny(['"', '\\', '\n', '\r', '\t']) < 0) return text;
        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
