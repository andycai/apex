// 自测片段 —— WebSocket 升级握手（[RWs]）。
//
// 以前 HttpListener 按 Host 头匹配前缀，前缀里只能写监听地址：客户端用域名连进来、或经过
// 保留 Host 头的七层代理，一律 404。这组用例用裸 TCP 发升级请求，直接看状态行。
using System.Net;
using System.Net.Sockets;
using System.Text;
using Apex.Server;
using Apex.Transport.WebSocket;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task WsHandshakeAsync()
    {
        var transport = new WebSocketServerTransport(IPAddress.Loopback, 0);
        var host = new ServerHost(transport, new ServerOptions { RequireAuthentication = false });
        await host.StartAsync().ConfigureAwait(false);
        int port = transport.BoundPort;
        try
        {
            foreach (string hostHeader in new[] { $"127.0.0.1:{port}", $"localhost:{port}", "game.example.com" })
            {
                CheckEq($"[RWs] Host: {hostHeader} 也能升级（不按 Host 头挑）",
                    await StatusAsync(port, Upgrade("/ws/", hostHeader, version: "13")).ConfigureAwait(false), 101);
            }

            CheckEq("[RWs] 路径不对回 404",
                await StatusAsync(port, Upgrade("/nope/", "x", version: "13")).ConfigureAwait(false), 404);
            CheckEq("[RWs] 不是升级请求回 400",
                await StatusAsync(port, "GET /ws/ HTTP/1.1\r\nHost: x\r\n\r\n").ConfigureAwait(false), 400);
            CheckEq("[RWs] 协议版本不是 13 回 400",
                await StatusAsync(port, Upgrade("/ws/", "x", version: "8")).ConfigureAwait(false), 400);
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string Upgrade(string path, string hostHeader, string version) =>
        $"GET {path} HTTP/1.1\r\nHost: {hostHeader}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
        $"Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: {version}\r\n\r\n";

    /// <summary>发一段原始请求，读回状态行里的状态码；连接被直接关掉返回 -1。</summary>
    private static async Task<int> StatusAsync(int port, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request)).ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var buffer = new byte[256];
        int length = 0;
        try
        {
            while (length < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                length += read;
                if (Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n")) break;
            }
        }
        catch (Exception) { }
        string line = Encoding.ASCII.GetString(buffer, 0, length);
        string[] parts = line.Split(' ');
        return parts.Length >= 2 && int.TryParse(parts[1], out int status) ? status : -1;
    }
}
