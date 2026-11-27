using Apex.Diagnostics;
using Apex.Time;

namespace Apex.Persistence;

/// <summary>
/// 仓储调用的韧性参数。
/// <para>
/// 默认值是「存储抖一下不惊动业务，存储真的死了不拖垮业务」：
/// 3 次尝试 × 50ms/100ms 退避 ≈ 150ms 内解决瞬时抖动；
/// 连续 20 次失败就熔断 2s，期间所有调用立刻失败，不占线程、不排队等 Mongo 的连接池。
/// </para>
/// </summary>
public sealed class PersistenceResilienceOptions
{
    /// <summary>单次调用最多尝试几次（含首次）。1 = 不重试。</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>首次退避时长，之后指数增长。</summary>
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>退避上限。</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>退避抖动比例（0.2 = ±20%）。没有抖动时，2000 个 Actor 会在同一毫秒一起重试。</summary>
    public double Jitter { get; init; } = 0.2;

    /// <summary>连续失败多少次触发熔断（按调用计，含每次尝试）。</summary>
    public int CircuitFailureThreshold { get; init; } = 20;

    /// <summary>熔断窗口：这段时间内所有调用直接失败，不做往返。</summary>
    public TimeSpan CircuitBreakDuration { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 自定义「这个异常算不算瞬时故障」。默认实现见 <see cref="ResilienceKernel.IsTransient"/>：
    /// 认不出的异常一律当瞬时，只有版本冲突、参数错误、AOT 反射禁用这类才是永久失败。
    /// </summary>
    public Func<Exception, bool>? IsTransient { get; init; }
}

/// <summary>
/// 存储不可用（熔断窗口内）。它与「这一次写失败」是两件事：
/// 前者应该让调用方看见「整个存储挂了」，而不是让每个 Actor 各自重试出一堆超时。
/// </summary>
public sealed class RepositoryUnavailableException : Exception
{
    public RepositoryUnavailableException(string message) : base(message) { }
}

/// <summary>重试 / 退避 / 熔断的唯一实现，两个装饰器共用。</summary>
internal sealed class ResilienceKernel
{
    private readonly PersistenceResilienceOptions _options;
    private readonly object _gate = new();
    private int _consecutiveFailures;
    /// <summary>熔断开始的时间戳（<see cref="MonotonicTimer"/>，单位不是毫秒，别直接加毫秒数）。0 = 闭合。</summary>
    private long _openAtStamp;
    private long _retries;
    private long _circuitRejections;

