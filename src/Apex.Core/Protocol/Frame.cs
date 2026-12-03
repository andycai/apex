using System.Buffers;
using System.Buffers.Binary;

namespace Apex.Protocol;

[Flags]
public enum FrameFlags : byte
{
    None        = 0,
    Notify      = 1 << 0, // 单向消息，不需要回包
    RpcRequest  = 1 << 1, // 请求，RequestId 必须 > 0
    RpcResponse = 1 << 2, // 响应，RequestId 与请求一致
    Error       = 1 << 3, // 仅与 RpcResponse 合用，Payload 为 UTF8 错误文本
    // 1 << 4 曾是 Compressed「预留」，从没实现过，已删。现在这个位有了真正的用处：
    // 置位表示帧头多 8 字节 IdemToken（见下方帧布局）。
    HasIdemToken = 1 << 4, // 帧头带客户端分配的幂等键；跨重连重发也只执行一次
    Heartbeat   = 1 << 5, // MsgId 固定为 0，Payload 为空
}

/// <summary>一条完整的应用层帧。Payload 只在解析当次有效，跨调用请先复制。</summary>
public readonly struct Frame
{
    public FrameFlags Flags { get; }
    public int MsgId { get; }
    public int RequestId { get; }
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>
    /// 客户端分配的幂等键，0 表示没带。
    ///
    /// <para>
    /// 与 <see cref="RequestId"/> 的分工：RequestId 的作用域是<b>一条连接</b>，重连后从 1
    /// 重新编号；IdemToken 的作用域是<b>一个玩家</b>，重连、换机、换传输都不变。
    /// 所以「断线重发」这种最需要去重的场景，RequestId 帮不上忙，只能靠它。
    /// </para>
    /// </summary>
    public long IdemToken { get; }

    public Frame(FrameFlags flags, int msgId, int requestId, ReadOnlyMemory<byte> payload, long idemToken = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(idemToken);
        // 标志位与字段必须同源：允许「置了标志但 token 为 0」会出现两种写法各自成立、
        // 实际字节却一样的帧，接收方和发送方对同一条帧的判断就会不一致。
        flags = idemToken != 0 ? flags | FrameFlags.HasIdemToken : flags & ~FrameFlags.HasIdemToken;
        Flags = flags;
        MsgId = msgId;
        RequestId = requestId;
        Payload = payload;
        IdemToken = idemToken;
    }

    public bool IsRpcRequest  => (Flags & FrameFlags.RpcRequest) != 0;
    public bool IsRpcResponse => (Flags & FrameFlags.RpcResponse) != 0;
    public bool IsHeartbeat   => (Flags & FrameFlags.Heartbeat) != 0;
    public bool IsError       => (Flags & FrameFlags.Error) != 0;
    public bool HasIdemToken  => (Flags & FrameFlags.HasIdemToken) != 0;

    /// <summary>
    /// 把载荷抄成这一帧自己的内存。
    ///
    /// <para>
    /// 拆包器（<see cref="FrameAssembler"/>）交给你的 <see cref="Payload"/> 指向它的复用缓冲：
    /// 下一次 <c>Append</c> 就会把那块缓冲写回去。所以只要这一帧要跨出「当前这次 TryRead」，
    /// 比如入队、交给另一个线程、先攒着晚点再处理，就必须先 <c>CopyOwned()</c>——
    /// 不然消费者读到的就是生产者后来写进去的字节（同一条请求被当成另一条，或者验签时发现
    /// 载荷对不上，而这两种症状都只在忙的时候出现）。
    /// </para>
    /// <para>
    /// 用普通数组而不是池子：这些帧的生命周期由队列长度封顶（入站队列都是有界的），
    /// 而池子需要每一帧都保证 <c>Release</c>——漏一处就变成了漏块，比多一次 gen0 贵得多。
    /// </para>
    /// </summary>
    public Frame CopyOwned() => new(Flags, MsgId, RequestId, Payload.ToArray(), IdemToken);
}

