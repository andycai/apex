using Apex.Distribution;

namespace Apex.CrossServer;

/// <summary>
/// 把「本节点不负责的玩家请求」转给 owner 节点（<see cref="ICrossServerForwarder"/> 的实现）。
///
/// <para>
/// 这一层的全部价值在于<b>让客户端连到哪台机器都能工作</b>：归属判定决定「这个 uid 的写在哪个进程里」，
/// 而连到哪台是负载均衡器决定的。扩容后新连接必然有一部分落在非 owner 上，
/// 只回 <c>WrongNode</c> 的代价是那部分玩家登录不了（客户端并不知道该连哪台）。
/// </para>
///
/// <para>
/// 三条边界，都是踩出来的：
/// </para>
/// <list type="number">
/// <item><b>不转给自己</b>：归属判定说别的节点、而目标恰好是本机，说明拓扑和路由表已经不一致。
/// 再转一次就是集群里画圈，最终以「所有节点互相等待直到超时」的形式炸掉——这种故障极难定位，
/// 所以宁可当场报错。</item>
/// <item><b>幂等键原样带上</b>：客户端重试是同一条请求的重发，丢掉 token 会让对端执行第二次。</item>
/// <item><b>失败不重试</b>：<see cref="CrossServerClient"/> 已经对「连不上」做了 2s 退避，
/// 在这一层再套一层重试，会让一次转发占用两次 <c>CallTimeout</c>，而客户端那边只看到超时。</item>
/// </list>
/// </summary>
public sealed class CrossServerForwarder : ICrossServerForwarder
{
    private readonly CrossServerClient _client;
    private readonly string _self;
    private long _forwarded;
    private long _failed;
    private long _refusedToSelf;
    private long _seen;

    public CrossServerForwarder(CrossServerClient client, string selfNode)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _self = string.IsNullOrWhiteSpace(selfNode)
            ? throw new ArgumentException("转发器必须知道自己是谁：没有本节点名就判不出「转给自己」", nameof(selfNode))
            : selfNode;
    }

    /// <summary>成功转发并拿到对端应答的次数。</summary>
    public long Forwarded => Interlocked.Read(ref _forwarded);

    /// <summary>转发失败（对端不可达、超时、对端拒绝）的次数。</summary>
    public long Failed => Interlocked.Read(ref _failed);

    /// <summary>本该转给别的节点、结果指回自己的次数（配置漂移的硬信号，应该恒为 0）。</summary>
    public long RefusedToSelf => Interlocked.Read(ref _refusedToSelf);

    /// <summary>收到过多少次转发请求（含被拒绝的）。</summary>
    public long Seen => Interlocked.Read(ref _seen);

    public async Task<ForwardedReply> ForwardAsync(
        string targetNode, int msgId, long idemToken, ReadOnlyMemory<byte> payload, long uid,
        CancellationToken ct)
    {
        Interlocked.Increment(ref _seen);

        if (string.IsNullOrEmpty(targetNode))
            return Refuse("归属判定没有给出 owner 节点名");

        if (string.Equals(targetNode, _self, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _refusedToSelf);
            return Refuse($"归属判定把 uid={uid} 指回了本节点（{_self}），拒绝转给自己");
        }

        CrossServerReply reply;
        try
        {
            reply = await _client
                .CallAsync(new CrossServerRequest(targetNode, msgId, idemToken, payload, uid), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failed);
            // 异常文本只进日志：回给客户端的消息由调用方决定（不要把内部异常文本回出去）。
            return ForwardedReply.Failure(Describe(ex));
        }

        if (!reply.IsSuccess)
        {
            Interlocked.Increment(ref _failed);
            return ForwardedReply.Failure(reply.Error ?? "对端没有给出失败原因");
        }

        Interlocked.Increment(ref _forwarded);
        return ForwardedReply.Success(reply.Payload);
    }

    private ForwardedReply Refuse(string error)
    {
        Interlocked.Increment(ref _failed);
        return ForwardedReply.Failure(error);
    }

    /// <summary>
    /// 把异常压成一句能进日志的人话。分类型是因为处置完全不同：
    /// 「对端不存在」要去查成员表，「超时」要去查对端卡在哪，「连不上」要去查网络。
    /// </summary>
    private static string Describe(Exception ex) => ex switch
    {
        TimeoutException => "对端在超时内没有应答",
        IOException => ex.Message,
        _ => $"{ex.GetType().Name}: {ex.Message}",
    };
}
