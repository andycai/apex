using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Apex.CrossServer;
using Apex.Transport;
using Apex.Transport.Kcp;
using Apex.Transport.Tcp;
using Apex.Transport.WebSocket;

namespace Apex.Demo;

/// <summary>
/// [82] 明文监听闸：绑到非环回地址又没有加密的入口，必须由部署方显式承认。
///
/// <para>
/// 断言的重点是「拒绝启动」，不是「能起来」：把 <c>127.0.0.1</c> 写成 <c>0.0.0.0</c>
/// 是部署时最省事的一次改动，而改完编译通过、自测照过、流量全裸——
/// 从服务端自己的视角看一切正常，所以这条闸门只能靠一次显式的拒绝来提醒。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    private static async Task PlaintextBindingAsync()
    {
        var loopback = new IPEndPoint(IPAddress.Loopback, 9000);
        var lan = new IPEndPoint(IPAddress.Parse("10.1.2.3"), 9000);
        var any = new IPEndPoint(IPAddress.Any, 9000);

        Check("[82] 环回明文放行（回环不经过任何网络）", Passes(loopback, encrypted: false, declared: false));
        Check("[82] 非环回明文被拒", !Passes(lan, encrypted: false, declared: false));
        Check("[82] 非环回 + 显式声明（加密由代理/隧道负责）放行", Passes(lan, encrypted: false, declared: true));
        Check("[82] 非环回 + 本端 TLS 放行", Passes(lan, encrypted: true, declared: false));
        Check("[82] 0.0.0.0 与具体内网地址同等对待", !Passes(any, encrypted: false, declared: false));

        // 三个传输都要真的在启动时拒绝，而不只是策略函数算对了：
        // 少了这一步，「忘了调用」就不会被任何断言发现。
        Check("[82] TCP 明文绑 0.0.0.0 拒绝启动",
            Rejects(() => new TcpServerTransport(IPAddress.Any, 0)));
        Check("[82] WebSocket 明文绑 0.0.0.0 拒绝启动",
            Rejects(() => new WebSocketServerTransport(IPAddress.Any, 0)));
        Check("[82] KCP 明文绑 0.0.0.0 拒绝启动",
            Rejects(() => new KcpServerTransport(IPAddress.Any, 0)));

        // 拒绝但不给补救办法，最可能的结局是这行检查被注释掉。
        Check("[82] 拒绝消息里带补救办法（allowPlaintextPublicBind 与证书两条路）",
            RejectMessage(() => new WebSocketServerTransport(IPAddress.Any, 0))
                .Contains("allowPlaintextPublicBind", StringComparison.Ordinal));

        Check("[82] 跨服节点绑 0.0.0.0 也必须先声明",
            await CrossNodeRejectsAnyAsync().ConfigureAwait(false));
    }

    private static bool Passes(IPEndPoint endPoint, bool encrypted, bool declared)
    {
        try
        {
            PlaintextBinding.EnsureAllowed(endPoint, encrypted, declared, "test", "remedy");
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>造一个传输、只调 StartAsync：闸门在监听之前，所以这里不会真的占用公网端口。</summary>
    private static bool Rejects(Func<ITransport> factory)
    {
        var transport = factory();
        try
        {
            transport.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            transport.StopAsync().GetAwaiter().GetResult();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        finally
        {
            transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static string RejectMessage(Func<ITransport> factory)
    {
        var transport = factory();
        try
        {
            transport.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            return string.Empty;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
        finally
        {
            transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static async Task<bool> CrossNodeRejectsAnyAsync()
    {
        await using var node = new CrossServerNode(new CrossServerOptions
        {
            NodeId = "arbiter",
            Secret = CrossSecret,
            Port = 0,
            ListenAddress = IPAddress.Any,
        });

        try
        {
            await node.StartAsync().ConfigureAwait(false);
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
}
