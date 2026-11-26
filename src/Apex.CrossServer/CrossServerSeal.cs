using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Apex.Protocol;

namespace Apex.CrossServer;

/// <summary>
/// 已握手连接的逐帧完整性：每帧带序号与 HMAC，序号严格递增挡重放。
///
/// <para>
/// 存在的理由不是「加密」（这条链路仍可能明文），而是<b>两端之外的人改不了、也重放不了</b>：
/// 握手摘要只覆盖 Hello 一次，之后所有 <see cref="CrossServerWire.CallMsgId"/> 帧的
/// uid 与载荷在外面是完全裸的，中间人把 uid 从 7 改成 8 就能让对端给另一个玩家结算。
/// </para>
/// <para>
/// Hello 本身靠 HMAC 认证，但其 nonce 由发起方自选、服务端不记账，所以一条<b>合法的 Hello 可以被原样重放</b>。
/// 重放换不到任何干货：帧密钥依赖服务端新出的 serverNonce，攻击者没有 secret 就算不出密钥，
/// 一帧都发不出，这条连接会在认证前就被握手超时回收（见 <c>CrossServerNode.SweepHandshakesAsync</c>）。
/// 残留风险只剩「在超时窗口内多占几个连接槽」，不是冒充。
/// </para>
/// <para>
/// 序号用「严格等于期望值」而不是滑动窗口：TCP 有序不丢，所以乱序、重复、跳号只可能是
/// 攻击或串线，两种都必须断链。窗口只会给重放留出位置，换不来任何容错。
/// </para>
/// <para>
/// 本类<b>不是</b>线程安全的：写侧由一条连接的发送闸门串行，读侧由单读者串行。
/// 跨服连接数是个位数到几十，把这两个约束交给<em>结构</em>而不是锁，比每帧抢锁便宜。
/// </para>
/// </summary>
public sealed class CrossServerSeal
{
    /// <summary>帧内序号长度。</summary>
    public const int SeqSize = 8;

    /// <summary>帧内 MAC 长度（HMAC-SHA256）。</summary>
    public const int MacSize = 32;

    /// <summary>逐帧开销：序号 + MAC。大帧预算要把它算进去，否则 <c>MaxFrameSize</c> 边界会移位。</summary>
    public const int Overhead = SeqSize + MacSize;

    /// <summary>MAC 输入的用途前缀，与握手/应答/派生的前缀互不共用。</summary>
    private const string Context = "apex-cross/frame/v1";

    private readonly byte[] _key;
    private long _nextSendSeq;
    private long _expectedInboundSeq;

    public CrossServerSeal(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != MacSize)
            throw new ArgumentException($"逐帧密钥必须是 {MacSize} 字节", nameof(key));
        _key = key;
    }

    /// <summary>已封出的帧数（下一条要用的序号）。</summary>
    public long NextSendSeq => _nextSendSeq;

    /// <summary>下一条允许入站的序号。落后者即被判为重放/乱序。</summary>
    public long ExpectedInboundSeq => _expectedInboundSeq;

    /// <summary>
    /// 封一帧：载荷变成 <c>序号(8) + MAC(32) + 原载荷</c>。
    /// MAC 覆盖帧头（msgId / flags / requestId）与载荷——只覆盖载荷的话，
    /// 改一个 requestId 就能把应答错配到另一笔调用上。
    /// </summary>
    public Frame Seal(in Frame frame)
    {
        long seq = _nextSendSeq++;
        var payload = new byte[Overhead + frame.Payload.Length];
        BinaryPrimitives.WriteInt64LittleEndian(payload, seq);
        frame.Payload.Span.CopyTo(payload.AsSpan(Overhead));
        Mac(seq, frame, frame.Payload.Span).CopyTo(payload.AsSpan(SeqSize));
        return new Frame(frame.Flags, frame.MsgId, frame.RequestId, payload);
    }

    /// <summary>
    /// 拆一帧并校验。返回 false 时调用方<b>必须断链</b>，且要留下原因——
    /// 继续用一条已被改过的连接，等于把鉴权之后的所有保证一起作废。
    /// </summary>
    public bool TryOpen(in Frame sealedFrame, out Frame frame, out string reason)
    {
        frame = default;

        if (sealedFrame.Payload.Length < Overhead)
        {
            reason = $"帧长 {sealedFrame.Payload.Length} 不足逐帧开销 {Overhead}";
            return false;
        }

        var payload = sealedFrame.Payload.Span;
        long seq = BinaryPrimitives.ReadInt64LittleEndian(payload);
        var presented = payload.Slice(SeqSize, MacSize);
        var body = payload.Slice(Overhead);

        Span<byte> expected = stackalloc byte[MacSize];
        Mac(seq, sealedFrame, body).CopyTo(expected);
        if (!CryptographicOperations.FixedTimeEquals(presented, expected))
        {
            reason = "MAC 不匹配（帧被改过，或两端密钥不一致）";
            return false;
        }

        // 先验 MAC 再判序号：反过来的话，攻击者用一个乱序号就能让本端吐出「期望值」
        // 这类内部状态，而那条日志本该只在合法对端出问题时才出现。
        if (seq != _expectedInboundSeq)
        {
            reason = $"序号不是期望值（收到 {seq}，期望 {_expectedInboundSeq}）：重放或乱序";
            return false;
        }

        _expectedInboundSeq++;
        frame = new Frame(sealedFrame.Flags, sealedFrame.MsgId, sealedFrame.RequestId,
            sealedFrame.Payload.Slice(Overhead));
        reason = string.Empty;
        return true;
    }

    private byte[] Mac(long seq, in Frame frame, ReadOnlySpan<byte> body)
    {
        var context = Encoding.UTF8.GetBytes(Context);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt64LittleEndian(header, seq);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], frame.MsgId);
        header[12] = (byte)frame.Flags;

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _key);
        hmac.AppendData(context);
        hmac.AppendData(header);
        Span<byte> requestId = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(requestId, frame.RequestId);
        hmac.AppendData(requestId);
        hmac.AppendData(body);
        return hmac.GetHashAndReset();
    }
}
