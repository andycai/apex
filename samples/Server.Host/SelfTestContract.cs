// 自测片段 —— 契约与落库（[18] 版本冲突、[25] 令牌边界、[27] 落库键、[28] 拓扑常量）。
// 从 Program.Main 里搬出来的理由：Main 原本 1000+ 行，读一遍要上下滚十几屏；
// 这些块各自建服务器、各自断连，本来就不依赖 Main 里的局部变量。

using NexTs.Actors;
using NexTs.Demo.Generated;
using NexTs.Persistence;
using NexTs.Security;
using NexTs.Time;

namespace NexTs.Demo;

internal static partial class Program
{
    /// <summary>落库必须带版本：别人先写过就不能覆盖。</summary>
    private static async Task StaleVersionCannotOverwriteAsync()
    {
        var conflictRepo = new ConflictRepository();
        var conflictActor = new FlushProbeActor(ActorId.Player(7001), conflictRepo,
            SystemClock.Instance, persistInterval: TimeSpan.FromMilliseconds(80));
        var persistErrors = new List<Exception>();
        conflictActor.PersistError += (_, ex) => { lock (persistErrors) persistErrors.Add(ex); };

        var key = ActorId.Player(7001);
        await conflictActor.TellAsync(new Deposit(3), CancellationToken.None).ConfigureAwait(false);

        // 等第一次落库成功（版本 0 -> 1）
        var firstDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < firstDeadline && conflictActor.Version == 0)
            await Task.Delay(20).ConfigureAwait(false);
        Check("[18] 首次落库拿到版本 1", conflictActor.Version == 1, $"(version={conflictActor.Version})");

        // 另一个进程抢先写了同一条状态：版本被推到 2
        conflictRepo.InterfereWith(StateKey.Of(key), 1, new PlayerState { Uid = 7001, Coins = 999 });

