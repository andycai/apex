using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NexTs.Persistence;

/// <summary>
/// 持久化发现版本冲突：别人已经写过这条状态。
/// 绝不能覆盖——覆盖就是「两个进程各自以为自己在写同一个玩家」的静默丢数据。
/// </summary>
public sealed class StateConflictException : Exception
{
    public string StateId { get; }
    public long ExpectedVersion { get; }
    public long ActualVersion { get; }

    public StateConflictException(string stateId, long expectedVersion, long actualVersion)
        : base($"状态 {stateId} 版本冲突：期望 {expectedVersion}，实际 {actualVersion}")
    {
        StateId = stateId;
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
/// </summary>
public interface IStateRepository<TState> where TState : class, new()
{
    Task<StateEnvelope<TState>?> LoadAsync(string id, CancellationToken ct);

    /// <summary>写入并返回新版本号；<paramref name="expectedVersion"/> 不匹配时抛 <see cref="StateConflictException"/>。</summary>
    Task<long> SaveAsync(string id, TState state, long expectedVersion, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);
}

/// <summary>零依赖默认实现，自测/单机可用；生产换 MongoStateRepository。</summary>
public sealed class InMemoryStateRepository<TState> : IStateRepository<TState>
    where TState : class, new()
{
    private sealed record Entry(byte[] Bytes, long Version);

    // 存序列化后的字节，模拟「落库是拷贝」：Actor 之后改内存不会污染已持久化快照
    private readonly ConcurrentDictionary<string, Entry> _store = new();

    public Task<StateEnvelope<TState>?> LoadAsync(string id, CancellationToken ct)
    {
        if (!_store.TryGetValue(id, out var entry)) return Task.FromResult<StateEnvelope<TState>?>(null);
        var state = JsonSerializer.Deserialize<TState>(entry.Bytes);
        return Task.FromResult<StateEnvelope<TState>?>(state is null ? null : new(state, entry.Version));
    }

    public Task<long> SaveAsync(string id, TState state, long expectedVersion, CancellationToken ct)
    {
        while (true)
        {
            _store.TryGetValue(id, out var existing);
            var actual = existing?.Version ?? 0;
            if (actual != expectedVersion)
                throw new StateConflictException(id, expectedVersion, actual);

            var next = new Entry(JsonSerializer.SerializeToUtf8Bytes(state), expectedVersion + 1);
            bool ok = existing is null
                ? _store.TryAdd(id, next)
                : _store.TryUpdate(id, next, existing);   // 比对整条，等价于「版本没被别人改过」
            if (ok) return Task.FromResult(next.Version);
        }
    }

    public Task DeleteAsync(string id, CancellationToken ct)
    {
        _store.TryRemove(id, out _);
        return Task.CompletedTask;
    }
}
