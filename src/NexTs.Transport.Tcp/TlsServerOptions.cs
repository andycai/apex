using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace NexTs.Transport.Tcp;

/// <summary>
/// TCP 传输的 TLS 配置。给 null（默认）就是明文——唯一的理由是跨仓兼容：
/// 已经发出去的客户端还没有 TLS 能力，默认打开会让它们全部连不上。
/// 对外暴露的部署必须先把它打开，见 docs 的生产化缺口清单。
/// </summary>
public sealed class TlsServerOptions
{
    /// <summary>服务端证书（含私钥）。生产用 PFX/PEM 加载，自测用运行时自签名。</summary>
    public required X509Certificate2 Certificate { get; init; }

    /// <summary>只允许 TLS 1.2 及以上：1.0/1.1 已被主流浏览器与合规要求淘汰。</summary>
    public SslProtocols Protocols { get; init; } = SslProtocols.Tls12 | SslProtocols.Tls13;

    /// <summary>
    /// 握手的截止时间。TLS 握手是攻击面：连上就发垃圾字节可以让服务端一直等握手完成，
    /// 这段等待发生在业务层「未认证超时」之前，那里管不到。
    /// </summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>要求客户端证书（mTLS）。游戏客户端通常不带证书，默认关。</summary>
    public bool RequireClientCertificate { get; init; }
}
