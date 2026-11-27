using Apex.Protocol;

namespace Apex.Push;

/// <summary>
/// 向一个推送组广播。
///
/// <para>
/// 两件事是这里唯一的价值：<b>payload 只序列化一次</b>，<b>帧只编码一次</b>。
/// 200 人联盟的频道消息如果逐个成员 <c>NotifyAsync</c>，同一段 protobuf 要被序列化 200 次、
/// 帧头要被拼 200 次——而这些字节逐字节相同。编码一次之后 200 条连接共享同一个
/// <c>byte[]</c>（只读，队列不会改动它）。
/// </para>
/// <para>
/// <b>非阻塞。</b> 本方法只做入队，不 <c>await</c> 任何一次真实写入，
/// 因此 200 个成员里有 1 个卡死不会让剩下 199 个等满 <c>SendTimeout</c>。
/// 写出去的成本摊到各连接自己的抽水循环上（见 <c>Session/OutboundQueue.cs</c>）。
/// </para>
/// <para>
/// 顺带的取舍：因为是「入队即成功」，本方法返回时对端还没收到。要「确认送达」的业务
/// （比如结算广播）应该走 RPC 而不是这里——推送语义就是「尽力而为」。
/// </para>
/// </summary>
public sealed class PushBroadcaster
{
    private readonly PushGroups _groups;
    private readonly IMessageSerializer _serializer;
    private readonly int _maxFrameSize;

    public PushBroadcaster(PushGroups groups, IMessageSerializer serializer, int maxFrameSize)
    {
        _groups = groups ?? throw new ArgumentNullException(nameof(groups));
        _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
        if (maxFrameSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFrameSize), "帧长度上限必须为正数");
        _maxFrameSize = maxFrameSize;
    }

    /// <summary>
    /// 向组内所有在线成员推一条 Notify 帧。
    ///
    /// <para>
    /// 编码用的是 <c>ServerOptions.MaxFrameSize</c>，而每条连接自己还有
    /// 「与 <c>connection.MaxFrameSize</c> 取小者」的限制。任一成员的连接比全局上限更小时，
    /// 那一条会在 <c>Session.TryEnqueuePush</c> 抛 <see cref="InvalidOperationException"/>——
    /// 这里<b>不</b>吞掉它：同一台服务器上出现两种帧上限，说明配置本身有问题，
    /// 悄悄少发给一部分玩家比抛错更难查。混合传输（TCP + KCP）时由服务器按传输拆环境。
    /// </para>
    /// </summary>
    /// <param name="minProtocol">
    /// 这条推送最早在哪个协议版本存在（0 = 所有版本）。低于它的连接收不到——
    /// 老客户端收到一条它不认识的推送，症状是「解析失败」或更糟：按旧形状解读。
    /// 跳过记在 <see cref="PushResult.Dropped"/> 里，和队列满的丢弃分开不了，但都不该静默。
    /// </param>
    public PushResult Broadcast(PushChannel channel, int msgId, object message, int minProtocol = 0)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));

        var members = _groups.Members(channel);
        if (members.Length == 0) return new PushResult(0, 0, 0);

        var payload = _serializer.Serialize(msgId, message);
        var frame = new Frame(FrameFlags.Notify, msgId, 0, payload);
        var encoded = FrameCodec.ToArray(frame, _maxFrameSize);

        int accepted = 0, dropped = 0;
        foreach (var session in members)
        {
            // 未声明版本（0）的连接照发：那是灰度期还没升级的客户端，
            // 它们本来就在收这些推送，不能因为「没声明」把它们排除在外。
            if (minProtocol > 0 && session.ProtocolVersion > 0 && session.ProtocolVersion < minProtocol)
            {
                dropped++;
                continue;
            }

            if (session.TryEnqueuePush(encoded)) accepted++;
            else dropped++;
        }

        return new PushResult(members.Length, accepted, dropped);
    }

    /// <summary>组内在线人数。业务用它区分「没人订阅」与「推送丢了」。</summary>
    public int OnlineCount(PushChannel channel) => _groups.Count(channel);
}
