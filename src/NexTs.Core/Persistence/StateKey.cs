using NexTs.Actors;

namespace NexTs.Persistence;

/// <summary>
/// Actor 状态的落库键：<c>kind:key</c>。全仓唯一生成点。
///
/// 为什么单独一个函数：这个字符串同时是领域身份和数据库主键。
/// 它原来散在 <c>LoadAsync</c> / <c>SaveAsync</c> 两处（各写一次 <c>Id.ToString()</c>），
/// 任何一次「顺手改一下格式」都是静默的数据迁移——老数据读不到、新数据写进另一个键，
/// 而编译器一句话都不会说。
///
/// 为什么不含 zone / 节点：<c>ActorId</c> 是领域身份，拓扑是部署属性。
/// 把 zone 拼进来会让所有已落库的 _id 从 <c>player:123</c> 变成 <c>z1:player:123</c>，
/// 那是全量数据迁移，而且把「这个玩家在哪台机器上」泄漏进领域模型。
/// 跨节点路由该另加 <c>ActorAddress(ZoneId, ActorId)</c>，只在路由层用。
/// </summary>
public static class StateKey
{
    /// <summary>
    /// 委托给 <see cref="ActorId.ToString"/>，让格式只有一个定义点：
    /// 落库键与 ActorId 的字符串形式必须永远相等，多写一份拼接逻辑就多一处漂移。
    /// </summary>
    public static string Of(ActorId id) => id.ToString();
}
