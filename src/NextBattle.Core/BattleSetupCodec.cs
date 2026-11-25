using System;
using System.Buffers.Binary;

namespace NextBattle
{
    /// <summary>
    /// 把 <see cref="BattleSetup"/> 与 <see cref="BattleOutcome"/> 编成字节。
    ///
    /// <para>
    /// 这一个编解码同时服务三件事，所以值得单独一个文件：
    /// ① 战斗录像（存下来以后回放、客服申诉、跨服仲裁都要它）；
    /// ② 跨服载荷（仲裁服收到的就是一份 setup，算完回一份 outcome）；
    /// ③ 客户端上报（客户端算完把 setup 报上来，服务端用同一份字节重算）。
    /// </para>
    /// <para>
    /// 手写小端而不复用 protobuf：录像和跨服载荷两端都是同一份源码编译出来的，
    /// 加一层会变的契约换不来任何兼容性，却会让「同一场战斗」有两种字节表示——
    /// 而摘要是在解码后的对象上算的，字节表示一旦不同，位级比较就失去意义。
    /// </para>
    /// </summary>
    public static class BattleSetupCodec
    {
        private const int UnitSize = 28;
        private const int CommandSize = 12;

        /// <summary><see cref="BattleSetup.MaxUnits"/> 的硬上限，解码时用它挡掉「声称有 10 亿个单位」。</summary>
        public const int MaxUnits = 1024;

        /// <summary><see cref="BattleSetup.MaxTicksLimit"/>。</summary>
        public const int MaxTicks = 10_000;

        /// <summary>最多能编码多少条指令——超出就说明有人在用录像格式当传文件通道。</summary>
        public const int MaxCommands = 8192;

        public static int EncodedSetupSize(int unitCount, int commandCount)
            => 20 + unitCount * UnitSize + 4 + commandCount * CommandSize;

        public static byte[] Encode(BattleSetup setup)
        {
            if (setup is null) throw new ArgumentNullException(nameof(setup));
            var units = setup.Units;
            var commands = setup.Commands;
            if (units.Length > MaxUnits) throw new ArgumentOutOfRangeException(nameof(setup), "单位数超过上限");
            if (commands.Length > MaxCommands) throw new ArgumentOutOfRangeException(nameof(setup), "指令数超过上限");

            var buffer = new byte[EncodedSetupSize(units.Length, commands.Length)];
            var span = buffer.AsSpan();
            BinaryPrimitives.WriteInt32LittleEndian(span, setup.Version);
            BinaryPrimitives.WriteUInt64LittleEndian(span[4..], setup.Seed);
            BinaryPrimitives.WriteInt32LittleEndian(span[12..], setup.MaxTicks);
            BinaryPrimitives.WriteInt32LittleEndian(span[16..], units.Length);

            var offset = 20;
            for (var i = 0; i < units.Length; i++)
            {
                var unit = units[i];
                var slot = span.Slice(offset, UnitSize);
                BinaryPrimitives.WriteInt32LittleEndian(slot, unit.Id);
                BinaryPrimitives.WriteInt32LittleEndian(slot[4..], unit.Side);
                BinaryPrimitives.WriteInt32LittleEndian(slot[8..], unit.MaxHp.Raw);
                BinaryPrimitives.WriteInt32LittleEndian(slot[12..], unit.Attack.Raw);
                BinaryPrimitives.WriteInt32LittleEndian(slot[16..], unit.Defense.Raw);
                BinaryPrimitives.WriteInt32LittleEndian(slot[20..], unit.Speed.Raw);
                BinaryPrimitives.WriteInt32LittleEndian(slot[24..], unit.CritPerMille);
                offset += UnitSize;
            }

            BinaryPrimitives.WriteInt32LittleEndian(span[offset..], commands.Length);
            offset += 4;
            for (var i = 0; i < commands.Length; i++)
            {
                var slot = span.Slice(offset, CommandSize);
                BinaryPrimitives.WriteInt32LittleEndian(slot, commands[i].Tick);
                BinaryPrimitives.WriteInt32LittleEndian(slot[4..], commands[i].UnitId);
                BinaryPrimitives.WriteInt32LittleEndian(slot[8..], commands[i].TargetId);
                offset += CommandSize;
            }

            return buffer;
        }

