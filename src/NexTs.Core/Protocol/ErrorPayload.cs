using System;
using System.Buffers.Binary;
using System.Text;

namespace NexTs.Protocol;

/// <summary>
/// Error 帧的 Payload 布局：<c>[Code:int32 LE][UTF8 文本]</c>。
///
/// 之前 Payload 只有一段 UTF8 文本，且文本直接取自 <c>ex.Message</c>——
/// 那等于把仓储连接串、驱动内部类型、文件路径原样发给对端。
/// 现在码是机器可读的稳定部分，文本只用来说人话，且由服务端决定写什么。
/// </summary>
public readonly record struct ErrorPayload(int Code, string Message)
{
    public const int HeaderSize = 4;

    public byte[] Encode()
    {
        var text = Encoding.UTF8.GetBytes(Message);
        var buffer = new byte[HeaderSize + text.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, HeaderSize), Code);
        text.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    public static ErrorPayload Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < HeaderSize)
            // 老版本对端只发了文本：按 Internal 收下，总比抛异常给调用方好
            return new ErrorPayload(ErrorCodes.Internal, Encoding.UTF8.GetString(payload));
        int code = BinaryPrimitives.ReadInt32LittleEndian(payload[..HeaderSize]);
        return new ErrorPayload(code, Encoding.UTF8.GetString(payload[HeaderSize..]));
    }
}