        // 本 Actor 再改一次，下一次落库必须撞冲突而不是把 999 覆盖成 3
        await conflictActor.TellAsync(new Deposit(4), CancellationToken.None).ConfigureAwait(false);
        var conflictDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < conflictDeadline)
        {
            lock (persistErrors) if (persistErrors.Any(e => e is StateConflictException)) break;
            await Task.Delay(20).ConfigureAwait(false);
        }
        bool sawConflict;
        lock (persistErrors) sawConflict = persistErrors.Any(e => e is StateConflictException);
        Check("[18] 版本冲突被报出而不是静默覆盖", sawConflict,
            $"({string.Join(" | ", persistErrors.Select(e => e.GetType().Name))})");

        // 库里必须还是别人写的那份，没被覆盖
        var afterConflict = await conflictRepo.LoadAsync(StateKey.Of(key), CancellationToken.None)
            .ConfigureAwait(false);
        CheckEq("[18] 冲突时没有覆盖别人的数据", afterConflict?.State.Coins, 999L);
        Exception? finalConflict = null;
        try { await conflictActor.StopAsync().ConfigureAwait(false); }
        catch (StateConflictException ex) { finalConflict = ex; }
        Check("[18] 最终落库冲突阻止停止成功", finalConflict is StateConflictException);

        // 版本号自身也要能挡住并发写：直接对仓储做两次同版本写入
        var rawRepo = new InMemoryStateRepository<PlayerState>();
        var rawKey = StateKey.Of(ActorId.Player(7002));
        await rawRepo.SaveAsync(rawKey, new PlayerState { Coins = 1 }, 0, CancellationToken.None)
            .ConfigureAwait(false);
        Exception? directConflict = null;
        try
        {
            await rawRepo.SaveAsync(rawKey, new PlayerState { Coins = 2 }, 0, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) { directConflict = ex; }
        Check("[18] 同版本重复写被拒", directConflict is StateConflictException,
            $"({directConflict?.GetType().Name ?? "无异常"})");
    }

    /// <summary>令牌的三个边界：宽限期、有效期上限、密钥强度。</summary>
    private static async Task TokenBoundariesAsync()
    {
        var now = DateTimeOffset.UtcNow;

        // 宽限期只该覆盖时钟漂移，不该是「过期后还能用一分钟」
        CheckEq("[25] 过期 30 秒的令牌被拒",
            Tokens.Verify(Tokens.Issue(101, now.AddSeconds(-30))), 0L);
        CheckEq("[25] 刚过期 3 秒仍在宽限内",
            Tokens.Verify(Tokens.Issue(102, now.AddSeconds(-3))), 102L);

        // 有效期上限：签不出「永不过期」的令牌
        Exception? tooLong = null;
        try { Tokens.Issue(103, now.AddYears(100)); }
        catch (Exception ex) { tooLong = ex; }
        Check("[25] 有效期超过上限时拒绝签发", tooLong is ArgumentOutOfRangeException,
            $"({tooLong?.GetType().Name ?? "没拒绝"})");

        // 弱密钥：16 字节能算出 HMAC，但强度不够，构造时就该拒绝
        Exception? weakKey = null;
        try { _ = new SignedToken(new byte[16]); }
        catch (Exception ex) { weakKey = ex; }
        Check("[25] 16 字节密钥被拒绝", weakKey is ArgumentException,
            $"({weakKey?.GetType().Name ?? "接受了"})");
    }

    /// <summary>落库键是契约：格式变了就是数据迁移。</summary>
    private static async Task StateKeyIsContractAsync()
    {
        await Task.CompletedTask;
        CheckEq("[27] 落库键格式", StateKey.Of(ActorId.Player(1)).Value, "player:1");
        CheckEq("[27] 落库键与其他 kind", StateKey.Of(ActorId.Room(7)).Value, "room:7");
        // 日志和异常消息里会插值打印这个类型，ToString 必须等于 Value，
        // 否则报错时看到的是 StateKey { Value = player:1 }
        CheckEq("[27] 落库键的日志形式", StateKey.Of(ActorId.Player(1)).ToString(), "player:1");

        // default(StateKey) 是唯一绕得过 Of 的口子（结构体默认值不受私有构造函数限制）。
        // Value 对它抛错，而不是静默返回空串——否则未初始化的字段会写一条 _id = "" 的文档。
        Exception? defaultKey = null;
        try { _ = default(StateKey).Value; }
        catch (Exception ex) { defaultKey = ex; }
        Check("[27] default 键取值时炸而不是返回空串", defaultKey is InvalidOperationException,
            $"({defaultKey?.GetType().Name ?? "没炸"})");
        CheckEq("[27] default 键的日志形式不抛", default(StateKey).ToString(), "<default>");
    }

    /// <summary>拓扑常量：kind 的归属与本地身份来自 topology.json，编译期固定。</summary>
    private static async Task TopologyIsCompileTimeAsync()
    {
    // 这两条检查钉的是「已登记 kind 的归属被删掉/改错」：那时它们变红，
    // 而不是让 ZoneOfKind 静默返回 null（路由会把它当「不归我管」而丢掉消息）。
    // 新增 ActorKind 仍需手工把它加进这两条——未登记的 kind 编译期无法枚举。
    CheckEq("[28] 拓扑：player 归属的 zone", Topology.ZoneOfKind(ActorId.Player(1).Kind), Topology.LocalZone);
    CheckEq("[28] 拓扑：room 归属的 node", Topology.NodeOfKind(ActorId.Room(1).Kind), Topology.LocalNode);
    Check("[28] 拓扑：未登记的 kind 不静默当本地",
        Topology.ZoneOfKind("battle") is null && !Topology.IsLocalKind("battle"),
        $"(zone={Topology.ZoneOfKind("battle") ?? "null"})");
    Check("[28] 拓扑：已登记 ActorKind 且归属正确",
        Topology.Kinds.Contains(ActorId.Player(1).Kind) && Topology.Kinds.Contains(ActorId.Room(1).Kind),
        $"(kinds={string.Join(",", Topology.Kinds)})");
    }
}
