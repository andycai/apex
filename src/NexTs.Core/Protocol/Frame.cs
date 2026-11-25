using System.Buffers;
using System.Buffers.Binary;

namespace NexTs.Protocol;

[Flags]
public enum FrameFlags : byte
{
    None        = 0,
    Notify      = 1 << 0, // 单向消息，不需要回包
    RpcRequest  = 1 << 1, // 请求，RequestId 必须 > 0
    RpcResponse = 1 << 2, // 响应，RequestId 与请求一致
    Error       = 1 << 3, // 仅与 RpcResponse 合用，Payload 为 UTF8 错误文本
    // 1 << 4 空着：这里曾有 Compressed「预留」，从没实现过。留一个永不置位的位等于
    // 给对端一个「可能有压缩」的错误承诺——真需要压缩时按数据重新设计协商位。
    Heartbeat   = 1 << 5, // MsgId 固定为 0，Payload 为空
}

/// <summary>一条完整的应用层帧。Payload 只在解析当次有效，跨调用请先复制。</summary>
public readonly struct Frame
{
    public FrameFlags Flags { get; }
    public int MsgId { get; }
    public int RequestId { get; }
    public ReadOnlyMemory<byte> Payload { get; }

    public Frame(FrameFlags flags, int msgId, int requestId, ReadOnlyMemory<byte> payload)
    {
        Flags = flags;
        MsgId = msgId;
        RequestId = requestId;
        Payload = payload;
    }

    public bool IsRpcRequest  => (Flags & FrameFlags.RpcRequest) != 0;
    public bool IsRpcResponse => (Flags & FrameFlags.RpcResponse) != 0;
    public bool IsHeartbeat   => (Flags & FrameFlags.Heartbeat) != 0;
    public bool IsError       => (Flags & FrameFlags.Error) != 0;
}

/// <summary>
/// 帧布局（整数统一小端）：
/// [Length:4][Flags:1][MsgId:4][RequestId:4][Payload:N]
/// Length = 9 + N，不含自身 4 字节。Length 上限由 MaxFrameSize 兜底，防止恶意大包。
/// </summary>
public static class FrameCodec
{
    public const int LengthPrefixSize = 4;
    public const int BodyHeaderSize  = 1 + 4 + 4;
    public const int HeaderSize      = LengthPrefixSize + BodyHeaderSize; // 13
    public const int DefaultMaxFrameSize = 1 << 20;                      // 1 MiB

    public static int GetFrameSize(int payloadLength) => HeaderSize + payloadLength;

    public static void Write(IBufferWriter<byte> writer, in Frame frame)
    {
        var payload = frame.Payload;
        var header = writer.GetSpan(HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(header, BodyHeaderSize + payload.Length);
        header[4] = (byte)frame.Flags;
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(5, 4), frame.MsgId);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(9, 4), frame.RequestId);
        writer.Advance(HeaderSize);

