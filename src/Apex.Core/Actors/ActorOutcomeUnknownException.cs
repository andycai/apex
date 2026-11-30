namespace Apex.Actors;

/// <summary>
/// Ask 没等到结果，而消息<b>已经开始执行</b>：它可能成功也可能失败。
///
/// <para>
/// 和普通 <see cref="TimeoutException"/> 的区别就是「能不能重试」：普通超时说明消息还在排队就被撤回了，
/// 永远不会执行，重试是安全的；这个异常说明执行已经开始，调用方把它当成「没发生」去重试，
/// 就是扣两次款、发两次货。宿主据此不放掉去重键（见 <c>ServerHost</c> 的请求管线）。
/// </para>
/// <para>
/// 继承 <see cref="TimeoutException"/>：只认「超时」的旧调用方照样按失败处理，不会因为多了一种类型而漏接。
/// </para>
/// </summary>
public sealed class ActorOutcomeUnknownException : TimeoutException
{
    public ActorOutcomeUnknownException(ActorId actor, object message, Exception inner)
        : base($"Actor {actor} 在等待期限内没有处理完 {message.GetType().Name}：消息已经开始执行，结果未知", inner)
    {
        Actor = actor;
        MessageType = message.GetType().Name;
    }

    public ActorId Actor { get; }

    public string MessageType { get; }
}
