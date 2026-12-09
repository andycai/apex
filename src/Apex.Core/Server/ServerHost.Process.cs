using Apex.Actors;
using Apex.Diagnostics;
using Apex.Protocol;
using Apex.Push;
using Apex.Routing;
using Apex.Sessions;
using Apex.Time;

namespace Apex.Server;

public sealed partial class ServerHost
{
    private async ValueTask ProcessAsync(Session session, InboundFrame inbound)
    {
        _metrics.Frame();
        var flags = inbound.Flags;
        // 在 try 之外声明：catch 里也要能放手，否则异常会把这条请求永远钉成「执行中」。
        DedupeHandle? dedupeKey = null;
        try
        {
            // 限速在认证之前：连登录都刷的连接不该走到鉴权逻辑里去比对 HMAC。
            // 心跳也要占额度——否则它在限速之外，一条连接光刷心跳就能把带宽和 CPU 打满。
            if (!session.TryConsumeMessage())
            {
                // 429 有两条出口（这里的令牌桶 + handler 抛出的限速异常），两边都要计数，
                // 否则「到底拒了多少」这个问题只有一半答案。
                _metrics.RateLimited();
                ApexTelemetry.RateLimited.Add(1);
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.RateLimited, "请求过于频繁").ConfigureAwait(false);
                return;
            }

            // 按用途配额：在认证/归属/去重之前，和连接级限速同一层。
            // 放在去重之前是对的——被配额拒掉的请求根本不该占用幂等键，
            // 否则「先被拒、再合法重试」会被当成重放而拿回 429。
            if (_quotas.Count > 0
                && _quotas.TryGetValue(inbound.MsgId, out var quota)
                && !await QuotaAllowsAsync(session, inbound.MsgId, quota).ConfigureAwait(false))
            {
                _metrics.RateLimited();
                ApexTelemetry.RateLimited.Add(1);
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.RateLimited, "该操作过于频繁，请稍后再试")
                        .ConfigureAwait(false);
                return;
            }

