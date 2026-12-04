using System.Net;
using System.Net.Sockets;
using System.Text;
using Apex.Protocol;
using Apex.Transport.Tcp;

namespace Apex.Demo;

/// <summary>
/// 帧的所有权：拆包器交出来的 <c>Payload</c> 指向它自己的复用缓冲，
/// 「入队」是跨出 <c>TryRead</c> 的那一步，必须先把载荷抄成自己的内存。
///
/// <para>
/// 为什么这条用例必须在**真链路**上跑：把 <c>FrameAssembler</c> 单独拿出来测是测不出来的——
/// 它按约定复用缓冲，任何直接调用它的代码都会先自己复制（<c>Session.OnData</c> 就复制了）。
/// 出事的是那些「拆完就交出去」的入队点：跨服节点与 <c>TcpLink</c> 的读循环。
/// 它们的特征是一条读循环 + 一条队列 + 没人保证「取出前不再 Append」，而这条时序
/// 只有把帧真的送进 socket、让它排队，才复现得出来。
/// </para>
/// </summary>
public static partial class SelfTestSuite
{
    /// <summary>标记载荷：16 字节，够短（保证不触发缓冲扩容）又一眼能认出被复写。</summary>
    private static readonly byte[] EnqueueMarker = Encoding.UTF8.GetBytes("S0-1-old-frame!!");

    private static async Task CrossServerEnqueueCopiesPayloadAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
            // 先发起到接受：反过来的话 Accept 会一直等一个还没开始的连接（自己把自己卡死）。
            var connect = TcpLink.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, port), TimeSpan.FromSeconds(5));
            using var peer = await listener.AcceptTcpClientAsync()
                .WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await using var link = await connect.ConfigureAwait(false);
            var stream = peer.GetStream();

            // ① 帧 A：读循环收到它 → 拆出来 → 进队列（此时没人读，它就躺在队列里）
            await stream.WriteAsync(FrameCodec.ToArray(
                new Frame(FrameFlags.RpcRequest, 9001, 1, EnqueueMarker))).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
            // 等读循环把 A 追加进缓冲并拆包入队。这一步之后缓冲被清空（_start == _end == 0），
            // 所以下一次 Append 会从偏移 0 开始写——也就是正好盖住 A 的载荷所在的那几字节。
            await Task.Delay(500).ConfigureAwait(false);

            // ② 帧 B：必须小到不触发缓冲扩容（扩容会换一块新数组，旧帧反而「碰巧安全」）。
            // 4013 字节 < 8192（TcpLink 的读缓冲），写进去就是原地复写。
            await stream.WriteAsync(FrameCodec.ToArray(
                new Frame(FrameFlags.RpcRequest, 9002, 2, new byte[4000]))).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
            await Task.Delay(500).ConfigureAwait(false);

            // ③ 现在才取 A：它要么是自己的内存（拷贝过），要么已经被 B 盖掉
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var a = await link.ReadAsync(cts.Token).ConfigureAwait(false);
            var got = a.Payload.Span;
            Check("[S0-1] 出队的是先到的那一帧（前置：队列按序，且 A 没被拆错）",
                a.MsgId == 9001, $"(读到 msgId={a.MsgId})");
            Check("[S0-1] 链路入队的帧是拷贝过的（生产者复写缓冲后，读到的仍是旧内容）",
                got.SequenceEqual(EnqueueMarker),
                $"(读到 {got.Length} 字节：{Convert.ToHexString(got[..Math.Min(16, got.Length)])})");
        }
        finally
        {
            listener.Stop();
        }
    }
}
