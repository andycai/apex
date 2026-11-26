using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Apex.Persistence;

/// <summary>
/// 持久化发现版本冲突：别人已经写过这条状态。
/// 绝不能覆盖——覆盖就是「两个进程各自以为自己在写同一个玩家」的静默丢数据。
/// </summary>
public sealed class StateConflictException : Exception
{
    public string StateId { get; }
    public long ExpectedVersion { get; }
    public long ActualVersion { get; }

    public StateConflictException(StateKey key, long expectedVersion, long actualVersion)
        : base($"状态 {key} 版本冲突：期望 {expectedVersion}，实际 {actualVersion}")
    {
        StateId = key.Value;
        ExpectedVersion = expectedVersion;
        ActualVersion = actualVersion;
    }
}

/// <summary>从仓储读回来的状态 + 它的版本号（0 = 不存在）。</summary>
public readonly record struct StateEnvelope<TState>(TState State, long Version) where TState : class, new();

/// <summary>
/// 领域状态的持久化边界。放 Core 里，实现可以是 MongoDB / Redis / 文件 / 内存。
/// 注意：这里存的是 POCO 状态，不是 protobuf 生成类 —— 网络契约与存储模型分开。
///
/// <para>
/// 写入必须带期望版本：无条件覆盖在「两个进程同时持有同一个 Actor」时
/// 会让后写的一方静默吃掉先写的一方（split-brain 时正确的那份数据被丢掉）。
/// 冲突时抛 <see cref="StateConflictException"/>，由调用方决定重载还是停机。
/// </para>
/// <para>
/// 键的类型是 <see cref="StateKey"/> 而不是 <c>string</c>：让「手拼一个键」在编译期就失败。
/// </para>
/// </summary>
public interface IStateRepository<TState> where TState : class, new()
{
    Task<StateEnvelope<TState>?> LoadAsync(StateKey key, CancellationToken ct);

    /// <summary>写入并返回新版本号；<paramref name="expectedVersion"/> 不匹配时抛 <see cref="StateConflictException"/>。</summary>
    Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, CancellationToken ct);

    Task DeleteAsync(StateKey key, CancellationToken ct);

    /// <summary>
    /// 这份状态在存储侧大约占多少字节；实现不知道就返回 -1（默认）。
    /// <para>
    /// 存在的理由：查「谁在涨内存」时，聚合指标只能给出总量，<see cref="Apex.Actors.ActorSnapshot"/>
    /// 给出排序，但「这个 Actor 到底背了多少数据」只有存储层知道——它才是那个真正序列化过的人。
    /// </para>
    /// <para>
    /// <b>不要在热路径上调用</b>：真序列化的实现（Mongo / MySQL）每次都会分配一份完整字节数组。
    /// 它唯一的消费者是诊断端点，按需、限量地调。
    /// </para>
    /// </summary>
    int EstimateBytes(StateKey key, TState state) => -1;

    /// <summary>
    /// 批量读，返回顺序与 <paramref name="keys"/> 一一对应（不存在的位置为 null）。
    /// <para>
    /// 默认实现是逐条 <see cref="LoadAsync"/> 并发跑：语义正确，但不减往返次数。
    /// 仓储能一次取到时覆盖它（Mongo 用 <c>$in</c>）。
    /// 没有这个入口的后果很具体：50 人的好友列表 = 最多 50 次单文档查询，每次都是一次往返。
    /// </para>
    /// </summary>
    async Task<StateEnvelope<TState>?[]> LoadManyAsync(IReadOnlyList<StateKey> keys, CancellationToken ct)
    {
        var results = new StateEnvelope<TState>?[keys.Count];
        await Task.WhenAll(keys.Select(async (key, index) =>
            results[index] = await LoadAsync(key, ct).ConfigureAwait(false))).ConfigureAwait(false);
        return results;
    }
}

/// <summary>零依赖默认实现，自测/单机可用；生产换 MongoStateRepository。</summary>
public sealed class InMemoryStateRepository<TState> : IStateRepository<TState>
    where TState : class, new()
{
    private sealed record Entry(byte[] Bytes, long Version);

    /// <summary>
    /// 状态快照用的 JSON 元数据。默认 <c>null</c> 走反射（JIT 宿主上的老行为）。
    /// <para>
    /// Native AOT 会把反射式 JSON 序列化关掉（启动即把
    /// <c>JsonSerializerIsReflectionEnabledByDefault</c> 设为 false），此时每次落库都抛
    /// <c>InvalidOperationException: Reflection-based serialization has been disabled</c>——
    /// 而且它是在 Actor 提交路径上抛的，表现为「所有经济操作提交失败、Actor 逐个停机」。
    /// 所以发布成 AOT 的宿主必须在创建仓储之前把 source-gen 的
    /// <see cref="JsonTypeInfo{T}"/> 交进来一次（构造参数或这个静态属性都行）。
    /// </para>
    /// </summary>
    public static JsonTypeInfo<TState>? DefaultTypeInfo { get; set; }

    private readonly JsonTypeInfo<TState>? _typeInfo;

    public InMemoryStateRepository(JsonTypeInfo<TState>? typeInfo = null) => _typeInfo = typeInfo;

    // 延到用时才解析：静态属性通常在宿主 Main 的第一行赋值，而仓储可能在更早的静态初始化里就被造出来
    private JsonTypeInfo<TState>? TypeInfo => _typeInfo ?? DefaultTypeInfo;

    // 存序列化后的字节，模拟「落库是拷贝」：Actor 之后改内存不会污染已持久化快照
    private readonly ConcurrentDictionary<string, Entry> _store = new();

    public Task<StateEnvelope<TState>?> LoadAsync(StateKey key, CancellationToken ct)
    {
        if (!_store.TryGetValue(key.Value, out var entry)) return Task.FromResult<StateEnvelope<TState>?>(null);
        // 与 SaveAsync 同理：元数据为空时走反射重载，而不是把 null 传给要求非空的参数
        var state = TypeInfo is null
            ? JsonSerializer.Deserialize<TState>(entry.Bytes)
            : JsonSerializer.Deserialize(entry.Bytes, TypeInfo);
        return Task.FromResult<StateEnvelope<TState>?>(state is null ? null : new(state, entry.Version));
    }

    /// <summary>内存仓储免费：它本来就存着序列化后的字节，直接读长度即可。</summary>
    public int EstimateBytes(StateKey key, TState state)
        => _store.TryGetValue(key.Value, out var entry) ? entry.Bytes.Length : -1;

    public Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, CancellationToken ct)
    {
        while (true)
        {
            _store.TryGetValue(key.Value, out var existing);
            var actual = existing?.Version ?? 0;
            if (actual != expectedVersion)
                throw new StateConflictException(key, expectedVersion, actual);

            var bytes = TypeInfo is null
                ? JsonSerializer.SerializeToUtf8Bytes(state)
                : JsonSerializer.SerializeToUtf8Bytes(state, TypeInfo);
            var next = new Entry(bytes, expectedVersion + 1);
            bool ok = existing is null
                ? _store.TryAdd(key.Value, next)
                : _store.TryUpdate(key.Value, next, existing);   // 比对整条，等价于「版本没被别人改过」
            if (ok) return Task.FromResult(next.Version);
        }
    }

    public Task DeleteAsync(StateKey key, CancellationToken ct)
    {
        _store.TryRemove(key.Value, out _);
        return Task.CompletedTask;
    }
}