            // 协议版本闸：只在客户端声明过版本、且这条消息比它更新时才拒。
            // 未声明（0）不拦——老客户端根本不会发这个声明，挡它等于把灰度的另一半关在门外。
            if (_messageMinProtocol.Count > 0
                && session.ProtocolVersion > 0
                && _messageMinProtocol.TryGetValue(inbound.MsgId, out int minProtocol)
                && session.ProtocolVersion < minProtocol)
            {
                _metrics.ProtocolRejected();
                ApexTelemetry.ProtocolRejected.Add(1);
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.UpgradeRequired,
                        $"这条消息需要客户端协议 v{minProtocol} 及以上，当前 v{session.ProtocolVersion}")
                        .ConfigureAwait(false);
                return;
            }

            // 幂等键只对「客户端要求服务端做事」的帧有意义。心跳/响应带 token 是协议错——
            // 它进不了去重表（uid 是服务端自己的），但也不能默默当正常帧放行：
            // 那种帧背后一定有个客户端实现错了，现在报出来比上线后查双扣币便宜。
            // 放在心跳分支之前：否则一条带 token 的心跳会在下面被当成正常心跳吃掉。
            if (inbound.IdemToken != 0 && (flags & (FrameFlags.RpcRequest | FrameFlags.Notify)) == 0)
            {
                Notify(
                    $"连接 {session.Id} 的 uid={session.UserId} 在 flags={flags} 的帧上带了幂等键 {inbound.IdemToken}，已丢弃");
                return;
            }

            // 认证闸门放在最前面：未认证的连接连消息体都不该被路由/执行。
            if (_options.RequireAuthentication && !session.IsAuthenticated && !_anonymousMsgIds.Contains(inbound.MsgId))
            {
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.Unauthorized,
                        "未认证：请先完成登录").ConfigureAwait(false);
                return;
            }

            // 租约闸门在路由闸门之前：「我还算这个节点吗」是比「这个 uid 归谁」更靠前的问题。
            // 失去租约时连自己名下的玩家都不能服务——那批玩家此刻可能已经在别人的进程里活着，
            // 继续服务就是两份可写状态。这里不做「看起来更友好」的降级（只读、只排队），
            // 因为降级后的行为没有任何一方验证过。
            if (_options.OwnershipGuard is { IsHeld: false } leaseGuard)
            {
                // 503 而不是 421：421 的语义是「这个玩家归别的节点」，答案是一次路由查询；
                // 整台机器失去归属是「这个进程现在不该服务任何人」，客户端该做的是换一台重连。
                // 两者混用会让客户端按「问 owner 要地址」的逻辑处理一次整机下线。
                //
                // 回给客户端的话是固定的：LostReason 带 holder、任期、时钟差，是运维看的，
                // 而这个分支在鉴权之后、业务之前，回显内部状态没有任何用处。
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.Unavailable,
                        "本节点已失去归属租约，请重连到其它节点").ConfigureAwait(false);
                else
                    Notify(
                        $"连接 {session.Id} 的消息被拒：本节点已失去归属租约（{leaseGuard.LostReason ?? "原因未知"}）");
                return;
            }

            // 心跳回在闸门之后：pong 是客户端判断「这台机器还能用」的依据。放在闸门之前，
            // 一个已经不该服务任何人的进程会照常回 pong，客户端就一直挂在这台机器上重试。
            if ((flags & FrameFlags.Heartbeat) != 0)
            {
                if (_options.AutoPong)
                    await session.SendFrameAsync(
                        new Frame(FrameFlags.Heartbeat, 0, 0, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
                // 只带心跳就到此为止；但 Heartbeat|RpcRequest 的组合帧不能在这里 return，
                // 否则 pong 回了、请求被静默丢掉，客户端只能等到超时。
                if ((flags & FrameFlags.RpcRequest) == 0) return;
            }

            // 归属闸门：这个 uid 归别的节点时，在本节点执行就会出现「同一个玩家两份可写状态」。
            // 放在权限闸与去重之前：幂等键在错误的节点上占位，会把发给 owner 的那一份当成重放。
            if (_ownership is not null && session.UserId != 0 && !_ownership.IsOwnedHere(session.UserId))
            {
                var owner = _ownership.OwnerOf(session.UserId);
                // 转发优先于「请重连」：客户端不知道自己该连哪台，能接住请求的就只有 owner。
                // 只有配置了转发器（集群装配时才有）且这条帧带请求号时才走这条路——
                // 单向帧没有回程，转发失败连一句“没送到”都回不去，留在本地拒掉更好排查。
                if (_forwarder is not null && (flags & FrameFlags.RpcRequest) != 0 && owner is not null)
                {
                    var forwarded = await _forwarder.ForwardAsync(
                            owner, inbound.MsgId, inbound.IdemToken, inbound.Payload, session.UserId,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    if (forwarded.Ok)
                    {
                        _metrics.Forwarded();
                        ApexTelemetry.Forwarded.Add(1);
                        // 对端已经序列化好了：这里只搬字节，不动契约。
                        await session.SendFrameAsync(
                                new Frame(FrameFlags.RpcResponse, inbound.MsgId, inbound.RequestId, forwarded.Payload))
                            .ConfigureAwait(false);
                        return;
                    }

                    _metrics.ForwardFailed();
                    // 转发失败正是客户端最需要知道「该去哪儿」的时刻：503 的文案让它
                    // 「重连到其它节点」，却不说其它节点在哪。这里与 421 走同一套推送。
                    await SendRedirectAsync(session, Target(owner)).ConfigureAwait(false);
                    await session.ReplyErrorAsync(
                            inbound.RequestId, ErrorCodes.Unavailable,
                            $"该玩家归节点 {owner}，转发失败：{forwarded.Error}")
                        .ConfigureAwait(false);
                    return;
                }

                if ((flags & FrameFlags.RpcRequest) != 0)
                {
                    // 先把「去哪儿」推给客户端，再回 421。顺序不能反：421 之后客户端
                    // 多半立刻断开，这一帧就发不出去了。
                    var target = Target(owner);
                    await SendRedirectAsync(session, target).ConfigureAwait(false);
                    await session.ReplyErrorAsync(
                            inbound.RequestId, ErrorCodes.WrongNode,
                            $"该玩家归节点 {target}，请重连")
                        .ConfigureAwait(false);
                }
                else
                {
                    // 单向帧不推：它本来就没有应答通道，客户端不会因此换节点；而一条
                    // 停在错误节点上的连接每发一条单向帧就多收一帧推送，出站缓冲区会
                    // 被自己的错误放大。要拿到目标，它得发一条 RPC。
                    Notify(
                        $"连接 {session.Id} 的 uid={session.UserId} 发送 msg={inbound.MsgId} 被拒：该玩家归节点 {owner}");
                }
                return;
            }

            // 带请求号却没有 RpcRequest 标志的帧既不会回包、也不进去重表，
            // 等于把「同号只执行一次」整条绕过（handler 照跑，客户端却得不到应答）。
            // 正常客户端的单向消息请求号是 0（见 RpcManager.NextRequestId 的注释），
            // 所以这里可以安全地把它当成畸形帧丢掉，而不是猜它想干什么。
            if (inbound.RequestId != 0 && (flags & FrameFlags.RpcRequest) == 0)
            {
                session.ReportMalformedFrame(inbound);
                return;
            }

            // 权限闸门在认证之后、去重之前：没权限的请求不应占一个去重键，
            // 否则同一个请求号先被拒一次、拿到权限再发就会被当成重放。
            if (_options.MessagePermissions.Count != 0
                && _options.MessagePermissions.TryGetValue(inbound.MsgId, out var requiredPermission)
                && !session.HasPermission(requiredPermission))
            {
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(
                        inbound.RequestId, ErrorCodes.Forbidden,
                        "无权限：该操作需要「" + requiredPermission + "」").ConfigureAwait(false);
                else
                    // 单向消息回不了包（没有请求号可配），只能靠 Notice 让运维看见
                    Notify(
                        $"连接 {session.Id} 的 uid={session.UserId} 发送 msg={inbound.MsgId} 被拒：需要权限「{requiredPermission}」");
                return;
            }

            // 重放保护，两种作用域：
            //   带 IdemToken → 玩家级（跨重连），这才是「断线重发」的真需求；
            //   没带 → 退回原来的连接内去重（RequestId 按连接分配，重连后重编号）。
            // 未认证的连接不参与：登录本身就允许重试，用 uid=0 当键会把两个玩家的登录合并。
            bool hasIdemToken = inbound.IdemToken != 0;
            if (_dedupe is not null
                && session.UserId != 0
                && (hasIdemToken || ((flags & FrameFlags.RpcRequest) != 0 && inbound.RequestId != 0)))
            {
                if (hasIdemToken)
                {
                    var playerKey = new PlayerDedupeKey(session.UserId, inbound.MsgId, inbound.IdemToken);
                    DedupeSlot slot;
                    try
                    {
                        slot = await _playerDedupe!.TryBeginAsync(playerKey, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 去重表不可用：不执行。退回本地等于把跨节点保护关掉，
                        // 而它的症状只在「重连 + 重发」时出现——双倍发币，且没有日志。
                        Notify(
                            $"去重表不可用，已拒绝 uid={session.UserId} msg={inbound.MsgId}：{ex.Message}");
                        if ((flags & FrameFlags.RpcRequest) != 0)
                            await session.ReplyErrorAsync(
                                inbound.RequestId, ErrorCodes.Unavailable, "去重表不可用，请稍后重试")
                                .ConfigureAwait(false);
                        return;
                    }

                    if (!slot.IsFirst)
                    {
                        // 窗口外的同键重发（D1）：不重放、也不重新执行。重放会回一份可能
                        // 早已被后续请求改过的结果，重新执行则是双扣；两种都比「让客户端
                        // 换个幂等键重来」糟。计数分两条路：进程内表在它的 TryBegin 过期分支里
                        // 已经记过一次（LocalPlayerDedupeStore 只是包了它），共享表却不归
                        // 本进程管、自己不记，所以这里给共享表记；否则跨节点部署上
                        // dedupeExpired 恒 0。这里只负责把结果说出来。
                        if (slot.ExpiredOutcome)
                        {
                            // 共享表那条路（Redis）在 Lua 里只返回状态码，不碰本进程指标；
                            // 进程内那条路已经在 RequestDeduplicator.Emit 里记过，再记就双计。
                            if (_playerDedupe is not LocalPlayerDedupeStore)
                                ApexTelemetry.DedupeExpired.Add(1);
                            Notify(
                                $"uid={session.UserId} msg={inbound.MsgId} 的幂等键 {inbound.IdemToken} 已出窗口，拒绝重发（请用新幂等键重试）");
                            if ((flags & FrameFlags.RpcRequest) != 0)
                                await session.ReplyErrorAsync(
                                    inbound.RequestId, ErrorCodes.Unavailable,
                                    "这次操作已经出了幂等窗口，不能再重发；请用新的幂等键重试")
                                    .ConfigureAwait(false);
                            return;
                        }

                        // 与进程内那条路径同一套语义：已完成就重放，执行中就什么都不发。
                        if (slot.Frame is { Length: > 0 })
                            await session.SendEncodedAsync(RewriteRequestId(slot.Frame, inbound.RequestId))
                                .ConfigureAwait(false);
                        return;
                    }

                    dedupeKey = DedupeHandle.ForPlayer(playerKey, slot.Lease ?? string.Empty);
                }
                else
                {
                    var key = RequestDeduplicator.Key.OfRequest(
                        session.UserId, session.Id, inbound.MsgId, inbound.RequestId);
                    if (!_dedupe.TryBegin(key, out var cachedFrame, out var outcome, out var lease))
                    {
                        // 窗口外的同键重发（D1）：不回放旧结果、也不重新执行，回可重试错误。
                        if (outcome == DedupeOutcome.Expired)
                        {
                            Notify(
                                $"连接 {session.Id} 的 uid={session.UserId} msg={inbound.MsgId} req={inbound.RequestId} 已出幂等窗口，拒绝重发");
                            if ((flags & FrameFlags.RpcRequest) != 0)
                                await session.ReplyErrorAsync(
                                    inbound.RequestId, ErrorCodes.Unavailable,
                                    "这次操作已经出了幂等窗口，不能再重发；请重新发起一次请求")
                                    .ConfigureAwait(false);
                            return;
                        }

                        // 重放：把第一次的响应再发一遍；还在执行时什么都不发，
                        // 因为那次的响应会带回同一个 RequestId。
                        // 空数组 = Notify 那次已完成、无事可回（见 CompleteWithoutReply）。
                        if (cachedFrame is { Length: > 0 })
                            await session.SendEncodedAsync(RewriteRequestId(cachedFrame, inbound.RequestId))
                                .ConfigureAwait(false);
                        return;
                    }
                    dedupeKey = DedupeHandle.ForConnection(key, lease);
                }
            }

            var message = Serializers.Deserialize(inbound.MsgId, inbound.Payload);
            var ctx = new MessageContext
            {
                MsgId = inbound.MsgId,
                RequestId = inbound.RequestId,
                Flags = flags,
                Message = message,
            };

            // 只量管线执行，不含上面的闸门与反序列化：运维问「哪个 handler 慢」时，
            // 把限速/鉴权/去重的开销摊进 handler 耗时只会让数字无法归因。
            // 没有监听者时 activity 为 null、histogram 的 Record 是一次空委托调用。
            // 节点级在途上限：拒绝比排队好——排队的请求最后一样超时，还占着连接与内存。
            if (!_inFlight.TryEnter())
            {
                _metrics.Shed();
                ApexTelemetry.Shed.Add(1);
                // 被拒的请求根本没执行：去重键必须放手。留在「执行中」的话，
                // 客户端照提示退避后原样重发，会被当成「还在处理」静默吞掉，直到去重窗口过期。
                if (dedupeKey is { } shedKey) await ForgetDedupeAsync(shedKey).ConfigureAwait(false);
                if ((flags & FrameFlags.RpcRequest) != 0)
                    await session.ReplyErrorAsync(inbound.RequestId, ErrorCodes.Unavailable,
                        $"本节点在途请求已达上限 {_options.MaxConcurrentHandlers}，请退避后重试").ConfigureAwait(false);
                return;
            }

            long startedAt = MonotonicTimer.GetTimestamp();
            var activity = ApexTelemetry.StartHandler(inbound.MsgId, session.UserId);
            try
            {
                await _pipeline.InvokeAsync(session, ctx, CancellationToken.None).ConfigureAwait(false);
                ApexTelemetry.HandlerDuration.Record(
                    MonotonicTimer.ElapsedMs(startedAt, MonotonicTimer.GetTimestamp()),
                    new KeyValuePair<string, object?>("apex.msg_id", inbound.MsgId),
                    new KeyValuePair<string, object?>("apex.outcome", "ok"));
            }
            catch
            {
                ApexTelemetry.HandlerDuration.Record(
                    MonotonicTimer.ElapsedMs(startedAt, MonotonicTimer.GetTimestamp()),
                    new KeyValuePair<string, object?>("apex.msg_id", inbound.MsgId),
                    new KeyValuePair<string, object?>("apex.outcome", "error"));
                throw;
            }
            finally
            {
                _inFlight.Exit();
                activity?.Dispose();
            }

            if ((flags & FrameFlags.RpcRequest) == 0)
            {
                // Notify 也带了幂等键：执行完了要标一声，否则重发会被当成第一次请求再执行一遍。
                // 标成「已完成、无事可回」而不是丢掉条目。
                if (dedupeKey is { } notifyKey) await CompleteDedupeAsync(notifyKey, null).ConfigureAwait(false);
                return;
            }

            var reply = ctx.ShortCircuited || ctx.Reply is null
                ? Session.BuildError(
                    inbound.RequestId,
                    ctx.ErrorCode == 0 ? ErrorCodes.Internal : ctx.ErrorCode,
                    ctx.Error ?? "handler 未返回响应")
                : session.BuildReply(inbound.RequestId, ctx.Reply.Value.MsgId, ctx.Reply.Value.Body);

            // 成功的响应才进去重表：失败可能是瞬时的（数据库抖了一下），
            // 把错误也缓存两分钟等于让玩家在两分钟内反复拿到同一个失败。
            if (dedupeKey is { } completedKey)
            {
                if ((reply.Flags & FrameFlags.Error) == 0)
                    await CompleteDedupeAsync(completedKey, FrameCodec.ToArray(reply)).ConfigureAwait(false);
                else
                    await ForgetDedupeAsync(completedKey).ConfigureAwait(false);
            }
            await session.SendFrameAsync(reply).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 细节只进服务端日志；对端只拿到一个稳定错误码和人话。
            // 原来这里直接回 ex.Message：仓储连接串、驱动类型名、文件路径都会漏给客户端。
            Error?.Invoke(ex);
            var code = CodeOf(ex);
            if (dedupeKey is { } failedKey)
            {
                if (ex is ActorOutcomeUnknownException)
                {
                    // 结果未知（Actor 已经开始执行却没等到它做完）：这一次可能已经生效了。
                    // 放手的话，同一个 RequestId/幂等键的重发会把同一笔操作再做一遍。
                    // 把这次的错误当成「这次请求的结果」记下来，重发拿到的是同一句话。
                    if ((flags & FrameFlags.RpcRequest) != 0)
                        await CompleteDedupeAsync(failedKey,
                            FrameCodec.ToArray(Session.BuildError(inbound.RequestId, code, Describe(ex))))
                            .ConfigureAwait(false);
                    else
                        await CompleteDedupeAsync(failedKey, null).ConfigureAwait(false);
                }
                else
                {
                    // 其余失败必须放手：不放的话这个 (uid, 连接, MsgId, RequestId) 会永远停在「执行中」，
                    // 客户端重发只能等到 RPC 超时——比根本没做去重更糟。
                    await ForgetDedupeAsync(failedKey).ConfigureAwait(false);
                }
            }
            if (code == ErrorCodes.RateLimited) _metrics.RateLimited();
            if ((flags & FrameFlags.RpcRequest) != 0)
                await session.ReplyErrorAsync(inbound.RequestId, code, Describe(ex)).ConfigureAwait(false);
        }
    }
}
