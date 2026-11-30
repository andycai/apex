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

            // RFC 6455 §4.2.2：版本不支持是 426，并告诉客户端我们说的是 13——只回一句 400 的话，
            // 客户端不知道该改成哪个版本，只会原样重试。
            var (versionStatus, versionHead) = await HeadAsync(port, Upgrade("/ws/", "x", version: "8"))
                .ConfigureAwait(false);
            CheckEq("[RWs] 协议版本不是 13 回 426（Upgrade Required）", versionStatus, 426);
            Check("[RWs] 426 响应带上服务器支持的版本（Sec-WebSocket-Version: 13）",
                versionHead.Contains("Sec-WebSocket-Version: 13", StringComparison.OrdinalIgnoreCase),
                versionHead.Split("\r\n").FirstOrDefault() ?? "没有响应");

            // 请求头超限：明确回 431，而不是「连上又被静默关掉」。
            string oversized = "GET /ws/ HTTP/1.1\r\nHost: x\r\nX-Big: " + new string('a', 17 * 1024) + "\r\n\r\n";
            CheckEq("[RWs] 请求头超过上限回 431", await StatusAsync(port, oversized).ConfigureAwait(false), 431);
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }

        // 并进同一个入口：以前这条只在 --ws-handshake-only 里跑，整套自测（verify.sh）永远看不到它。
        await WsRejectedConnectionIsCleanedUpAsync().ConfigureAwait(false);
    }

    /// <summary>订阅方在 OnConnected 里拒收：连接必须被摘掉并关掉，接入循环要继续接下一个。</summary>
    private static async Task WsRejectedConnectionIsCleanedUpAsync()
    {
        var sink = new RejectingSink();
        var transport = new WebSocketServerTransport(IPAddress.Loopback, 0);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        // 等到「回调真的发生了」再断言，而不是等 sink 抛异常那一刻就去数：
        // 实现是 Close() 之后才调 AcceptError，抢跑会时红时绿（实测 20 次里 9 次红）。
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.Attach(sink);
        transport.AcceptError += error =>
        {
            errors.Enqueue(error);
            reported.TrySetResult();
        };
        await transport.StartAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            CheckEq("[RWs] 订阅方拒收时不再给客户端 101 之外的承诺（握手照常回包，随后断开）",
                await StatusAsync(transport.BoundPort, Upgrade("/ws/", "x", version: "13")).ConfigureAwait(false), 101);
            await sink.Rejected.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await reported.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            Check("[RWs] 订阅方拒收被报成错误（不是静默丢弃）", errors.Count == 1,
                $"AcceptError 次数={errors.Count}");
            // 核心是清理：连接必须已从在线表摘掉并关闭。断言 AcceptError 次数区分不出修复前后
            // （修复前外层 catch 也会报错），只有在线表里还有没有它才区分得出。
            Check("[RWs] 被拒的连接已从在线表摘除（不会变成没人消费的黑洞）",
                transport.ConnectionCount == 0, "连接数=" + transport.ConnectionCount);

            // 拒收之后接入循环仍在工作：把拒收关掉，下一条连接必须被正常接收。
            sink.Throw = false;
            await StatusAsync(transport.BoundPort, Upgrade("/ws/", "x", version: "13")).ConfigureAwait(false);
            Check("[RWs] 拒收一条连接不影响后续接入",
                await Task.WhenAny(sink.Accepted.Task, Task.Delay(TimeSpan.FromSeconds(3))) == sink.Accepted.Task);
        }
        finally
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class RejectingSink : Apex.Transport.ITransportSink
    {
        public volatile bool Throw = true;
        public readonly TaskCompletionSource Rejected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnConnected(Apex.Transport.IConnection connection)
        {
            if (Throw)
            {
                Rejected.TrySetResult();
                throw new InvalidOperationException("订阅方拒收这条连接");
            }
            Accepted.TrySetResult();
        }

        public void OnDisconnected(Apex.Transport.IConnection connection) { }

        public void OnData(Apex.Transport.IConnection connection, ReadOnlyMemory<byte> data) { }
    }

    private static string Upgrade(string path, string hostHeader, string version) =>
        $"GET {path} HTTP/1.1\r\nHost: {hostHeader}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
        $"Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: {version}\r\n\r\n";

    /// <summary>发一段原始请求，读回状态行里的状态码；连接被直接关掉返回 -1。</summary>
    private static async Task<int> StatusAsync(int port, string request)
        => (await HeadAsync(port, request).ConfigureAwait(false)).Status;

    /// <summary>同 <see cref="StatusAsync"/>，但把响应头也带回来（426 要核对它带的版本）。</summary>
    private static async Task<(int Status, string Head)> HeadAsync(int port, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request)).ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var buffer = new byte[512];
        int length = 0;
        try
        {
            while (length < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                length += read;
                if (Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n")) break;
            }
        }
        catch (Exception) { }
        string head = Encoding.ASCII.GetString(buffer, 0, length);
        string[] parts = head.Split(' ');
        return (parts.Length >= 2 && int.TryParse(parts[1], out int status) ? status : -1, head);
    }
}
