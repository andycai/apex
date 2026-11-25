using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using NexTs.Distribution;
using NexTs.Protocol;

namespace NexTs.CrossServer;

/// <summary>
/// 跨服通道的线上格式。
///
/// <para>
/// 复用客户端那套 <see cref="FrameCodec"/>（已经过池化、变长头、上限校验的验证），
/// 但消息号落在**内部号段** <c>0x2000_xxxx</c>，与 <c>msg_id.json</c> 的业务号段
/// （18000+）和客户端系统号段完全分开。分开的意义不是好记，而是：客户端帧里出现
/// 内部号段时可以在闸门上一律丢弃，而不用去查"这个号是不是也被业务用了"。
/// </para>
/// <para>
/// 载荷手写小端而不是 protobuf：跨服链路两端都是同一个仓库编译出来的，
/// 加一层 protobuf 只会多一份要同步的契约，换不来任何兼容性。
/// </para>
/// </summary>
public static class CrossServerWire
{
    /// <summary>握手请求。必须是对端第一条消息。</summary>
    public const int HelloMsgId = 0x2000_0001;

    /// <summary>握手应答。</summary>
    public const int HelloAckMsgId = 0x2000_0002;

    /// <summary>一次跨服调用。</summary>
    public const int CallMsgId = 0x2000_0003;

    /// <summary>调用应答（与请求同 <c>RequestId</c>）。</summary>
    public const int CallReplyMsgId = 0x2000_0004;

    /// <summary>内部号段起点，闸门按这个判断「这不是客户端该发的东西」。</summary>
    public const int InternalMsgIdBase = 0x2000_0000;

    /// <summary>内部号段上界（含）。</summary>
    public const int InternalMsgIdEnd = 0x2FFF_FFFF;

    /// <summary>
    /// 跨服<b>业务</b>消息号的起点。
    ///
    /// <para>
    /// 与内部号段分开是必须的：内部号段里住着 Hello/Call/应答这几个控制帧，
    /// 一旦业务消息也用这一段，闸门就再也分不清「对端转发过来的业务调用」和
    /// 「对端直接发的控制帧」——而后者能把连接打进未握手状态。
    /// </para>
    /// </summary>
    public const int BusinessMsgIdBase = 0x3000_0000;

    /// <summary>HMAC 输入里区分用途的前缀。少了它，同一条握手摘要就有可能被挪去当别的东西用。</summary>
    private const string HandshakeContext = "nexts-cross/hello/v1";

    public static bool IsInternalMsgId(int msgId) => msgId >= InternalMsgIdBase && msgId <= InternalMsgIdEnd;

    /// <summary>是不是通道自身的控制帧。控制帧永远不能当成业务调用的目标消息号。</summary>
    public static bool IsControlMsgId(int msgId)
        => msgId == HelloMsgId || msgId == HelloAckMsgId || msgId == CallMsgId || msgId == CallReplyMsgId;

    /// <summary>握手载荷：nodeId 长度(4) + nodeId + nonce(8) + hmac(32)。</summary>
    public static byte[] EncodeHello(string nodeId, ulong nonce, ReadOnlySpan<byte> secret)
    {
        if (string.IsNullOrEmpty(nodeId)) throw new ArgumentException("节点名不能为空", nameof(nodeId));
        var idBytes = Encoding.UTF8.GetBytes(nodeId);
        if (idBytes.Length > 255) throw new ArgumentException($"节点名过长（{idBytes.Length} 字节）", nameof(nodeId));

        var payload = new byte[4 + idBytes.Length + 8 + 32];
        BinaryPrimitives.WriteInt32LittleEndian(payload, idBytes.Length);
        idBytes.CopyTo(payload, 4);
        var nonceOffset = 4 + idBytes.Length;
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(nonceOffset), nonce);

        var mac = ComputeHandshakeMac(nodeId, nonce, secret);
        mac.CopyTo(payload, nonceOffset + 8);
        return payload;
    }

    /// <summary>
    /// 解握手并**常量时间**比对摘要。失败返回 false，调用方必须立刻断开——
    /// 返回一个"未认证的连接"让它继续收帧，等于把鉴权做成摆设。
    /// </summary>
    public static bool TryDecodeHello(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> secret, out string nodeId)
    {
        nodeId = string.Empty;
        if (payload.Length < 4) return false;

        int idLength = BinaryPrimitives.ReadInt32LittleEndian(payload);
        if (idLength <= 0 || idLength > 255 || payload.Length != 4 + idLength + 8 + 32) return false;

        var idBytes = payload.Slice(4, idLength);
        nodeId = Encoding.UTF8.GetString(idBytes);
        var nonceOffset = 4 + idLength;
        var nonce = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(nonceOffset, 8));
        var presented = payload.Slice(nonceOffset + 8, 32);

        Span<byte> expected = stackalloc byte[32];
        ComputeHandshakeMac(nodeId, nonce, secret).CopyTo(expected);
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }

    private static byte[] ComputeHandshakeMac(string nodeId, ulong nonce, ReadOnlySpan<byte> secret)
    {
        using var hmac = new HMACSHA256(secret.ToArray());
        var context = Encoding.UTF8.GetBytes(HandshakeContext);
        var idBytes = Encoding.UTF8.GetBytes(nodeId);
        var buffer = new byte[context.Length + idBytes.Length + 8];
        context.CopyTo(buffer, 0);
        idBytes.CopyTo(buffer, context.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(context.Length + idBytes.Length), nonce);
        return hmac.ComputeHash(buffer);
    }

    /// <summary>调用载荷：uid(8) + idemToken(8) + 目标 msgId(4) + 业务载荷。</summary>
    public static byte[] EncodeCall(in CrossServerRequest request)
    {
        var payload = request.Payload;
        var buffer = new byte[20 + payload.Length];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, request.Uid);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8), request.IdemToken);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(16), request.MsgId);
        payload.Span.CopyTo(buffer.AsSpan(20));
        return buffer;
    }

    public static bool TryDecodeCall(ReadOnlySpan<byte> payload, out CrossServerRequest request)
    {
        request = default;
        if (payload.Length < 20) return false;

        var uid = BinaryPrimitives.ReadInt64LittleEndian(payload);
        var idem = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(8));
        var msgId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(16));
        request = new CrossServerRequest(string.Empty, msgId, idem, payload.Slice(20).ToArray(), uid);
        return true;
    }
}
