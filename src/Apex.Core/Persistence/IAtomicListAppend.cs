namespace Apex.Persistence;

/// <summary>
/// 仓储能对文档里的某个列表字段做「原子追加 + 截断」时实现这个接口。
///
/// <para>
/// 为什么需要它：读-改-写在整个文档层面是唯一安全的写法（乐观锁），但对「往列表末尾加一条」
/// 这件事，两端同时说话就会连环撞版本号——每次撞都要重读一整份文档再整份写回，
/// 一次追加变成三次往返，而且撞得越频繁重试越不顶用。一次 <c>$push</c> + <c>$slice</c> 就够。
/// </para>
///
/// <para>
/// 用独立的接口而不是往 <see cref="IStateRepository{TState}"/> 上塞方法：不是每个后端都能表达
/// 这个操作（内存/文件实现只能退回读改写）。调用方按能力探测，探测不到就走原路。
/// </para>
/// </summary>
public interface IAtomicListAppend
{
    /// <summary>
    /// 把 <paramref name="item"/> 追加到 <paramref name="key"/> 对应文档的
    /// <paramref name="listMember"/> 列表末尾，只保留最后 <paramref name="keepCount"/> 条。
    /// 文档不存在时创建。不读旧值，因此不会抛 <see cref="StateConflictException"/>。
    /// </summary>
    /// <param name="listMember">
    /// 状态类型上那个属性的名字（如 <c>nameof(ChatHistoryState.Lines)</c>），
    /// 不是数据库里的字段名——字段名由各后端自己映射。
    /// </param>
    Task AppendAsync(StateKey key, string listMember, object item, int keepCount, CancellationToken ct);
}
