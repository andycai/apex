using System;
using System.Collections.Generic;

namespace NextBattle
{
    /// <summary>
    /// 一场战斗的完整可回放记录。
    ///
    /// <para>
    /// 为什么要在「已经重算过一遍」之后再存一份：重算只回答「这一次客户端给的结果对不对」。
    /// 三个月后玩家申诉、或者某个数值改动被怀疑有问题时，要回答的是「当时到底打了什么」。
    /// 没有录像，这两个问题的唯一答案都是「不知道」。
    /// </para>
    /// <para>
    /// 存的是**输入**（种子 + 规则版本 + 单位表 + 指令流）而不是过程：过程随时可以重算出来，
    /// 而输入不变。这也是战斗必须做成定点的全部意义——换掉定点，录像就退化成一段
    /// 只能看不能验的日志。
    /// </para>
    /// <para>
    /// 放在战斗内核里而不是服务端框架里，是为了让客户端也能读同一份录像（战报回放）。
    /// 两端读同一份格式，才不会出现「服务端能验、客户端放不出来」。
    /// </para>
    /// </summary>
    public sealed class BattleRecording
    {
        /// <summary>单条录像的上限（字节）。超过说明指令流本身可疑，宁可拒存也不要让一条记录吃掉整个集合。</summary>
        public const int MaxBytes = 256 * 1024;

        public BattleRecording(
            long battleId,
            long uid,
            ulong seed,
            int ruleVersion,
            byte[] setup,
            byte[] commands,
            ulong resultHash,
            int ticks,
            int actions,
            int winnerSide,
            bool matched,
            DateTimeOffset recordedAtUtc)
        {
            if (battleId <= 0) throw new ArgumentOutOfRangeException(nameof(battleId), battleId, "战斗号必须为正");
            if (ruleVersion <= 0) throw new ArgumentOutOfRangeException(nameof(ruleVersion), ruleVersion, "规则版本必须为正");
            if (setup == null) throw new ArgumentNullException(nameof(setup));
            if (commands == null) throw new ArgumentNullException(nameof(commands));
            if (setup.Length + commands.Length > MaxBytes)
                throw new ArgumentOutOfRangeException(nameof(commands), commands.Length,
                    $"录像 {setup.Length + commands.Length} 字节超过上限 {MaxBytes}");

            BattleId = battleId;
            Uid = uid;
            Seed = seed;
            RuleVersion = ruleVersion;
            Setup = setup;
            Commands = commands;
            ResultHash = resultHash;
            Ticks = ticks;
            Actions = actions;
            WinnerSide = winnerSide;
            Matched = matched;
            RecordedAtUtc = recordedAtUtc;
        }

        public long BattleId { get; }
        public long Uid { get; }
        public ulong Seed { get; }
        public int RuleVersion { get; }

        /// <summary><see cref="BattleSetupCodec.Encode"/> 的产物。存下来而不是「按规则版本重算」：规则会变。</summary>
        public byte[] Setup { get; }

        /// <summary>客户端上报的原始字节，一个字节都不改（改过的录像不能用来判「谁算错了」）。</summary>
        public byte[] Commands { get; }

        public ulong ResultHash { get; }
        public int Ticks { get; }
        public int Actions { get; }
        public int WinnerSide { get; }

        /// <summary>客户端摘要是否与服务端重算一致。<c>false</c> 的录像最值钱——它是申诉与作弊分析的原始证据。</summary>
        public bool Matched { get; }

        public DateTimeOffset RecordedAtUtc { get; }
    }

    /// <summary>
    /// 录像的读写端。
    ///
    /// <para>
    /// 写方法只有一个，而且没有 Update/Delete：录像一旦写下就不该被改，能改的证据在申诉时等于没有。
    /// </para>
    /// </summary>
    public interface IBattleRecordingSink
    {
        void Record(BattleRecording recording);

        /// <summary>找不到返回 null（不是抛）：过期清理是正常路径，不是错误。</summary>
        BattleRecording? Find(long battleId);
    }

    /// <summary>开发/自测用的有界内存录像。容量满了丢最旧的——它只是为了让流程能跑通。</summary>
    public sealed class InMemoryBattleRecordingSink : IBattleRecordingSink
    {
        private readonly object _gate = new object();
        private readonly Dictionary<long, BattleRecording> _byId = new Dictionary<long, BattleRecording>();
        private readonly Queue<long> _order = new Queue<long>();
        private readonly int _capacity;

        public InMemoryBattleRecordingSink(int capacity = 1024)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "容量必须为正");
            _capacity = capacity;
        }

        public int Count
        {
            get { lock (_gate) return _byId.Count; }
        }

        public void Record(BattleRecording recording)
        {
            if (recording == null) throw new ArgumentNullException(nameof(recording));
            lock (_gate)
            {
                if (!_byId.ContainsKey(recording.BattleId)) _order.Enqueue(recording.BattleId);
                _byId[recording.BattleId] = recording;

                while (_order.Count > _capacity)
                    _byId.Remove(_order.Dequeue());
            }
        }

        public BattleRecording? Find(long battleId)
        {
            lock (_gate)
            {
                // 声明成 `BattleRecording?`：net8.0 的 BCL 给 TryGetValue 的 out 参数标了
                // [MaybeNullWhen(false)]，netstandard2.1 没有那个标注所以看不见这个隐患。
                // 两处都要能编过，所以按更严的那份写。
                BattleRecording? found;
                return _byId.TryGetValue(battleId, out found) ? found : null;
            }
        }
    }

    /// <summary>
    /// 把一条录像重新跑一遍。
    ///
    /// <para>
    /// 回放**只算不发奖**。任何让回放能改玩家状态的设计，最后都会变成「重放一次录像刷一次奖励」。
    /// </para>
    /// </summary>
    public static class BattleReplay
    {
        /// <summary>
        /// 重算录像。单位表或指令流解不出来返回 false——那种录像已经验不了了，
        /// 不能当成「算出个结果就算通过」。
        /// </summary>
        public static bool TryRun(BattleRecording recording, out BattleOutcome outcome)
        {
            if (recording == null) throw new ArgumentNullException(nameof(recording));
            outcome = null!;

            BattleSetup setup;
            if (!BattleSetupCodec.TryDecode(recording.Setup, out setup)) return false;

            BattleCommand[] commands;
            try
            {
                commands = BattleCommandCodec.Decode(recording.Commands);
            }
            catch (ArgumentException)
            {
                return false;
            }

            try
            {
                // 用录像里的单位表而不是当前规则表：规则改了之后按当前表重算，
                // 会得到一个「当时并不存在」的结果，而那正是回放最不该做的事。
                var withCommands = new BattleSetup(setup.Version, setup.Seed, setup.Units, commands, setup.MaxTicks);
                outcome = BattleEngine.Run(withCommands);
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        /// <summary>录像重算后是否与当时记录的摘要一致。回放链路的唯一判据。</summary>
        public static bool Matches(BattleRecording recording)
        {
            BattleOutcome outcome;
            return TryRun(recording, out outcome) && outcome.Hash64 == recording.ResultHash;
        }
    }
}
