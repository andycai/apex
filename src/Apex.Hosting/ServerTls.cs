using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Apex.Transport.Tcp;
using Apex.Time;

namespace Apex.Hosting;

/// <summary>
/// TLS 装配。存在的理由：这段代码在原宿主里夹在「解析命令行」与「起传输」之间，
/// 于是每个新宿主都会把它重写一遍，而重写时最常丢的是「临时开发证书」这件事的可见性——
/// 一个静默用自签名的生产部署，比明文还危险，因为链路上每个人都以为自己加密了。
///
/// 引 <c>Apex.Transport.Tcp</c> 是刻意的：<see cref="TlsServerOptions"/> 就住在那，
/// 为了「不耦合传输」而在这里复制一份同名字段，只会让两边慢慢漂开。
/// </summary>
public static class ServerTls
{
    /// <summary>
    /// 从 PFX 文件加载。生产走这条：证书来自编排系统的挂载卷，密码来自环境。
    /// </summary>
    /// <param name="pfxPath">PFX/PKCS#12 文件路径。</param>
    /// <param name="password">PFX 密码；无密码传 null。</param>
    public static TlsServerOptions FromPfx(string pfxPath, string? password = null)
    {
        if (string.IsNullOrWhiteSpace(pfxPath))
            throw new ArgumentException("pfx 路径不能为空", nameof(pfxPath));
        // 用 MachineKeySet 不需要：服务端只需要私钥在本进程内可读一遍。
        var cert = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password);
        return new TlsServerOptions { Certificate = cert };
    }

    /// <summary>
    /// 生成一份运行时自签名证书。**只够联调与自测**：域名与信任链都不对。
    ///
    /// 时间从 <paramref name="clock"/> 取而不是直接读墙钟，是架构规则第 3 条的硬要求，
    /// 顺带让「证书刚好过期」这种边界能用一个 <c>ManualClock</c> 直接测，不用等一天。
    /// </summary>
    public static TlsServerOptions Development(IClock clock, string commonName = "apex-dev", string dnsName = "localhost")
    {
        ArgumentNullException.ThrowIfNull(clock);
        return new TlsServerOptions { Certificate = CreateSelfSigned(clock, commonName, dnsName) };
    }

    private static X509Certificate2 CreateSelfSigned(IClock clock, string commonName, string dnsName)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={commonName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dnsName);
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));

        var now = clock.UtcNow;
        // 往前留 5 分钟：客户端与服务器的时钟不会严格一致，notBefore 卡在「现在」
        // 会让刚生成的证书在慢一秒的机器上被判「尚未生效」。
        using var created = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        // 重新导入一次：Windows 上 CreateSelfSigned 产出的私钥有时不可用于 SslStream。
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), password: null);
    }

    /// <summary>证书指纹（SHA-256），用来在日志里说清「现在用的是哪一张」。</summary>
    public static string Fingerprint(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }
}
