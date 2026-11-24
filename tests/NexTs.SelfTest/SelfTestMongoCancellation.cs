using MongoDB.Driver;
using NexTs.Actors;
using NexTs.Persistence;
using NexTs.Persistence.Mongo;

namespace NexTs.Demo;

public static partial class SelfTestSuite
{
    private static async Task MongoCancellationAsync()
    {
        var settings = MongoClientSettings.FromConnectionString("mongodb://127.0.0.1:1");
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(5);
        var repo = new MongoStateRepository<PlayerState>(
            new MongoClient(settings).GetDatabase("unused_cancellation_probe"),
            operationTimeout: TimeSpan.FromMilliseconds(100));
        var key = StateKey.Of(ActorId.Player(1));
        using var caller = new CancellationTokenSource();
        var callerRepo = new MongoStateRepository<PlayerState>(
            new MongoClient(settings).GetDatabase("unused_cancellation_probe"),
            operationTimeout: TimeSpan.FromSeconds(5));
        var deletion = callerRepo.DeleteAsync(key, caller.Token);
        caller.CancelAfter(20);
        Exception? error = null;
        try { await deletion.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception ex) { error = ex; }
        Check("[RMongo] 删除等待期间调用方取消仍生效", error is OperationCanceledException,
            error?.GetType().Name ?? "未失败");

        var timed = repo.DeleteAsync(key, CancellationToken.None);
        error = null;
        try { await timed.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception ex) { error = ex; }
        Check("[RMongo] 删除保持操作超时直到任务结束", error is OperationCanceledException,
            error?.GetType().Name ?? "未失败");
        // 仅连接本机未监听端口，不会写入或删除数据库。
        try { await Task.WhenAll(deletion, timed); } catch { }
    }
}
