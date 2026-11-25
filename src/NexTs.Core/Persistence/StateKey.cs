using NexTs.Actors;

namespace NexTs.Persistence;

/// <summary>
/// Actor 状态的落库键：<c>kind:key</c>。全仓唯一生成点。
///
/// 为什么是一个类型而不是 <c>string</c>：这个字符串同时是领域身份和数据库主键。
/// 它原来散在 <c>LoadAsync</c> / <c>SaveAsync</c> 两处（各写一次 <c>Id.ToString()</c>），
/// 任何一次「顺手改一下格式」都是静默的数据迁移——老数据读不到、新数据写进另一个键，
/// 而编译器一句话都不会说。
///
/// 用 <c>string</c> 时这条纪律只能靠 <c>tools/check_arch.py</c> 的正则守：
/// 实测 <c>SaveAsync($"{a}:{b}", …)</c> 拦得住，但 <c>var k = $"{a}:{b}"; SaveAsync(k, …)</c>
/// 拦不住——正则不追数据流。改成类型之后这两种写法都编译不过，正则那三条规则也就删掉了。
/// 编译器比人和正则都可靠，这是 <c>IClock</c> 那次用必填参数堵静默降级的同一手法。
///
/// 构造函数私有：唯一的生成途径是 <see cref="Of"/>。想手拼一个键，必须写出
/// <c>StateKey.Of(...)</c> 这种一眼可见的东西，而不是在任何地方随手插值。
///
/// <para>
/// <c>default(StateKey)</c> 仍然存在（结构体的默认值不受私有构造函数限制），它是本类型
/// 唯一绕得过 <see cref="Of"/> 的口子。对策是让 <see cref="Value"/> 对 default 抛错而不是
/// 静默返回空串——否则一个没初始化的字段会往库里写一条 <c>_id = ""</c> 的文档，
/// 那正是「静默降级」，和 <c>IClock</c> 那次要堵的是同一类问题。
/// <see cref="ToString"/> 对 default 宽容，因为日志/异常插值不该因为一个坏值再炸一次。
/// </para>
///
/// 为什么不含 zone / 节点：<c>ActorId</c> 是领域身份，拓扑是部署属性。
/// 把 zone 拼进来会让所有已落库的 _id 从 <c>player:123</c> 变成 <c>z1:player:123</c>，
/// 那是全量数据迁移，而且把「这个玩家在哪台机器上」泄漏进领域模型。
/// 跨节点路由该另加 <c>ActorAddress(ZoneId, ActorId)</c>，只在路由层用。
/// </summary>
public readonly record struct StateKey
{
    private readonly string? _value;

    private StateKey(string value) => _value = value;

    /// <summary>
    /// 委托给 <see cref="ActorId.ToString"/>，让格式只有一个定义点：
    /// 落库键与 ActorId 的字符串形式必须永远相等，多写一份拼接逻辑就多一处漂移。
    /// </summary>
    public static StateKey Of(ActorId id) => new(id.ToString());

    /// <summary>
    /// 原始字符串，只给数据库驱动和日志用。
    /// 生产代码拿它去拼别的键，就是把刚收掉的口子重新打开。
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// 未经过 <see cref="Of"/> 的 <c>default</c> 值。宁可炸在调用点，也不要静默写一个空键。
    /// </exception>
    public string Value => _value
        ?? throw new InvalidOperationException("StateKey 未经 StateKey.Of 构造（default 值）");

    /// <summary>
    /// 键的 kind 段（<c>"player:123"</c> 里的 <c>player</c>）。
    /// 集合按 Kind 分：同一类型不同 Kind 的 Actor 混在一个集合里会互相挤索引，
    /// 也让「按玩家归档」这种运维动作变成正则扫描。
    /// </summary>
    public string Kind
    {
        get
        {
            var value = Value;
            int colon = value.IndexOf(':');
            return colon <= 0 ? value : value[..colon];
        }
    }

    /// <summary>日志与异常消息用；对 <c>default</c> 打印占位符而不是再抛一次。</summary>
    public override string ToString() => _value ?? "<default>";
}