        /// <summary>
        /// 解码。**任何长度不自洽的输入都返回 <c>false</c>**，不去猜「大概是想表达什么」——
        /// 猜错的代价是把一场被截断的战斗当成完整战斗来结算，而它看起来完全正常。
        /// </summary>
        public static bool TryDecode(ReadOnlySpan<byte> payload, out BattleSetup setup)
        {
            setup = null!;
            if (payload.Length < 24) return false;

            var version = BinaryPrimitives.ReadInt32LittleEndian(payload);
            var seed = BinaryPrimitives.ReadUInt64LittleEndian(payload[4..]);
            var maxTicks = BinaryPrimitives.ReadInt32LittleEndian(payload[12..]);
            var unitCount = BinaryPrimitives.ReadInt32LittleEndian(payload[16..]);
            if (unitCount <= 0 || unitCount > MaxUnits) return false;
            if (maxTicks <= 0 || maxTicks > MaxTicks) return false;

            var offset = 20;
            if (payload.Length < offset + unitCount * UnitSize + 4) return false;

            var units = new BattleUnitDef[unitCount];
            for (var i = 0; i < unitCount; i++)
            {
                var slot = payload.Slice(offset, UnitSize);
                units[i] = new BattleUnitDef(
                    BinaryPrimitives.ReadInt32LittleEndian(slot),
                    BinaryPrimitives.ReadInt32LittleEndian(slot[4..]),
                    Fix.FromRaw(BinaryPrimitives.ReadInt32LittleEndian(slot[8..])),
                    Fix.FromRaw(BinaryPrimitives.ReadInt32LittleEndian(slot[12..])),
                    Fix.FromRaw(BinaryPrimitives.ReadInt32LittleEndian(slot[16..])),
                    Fix.FromRaw(BinaryPrimitives.ReadInt32LittleEndian(slot[20..])),
                    BinaryPrimitives.ReadInt32LittleEndian(slot[24..]));
                offset += UnitSize;
            }

            var commandCount = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]);
            offset += 4;
            if (commandCount < 0 || commandCount > MaxCommands) return false;
            if (payload.Length != offset + commandCount * CommandSize) return false;

            var commands = new BattleCommand[commandCount];
            for (var i = 0; i < commandCount; i++)
            {
                var slot = payload.Slice(offset, CommandSize);
                commands[i] = new BattleCommand(
                    BinaryPrimitives.ReadInt32LittleEndian(slot),
                    BinaryPrimitives.ReadInt32LittleEndian(slot[4..]),
                    BinaryPrimitives.ReadInt32LittleEndian(slot[8..]));
                offset += CommandSize;
            }

            setup = new BattleSetup(version, seed, units, commands, maxTicks);
            return true;
        }

        /// <summary>
        /// 结果编码。<see cref="BattleOutcome.Hash64"/> 放在最前面：跨服仲裁的核心是
        /// 「两端算出的摘要是否相同」，它比胜负、回合数都更值得先读到。
        /// </summary>
        public static byte[] EncodeOutcome(BattleOutcome outcome)
        {
            if (outcome is null) throw new ArgumentNullException(nameof(outcome));
            var hp = outcome.HpRaw;
            var alive = outcome.Alive;
            var buffer = new byte[20 + hp.Length * 5];
            var span = buffer.AsSpan();
            BinaryPrimitives.WriteUInt64LittleEndian(span, outcome.Hash64);
            BinaryPrimitives.WriteInt32LittleEndian(span[8..], outcome.WinnerSide);
            BinaryPrimitives.WriteInt32LittleEndian(span[12..], outcome.Ticks);
            BinaryPrimitives.WriteInt32LittleEndian(span[16..], hp.Length);
            var offset = 20;
            for (var i = 0; i < hp.Length; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(span[offset..], hp[i]);
                span[offset + 4] = alive[i] ? (byte)1 : (byte)0;
                offset += 5;
            }
            return buffer;
        }

        /// <summary>只解摘要与胜负这几项——绝大多数跨服调用只需要它们。</summary>
        public static bool TryDecodeOutcomeSummary(
            ReadOnlySpan<byte> payload, out ulong hash64, out int winnerSide, out int ticks)
        {
            hash64 = 0;
            winnerSide = -1;
            ticks = 0;
            if (payload.Length < 20) return false;
            hash64 = BinaryPrimitives.ReadUInt64LittleEndian(payload);
            winnerSide = BinaryPrimitives.ReadInt32LittleEndian(payload[8..]);
            ticks = BinaryPrimitives.ReadInt32LittleEndian(payload[12..]);
            return true;
        }
    }
}
