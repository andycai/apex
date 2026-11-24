using NexTs.Actors;
using NexTs.Persistence;
using NexTs.Time;

namespace NexTs.Bench;

/// <summary>
/// 基准用的玩家 Actor。刻意和演示仓的 <c>PlayerActor</c> 不共享代码：
/// 演示仓是「怎么用框架」的说明，基准是「压力下框架表现如何」的尺子，
/// 两者纠缠在一起时，为了基准好测而改演示代码（或反过来）会让一方失真。
///
/// 关键点：只有写操作 <see cref="ActorBase{TState}.MarkDirty"/>。
/// 读操作（拉主城、拉邮件）标脏会让每一个查询都变成一次 100KB 落库，
/// 那不是「框架写放大」，那是业务写错了。
/// </summary>
public sealed class BenchPlayerActor : ActorBase<BenchPlayerState>
{
    private readonly long _uid;
    private readonly IClock _clock;

    public BenchPlayerActor(
        ActorId id,
        IStateRepository<BenchPlayerState> repository,
        IClock clock,
        TimeSpan? persistInterval = null)
        : base(id, repository, clock, persistInterval)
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
        if (State.Uid == 0)
        {
            State.Uid = _uid;
            MarkDirty();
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
                // 行军也排一个定时器：这正是「每人 30 个定时器」的来源
                State.Timers.Add(new BenchTimer
                {
                    Id = $"march{order.TroopId}",
                    DueAt = order.ArriveAt,
                    Kind = "march",
                    Payload = $"troop={order.TroopId};x={order.TargetX};y={order.TargetY}",
                });
                MarkDirty();
                return new BenchMarchDto(order.TroopId, order.ArriveAt);
            }

            case BenchMarchSettle settle:
            {
                // march_id 是客户端下达行军时拿到的号；这里按号取模落到某一队上，
                // 只要「同一个号总是改同一队」，测出的写放大就是稳定的。
                int slot = (int)(settle.MarchId % State.Troops.Count);
                var troop = State.Troops[slot];
                troop.State = 0;
                int loot = 3 + slot % 5;
                State.Coins += loot * 100L;
                State.Power += loot;
                MarkDirty();
                await CommitAsync(ct).ConfigureAwait(false);   // 经济入账：回包前必须落库
                return new BenchSettleDto(loot, State.Coins, _clock.TimestampMs);
            }

            // 登录复用演示仓的 LoginHandler（它 Ask 的就是这条消息），所以类型也复用它。
            case NexTs.Demo.RegisterLogin login:
                State.Nickname = login.Nickname;
                State.LoginCount++;
                MarkDirty();
                return new NexTs.Demo.ProfileDto(State.Uid, State.Nickname, State.CityLevel, State.Coins, State.LoginCount);

            default:
                throw new InvalidOperationException($"未知 Actor 消息: {message.GetType().Name}");
        }
    }
}
