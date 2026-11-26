using Apex.Actors;
using Apex.Persistence;
using Apex.Time;

namespace Apex.Demo;

public static partial class SelfTestSuite
{
    /// <summary>
    /// outbox 与幂等账本的交叉：两条重放路径叠在一起时，金币只该扣一次。
    ///
    /// <para>
    /// 单独看，outbox 的重放是「投过的再投一遍」（消费端按 OpId 去重），账本的重放是
    /// 「这个请求只生效一次」。两者同时在场时真正的问题只有一个：会不会既重投又重扣。
    /// </para>
    /// </summary>
    private static async Task OutboxAsync()
    {
        var id = ActorId.Player(9951);
        var key = StateKey.Of(id);
        var repo = new InMemoryStateRepository<OutboxState>();
        var clock = SystemClock.Instance;
        var store = new InMemoryOutboxStore();
        var sink = new OutboxRecordingSink();

        await using (var first = new ActorSystem(
            (actorId, c) => new OutboxProbeActor(actorId, repo, c, store, sink), clock: clock))
        {
            CheckEq("[97] 扣款后金币正确", await first.AskAsync<long>(id, new Charge(9001), null, default), 1L);

            // 同一请求重放：账本挡住，所以既不会再扣，也不会再登记一笔副作用。
            // 这一条是交叉点：账本管状态、outbox 管外部副作用，两边的「只一次」必须同时成立。
            CheckEq("[97] 重放同键不重复扣", await first.AskAsync<long>(id, new Charge(9001), null, default), 1L);

            // 落库与投递都发生在 flush（这里是停机）：persistInterval 是 1 小时，
            // Ask 返回时状态还在内存里，断言必须放在 block 之后才符合真实时序。
        }

        CheckEq("[97] 副作用投出一次", sink.Count, 1);
        CheckEq("[97] 投递成功后记录被删", store.Count, 0);
        Check("[97] 投出去的是登记时那一笔（序号来自时钟，不会是 0）", sink.Ids[0].Sequence > 0);

        // 重启：库里还留着一笔没投出去（模拟「投递成功后没来得及删记录」）
        var leftover = new OutboxOp
        {
            Id = new OpId(id.ToString(), 4242),
            Kind = "ledger.append",
            Payload = BitConverter.GetBytes(9002L),
            ExpectedVersion = 1,
            CreatedUtc = clock.UtcNow.UtcDateTime,
        };
        await store.SaveAsync(id, new[] { leftover }, CancellationToken.None);

        await using (var second = new ActorSystem(
            (actorId, c) => new OutboxProbeActor(actorId, repo, c, store, sink), clock: clock))
        {
            var before = sink.Count;
            var result = await OutboxRecovery.ReplayAsync(store, second, limit: 10, ct: CancellationToken.None);
            // ReplayAsync 只是把记录 Tell 给属主，投递发生在 Actor 的邮箱循环里。
            // 不先等一轮，下面读到的是「还没处理」的中间态——那正是第一版三条断言全红的原因。
            long spentAfterReplay = await second.AskAsync<long>(id, new Peek(), null, default);
            CheckEq("[97] 恢复投出一个属主", result.Owners, 1);
            CheckEq("[97] 残留那笔被投出去", sink.Count, before + 1);

            // 关键：重投用的是原来那个 OpId，不是新号。消费端去重全靠它。
            Check("[97] 重投沿用原 OpId（消费端按它去重）", sink.Ids[^1] == leftover.Id);
            CheckEq("[97] 投完记录被清", store.Count, 0);

            // 状态没有被这一重投改动：副作用是外部动作，不是状态变更。
            CheckEq("[97] 重投不改状态（金币没被再扣）", spentAfterReplay, 1L);
        }

        // 反向分支：状态没落库的那笔必须丢弃，绝不能补投。
        // 那意味着「操作从未发生」，补投就是凭空发一笔奖励，而且查不出来。
        var neverHappened = new OutboxOp
        {
            Id = new OpId(id.ToString(), 5555),
            Kind = "ledger.append",
            Payload = BitConverter.GetBytes(9003L),
            ExpectedVersion = 99,
            CreatedUtc = clock.UtcNow.UtcDateTime,
        };
        await store.SaveAsync(id, new[] { neverHappened }, CancellationToken.None);

        await using (var third = new ActorSystem(
            (actorId, c) => new OutboxProbeActor(actorId, repo, c, store, sink), clock: clock))
        {
            var before = sink.Count;
            await OutboxRecovery.ReplayAsync(store, third, limit: 10, ct: CancellationToken.None);
            await third.AskAsync<long>(id, new Peek(), null, default);   // 等邮箱把重放处理完
            CheckEq("[97] 状态没落库的那笔不投", sink.Count, before);
            CheckEq("[97] 但它仍然要从库里删掉（否则每次启动都重扫一遍）", store.Count, 0);
        }

        _ = key;
    }

    private sealed record Charge(long Key);

    private sealed record Peek;

    private sealed class OutboxState : IIdempotentState
    {
        public IdempotencyLedger Ledger { get; set; } = new();

        /// <summary>花掉的钱。扣一次是 1，重复扣会变 2——这是「有没有双扣」最直接的读数。</summary>
        public long Spent { get; set; }
    }

    private sealed class OutboxProbeActor : ActorBase<OutboxState>
    {
        public OutboxProbeActor(
            ActorId id, IStateRepository<OutboxState> repository, IClock clock,
            IOutboxStore store, IOutboxSink sink)
            : base(id, repository, clock, persistInterval: TimeSpan.FromHours(1),
                outbox: store, outboxSink: sink)
            => Ledger.Capacity = 16;

        private IdempotencyLedger Ledger => State.Ledger;

        protected override ValueTask<object?> HandleAsync(object message, CancellationToken ct)
        {
            switch (message)
            {
                case Charge charge:
                    if (!AlreadyApplied(charge.Key))
                    {
                        State.Spent += 1;
                        RecordApplied(charge.Key);
                        // 状态与副作用在同一次落库里定稿：先写 outbox 再写状态。
                        EnqueueOutbox("ledger.append", BitConverter.GetBytes(charge.Key));
                    }
                    return ValueTask.FromResult<object?>(State.Spent);

                case Peek:
                    return ValueTask.FromResult<object?>(State.Spent);

                default:
                    throw new InvalidOperationException($"未知消息 {message.GetType().Name}");
            }
        }
    }

    /// <summary>记下每一次投递的 OpId。去重逻辑在这里不上——那是消费端的事，框架要保证的是「号不变」。</summary>
    private sealed class OutboxRecordingSink : IOutboxSink
    {
        private readonly List<OpId> _ids = new();

        public int Count { get { lock (_ids) return _ids.Count; } }

        public IReadOnlyList<OpId> Ids { get { lock (_ids) return _ids.ToArray(); } }

        public Task ApplyAsync(OutboxOp op, CancellationToken ct)
        {
            lock (_ids) _ids.Add(op.Id);
            return Task.CompletedTask;
        }
    }
}
