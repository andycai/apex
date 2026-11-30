using System.Buffers;
using System.Threading.Channels;

namespace Apex.Sessions;

/// <summary>
/// 一条连接的出站推送队列 + 一个专用抽水循环。
///
/// <para>
/// 存在的唯一理由：<b>广播不能等任何一条连接</b>。广播方是别的玩家的 handler，
/// 如果它 <c>await</c> 每个成员的 <c>SendAsync</c>，那么 200 人联盟里有一个人
/// TCP 窗口满了，剩下 199 个人要陪他等满 <c>SendTimeout</c>（默认 10s）——
/// 一次广播就把整台服务器的推送堵死。队列把「交给队列」和「真正写出去」拆开：
/// 广播方只做 <see cref="TryEnqueue"/>（写内存，永不阻塞），写出由本连接的抽水循环负责。
/// </para>
/// <para>
/// <b>满了就丢，丢的是最新那帧。</b> 不是「等」也不是「断开」：等会传染给广播方；
/// 断开会让一个只是短暂卡顿的玩家掉线。丢弃 + 计数 + 暴露给指标，让运维看见
/// 「这个连接一直在丢」，由业务或运维决定要不要踢。丢掉的那一帧对 SLG 是可恢复的
/// （下一次状态推送会带上全量），对本类型来说是可接受的代价。
/// </para>
/// <para>
/// <b>合并写。</b> 抽水时把队列里攒的帧拼进同一段缓冲区，一次
/// <c>Connection.SendAsync</c> 写出去。TCP 上一个帧一次 write 是每帧一次系统调用，
/// 200 人广播 × 每帧一次 syscall 的成本远大于拼一次的开销；帧自带长度前缀，
/// 对端拆包器按流处理，拼接不会改变语义。
/// </para>
/// </summary>
internal sealed class OutboundQueue
{
    private readonly Channel<byte[]> _queue;
    private readonly Session _session;
    private readonly int _maxBatchBytes;
    private readonly int _capacity;
    private Task? _pump;
    private long _dropped;
    private long _sent;
    private long _batches;

    internal OutboundQueue(Session session, int capacity, int maxBatchBytes)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity), "出站队列容量必须为正数");
        if (maxBatchBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBatchBytes), "合并写上限必须为正数");
        _session = session;
        _capacity = capacity;
        _maxBatchBytes = maxBatchBytes;
        _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            // Wait 而不是 DropWrite：DropWrite 的 TryWrite 恒返回 true，
            // 调用方拿不到「已经丢了」，慢消费者就永远不出现在指标里。
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
    }

    internal int Capacity => _capacity;

    internal int Depth => _queue.Reader.Count;

    internal long Dropped => Interlocked.Read(ref _dropped);

    internal long SentFrames => Interlocked.Read(ref _sent);

    /// <summary>已经真正写出去的批次数。<c>SentFrames / Batches</c> 就是合并率。</summary>
    internal long Batches => Interlocked.Read(ref _batches);

    /// <summary>
    /// 入队一帧已编码的字节。<c>false</c> = 队列满，这帧被丢了。
    ///
    /// <para>
    /// 传进来的数组是<b>广播方共享的同一段 buffer</b>（编码一次给 200 个人用），
    /// 因此本队列只读不写它，也不许在别处修改。
    /// </para>
    /// </summary>
    internal bool TryEnqueue(byte[] frame)
    {
        Start();
        if (_queue.Writer.TryWrite(frame)) return true;
        Interlocked.Increment(ref _dropped);
        Apex.Diagnostics.ApexTelemetry.PushDropped.Add(1);
        return false;
    }

    internal void Complete() => _queue.Writer.TryComplete();

    private readonly object _startGate = new();

    private void Start()
    {
        // 两个广播方并发首次入队时都可能看到 null：起两个抽水循环会让同一条连接的推送乱序。
        if (Volatile.Read(ref _pump) is not null) return;
        lock (_startGate) _pump ??= Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        byte[]? rented = null;
        // 按消息收发的连接（KCP、WebSocket）不合批：对端把一条消息当一帧解，
        // 拼进去的第二帧起会被当成长度不符整条丢掉。合批省下的系统调用换不回丢掉的推送。
        bool batch = !_session.Connection.PreservesMessageBoundaries;
        try
        {
            var reader = _queue.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                if (!batch)
                {
                    while (reader.TryRead(out var single))
                    {
                        await _session.SendRawAsync(single, CancellationToken.None).ConfigureAwait(false);
                        Interlocked.Increment(ref _sent);
                        Interlocked.Increment(ref _batches);
                    }
                    continue;
                }

                if (rented is null) rented = ArrayPool<byte>.Shared.Rent(_maxBatchBytes);
                int used = 0;
                while (reader.TryRead(out var frame))
                {
                    // 单帧就装不下这一批（帧比批上限还大）：先把攒着的发掉，再单独发它。
                    if (frame.Length > _maxBatchBytes - used)
                    {
                        if (used > 0)
                        {
                            await FlushAsync(rented, used).ConfigureAwait(false);
                            used = 0;
                        }

                        if (frame.Length > _maxBatchBytes)
                        {
                            await _session.SendRawAsync(frame, CancellationToken.None).ConfigureAwait(false);
                            Interlocked.Increment(ref _sent);
                            Interlocked.Increment(ref _batches);
                            continue;
                        }
                    }

                    frame.CopyTo(rented, used);
                    used += frame.Length;
                    Interlocked.Increment(ref _sent);

                    if (used >= _maxBatchBytes) break;
                }

                if (used > 0) await FlushAsync(rented, used).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // 抽水失败不能让异常消失在 Task 里：连接已经写不动了，但「写不动」这件事
            // 必须出现在宿主的错误通道上，否则现场只能看到「推送偶然少几帧」。
            _session.ReportPushError(ex);
        }
        finally
        {
            _queue.Writer.TryComplete();
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private async ValueTask FlushAsync(byte[] rented, int length)
    {
        Interlocked.Increment(ref _batches);
        await _session.SendRawAsync(rented.AsMemory(0, length), CancellationToken.None).ConfigureAwait(false);
    }
}