        if (!payload.IsEmpty)
        {
            var dest = writer.GetSpan(payload.Length);
            payload.Span.CopyTo(dest);
            writer.Advance(payload.Length);
        }
    }

    /// <summary>
    /// 校验长度并返回这一帧的编码后字节数（含 4 字节长度前缀）。超限直接抛。
    /// 每一步发送都要过这道闸：发出去的后果不是「对端收到一个大帧」，而是对端按
    /// 非法帧长度断连 —— 症状是「推一条大消息，连接莫名断了」，本端日志指不到那次发送。
    /// </summary>
    public static int EnsureFrameSize(in Frame frame, int maxFrameSize = DefaultMaxFrameSize)
    {
        int size = GetFrameSize(frame.Payload.Length);
        if (size > maxFrameSize)
            throw new InvalidOperationException(
                $"帧超过长度上限：msgId={frame.MsgId} 帧 {size} 字节，上限 {maxFrameSize} 字节");
        return size;
    }

    /// <summary>把一帧写进已备好的 <paramref name="destination"/>（长度必须 ≥ <see cref="EnsureFrameSize"/>）。</summary>
    public static void WriteTo(Span<byte> destination, in Frame frame)
    {
        BinaryPrimitives.WriteInt32LittleEndian(destination, BodyHeaderSize + frame.Payload.Length);
        destination[4] = (byte)frame.Flags;
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(5, 4), frame.MsgId);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(9, 4), frame.RequestId);
        frame.Payload.Span.CopyTo(destination.Slice(HeaderSize));
    }

    /// <summary>
    /// 从 <see cref="ArrayPool{T}.Shared"/> 租一段缓冲并编码，返回长度 <paramref name="size"/>。
    /// 租来的数组比 <paramref name="size"/> 长（池子是 2 的幂），**下游只能看前 size 个字节**：
    /// 拿整个数组去解析会读到上一任用户留下的残留字节。用完必须 <see cref="ArrayPool{T}.Return{T}"/>。
    /// </summary>
    public static byte[] Rent(in Frame frame, int maxFrameSize, out int size)
    {
        size = EnsureFrameSize(frame, maxFrameSize);
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        WriteTo(buffer.AsSpan(0, size), frame);
        return buffer;
    }

    public static byte[] ToArray(in Frame frame, int maxFrameSize = DefaultMaxFrameSize)
    {
        int size = EnsureFrameSize(frame, maxFrameSize);
        var buffer = new byte[size];
        WriteTo(buffer, frame);
        return buffer;
    }

    /// <summary>数据不足返回 false；长度非法直接抛异常（由上层断连）。</summary>
    public static bool TryRead(
        ReadOnlyMemory<byte> input,
        out Frame frame,
        out int consumed,
        int maxFrameSize = DefaultMaxFrameSize)
    {
        frame = default;
        consumed = 0;
        if (input.Length < LengthPrefixSize) return false;

        int bodyLen = BinaryPrimitives.ReadInt32LittleEndian(input.Span);
        if (bodyLen < BodyHeaderSize || bodyLen > maxFrameSize - LengthPrefixSize)
            throw new InvalidDataException($"非法帧长度 {bodyLen}，上限 {maxFrameSize} 字节");

        int total = LengthPrefixSize + bodyLen;
        if (input.Length < total) return false;

        var body = input.Slice(LengthPrefixSize, bodyLen);
        var flags = (FrameFlags)body.Span[0];
        int msgId = BinaryPrimitives.ReadInt32LittleEndian(body.Span.Slice(1, 4));
        int requestId = BinaryPrimitives.ReadInt32LittleEndian(body.Span.Slice(5, 4));
        frame = new Frame(flags, msgId, requestId, body.Slice(BodyHeaderSize));
        consumed = total;
        return true;
    }
}

/// <summary>
/// 增量拆包器：把 TCP/WS 的字节流攒成完整帧，自动处理粘包与半包。
/// 单连接单读循环调用即可；TryRead 返回的 Payload 指向内部缓冲，必须立刻消费或复制。
/// </summary>
public sealed class FrameAssembler
{
    private readonly int _maxFrameSize;
    private byte[] _buffer;
    private int _start;
    private int _end;

    public FrameAssembler(int maxFrameSize = FrameCodec.DefaultMaxFrameSize, int initialCapacity = 4096)
    {
        _maxFrameSize = maxFrameSize;
        _buffer = new byte[Math.Max(initialCapacity, FrameCodec.HeaderSize)];
    }

    /// <summary>缓冲区里还没有被拆成完整帧的字节数；&gt;0 表示正等着一帧的剩余部分（半包）。</summary>
    public int Buffered => _end - _start;

    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        EnsureSpace(data.Length);
        data.CopyTo(_buffer.AsSpan(_end));
        _end += data.Length;
    }

    public bool TryRead(out Frame frame)
    {
        bool ok = FrameCodec.TryRead(
            _buffer.AsMemory(_start, _end - _start), out frame, out int consumed, _maxFrameSize);
        if (!ok) return false;

        _start += consumed;
        if (_start == _end) _start = _end = 0;
        return true;
    }

    private void EnsureSpace(int extra)
    {
        int used = _end - _start;
        // 判据必须看写入位置 _end，不是剩余量 used，否则会跳过压缩直接写越界：
        // _start=10253、_end=16384、buffer=16384 时 used+extra 还装得下，
        // 但写入点已经在末尾——那一笔 CopyTo 抛「Destination is too short」，
        // 读循环把它当成非法帧，把一条好好的连接断掉。
        if (_start > 0 && _end + extra > _buffer.Length)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, used);
            _start = 0;
            _end = used;
        }
        if (used + extra <= _buffer.Length) return;

        int size = _buffer.Length;
        while (size < used + extra) size *= 2;
        var next = new byte[size];
        Buffer.BlockCopy(_buffer, _start, next, 0, used);
        _buffer = next;
        _start = 0;
        _end = used;
    }
}
