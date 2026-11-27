namespace Apex.Persistence;

/// <summary>
/// 状态分区的名字：落库文档 _id 的后缀，也是 Actor 追踪「哪些部分脏了」的单位。
///
/// <para>
/// 为什么是一个类型而不是 <c>string</c>：和 <see cref="StateKey"/> 同一条理由。
/// 分区名同时是数据库主键的一部分，写成 <c>"inventroy"</c> 会静默写进另一个文档——
/// 老数据读不到、新数据落在孤儿文档里，而编译器一句话都不会说。
/// </para>
///
/// <para>
/// 字符集限制不是洁癖：这个值会拼进 <c>_id</c>，而 <c>_id</c> 是本框架唯一的主键来源。
/// 允许 <c>#</c> 会让「状态键 + 分区名」的拼接产生二义（<c>player:1#base</c> 到底切哪一刀），
/// 允许大写会让 <c>Base</c> 与 <c>base</c> 在大小写不敏感的文件系统/工具里互相覆盖。
/// </para>
/// </summary>
public readonly record struct StatePartition
{
    /// <summary>分区名上限。留够表达力，又不至于让 <c>_id</c> 长度失控。</summary>
    public const int MaxNameLength = 32;

    private readonly string? _name;

    private StatePartition(string name) => _name = name;

    /// <summary>
    /// 唯一构造入口。非法名字在**构造点**抛，而不是等第一笔写落库时由数据库报一句看不懂的话。
    /// </summary>
    public static StatePartition Named(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Length > MaxNameLength)
            throw new ArgumentException($"分区名过长（{name.Length} > {MaxNameLength}）：{name}", nameof(name));
        foreach (var c in name)
        {
            bool ok = c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-';
            if (!ok)
                throw new ArgumentException(
                    $"分区名只允许小写字母、数字、下划线与连字符，遇到「{c}」：{name}", nameof(name));
        }

        return new StatePartition(name);
    }

    /// <summary>原始名字，只给落库拼 <c>_id</c> 用。</summary>
    /// <exception cref="InvalidOperationException">未经过 <see cref="Named"/> 的 <c>default</c> 值。</exception>
    public string Name => _name
        ?? throw new InvalidOperationException("StatePartition 未经 StatePartition.Named 构造（default 值）");

    /// <summary>日志用；对 <c>default</c> 打印占位符而不是再抛一次。</summary>
    public override string ToString() => _name ?? "<default>";
}

/// <summary>
/// 会把自身拆成若干分区的状态。大状态（100KB 级）必须实现它，否则每轮落库都要搬整份文档。
///
/// <para>
/// 实测依据：Plan 01 的基准里单玩家状态 BSON 143KB、落库周期 5s，
/// 2000 个 Actor 就产生 109MB/s 的写放大——而其中绝大多数轮次只改了几十个字节。
/// 拆分区之后，改金币只写 base 分区（实测 79 字节），不再搬整份。
/// </para>
///
/// <para>
/// 本接口刻意不约束 <see cref="Actors.ActorBase{TState}"/> 的泛型参数：现有状态类型不必改造，
/// 想省写放大就实现它，不想就继续用整份文档的 <see cref="IStateRepository{TState}"/>。
/// </para>
/// </summary>
public interface IPartitionedState
{
    /// <summary>
    /// 全部分区的规范名。顺序固定：落库与合并都按它走，读回来的分区也照这个顺序装配。
    /// </summary>
    IReadOnlyList<StatePartition> Partitions { get; }

    /// <summary>
    /// 取某分区当前内容。返回活对象（仓储只读不写），调用方不要在每个分区上都复制一遍。
    /// </summary>
    object BodyOf(StatePartition partition);

    /// <summary>把某分区的内容装回状态。载入时每个分区调一次。</summary>
    void MergeBody(StatePartition partition, object body);

    /// <summary>
    /// 分区体的 CLR 类型。仓储靠它做显式类型反序列化——
    /// 不这么做就只能把分区体声明成 <c>object</c> 字段交给驱动，
    /// 而驱动的 <c>ObjectSerializer</c> 要求每个具体类型预先全局注册
    /// （实测报 <c>BsonSerializationException: Type X is not configured as a type that is
    /// allowed to be serialized for this instance of ObjectSerializer</c>），
    /// 那又是一个「跑得好好的，第一笔写才炸」的坑。
    /// </summary>
    Type BodyTypeOf(StatePartition partition);
}

/// <summary>
/// 支持「只写变更分区」的仓储。<see cref="Actors.ActorBase{TState}"/> 运行期嗅探这个接口，
/// 查到且脏分区清单可用时走增量写，否则退回 <see cref="IStateRepository{TState}"/> 的整份写。
///
/// <para>
/// 为什么是一个独立接口而不是给 <see cref="IStateRepository{TState}"/> 加参数：
/// 加参数会让所有现有实现（内存仓储、基准里的计数装饰器、业务仓里的假仓储）一起编译失败，
/// 而这只是一条可选的优化路径。子接口让「没实现」等价于「不支持增量写」，不是错误。
/// </para>
/// </summary>
public interface IPartitionedStateRepository<TState> : IStateRepository<TState>
    where TState : class, new()
{
    /// <summary>
    /// 只写 <paramref name="dirty"/> 里的分区，其余分区保持库里的旧值。
    /// 所有分区共用一个逻辑版本号（<paramref name="expectedVersion"/> 进来，成功则整体 +1）——
    /// 见 MongoStatePartitionedRepository 的实现注释里对「为什么不按分区各记版本」的说明。
    /// </summary>
    /// <returns>写入成功后的新版本号。</returns>
    Task<long> SavePartitionsAsync(
        StateKey key,
        TState state,
        long expectedVersion,
        IReadOnlyList<StatePartition> dirty,
        CancellationToken ct);

    /// <summary>
    /// 带围栏的分区写入。默认实现是<b>明确拒绝</b>，而不是忽略任期照写。
    /// <para>
    /// 为什么默认拒绝：围栏的意义是「租约易手之后旧节点的写落不了库」。忽略任期照写等于给出一个
    /// 不成立的保证——调用方以为有保护，实际没有，而症状只会在真出现双主时暴露（那时损失已经发生）。
    /// 半做的围栏比没有围栏更危险，所以这里选「立刻失败」。
    /// </para>
    /// <para>
    /// 要支持的话：围栏值得像分区版本号 <c>v</c> 一样进每一条分区行，并与 <c>v</c> 同一个原子写。
    /// </para>
    /// </summary>
    Task<long> SavePartitionsAsync(
        StateKey key,
        TState state,
        long expectedVersion,
        IReadOnlyList<StatePartition> dirty,
        long? fence,
        CancellationToken ct)
        => fence is null
            ? SavePartitionsAsync(key, state, expectedVersion, dirty, ct)
            : throw new NotSupportedException(
                $"分区仓储不支持围栏写入（状态 {key}，任期 {fence}）：" +
                "多节点部署请改用单文档仓储，或先把围栏列扩展到分区表。");
}
