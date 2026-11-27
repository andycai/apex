using Apex.Actors;
using Apex.Persistence;
using Apex.Protocol;
using Apex.Server;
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

    private static async Task<Exception?> StopFailureAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(2)); return null; }
        catch (Exception ex) { return ex; }
    }

    private sealed class HostStopRepository : IStateRepository<PlayerState>
    {
        private readonly InMemoryStateRepository<PlayerState> _inner = new();
        public bool Fail, Hold;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<StateEnvelope<PlayerState>?> LoadAsync(StateKey key, CancellationToken ct)
            => _inner.LoadAsync(key, ct);
        public async Task<long> SaveAsync(StateKey key, PlayerState state, long version, long? fence, CancellationToken ct)
        {
            if (Fail) throw new IOException("injected host save failure");
            if (Hold) { Entered.TrySetResult(); await Release.Task; }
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
