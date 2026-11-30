using System.Collections.Concurrent;
using Apex.Actors;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Server;
using Apex.Time;
using Apex.Transport;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    private static async Task HostStopAsync()
    {
        // 最终落库连续失败不能被 Host 的停止标记吞掉，Dispose 也必须保留重试机会。
        var repo = new HostStopRepository();
        var transport = new HostStopTransport();
        var host = HostWithRepository(transport, repo);
        var id = ActorId.Player(9501);
        await host.Actors!.AskAsync<CoinsDto>(id, new Deposit(17));
        repo.Fail = true;
        var firstError = await StopFailureAsync(host.StopAsync());
        var secondError = await StopFailureAsync(host.StopAsync());
        Check("[RStop] 两次停止均报告最终落库失败", firstError is not null && secondError is not null);
        var disposeError = await StopFailureAsync(host.DisposeAsync().AsTask());
        Check("[RStop] 停止失败不释放传输或 Actor 所有权",
            disposeError is not null && transport.DisposeCount == 0 && host.Actors.Count == 1);
        repo.Fail = false;
        await host.DisposeAsync();
        var saved = await repo.LoadAsync(StateKey.Of(id), CancellationToken.None);
        Check("[RStop] 修复仓储后 Dispose 重试落库并释放", saved?.State.Coins == 17
            && host.Actors.Count == 0 && transport.DisposeCount == 1);
        // 修前 Host 会跳过 Actor；确保正式红也不留下后台循环。
        await host.Actors.DisposeAsync();

        // 同时调用者必须等同一轮停机，而不是第二个调用提前报成功。
        repo = new HostStopRepository { Hold = true };
        transport = new HostStopTransport();
        host = HostWithRepository(transport, repo);
        await host.Actors!.AskAsync<CoinsDto>(id, new Deposit(19));
        var stopping = host.StopAsync();
        await repo.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var concurrent = host.StopAsync();
        var disposing = host.DisposeAsync().AsTask();
        Check("[RStop] 并发 Stop 共享本轮任务并等待落库",
            ReferenceEquals(stopping, concurrent) && !concurrent.IsCompleted && !disposing.IsCompleted
            && transport.DisposeCount == 0);
        repo.Release.TrySetResult();
        await Task.WhenAll(stopping, concurrent, disposing).WaitAsync(TimeSpan.FromSeconds(2));
        Check("[RStop] 并发停止成功只关闭一次输入", transport.StopCount == 1 && transport.DisposeCount == 1);

        // 传输自己的 Stop/Dispose 失败也不能被记成阶段成功。
        repo = new HostStopRepository();
        transport = new HostStopTransport { FailStop = true };
        host = HostWithRepository(transport, repo);
        await host.Actors!.AskAsync<CoinsDto>(id, new Deposit(29));
        var inputError = await StopFailureAsync(host.StopAsync());
        Check("[RStop] 输入关闭失败向调用方传播并保留 Actor", inputError is IOException && host.Actors.Count == 1);
        transport.FailStop = false;
        transport.FailDispose = true;
        var transportError = await StopFailureAsync(host.DisposeAsync().AsTask());
        Check("[RStop] 传输释放失败不会报告 Dispose 成功", transportError is IOException
            && transport.StopCount == 2 && host.Actors.Count == 0);
        transport.FailDispose = false;
        await host.DisposeAsync();
        Check("[RStop] 传输释放可重试且不重复已成功的停止", transport.StopCount == 2 && transport.DisposeCount == 2);

        // 排空超时后连接已摘出在线表；重试必须仍等原消费链，不能提前拆 Actor。
        await HostDrainRetryAsync(disconnectFirst: false);
        await HostDrainRetryAsync(disconnectFirst: true);

        // 故障的消费任务不能因连接离线被遗忘，也不能把异常转换成停止成功。
        repo = new HostStopRepository();
        transport = new HostStopTransport();
        host = HostWithRepository(transport, repo);
        await host.Actors!.AskAsync<CoinsDto>(id, new Deposit(31));
        var consumerFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Error += _ =>
        {
            consumerFailed.TrySetResult();
            throw new IOException("injected consumer failure");
        };
        await host.StartAsync();
        var failedConnection = transport.Connect(1);
        failedConnection.Input(new Frame(FrameFlags.Notify, 999, 0, ReadOnlyMemory<byte>.Empty));
        await consumerFailed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        failedConnection.Close();
        var consumerError = await StopFailureAsync(host.StopAsync());
        var consumerRetry = await StopFailureAsync(host.DisposeAsync().AsTask());
        Check("[RStop] 消费链故障在停止和重试中传播", consumerError is IOException && consumerRetry is IOException
            && host.Actors.Count == 1 && transport.DisposeCount == 0);
        await host.Actors.DisposeAsync();
        await transport.DisposeAsync();

        await HostStopBoundedAsync();
        await GameHostRetryAsync();
        await StopDeadlineCoversAllWaitsAsync();
    }

    /// <summary>
    /// 最终落库也必须有界：一次永不返回的写（库挂住、驱动卡死）以前能让停机永远挂着——
    /// next 的 [S1] 就是这么挂住的（排空因 Ask 超时而「完成」，随后卡在最终落库）。
    /// 过了时限，没停成的实例留在容器里交给重试；健康的实例不被它挡住。
    /// </summary>
    private static async Task HostStopBoundedAsync()
    {
        var repo = new HostStopRepository { Hold = true };
        var transport = new HostStopTransport();
        var host = HostWithRepository(transport, repo, TimeSpan.FromMilliseconds(300));
        var stuck = ActorId.Player(9601);
        var healthy = ActorId.Player(9602);
        repo.HoldKey = StateKey.Of(stuck);
        await host.Actors!.AskAsync<CoinsDto>(stuck, new Deposit(5));
        await host.Actors.AskAsync<CoinsDto>(healthy, new Deposit(7));

        var stopping = host.StopAsync();
        bool returned = await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(10))) == stopping;
        Check("[RStop] 最终落库挂住时停机在时限内交还控制权（不是永远挂着）", returned);
        if (!returned)
        {
            repo.Release.TrySetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(10));
            return;
        }
        var stopError = await StopFailureAsync(stopping);
        Check("[RStop] 超时如实报告为失败（AggregateException 里带 TimeoutException）",
            stopError is AggregateException agg && agg.InnerExceptions.Any(e => e is TimeoutException));
        var healthySaved = await repo.LoadAsync(StateKey.Of(healthy), CancellationToken.None);
        CheckEq("[RStop] 健康实例照常落库，不被卡住的实例挡在后面", healthySaved?.State.Coins ?? -1, 7L);
        CheckEq("[RStop] 只有卡住的实例留在容器里等重试", host.Actors.Count, 1);
        Check("[RStop] 停机没成功就不释放传输", transport.DisposeCount == 0);

        repo.Release.TrySetResult();
        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var stuckSaved = await repo.LoadAsync(StateKey.Of(stuck), CancellationToken.None);
        Check("[RStop] 写恢复后 Dispose 重试把卡住的那份落完并释放",
            stuckSaved?.State.Coins == 5 && host.Actors.Count == 0 && transport.DisposeCount == 1);
    }

    /// <summary>
    /// 宿主兑现「停机失败由调用方重试」的契约：有界重试，期间写恢复了就正常退出；
    /// 次数用尽才报退出码 2。以前 GameHost 只等一次，超时即退出，最近一个落库周期的改动随进程丢掉。
    /// </summary>
    private static async Task GameHostRetryAsync()
    {
        foreach (bool recovers in new[] { true, false })
        {
            var repo = new HostStopRepository { Hold = true };
            var transport = new HostStopTransport();
            var host = HostWithRepository(transport, repo, TimeSpan.FromMilliseconds(200));
            var id = ActorId.Player(recovers ? 9611 : 9612);
            await host.Actors!.AskAsync<CoinsDto>(id, new Deposit(3));
            await host.StartAsync();

            var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var firstFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gameHost = new Apex.Hosting.GameHost(host, new Apex.Hosting.HostOptions
            {
                HandleSignals = false,
                StopAttempts = 3,
                Log = line =>
                {
                    lines.Enqueue(line);
                    if (line.Contains("1/3")) firstFailure.TrySetResult();
                },
            });
            gameHost.RequestShutdown("自测：最终落库卡住");
            var running = gameHost.RunUntilShutdownAsync();
            if (recovers)
            {
                // 不用 WaitAsync 抛超时：那会中断整轮自测、把后面的用例一起带走（且被入口误报成「连不上库」）。
                var first = await Task.WhenAny(firstFailure.Task, running, Task.Delay(TimeSpan.FromSeconds(10)));
                Check("[RStop] 第一次停机没完成时宿主进入重试，而不是直接退出", first == firstFailure.Task);
                repo.Release.TrySetResult();
            }
            bool done = await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(20))) == running;
            Check(recovers
                    ? "[RStop] 宿主重试期间写恢复：本次停机在重试里完成"
                    : "[RStop] 宿主重试有界：次数用尽就返回而不是挂着",
                done);
            if (!done) { repo.Release.TrySetResult(); await running.WaitAsync(TimeSpan.FromSeconds(20)); continue; }
            int code = await running;
            var saved = await repo.LoadAsync(StateKey.Of(id), CancellationToken.None);
            if (recovers)
            {
                CheckEq("[RStop] 重试成功按正常退出（0）", code, Apex.Hosting.HostExitCodes.Ok);
                CheckEq("[RStop] 重试成功时最终落库确实发生", saved?.State.Coins ?? -1, 3L);
                await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                CheckEq("[RStop] 重试用尽报排空超时（2），不报 0", code, Apex.Hosting.HostExitCodes.DrainTimeout);
                Check("[RStop] 每一次失败的尝试都留了日志", lines.Count(l => l.Contains("/3")) >= 2);
                repo.Release.TrySetResult();
                await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }
            await host.Actors.DisposeAsync();
        }
    }

    private static ServerHost HostWithRepository(HostStopTransport transport, HostStopRepository repo,
        TimeSpan? drainTimeout = null)
        => new(transport, new ServerOptions
        {
            RequireAuthentication = false,
            ShutdownDrainTimeout = drainTimeout ?? TimeSpan.FromSeconds(2),
            ActorFactory = (key, clock) => new FlushProbeActor(key, repo, clock, TimeSpan.FromHours(1)),
        });

    private static async Task HostDrainRetryAsync(bool disconnectFirst)
    {
        var repo = new HostStopRepository();
        var transport = new HostStopTransport();
        var host = HostWithRepository(transport, repo, TimeSpan.FromMilliseconds(120));
        var id = ActorId.Player(disconnectFirst ? 9503 : 9502);
        await host.Actors!.AskAsync<CoinsDto>(id, new Deposit(1));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Serializers.Register<string>(71, System.Text.Encoding.UTF8.GetBytes,
            p => System.Text.Encoding.UTF8.GetString(p.Span));
        host.Router.Register(71, new RpcProbeHandler(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            try { await host.Actors.AskAsync<CoinsDto>(id, new Deposit(23)); }
            finally { finished.TrySetResult(); }
            return null;
        }));
        await host.StartAsync();
        var connection = transport.Connect(1);
        connection.Input(new Frame(FrameFlags.Notify, 71, 0, "hold"u8.ToArray()));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (disconnectFirst) connection.Close();
        string label = disconnectFirst ? "预先断连" : "停机断连";
        var timeout = await StopFailureAsync(host.DisposeAsync().AsTask());
        Check($"[RStop] {label}排空超时明确失败并保留资源", timeout is TimeoutException
            && host.Actors.Count == 1 && transport.DisposeCount == 0);
        var retry = host.StopAsync();
        Check($"[RStop] {label}重试仍等待原消费链", !retry.IsCompleted);
        // 输入关闭之后即使有迟到连接回调也不得再接入业务。
        var late = transport.Connect(2);
        Check($"[RStop] {label}停止期间拒绝新连接", late.Closed);
        release.TrySetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await retry.WaitAsync(TimeSpan.FromSeconds(2));
        await host.DisposeAsync();
        var saved = await repo.LoadAsync(StateKey.Of(id), CancellationToken.None);
        Check($"[RStop] {label}重试完成原写入并最终落库", saved?.State.Coins == 24
            && host.Actors.Count == 0 && transport.DisposeCount == 1 && transport.StopCount == 1);
        await host.Actors.DisposeAsync();
    }

    /// <summary>
    /// 停机时限要罩住所有等待，而不只是「最终落库」那一次：
    ///
    /// <para>
    /// ① 过了整轮时限的实例不能再开始停止。一调用 <c>StopAsync</c> 就封邮箱并开始落库，
    /// 时限已过才发现并报超时，等于给排在后面的每个实例都白白发起一次写——并发上限形同虚设，
    /// 而库慢、脏实例多恰好是这个上限要防的场景。
    /// </para>
    /// <para>
    /// ② 槽门被一次卡住的停止握着时，有界停机不能被这把门重新拖成无限挂起；
    /// ③ 销毁容器也不能被空闲清扫器里那次卡住的最终落库挂住（否则 SIGTERM 只等得到 SIGKILL）。
    /// </para>
    /// </summary>
    private static async Task StopDeadlineCoversAllWaitsAsync()
    {
        // ① 33 个实例 > 并发上限 32：前 32 个卡在最终落库上，第 33 个必须根本不开始停止。
        const int parallel = 32, total = 33;
        var repo = new HeldSaveRepository();
        var system = new ActorSystem((id, clock) => new FlushProbeActor(id, repo, clock,
            persistInterval: TimeSpan.FromHours(1)));
        var ids = Enumerable.Range(0, total).Select(i => ActorId.Player(9800 + i)).ToArray();
        try
        {
            foreach (var id in ids) await system.AskAsync<CoinsDto>(id, new Deposit(1)).ConfigureAwait(false);

            var stop = system.StopAllAsync(TimeSpan.FromMilliseconds(400));
            bool finished = await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(20))) == stop;
            Check("[RStop] 多个实例同时卡在最终落库上，整轮停机仍在时限内返回", finished);
            if (!finished)
            {
                repo.Release.TrySetResult();
                await stop.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            else
            {
                Exception? error = null;
                try { await stop.ConfigureAwait(false); } catch (Exception ex) { error = ex; }
                Check("[RStop] 超时如实报告为失败（AggregateException 里带 TimeoutException）",
                    error is AggregateException agg && agg.InnerExceptions.Any(e => e is TimeoutException));
            }

            // 基线在这里会给第 33 个也发起一次落库（并发上限被绕开）；修复后它不开始。
            await Task.Delay(300).ConfigureAwait(false);
            CheckEq("[RStop] 过了整轮时限就不再发起新的最终落库（并发上限不被绕开）",
                repo.Started.Count, parallel);

            repo.Release.TrySetResult();
            await system.StopAllAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            CheckEq("[RStop] 释放写之后重试把余下的实例全部停完", system.Count, 0);
        }
        finally
        {
            repo.Release.TrySetResult();
            try { await system.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }

        // ② 槽门被卡住的停止握着：有界停机不能无限等门。
        // ③ 销毁容器：清扫器里那次卡住的最终落库不能把 Dispose 挂住。
        var stuckRepo = new HeldSaveRepository();
        var clock = new ManualClock();
        var idle = new ActorSystem((id, c) => new FlushProbeActor(id, stuckRepo, c,
                persistInterval: TimeSpan.FromHours(1)),
            idleTimeout: TimeSpan.FromSeconds(1), clock: clock, stopTimeout: TimeSpan.FromSeconds(1));
        var stuckId = ActorId.Player(9880);
        try
        {
            await idle.AskAsync<CoinsDto>(stuckId, new Deposit(3)).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromSeconds(10));
            // 清扫器每轮至少 5s；它取到实例后会在最终落库上停住并一直握着槽门。
            await stuckRepo.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);

            var bounded = Task.Run(async () =>
            {
                try { await idle.StopAllAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); return (Exception?)null; }
                catch (Exception ex) { return ex; }
            });
            bool gateReturned = await Task.WhenAny(bounded, Task.Delay(TimeSpan.FromSeconds(5))) == bounded;
            Check("[RStop] 槽门被卡住的停止握着时，有界停机仍在时限内交还控制权", gateReturned);
            if (gateReturned)
            {
                Check("[RStop] 槽门等不到时如实报超时（不是静默跳过）",
                    await bounded.ConfigureAwait(false) is AggregateException);
            }
            else
            {
                stuckRepo.Release.TrySetResult();
                await bounded.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }

            var dispose = Task.Run(async () =>
            {
                try { await idle.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            });
            bool disposeReturned = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5))) == dispose;
            Check("[RStop] 销毁容器不被清扫器里卡住的最终落库挂住", disposeReturned);
            stuckRepo.Release.TrySetResult();
            await dispose.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        finally
        {
            stuckRepo.Release.TrySetResult();
        }
    }

    /// <summary>所有落库都记一次「尝试」并停在 Release 上：模拟「请求发出、库没回应」。</summary>
    private sealed class HeldSaveRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();
        public readonly ConcurrentDictionary<string, byte> Started = new();
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);

        public async Task<long> SaveAsync(StateKey key, PlayerState state, long version, long? fence, CancellationToken ct)
        {
            Started.TryAdd(key.Value, 0);
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return await _inner.SaveAsync(key, state, version, fence, ct).ConfigureAwait(false);
        }

        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);
    }

    private static async Task<Exception?> StopFailureAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(2)); return null; }
        catch (Exception ex) { return ex; }
    }

    private sealed class HostStopRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();
        public bool Fail, Hold;
        /// <summary>非 null 时 <see cref="Hold"/> 只拦这一个键：验「一个卡住的实例不挡住其它实例」。</summary>
        public StateKey? HoldKey;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);
        public async Task<long> SaveAsync(StateKey key, PlayerState state, long version, long? fence, CancellationToken ct)
        {
            if (Fail) throw new IOException("injected host save failure");
            if (Hold && (HoldKey is null || HoldKey == key)) { Entered.TrySetResult(); await Release.Task; }
            return await _inner.SaveAsync(key, state, version, ct);
        }
        public Task DeleteAsync(StateKey key, CancellationToken ct) => _inner.DeleteAsync(key, ct);
    }

    private sealed class HostStopTransport : ITransport
    {
        private ITransportSink _sink = null!;
        private readonly List<HostStopConnection> _connections = new();
        public int StopCount, DisposeCount;
        public bool FailStop, FailDispose;
        public void Attach(ITransportSink sink) => _sink = sink;
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public HostStopConnection Connect(long id)
        {
            var connection = new HostStopConnection(id, _sink);
            _connections.Add(connection);
            _sink.OnConnected(connection);
            return connection;
        }
        public Task StopAsync()
        {
            StopCount++;
            if (FailStop) throw new IOException("injected transport stop failure");
            foreach (var connection in _connections) connection.Close();
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return FailDispose ? ValueTask.FromException(new IOException("injected transport dispose failure"))
                : ValueTask.CompletedTask;
        }
    }

    private sealed class HostStopConnection(long id, ITransportSink sink) : IConnection
    {
        public long Id => id;
        public int MaxFrameSize => int.MaxValue;
        public bool Closed { get; private set; }
        public void Input(Frame frame) => sink.OnData(this, FrameCodec.ToArray(frame));
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => ValueTask.CompletedTask;
        public void Close() { if (!Closed) { Closed = true; sink.OnDisconnected(this); } }
    }
}
