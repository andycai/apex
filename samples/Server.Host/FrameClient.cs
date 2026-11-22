using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NexTs.Protocol;

namespace NexTs.Demo;

internal sealed class FrameClient : IDisposable
{
    private readonly TcpClient _client;
    private readonly Stream _stream;
    private readonly FrameAssembler _assembler = new();
    private readonly byte[] _buffer = new byte[8192];

    public FrameClient(int port) : this(port, pinCertificate: null) { }

    /// <param name="pinCertificate">
    /// 给了就说明这条连接必须加密，而且只认这张证书（客户端侧固定公钥）。
    /// 自测用自签名证书，所以不能交给系统的信任链去判。
    /// </param>
    public FrameClient(int port, X509Certificate2? pinCertificate)
    {
        _client = new TcpClient();
        _client.Connect(IPAddress.Loopback, port);
        if (pinCertificate is null)
        {
            _stream = _client.GetStream();
            return;
        }

        var expected = pinCertificate.GetCertHashString(HashAlgorithmName.SHA256);
        var ssl = new SslStream(_client.GetStream(), leaveInnerStreamOpen: false,
            (_, cert, _, _) => cert is not null
                && cert.GetCertHashString(HashAlgorithmName.SHA256) == expected);
        ssl.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12
                | System.Security.Authentication.SslProtocols.Tls13,
        });
        _stream = ssl;
    }

    /// <summary>自测用的自签名证书：只信自己造的那张，不碰系统信任链。</summary>
    public static X509Certificate2 CreateSelfSigned(string commonName)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={commonName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
        using var created = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        // 重新导入一次：Windows 上 CreateSelfSigned 产出的私钥有时不可用于 SslStream
        return new X509Certificate2(created.Export(X509ContentType.Pfx));
    }

    public async Task SendAsync(byte[] data, CancellationToken ct = default)
        => await _stream.WriteAsync(data, ct).ConfigureAwait(false);

    public async Task<Frame> ReadAsync(CancellationToken ct = default)
    {
        while (true)
        {
            if (_assembler.TryRead(out var frame))
                return new Frame(frame.Flags, frame.MsgId, frame.RequestId, frame.Payload.ToArray());
            int n = await _stream.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("连接已关闭");
            _assembler.Append(_buffer.AsSpan(0, n));
        }
    }

    public async Task<Frame> WaitForAsync(
        Func<Frame, bool> predicate, string label, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        while (true)
        {
            var frame = await ReadAsync(cts.Token).ConfigureAwait(false);
            if (predicate(frame)) return frame;
            Console.WriteLine($"   (跳过) 0x{frame.MsgId:X} reqId={frame.RequestId} flags={frame.Flags}");
        }
    }

    public void Dispose() => _client.Dispose();
}
