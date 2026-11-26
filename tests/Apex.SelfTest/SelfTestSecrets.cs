// 自测片段 —— 部署期密钥注入（[106]）。
//
// 这一组测的不是「能不能读到环境变量」，而是三种「配了等于没配」的情形：
// ① 空/未设置 → 必须拒绝启动，而不是退回随机密钥（否则滚动发布全员重登，现象是重连风暴）；
// ② 占位值（changeme/example/dev…）→ 必须拒绝，它们在任何教程里都公开出现过；
// ③ 太短 → 必须拒绝，8 个字符的 HMAC 密钥在离线爆破面前等于明文。
//
// 还有一个更隐蔽的：base64 解码后不足 32 字节。它看起来「配了」，强度却只有一半。

using System.Security.Cryptography;
using Apex.Security;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static Task SecretsAsync()
    {
        // ── SecretSource：三种拒绝 + 一种放行 ──
        Check("[106] 未设置的必填密钥拒绝启动", Throws(() => SecretSource.Require("APEX_TOKEN_KEY", _ => null)), "");
        Check("[106] 空白值等同未设置", Throws(() => SecretSource.Require("APEX_TOKEN_KEY", _ => "   ")), "");
        Check("[106] 占位值 changeme 被拒", Throws(() => SecretSource.Require("APEX_TOKEN_KEY", _ => "changeme")), "");
        Check("[106] 占位值大小写不敏感（ChangeMe 同样是错的）",
            Throws(() => SecretSource.Require("APEX_TOKEN_KEY", _ => "ChangeMe")), "");
        Check("[106] 太短的密钥被拒", Throws(() => SecretSource.Require("APEX_TOKEN_KEY", _ => "short")), "");
        CheckEq("[106] 足够长的密钥被接受并去掉首尾空白",
            SecretSource.Require("APEX_TOKEN_KEY", _ => "  " + new string('k', 24) + "  "), new string('k', 24));

        // 错误消息里不能回显密钥本身：日志/工单会把消息原文贴出去。
        // （占位值可以回显——它不是密钥；真实密钥一律不得出现在消息里。）
        string message = "";
        try { SecretSource.Require("APEX_TOKEN_KEY", _ => "abcdefghij"); }   // 10 字符，落在「太短」分支
        catch (InvalidOperationException ex) { message = ex.Message; }
        Check("[106] 拒绝消息不包含密钥原文", !message.Contains("abcdefghij", StringComparison.Ordinal), message);
        Check("[106] 但消息要说清「太短」和长度", message.Contains("太短", StringComparison.Ordinal) && message.Contains("10", StringComparison.Ordinal), message);

        // Optional：没配返回 null（开发期随机），配了占位值仍然抛
        CheckEq("[106] Optional 未配置返回 null", SecretSource.Optional("APEX_TOKEN_KEY", _ => null), null);
        Check("[106] Optional 配了占位值仍然抛", Throws(() => SecretSource.Optional("APEX_TOKEN_KEY", _ => "example")), "");

        // ── SignedToken.FromBase64 ──
        var key = RandomNumberGenerator.GetBytes(32);
        string keyBase64 = Convert.ToBase64String(key);
        var signer = SignedToken.FromBase64(keyBase64);
        string token = signer.Issue(42, DateTimeOffset.UtcNow.AddMinutes(5));
        CheckEq("[106] 从 base64 构造的签名器能验自己签的票", signer.VerifyClaims(token).Uid, 42L);

        // 同一把钥匙在两个进程里必须是「同一把」：这正是外部注入的全部意义
        var other = SignedToken.FromBase64(keyBase64);
        CheckEq("[106] 同一密钥在另一个实例里验得过（等价于重启后仍有效）", other.VerifyClaims(token).Uid, 42L);
        CheckEq("[106] 换一把密钥就验不过", SignedToken.FromBase64(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))
            .VerifyClaims(token).Uid, 0L);

        Check("[106] 空字符串被拒", Throws(() => SignedToken.FromBase64("")), "");
        Check("[106] 非 base64 被拒", Throws(() => SignedToken.FromBase64("not base64!!")), "");
        Check("[106] 解码后不足 32 字节被拒（16 字节看着像配了，强度减半）",
            Throws(() => SignedToken.FromBase64(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)))), "");

        string shortMessage = "";
        try { SignedToken.FromBase64(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))); }
        catch (ArgumentException ex) { shortMessage = ex.Message; }
        Check("[106] 太短的消息里带实际字节数（排障时要看的是这个）",
            shortMessage.Contains("16", StringComparison.Ordinal), shortMessage);

        return Task.CompletedTask;
    }

    private static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }
}
