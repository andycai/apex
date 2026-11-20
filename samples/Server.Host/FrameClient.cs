using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NexTs.Protocol;

namespace NexTs.Demo;

internal sealed class FrameClient : IDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly FrameAssembler _assembler = new();
    private readonly byte[] _buffer = new byte[8192];

    public FrameClient(int port)
    {
        _client = new TcpClient();
        _client.Connect(IPAddress.Loopback, port);
        _stream = _client.GetStream();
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