    public ResilienceKernel(PersistenceResilienceOptions options)
    {
        _options = options;
        if (options.MaxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxAttempts 至少为 1");
        if (options.BaseDelay < TimeSpan.Zero || options.MaxDelay < options.BaseDelay)
            throw new ArgumentOutOfRangeException(nameof(options), "退避时长必须非负，且 MaxDelay 不小于 BaseDelay");
        if (options.Jitter is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(options), "Jitter 取值 [0,1]");
        if (options.CircuitFailureThreshold < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "CircuitFailureThreshold 至少为 1");
    }

    public long Retries => Interlocked.Read(ref _retries);

    public long CircuitRejections => Interlocked.Read(ref _circuitRejections);

    public async Task<T> ExecuteAsync<T>(
        string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        long remaining = RemainingOpenMs();
        if (remaining > 0)
        {
            Interlocked.Increment(ref _circuitRejections);
            ApexTelemetry.PersistenceCircuitOpen.Add(1);
            throw new RepositoryUnavailableException(
                $"{operation}: 存储熔断中（还有 {remaining}ms），本次不做往返");
        }

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var result = await call(ct).ConfigureAwait(false);
                RecordSuccess();
                return result;
            }
            catch (Exception ex)
            {
                RecordFailure();
                if (attempt >= _options.MaxAttempts || !IsTransient(ex, ct)) throw;

                Interlocked.Increment(ref _retries);
                ApexTelemetry.PersistenceRetries.Add(1);
                await Task.Delay(DelayFor(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    public Task ExecuteAsync(string operation, Func<CancellationToken, Task> call, CancellationToken ct)
        => ExecuteAsync<bool>(operation, async token =>
        {
            await call(token).ConfigureAwait(false);
            return true;
        }, ct);

    /// <summary>
    /// 默认分类：认不出的异常当瞬时。
    /// <para>
    /// 反过来（只重试白名单里的异常类型）看着更保守，实际更糟：Core 不认识
    /// <c>MongoException</c> / <c>MySqlException</c>，白名单等于「一条都不重试」，
    /// 而一次网络抖动就会让这笔写永久失败——玩家看到的是「扣了钱没到货」。
    /// 永久性错误（版本冲突、参数错、AOT 反射被禁）在这里显式排除，3 次内必然暴露。
    /// </para>
    /// </summary>
    private bool IsTransient(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        if (_options.IsTransient is { } classifier) return classifier(ex);
        return ex switch
        {
            // 版本冲突重试 100 次也是同一个结果，而且会把「谁写错了」掩盖成「存储慢」。
            StateConflictException => false,
            ArgumentException => false,
            ObjectDisposedException => false,
            NotSupportedException => false,
            InvalidOperationException => false,
            OperationCanceledException => false,
            _ => true,
        };
    }

    private TimeSpan DelayFor(int attempt)
    {
        double ms = _options.BaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        ms = Math.Min(ms, _options.MaxDelay.TotalMilliseconds);
        if (_options.Jitter > 0)
            ms *= 1 + ((Random.Shared.NextDouble() * 2 - 1) * _options.Jitter);
        return TimeSpan.FromMilliseconds(Math.Max(0, ms));
    }

    private void RecordSuccess()
    {
        lock (_gate)
        {
            _consecutiveFailures = 0;
            _openAtStamp = 0;
        }
    }

    private void RecordFailure()
    {
        lock (_gate)
        {
            if (++_consecutiveFailures >= _options.CircuitFailureThreshold)
                _openAtStamp = MonotonicTimer.GetTimestamp();
        }
    }

    private long RemainingOpenMs()
    {
        lock (_gate)
        {
            if (_openAtStamp == 0) return 0;
            double remaining = _options.CircuitBreakDuration.TotalMilliseconds
                               - MonotonicTimer.ElapsedMs(_openAtStamp, MonotonicTimer.GetTimestamp());
            if (remaining <= 0)
            {
                // 窗口到期：放一次探针过去。它若再失败，RecordFailure 会马上重新打开。
                _openAtStamp = 0;
                return 0;
            }
            return (long)remaining;
        }
    }
}

/// <summary>
/// 给 <see cref="IStateRepository{TState}"/> 加韧性（重试 / 指数退避 + 抖动 / 熔断）。
/// <para>
/// 为什么装饰而不是改各个实现：Mongo / MySQL / 内存三条写路径的重试语义必须一致，
/// 而「一致」在三个实现里各写一遍就一定漂移。装饰器让「存储抖动怎么办」只有一处答案。
/// </para>
/// </summary>
public sealed class ResilientStateRepository<TState> : IStateRepository<TState>
    where TState : class, new()
{
    private readonly IStateRepository<TState> _inner;
    private readonly ResilienceKernel _kernel;

    public ResilientStateRepository(IStateRepository<TState> inner, PersistenceResilienceOptions? options = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _kernel = new ResilienceKernel(options ?? new PersistenceResilienceOptions());
    }

    public long Retries => _kernel.Retries;

    public long CircuitRejections => _kernel.CircuitRejections;

    /// <summary>
    /// 转发给内层。
    /// <para>
    /// 不转发就会被接口的默认实现接管并返回 -1 —— 而宿主在真库外**总是**包这一层，
    /// 表现是「测试里 stateBytes 有值、生产上恒为 -1」。默认接口成员让这种漏写不报错，
    /// 只能靠断言钉住（见 [103]）。
    /// </para>
    /// <para>
    /// 不走 <see cref="ResilienceKernel"/>：它不是一次 IO，重试与熔断对它没有意义，
    /// 拒绝服务期间诊断反而更需要这个数字。
    /// </para>
    /// </summary>
    public int EstimateBytes(StateKey key, TState state) => _inner.EstimateBytes(key, state);

    public Task<StateEnvelope<TState>?> LoadAsync(StateKey key, CancellationToken ct)
        => _kernel.ExecuteAsync($"load {key.Value}", token => _inner.LoadAsync(key, token), ct);

    /// <summary>不带围栏的写入：转发给内层时显式传 <c>null</c>，与装饰前的行为一致。</summary>
    public Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, CancellationToken ct)
        => SaveAsync(key, state, expectedVersion, null, ct);

    public Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, long? fence, CancellationToken ct)
        => _kernel.ExecuteAsync(
            $"save {key.Value}", token => _inner.SaveAsync(key, state, expectedVersion, fence, token), ct);

    public Task DeleteAsync(StateKey key, CancellationToken ct)
        => _kernel.ExecuteAsync($"delete {key.Value}", token => _inner.DeleteAsync(key, token), ct);

    public Task<StateEnvelope<TState>?[]> LoadManyAsync(IReadOnlyList<StateKey> keys, CancellationToken ct)
        => _kernel.ExecuteAsync("loadMany", token => _inner.LoadManyAsync(keys, token), ct);
}

/// <summary>
/// 分区仓储的韧性装饰器。分成两个类型而不是一个：装饰器承诺的能力必须与内层一致，
/// 「内层不支持分区、装饰层却说自己支持」会在 <c>ActorBase</c> 构造期被当成配置错误。
/// <para>
/// 批写（<see cref="IPartitionedStateBatchWriter{TState}"/>）不在这里装饰：合批的失败处理
/// 必须按单笔决定（哪几笔成功、哪几笔重试），逐笔重试会把一次 bulkWrite 退化成 N 次单写。
/// </para>
/// </summary>
public sealed class ResilientPartitionedStateRepository<TState> : IPartitionedStateRepository<TState>
    where TState : class, new()
{
    private readonly IPartitionedStateRepository<TState> _inner;
    private readonly ResilienceKernel _kernel;

    public ResilientPartitionedStateRepository(
        IPartitionedStateRepository<TState> inner, PersistenceResilienceOptions? options = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _kernel = new ResilienceKernel(options ?? new PersistenceResilienceOptions());
    }

    public long Retries => _kernel.Retries;

    public long CircuitRejections => _kernel.CircuitRejections;

    /// <summary>同上：装饰器不转发就等于把功能关掉，而且是静默的。</summary>
    public int EstimateBytes(StateKey key, TState state) => _inner.EstimateBytes(key, state);

    public Task<StateEnvelope<TState>?> LoadAsync(StateKey key, CancellationToken ct)
        => _kernel.ExecuteAsync($"load {key.Value}", token => _inner.LoadAsync(key, token), ct);

    /// <summary>不带围栏的写入：转发给内层时显式传 <c>null</c>，与装饰前的行为一致。</summary>
    public Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, CancellationToken ct)
        => SaveAsync(key, state, expectedVersion, null, ct);

    public Task<long> SaveAsync(StateKey key, TState state, long expectedVersion, long? fence, CancellationToken ct)
        => _kernel.ExecuteAsync(
            $"save {key.Value}", token => _inner.SaveAsync(key, state, expectedVersion, fence, token), ct);

    public Task<long> SavePartitionsAsync(
        StateKey key, TState state, long expectedVersion, IReadOnlyList<StatePartition> dirty, CancellationToken ct)
        => _kernel.ExecuteAsync(
            $"savePartitions {key.Value}",
            token => _inner.SavePartitionsAsync(key, state, expectedVersion, dirty, token), ct);

    public Task DeleteAsync(StateKey key, CancellationToken ct)
        => _kernel.ExecuteAsync($"delete {key.Value}", token => _inner.DeleteAsync(key, token), ct);

    public Task<StateEnvelope<TState>?[]> LoadManyAsync(IReadOnlyList<StateKey> keys, CancellationToken ct)
        => _kernel.ExecuteAsync("loadMany", token => _inner.LoadManyAsync(keys, token), ct);
}
