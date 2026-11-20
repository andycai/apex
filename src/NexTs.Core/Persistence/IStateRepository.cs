using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NexTs.Persistence;

/// <summary>
/// 领域状态的持久化边界。放 Core 里，实现可以是 MongoDB / Redis / 文件 / 内存。
/// 注意：这里存的是 POCO 状态，不是 protobuf 生成类 —— 网络契约与存储模型分开。
/// </summary>
public interface IStateRepository<TState> where TState : class, new()
{
    Task<TState?> LoadAsync(string id, CancellationToken ct);
    Task SaveAsync(string id, TState state, CancellationToken ct);
    Task DeleteAsync(string id, CancellationToken ct);
}

/// <summary>零依赖默认实现，自测/单机可用；生产换 MongoStateRepository。</summary>
public sealed class InMemoryStateRepository<TState> : IStateRepository<TState>
    where TState : class, new()
{
    // 存序列化后的字节，模拟「落库是拷贝」：Actor 之后改内存不会污染已持久化快照
    private readonly ConcurrentDictionary<string, byte[]> _store = new();

    public Task<TState?> LoadAsync(string id, CancellationToken ct)
    {
        if (!_store.TryGetValue(id, out var bytes)) return Task.FromResult<TState?>(null);
        return Task.FromResult(JsonSerializer.Deserialize<TState>(bytes));
    }

    public Task SaveAsync(string id, TState state, CancellationToken ct)
    {
        _store[id] = JsonSerializer.SerializeToUtf8Bytes(state);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string id, CancellationToken ct)
    {
        _store.TryRemove(id, out _);
        return Task.CompletedTask;
    }
}
