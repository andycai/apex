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
/// 跨服通道某一刻的健康快照。
/// <para>
/// <see cref="FrameRejects"/> 是<b>安全信号</b>：正常情况下恒为 0，非零意味着有人能往这条
/// 链路上写字节、两端密钥已经不一致，或者对端在发连帧头都不成立的字节。
/// <see cref="CloseHandlerFaults"/> 非零说明日志链路本身有 bug（订阅者抛异常）。
/// </para>
/// </summary>
/// <param name="Links">此刻已**认证**的入站连接数（握手完成且发过至少一条验签通过的帧）。</param>
/// <param name="FrameRejects">累计被拒的入站帧（验签失败 + 拆帧失败）。</param>
/// <param name="Closes">累计关闭的连接数（无论有没有订阅者）。</param>
/// <param name="ConnectionRejects">
/// 因为连接数超过 <c>MaxConnections</c> 而被立刻关掉的入站连接数。
/// 它与 <see cref="FrameRejects"/> 分开：那个是「对端发的东西不对」，这个是「本端坐满了」——
/// 两种数的处置完全不同（前者怀疑攻击/密钥不一致，后者该扩容或查对端为什么重连不停）。
/// </param>
/// <param name="CloseHandlerFaults">订阅关闭事件的处理器自己抛出的异常数。</param>
public readonly record struct MeshStats(
    int Links,
    long FrameRejects,
    long Closes,
    long CloseHandlerFaults,
    long ConnectionRejects = 0)
{
    /// <summary>全零快照：没有跨服通道时用它。</summary>
    public static MeshStats Empty => default;
}

/// <summary>
/// 会主动报告「链路什么时候断了」的转发器。
/// <para>
/// 不塞进 <see cref="ICrossServerForwarder"/>：单节点与测试桩没有链路，逼它们实现一组
/// 永远返回 0 的成员，只会让「实现了这个接口」不再等于「真的有观测」。
/// </para>
/// <para>
/// 事件而不是日志行：这一层不知道宿主怎么记录。但一定要有人记录——
/// 「对端说连不上，本端一点动静都没有」是跨服排障里最常见的僵局。
/// </para>
/// </summary>
public interface IMeshObservability
{
    /// <summary>某条连接被关闭：<c>(对端自报的节点名, 原因)</c>。握手前进来的连接节点名可能为空。</summary>
    event Action<string, string>? LinkClosed;

    /// <summary>读一次快照。只读：观测不是控制面。</summary>
    MeshStats Snapshot();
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
