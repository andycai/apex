using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Apex.Distribution;
using Apex.Protocol;

namespace Apex.CrossServer;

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

    /// <summary>
    /// master 下发的成员表。走内部号段（0x2xxxxxxx），与业务号段分开：
    /// 业务方不该收到、也不该能伪造一条「这条链路的节点表」。
    /// </summary>
    public const int MembershipMsgId = 0x2000_0005;

    /// <summary>
    /// 探活帧：不改任何状态，回包是本端成员表的版本号（4 字节）。
    /// 以前拿「重放成员表」当探活，于是对端表版本比探针高时探活会被判成
    /// 「版本不新」——把「对方还活着」和一个无关的不变量绑在了一起。
    /// </summary>
    public const int PingMsgId = 0x2000_0006;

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
    private const string HandshakeContext = "apex-cross/hello/v1";

    /// <summary>握手应答的 HMAC 前缀。与逐帧 MAC 分开：一张 ack 摘要不能挪去当某一帧的 MAC 用。</summary>
    private const string HelloAckContext = "apex-cross/helloack/v1";

    /// <summary>逐帧 MAC 密钥的派生前缀（KDF）。与帧 MAC 本身的前缀也不共用。</summary>
    private const string FrameKeyContext = "apex-cross/kdf/v1";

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
        => TryDecodeHello(payload, secret, out nodeId, out _);

    /// <summary>
    /// 解握手并取回对端 nonce。nonce 是逐帧密钥的一半：不取回来，逐帧 MAC 的密钥就只能两端各自猜。
    /// </summary>
    public static bool TryDecodeHello(
        ReadOnlySpan<byte> payload, ReadOnlySpan<byte> secret, out string nodeId, out ulong nonce)
    {
        nodeId = string.Empty;
        nonce = 0;
        if (payload.Length < 4) return false;

        int idLength = BinaryPrimitives.ReadInt32LittleEndian(payload);
        if (idLength <= 0 || idLength > 255 || payload.Length != 4 + idLength + 8 + 32) return false;

        var idBytes = payload.Slice(4, idLength);
        nodeId = Encoding.UTF8.GetString(idBytes);
        var nonceOffset = 4 + idLength;
        nonce = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(nonceOffset, 8));
        var presented = payload.Slice(nonceOffset + 8, 32);

        Span<byte> expected = stackalloc byte[32];
        ComputeHandshakeMac(nodeId, nonce, secret).CopyTo(expected);
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }

    /// <summary>
    /// 握手应答载荷：serverNonce(8) + mac(32)。
    ///
    /// <para>
    /// 应答必须带摘要，否则「连到一个假节点」和「连到真节点」在客户端看来一模一样：
    /// 假节点只要回 8 个字节的 nonce，客户端就会开始按派生密钥发帧，而那把密钥是可算的——
    /// 摘要证明对端真的知道 secret，也就顺带做了密钥确认。
    /// </para>
    /// </summary>
    public static byte[] EncodeHelloAck(ulong clientNonce, ulong serverNonce, ReadOnlySpan<byte> secret)
    {
        var payload = new byte[8 + 32];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, serverNonce);
        ComputeHelloAckMac(clientNonce, serverNonce, secret).CopyTo(payload, 8);
        return payload;
    }

    /// <summary>验握手应答并取回服务端 nonce。摘要不匹配返回 false，调用方必须断开。</summary>
    public static bool TryDecodeHelloAck(
        ReadOnlySpan<byte> payload, ulong clientNonce, ReadOnlySpan<byte> secret, out ulong serverNonce)
    {
        serverNonce = 0;
        if (payload.Length != 8 + 32) return false;

        serverNonce = BinaryPrimitives.ReadUInt64LittleEndian(payload);
        Span<byte> expected = stackalloc byte[32];
        ComputeHelloAckMac(clientNonce, serverNonce, secret).CopyTo(expected);
        return CryptographicOperations.FixedTimeEquals(payload.Slice(8, 32), expected);
    }

    private static byte[] ComputeHelloAckMac(ulong clientNonce, ulong serverNonce, ReadOnlySpan<byte> secret)
    {
        using var hmac = new HMACSHA256(secret.ToArray());
        var context = Encoding.UTF8.GetBytes(HelloAckContext);
        var buffer = new byte[context.Length + 16];
        context.CopyTo(buffer, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(context.Length), clientNonce);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(context.Length + 8), serverNonce);
        return hmac.ComputeHash(buffer);
    }

    /// <summary>
    /// 逐帧 MAC 的会话密钥：secret 与双方 nonce 一起派生，每条连接一把。
    ///
    /// <para>
    /// 两条连接共用一把密钥时，把 A 连接上抓到的一帧搬到 B 连接上就能通过 MAC 校验；
    /// 把 nonce 绑进来之后，帧只在它自己那条连接里有效。
    /// </para>
    /// </summary>
    public static byte[] DeriveFrameKey(ReadOnlySpan<byte> secret, ulong clientNonce, ulong serverNonce)
    {
        using var hmac = new HMACSHA256(secret.ToArray());
        var context = Encoding.UTF8.GetBytes(FrameKeyContext);
        var buffer = new byte[context.Length + 16];
        context.CopyTo(buffer, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(context.Length), clientNonce);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(context.Length + 8), serverNonce);
        return hmac.ComputeHash(buffer);
    }

    /// <summary>
    /// 握手 nonce。非零只是为了避免出现「一串 0」这种测试里看不出差异的值；
    /// 安全性不靠它是否唯一，而靠它参与派生后每条连接一把密钥。
    /// </summary>
    public static ulong NewNonce()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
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

    /// <summary>
    /// 成员表载荷：版本(4) + 条数(4) + N×(名字长度(2) + 名字 UTF8 + 地址长度(2) + 地址 UTF8)。
    /// 地址用字符串而不是 ip(4)+port(2)：master 下发的是运维写的东西，字符串才能在报错时原样念出来。
    /// </summary>
    public static byte[] EncodeMembership(int version, IEnumerable<KeyValuePair<string, EndpointAddress>> entries)
    {
        var list = entries as IReadOnlyCollection<KeyValuePair<string, EndpointAddress>> ?? entries.ToList();
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(version);
        w.Write(list.Count);
        foreach (var pair in list)
        {
            WriteString(w, pair.Key);
            WriteString(w, pair.Value.ToString());
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeMembership(
        ReadOnlySpan<byte> payload, out int version, out Dictionary<string, EndpointAddress> entries)
    {
        version = 0;
        entries = new Dictionary<string, EndpointAddress>(StringComparer.Ordinal);
        if (payload.Length < 8) return false;

        version = BinaryPrimitives.ReadInt32LittleEndian(payload);
        int count = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4));
        if (count < 0) return false;

        // 长度前缀会被对端随意填：先按剩余字节设上限，避免一条坏帧让我们按 2GB 分配。
        if (count > payload.Length) return false;

        int offset = 8;
        for (int i = 0; i < count; i++)
        {
            if (!TryReadString(payload, ref offset, out string node)) return false;
            if (!TryReadString(payload, ref offset, out string address)) return false;
            if (!EndpointAddress.TryParse(address, out var parsed)) return false;
            entries[node] = parsed;
        }
        return true;
    }

    private static void WriteString(BinaryWriter w, string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    private static bool TryReadString(ReadOnlySpan<byte> payload, ref int offset, out string value)
    {
        value = string.Empty;
        if (offset + 2 > payload.Length) return false;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset));
        offset += 2;
        if (offset + length > payload.Length) return false;
        value = System.Text.Encoding.UTF8.GetString(payload.Slice(offset, length));
        offset += length;
        return true;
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
