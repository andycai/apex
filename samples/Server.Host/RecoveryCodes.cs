using System.Security.Cryptography;
using System.Text;

namespace NexTs.Demo;

/// <summary>
/// 演示用的恢复码派生：<c>HMAC-SHA256(服务端密钥, "recovery:" + uid)</c> 取前 10 字节转十六进制。
///
/// 为什么不用 <see cref="Security.SignedToken"/> 签一个长寿命的票：
/// 票据的寿命上限被故意压到 7 天（比撤销机制的覆盖窗口短），而恢复码要活几年。
/// 把两者塞进同一个签发器，要么放松票据上限，要么让恢复码一个月就失效 —— 两种都是错的。
/// 恢复码也不需要携带过期时间：它证明的是「这台设备属于这个人」，不是「这次会话还有效」。
///
/// 因此恢复码**只能**用于找回，不能当成会话凭据：它的比对没有会话代、没有吊销，
/// 一旦能直接换登录态，泄露一条就等于永久接管。真实部署还要加使用频次限制。
/// </summary>
internal static class RecoveryCodes
{
    private const int Bytes = 10;

    /// <summary>进程内随机密钥：重启即换，演示够用。生产从 KMS/环境变量读，否则重启后所有人一起失联。</summary>
    private static readonly byte[] Secret = RandomNumberGenerator.GetBytes(32);

    public static string Of(long uid)
    {
        using var hmac = new HMACSHA256(Secret);
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes("recovery:" + uid));
        var text = new StringBuilder(Bytes * 2);
        for (int i = 0; i < Bytes; i++) text.Append(mac[i].ToString("x2"));
        return text.ToString();
    }
}
