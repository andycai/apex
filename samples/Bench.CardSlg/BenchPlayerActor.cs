using NexTs.Actors;
using NexTs.Persistence;
using NexTs.Time;

namespace NexTs.Bench;

/// <summary>
/// 基准用的玩家 Actor。刻意和演示仓的 <c>PlayerActor</c> 不共享代码：
/// 演示仓是「怎么用框架」的说明，基准是「压力下框架表现如何」的尺子，
/// 两者纠缠在一起时，为了基准好测而改演示代码（或反过来）会让一方失真。
///
/// 关键点：只有写操作 <see cref="ActorBase{TState}.MarkDirty()"/>。
/// 读操作（拉主城、拉邮件）标脏会让每一个查询都变成一次 100KB 落库，
/// 那不是「框架写放大」，那是业务写错了。
///
/// <para>
/// 写操作要标到**分区**上（<c>MarkDirty(BenchPartitions.X)</c>）：
/// 只写 <c>MarkDirty()</c> 是整份脏，分区仓储会退化成把四个分区都写一遍，
/// 那正好抹掉这次改造的全部收益。忘标是安全的（只是慢），标错才会写少。
/// </para>
/// </summary>
public sealed class BenchPlayerActor : ActorBase<BenchPlayerState>
{
    /// <summary>结算副作用的种类名。消费端按它分派，框架不解释。</summary>
    public const string SettleOpKind = "bench.settle";

    private readonly long _uid;
    private readonly IClock _clock;

    public BenchPlayerActor(
        ActorId id,
        IStateRepository<BenchPlayerState> repository,
        IClock clock,
        TimeSpan? persistInterval = null,
        IOutboxStore? outbox = null,
        IOutboxSink? outboxSink = null,
        StateWriteBatcher<BenchPlayerState>? writeBatcher = null)
        : base(id, repository, clock, persistInterval,
            outbox: outbox, outboxSink: outboxSink, writeBatcher: writeBatcher)
    {
        _uid = long.Parse(id.Key);
        _clock = clock;
    }

    /// <summary>
    /// 首次访问时按 100 KB 铺状态。放在这里而不是预灌库：
    /// 预灌 2 万个 100KB 文档要写 2 GB，那笔开销与「稳态写放大」无关，
    /// 混在一起会让第一轮的数字没有可比性。
    /// </summary>
    protected override BenchPlayerState OnCreateDefault() => BenchStateFactory.Build(_uid);

    protected override ValueTask OnActivatedAsync(CancellationToken ct)
    {
        // 用 IsNewState 而不是 `State.Uid == 0` 判别：OnCreateDefault 里已经把 Uid 填好了，
        // 那样的判别永远为假，于是新号不会标脏、只读操作也不标脏 —— 状态永远不落库。
        if (IsNewState)
        {
            State.Uid = _uid;
            MarkDirty(BenchPartitions.Base);
        }
        return ValueTask.CompletedTask;
    }

    protected override async ValueTask<object?> HandleAsync(object message, CancellationToken ct)
    {
        switch (message)
        {
            // 读：不标脏
            case BenchCitySnapshot:
                return new BenchCityDto(State.Uid, State.CityLevel, State.Power,
                    State.Items.Count, State.Troops.Count);

            case BenchMailPull pull:
                return new BenchMailDto(State.Timers.Count + pull.Page, 1_700_000_000_000 + pull.Page);

            // 写：标脏，落库由 5s 周期或显式 CommitAsync 决定
            case BenchMarchOrder order:
            {
                var troop = State.Troops.FirstOrDefault(t => t.TroopId == order.TroopId)
                    ?? State.Troops[0];
                troop.State = 1;                       // 1 = 行军
                troop.ToX = order.TargetX;
                troop.ToY = order.TargetY;
                troop.ArriveAt = order.ArriveAt;
                // 行军也排一个定时器：这正是「每人 30 个定时器」的来源。
                // 同 ID 重排而不是追加：行军可被打断重发，追加会让定时器列表
                // 随请求数无界增长（实测跑 20 秒就多出几百条，把 army 分区从
                // 4KB 涨到几十 KB）。真实业务里定时器必须有上界。
                string timerId = $"march{order.TroopId}";
                int existing = State.Timers.FindIndex(t => t.Id == timerId);
                var marchTimer = new BenchTimer
                {
                    Id = timerId,
                    DueAt = order.ArriveAt,
                    Kind = "march",
                    Payload = $"troop={order.TroopId};x={order.TargetX};y={order.TargetY}",
                };
                if (existing >= 0) State.Timers[existing] = marchTimer;
                else State.Timers.Add(marchTimer);
                MarkDirty(BenchPartitions.Troop(order.TroopId));
                MarkDirty(BenchPartitions.Timers);
                return new BenchMarchDto(order.TroopId, order.ArriveAt);
            }

            case BenchMarchSettle settle:
            {
                // march_id 是客户端下达行军时拿到的号；这里按号取模落到某一队上，
                // 只要「同一个号总是改同一队」，测出的写放大就是稳定的。
                int slot = (int)(settle.MarchId % State.Troops.Count);
                var troop = State.Troops[slot];
                troop.State = 0;
                // 结算即销定时器：真实业务里到期定时器必须被消费掉，
                // 只加不减的话定时器列表会被历史事件淹没。
                string timerId = $"march{troop.TroopId}";
                int timerIndex = State.Timers.FindIndex(t => t.Id == timerId);
                if (timerIndex >= 0) State.Timers.RemoveAt(timerIndex);
                int loot = 3 + slot % 5;
                State.Coins += loot * 100L;
                State.Power += loot;
                // 两个分区都变：金币/战力在 base，这队部队在 troop_N。
                // 这是分片的真实代价——一次业务操作跨分区，落库就要发两份文档。
                MarkDirty(BenchPartitions.Base);
                MarkDirty(BenchPartitions.Troop(troop.TroopId));
                if (timerIndex >= 0) MarkDirty(BenchPartitions.Timers);
                // 结算要发一封战报邮件：这是「状态 + 另一个文档」的典型组合，
                // 也就是 outbox 存在的理由。开着 --outbox 时才进这一支，
                // 好让「开 / 不开」两轮除这一个变量外完全一致。
                if (HasOutbox)
                    EnqueueOutbox(SettleOpKind,
                        System.Text.Encoding.UTF8.GetBytes($"{State.Uid}|{loot}"));
                await CommitAsync(ct).ConfigureAwait(false);   // 经济入账：回包前必须落库
                return new BenchSettleDto(loot, State.Coins, _clock.TimestampMs);
            }

            // 登录复用演示仓的 LoginHandler（它 Ask 的就是这条消息），所以类型也复用它。
            case NexTs.Demo.RegisterLogin login:
                State.Nickname = login.Nickname;
                State.LoginCount++;
                MarkDirty(BenchPartitions.Base);
                return new NexTs.Demo.ProfileDto(State.Uid, State.Nickname, State.CityLevel, State.Coins, State.LoginCount);

            default:
                throw new InvalidOperationException($"未知 Actor 消息: {message.GetType().Name}");
        }
    }
}