/// <summary>
/// 帧布局（整数统一小端）：
/// [Length:4][Flags:1][MsgId:4][RequestId:4][IdemToken:8?][Payload:N]
/// Length = 9 + N，带 IdemToken 时 Length = 17 + N，不含自身 4 字节。
/// Length 上限由 MaxFrameSize 兜底，防止恶意大包。
/// </summary>
public static class FrameCodec
{
    public const int LengthPrefixSize = 4;
    public const int BodyHeaderSize  = 1 + 4 + 4;
    public const int BodyHeaderSizeWithIdemToken = BodyHeaderSize + 8;
    public const int HeaderSize      = LengthPrefixSize + BodyHeaderSize; // 13
    public const int HeaderSizeWithIdemToken = LengthPrefixSize + BodyHeaderSizeWithIdemToken; // 21
    public const int DefaultMaxFrameSize = 1 << 20;                      // 1 MiB

    /// <summary>按标志位算帧头长度。**读帧时必须先读 Flags 再算它**，这是变长头的全部代价。</summary>
    public static int BodyHeaderSizeOf(FrameFlags flags)
        => (flags & FrameFlags.HasIdemToken) != 0 ? BodyHeaderSizeWithIdemToken : BodyHeaderSize;

    public static int GetFrameSize(int payloadLength, FrameFlags flags = FrameFlags.None)
        => LengthPrefixSize + BodyHeaderSizeOf(flags) + payloadLength;

    public static void Write(IBufferWriter<byte> writer, in Frame frame)
    {
        var payload = frame.Payload;
        int bodyHeader = BodyHeaderSizeOf(frame.Flags);
        int headerSize = LengthPrefixSize + bodyHeader;
        var header = writer.GetSpan(headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(header, bodyHeader + payload.Length);
        header[4] = (byte)frame.Flags;
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(5, 4), frame.MsgId);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(9, 4), frame.RequestId);
        if (bodyHeader == BodyHeaderSizeWithIdemToken)
            BinaryPrimitives.WriteInt64LittleEndian(header.Slice(13, 8), frame.IdemToken);
        writer.Advance(headerSize);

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
        int size = GetFrameSize(frame.Payload.Length, frame.Flags);
        if (size > maxFrameSize)
            throw new InvalidOperationException(
                $"帧超过长度上限：msgId={frame.MsgId} 帧 {size} 字节，上限 {maxFrameSize} 字节");
        return size;
    }

    /// <summary>把一帧写进已备好的 <paramref name="destination"/>（长度必须 ≥ <see cref="EnsureFrameSize"/>）。</summary>
    public static void WriteTo(Span<byte> destination, in Frame frame)
    {
        int bodyHeader = BodyHeaderSizeOf(frame.Flags);
        BinaryPrimitives.WriteInt32LittleEndian(destination, bodyHeader + frame.Payload.Length);
        destination[4] = (byte)frame.Flags;
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(5, 4), frame.MsgId);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(9, 4), frame.RequestId);
        if (bodyHeader == BodyHeaderSizeWithIdemToken)
            BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(13, 8), frame.IdemToken);
        frame.Payload.Span.CopyTo(destination.Slice(LengthPrefixSize + bodyHeader));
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

        // 变长帧头：Flags 决定后面有没有 8 字节 IdemToken，所以必须先拿到 Flags
        // 才能判断这一帧需要多少字节。少这 1 字节就返回 false 等对端再送——
        // 直接按 9 字节头解析会把 token 的前 8 字节当成载荷，{"payload 少 8 字节" 这种错
        // 只会在业务反序列化时以看不懂的形式炸出来。
        if (input.Length < LengthPrefixSize + 1) return false;
        var flags = (FrameFlags)input.Span[LengthPrefixSize];
        int bodyHeader = BodyHeaderSizeOf(flags);
        if (bodyLen < bodyHeader)
            throw new InvalidDataException($"带幂等键的帧长度 {bodyLen} 不足以容纳 {bodyHeader} 字节帧头");

        int total = LengthPrefixSize + bodyLen;
        if (input.Length < total) return false;

        var body = input.Slice(LengthPrefixSize, bodyLen);
        int msgId = BinaryPrimitives.ReadInt32LittleEndian(body.Span.Slice(1, 4));
        int requestId = BinaryPrimitives.ReadInt32LittleEndian(body.Span.Slice(5, 4));
        long idemToken = bodyHeader == BodyHeaderSizeWithIdemToken
            ? BinaryPrimitives.ReadInt64LittleEndian(body.Span.Slice(9, 8))
            : 0;
        frame = new Frame(flags, msgId, requestId, body.Slice(bodyHeader), idemToken);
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
