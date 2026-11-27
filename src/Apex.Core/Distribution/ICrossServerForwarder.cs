namespace Apex.Distribution;

/// <summary>
/// 一次转发的结果。<see cref="Payload"/> 已经是对端序列化好的应答字节，
/// 本节点原样塞进 <c>RpcResponse</c> 帧——再反序列化一次再序列化一次，只会让两端契约版本
/// 对不上时多一层“看起来是本地处理”的假象。
/// </summary>
public readonly record struct ForwardedReply(bool Ok, ReadOnlyMemory<byte> Payload, string? Error)
{
    public static ForwardedReply Success(ReadOnlyMemory<byte> payload) => new(true, payload, null);

    public static ForwardedReply Failure(string error) => new(false, ReadOnlyMemory<byte>.Empty, error);
}

/// <summary>
/// 把一条“本节点不负责”的请求转给它的 owner 节点。
///
/// <para>
/// 为什么需要它：玩家归属判定（<c>PlayerRouter</c>）决定「这个 uid 的写在哪个进程里」，
/// 而客户端连到哪台机器是负载均衡器决定的，两者对不上的概率在扩容/缩容/重连时接近 1。
/// 只回一个 <c>WrongNode</c> 的话，这个代价被推给客户端（重连到正确的节点——但它不知道是哪台），
/// 表现就是「扩容后一部分人登录不了」。转发的代价是一次内部往返，收益是任何节点都能接任何连接。
/// </para>
///
/// <para>
/// 实现在 <c>Apex.CrossServer</c> 里（本层没有网络依赖）。转发的语义边界：
/// 只转发<b>请求</b>，不转发「对端也判不出归属」的请求——那说明归属表和实际拓扑已经不一致，
/// 继续转发会在集群里画圈。
/// </para>
/// </summary>
public interface ICrossServerForwarder
{
    /// <param name="targetNode">owner 节点名（来自归属判定，不是客户端说的）。</param>
    /// <param name="msgId">原始消息号；对端按它分发。</param>
    /// <param name="idemToken">幂等键：必须原样带上，否则「客户端重试」在对端会变成第二次执行。</param>
    /// <param name="payload">已经反序列化过、又要原样转发的请求字节。</param>
    /// <param name="uid">请求所属玩家；对端用它再判一次归属（防配置漂移）。</param>
    Task<ForwardedReply> ForwardAsync(
        string targetNode, int msgId, long idemToken, ReadOnlyMemory<byte> payload, long uid,
        CancellationToken ct);
}
