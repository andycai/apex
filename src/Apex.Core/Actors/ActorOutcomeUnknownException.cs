namespace Apex.Actors;

/// <summary>
/// 消息没等到结果，而它<b>可能已经生效</b>：要么已经开始执行却没做完，要么落库失败在
/// 「请求已发出、响应没回来」那个窗口里（超时、连接断了）。
///
/// <para>
/// 和普通 <see cref="TimeoutException"/> 的区别就是「能不能重试」：普通超时说明消息还在排队就被撤回了，
/// 永远不会执行，重试是安全的；这个异常说明结果不确定，调用方把它当成「没发生」去重试，
/// 就是扣两次款、发两次货。宿主据此不放掉去重键（见 <c>ServerHost</c> 的请求管线）。
/// </para>
/// <para>
/// 继承 <see cref="TimeoutException"/>：只认「超时」的旧调用方照样按失败处理，不会因为多了一种类型而漏接。
/// </para>
/// </summary>
public sealed class ActorOutcomeUnknownException : TimeoutException
{
    public ActorOutcomeUnknownException(ActorId actor, object message, Exception inner)
        : this(actor, message.GetType().Name, inner)
    {
    }

    /// <summary><paramref name="operation"/> 是消息类型名或组件动作名（如 <c>CommitAsync</c>）。</summary>
    public ActorOutcomeUnknownException(ActorId actor, string operation, Exception inner)
        : base($"Actor {actor} 的 {operation} 没能确认结果：可能已经生效，结果未知", inner)
    {
        Actor = actor;
        MessageType = operation;
    }

    public ActorId Actor { get; }

    public string MessageType { get; }
}
