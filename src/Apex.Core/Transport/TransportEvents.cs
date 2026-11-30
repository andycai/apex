namespace Apex.Transport;

/// <summary>
/// 传输事件的安全触发。订阅方（宿主日志、自测）自己抛异常时不能把传输的接入循环或停止路径带塌。
///
/// <para>
/// 具体场景：样例宿主的 <c>AcceptError</c> 订阅方是 <c>Console.WriteLine</c>，stdout 管道一关就抛
/// <c>IOException</c>。这个异常从接入循环的 catch 块里冒出去，循环任务就带着异常结束；
/// 而 <c>StopAsync</c> 每次重试都在 await 同一个已失败的任务——停机永远失败，宿主走不到 Actor 的最终落库。
/// 停止路径里的那一次触发更直接：异常直接从 <c>StopAsync</c> 冒给调用方。
/// </para>
/// <para>
/// 这里逐个调订阅方、各自接住，失败只计数并写一行 stderr。与 <c>ClusterLeaseKeeper</c> 的日志处置一致。
/// </para>
/// </summary>
public static class TransportEvents
{
    /// <summary>订阅方抛异常的次数（进程级）。诊断用：非零说明有人在事件处理里抛。</summary>
    public static long SubscriberFailures => Interlocked.Read(ref _subscriberFailures);

    private static long _subscriberFailures;

    public static void Raise(Action<Exception>? handlers, Exception error)
    {
        if (handlers is null) return;
        foreach (Action<Exception> handler in handlers.GetInvocationList())
        {
            try { handler(error); }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _subscriberFailures);
                // 不抛回去：调用方（接入循环 / StopAsync）的职责是继续工作，不是替订阅方收尸。
                try { Console.Error.WriteLine($"[transport] 事件订阅方抛出异常（已忽略）：{ex.GetType().Name}: {ex.Message}"); }
                catch (Exception) { /* stderr 也写不进去时就彻底放弃，别在这里二次抛出 */ }
            }
        }
    }
}
