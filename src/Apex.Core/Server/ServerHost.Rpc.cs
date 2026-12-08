using System.Buffers.Binary;
using Apex.Actors;
using Apex.Protocol;
using Apex.Routing;
using Apex.Rpc;
using Apex.Sessions;

namespace Apex.Server;

public sealed partial class ServerHost
{
    // 传输的单读循环只处理应答；不执行中间件或业务 handler，业务仍由 Session 队列串行。
    internal void ProcessRpcResponse(Session session, InboundFrame inbound)
    {
        try
        {
            if (!session.TryConsumeMessage()) return;
            if (_options.RequireAuthentication && !session.IsAuthenticated && !_anonymousMsgIds.Contains(inbound.MsgId))
                return;
            if (inbound.Flags != FrameFlags.RpcResponse && inbound.Flags != (FrameFlags.RpcResponse | FrameFlags.Error))
                throw new RpcProtocolException("RPC 响应标记非法");
            session.CompleteRpc(inbound);
        }
        catch (Exception ex) { Error?.Invoke(ex); }
    }

    /// <summary>异常类型 -> 契约错误码。只有这几种是「客户端可以据此行动」的。</summary>
    private static int CodeOf(Exception ex) => ex switch
    {
        UnknownMessageException => ErrorCodes.NotFound,
        UnauthenticatedException => ErrorCodes.Unauthorized,
        RpcProtocolException => ErrorCodes.BadRequest,
        RateLimitedException => ErrorCodes.RateLimited,
        OperationCanceledException => ErrorCodes.Unavailable,
        _ => ErrorCodes.Internal,
    };

    /// <summary>给对端看的一句话。内部异常只回类型名，不回消息体。</summary>
    private static string Describe(Exception ex) => ex switch
    {
        UnknownMessageException unknown => unknown.Message,
        UnauthenticatedException unauthenticated => unauthenticated.Message,
        RpcProtocolException protocol => protocol.Message,
        RateLimitedException limited => limited.Message,
        ActorOutcomeUnknownException => "请求已受理，但没能确认结果：请刷新后再操作，不要原样重试",
        OperationCanceledException => "服务正在停机",
        _ => "服务端内部错误",
    };

    /// <summary>
    /// 给缓存的响应帧换上这次请求的 <paramref name="requestId"/>。
    ///
    /// <para>
    /// 跨连接重放必须换：RequestId 是**按连接**分配的，重连后客户端的第一次请求通常又是 1。
    /// 原样发回旧 RequestId，客户端匹配不上，只能等到 RPC 超时——于是「做了去重」的用户体验
    /// 比「没做去重」还差（至少没去重时会再执行一次并回来）。
    /// </para>
    /// <para>
    /// 复制而不是原地改：同一份缓存帧可能被两条连接同时重放，原地改会让它们互相覆盖
    /// 对方的 RequestId。重放本身就是罕见路径，一次拷贝无所谓。
    /// </para>
    /// </summary>
    private static byte[] RewriteRequestId(byte[] encodedFrame, int requestId)
    {
        // 布局：[Length:4][Flags:1][MsgId:4][RequestId:4][...]，RequestId 在第 9 字节。
        const int RequestIdOffset = FrameCodec.LengthPrefixSize + 1 + 4;
        var copy = (byte[])encodedFrame.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(RequestIdOffset, 4), requestId);
        return copy;
    }

    private async ValueTask TerminalAsync(Session session, MessageContext ctx, CancellationToken ct)
    {
        if (ctx.ShortCircuited) return;
        ctx.Reply = await Router.DispatchAsync(session, ctx.MsgId, ctx.Message, ct).ConfigureAwait(false);
    }

    private readonly struct DedupeHandle
    {
        private DedupeHandle(bool isPlayer, RequestDeduplicator.Key local, PlayerDedupeKey player, string lease)
        {
            IsPlayer = isPlayer;
            Local = local;
            Player = player;
            Lease = lease;
        }

        public bool IsPlayer { get; }
        public RequestDeduplicator.Key Local { get; }
        public PlayerDedupeKey Player { get; }
        public string Lease { get; }

        public static DedupeHandle ForConnection(in RequestDeduplicator.Key key, string? lease) =>
            new(false, key, default, lease ?? string.Empty);

        public static DedupeHandle ForPlayer(in PlayerDedupeKey key, string lease) =>
            new(true, default, key, lease);
    }

    /// <summary>
    /// 完成一次去重登记。<paramref name="frame"/> 为 null 表示「已完成、无事可回」（Notify 那次），
    /// 和 <see cref="RequestDeduplicator.CompleteWithoutReply"/> 是同一套语义。
    /// </summary>
    private async ValueTask CompleteDedupeAsync(DedupeHandle handle, byte[]? frame)
    {
        if (handle.IsPlayer)
        {
            await _playerDedupe!
                .CompleteAsync(handle.Player, handle.Lease, frame ?? Array.Empty<byte>(), CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        if (frame is null) _dedupe!.CompleteWithoutReply(handle.Local, handle.Lease);
        else _dedupe!.Complete(handle.Local, handle.Lease, frame);
    }

    /// <summary>释放登记，让同一个键可以重新开始（执行失败、没执行到的情况）。</summary>
    private async ValueTask ForgetDedupeAsync(DedupeHandle handle)
    {
        if (handle.IsPlayer)
        {
            await _playerDedupe!.ForgetAsync(handle.Player, handle.Lease, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        _dedupe!.Forget(handle.Local, handle.Lease);
    }

    /// <summary>
    /// 按用途配额。<see cref="ServerOptions.Quotas"/> 为 null 或未认证时退回按连接计（登录本身就该被限速），
    /// 否则问共享表。
    ///
    /// <para>
    /// 共享表抛异常时**放行**：配额是保护 CPU 的闸门，把它变成「Redis 一抖全站 429」
    /// 是把可用性问题放大成业务中断。放行的代价是一段时间内限流失效，这比拒绝所有请求小得多。
    /// </para>
    /// </summary>
    private async ValueTask<bool> QuotaAllowsAsync(Session session, int msgId, MessageQuota quota)
    {
        if (_quotaStore is null || session.UserId == 0) return session.TryConsumeQuota(msgId, quota);

        try
        {
            return await _quotaStore.TryConsumeAsync(session.UserId, msgId, quota, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Notify($"配额表不可用，已放行 uid={session.UserId} msg={msgId}：{ex.Message}");
            return true;
        }
    }

    private async Task RecordBindingAsync(long uid, Session session)
    {
        try
        {
            var binding = new PlayerBinding(
                uid, _options.NodeId ?? string.Empty, session.Id,
                _options.Clock.UtcNow + _options.SessionTicketLifetime);
            await _bindings!.BindAsync(binding, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Notify($"绑定表写入失败 uid={uid}：{ex.Message}");
        }
    }

    private async Task DropBindingAsync(long uid, long connectionId)
    {
        try
        {
            await _bindings!.UnbindAsync(uid, connectionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Notify($"绑定表删除失败 uid={uid}：{ex.Message}");
        }
    }

    /// <summary>
    /// 查这个账号现在挂在哪。只读查询，给路由/运维用；不在任何鉴权路径上。
    /// 表未配置或查询失败返回 null（与「查不到」同解：调用方只能退回自己的判断）。
    /// </summary>
    public async ValueTask<PlayerBinding?> LookupPlayerNodeAsync(long uid, CancellationToken ct = default)
    {
        if (_bindings is null) return null;

        try
        {
            return await _bindings.LookupAsync(uid, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Notify($"绑定表读取失败 uid={uid}：{ex.Message}");
            return null;
        }
    }
}
