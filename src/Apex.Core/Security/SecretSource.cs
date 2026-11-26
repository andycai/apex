// 部署期密钥注入。
//
// 这里的每一条检查都对应一次真实的「上线才发现」：
// ① 进程内随机密钥 → 滚动发布把所有人登出（客户端看到的是重连风暴）；
// ② 密钥与示例值相同 → 任何照抄仓库的人都能签出合法票，而服务端对此毫不知情；
// ③ 密钥为空但「用了默认值顶上」 → 等于没有签名。
//
// 所以取值只有一个入口：没给就抛，给的是占位符也抛。绝不回退到随机。

namespace Apex.Security;

/// <summary>从环境变量取部署期密钥。失败一律抛异常——密钥缺了就不该启动。</summary>
public static class SecretSource
{
    /// <summary>
    /// 仓库、示例、教程里出现过的占位值。它们一旦被当真用，等于把签名权公开。
    /// 比较时大小写不敏感：<c>ChangeMe</c> 和 <c>changeme</c> 是同一个错误。
    /// </summary>
    private static readonly string[] Placeholders =
    [
        "changeme", "change-me", "change_me", "please-change", "example", "sample",
        "test", "testing", "dev", "development", "secret", "password", "todo", "xxx",
    ];

    /// <summary>
    /// 读一个必填的密钥型环境变量。
    /// </summary>
    /// <param name="name">变量名，例如 <c>APEX_TOKEN_KEY</c>。</param>
    /// <param name="env">取值函数，默认读进程环境；自测注入用它。</param>
    /// <exception cref="InvalidOperationException">
    /// 未设置、为空、过短（&lt; 16 字符）或命中占位值。消息里只说变量名与原因，**不回显值**。
    /// </exception>
    public static string Require(string name, Func<string, string?>? env = null)
    {
        var read = env ?? Environment.GetEnvironmentVariable;
        var value = read(name);

        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                $"环境变量 {name} 没有设置。部署时必须注入（k8s 用 Secret → env 或挂载文件），" +
                "不能依赖进程内默认值：默认值意味着重启即失效或全员可伪造。");

        var trimmed = value.Trim();
        if (trimmed.Length < 16)
            throw new InvalidOperationException(
                $"环境变量 {name} 太短（{trimmed.Length} 个字符）。密钥至少 16 字符，实际部署请用 32 字节随机数的 base64。");

        foreach (var placeholder in Placeholders)
        {
            if (string.Equals(trimmed, placeholder, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"环境变量 {name} 是示例占位值（{placeholder}）。它在仓库和教程里公开出现过，" +
                    "用它等于没有签名权。生成方法：openssl rand -base64 32。");
        }

        return trimmed;
    }

    /// <summary>
    /// 读一个可选的密钥型环境变量：没设置返回 null（调用方走「开发期随机」），
    /// 但**设置了占位值仍然抛**——「我配了」和「我用的是 changeme」是两件事。
    /// </summary>
    public static string? Optional(string name, Func<string, string?>? env = null)
    {
        var read = env ?? Environment.GetEnvironmentVariable;
        var value = read(name);
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Require(name, env);   // 复用同一套校验，避免两条路径的规则漂移
    }
}
