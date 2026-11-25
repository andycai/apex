using System;

namespace NextBattle
{
    /// <summary>
    /// 指令流的线上编码：每条 12 字节（tick / unit_id / target_id 各 int32 小端）。
    ///
    /// <para>
    /// 放在这个工程里而不是各端各写一份，是因为它必须**逐位相同**：客户端编出来的字节
    /// 要能被服务端解成同一串 <see cref="BattleCommand"/>，否则「同一份输入」这个前提就没了。
    /// 用定长二进制而不是 protobuf 的 <c>repeated</c>，是为了让 Unity 侧不依赖任何序列化库
    /// 也能解——多一层编码就多一处可能漂移的地方。
    /// </para>
    /// <para>
    /// 手写移位而不是 <c>BitConverter</c>：后者按机器字节序，大小端机器上解出来的是另一个数。
    /// </para>
    /// </summary>
    public static class BattleCommandCodec
    {
        /// <summary>每条指令的字节数。</summary>
        public const int Size = 12;

        /// <summary>上限与 <see cref="BattleSetup.MaxUnits"/> 同源：指令条数超过单位数×回合数没有意义。</summary>
        public const int MaxCommands = 8192;

        public static int EncodedSize(int count) => count * Size;

        /// <summary>把指令逐条写进 <paramref name="destination"/>，返回写出的字节数。</summary>
        public static int Encode(ReadOnlySpan<BattleCommand> commands, Span<byte> destination)
        {
            var needed = EncodedSize(commands.Length);
            if (destination.Length < needed)
                throw new ArgumentException($"目标缓冲 {destination.Length} 字节装不下 {commands.Length} 条指令（需要 {needed}）", nameof(destination));

            var offset = 0;
            for (var i = 0; i < commands.Length; i++)
            {
                WriteInt32(destination, offset, commands[i].Tick);
                WriteInt32(destination, offset + 4, commands[i].UnitId);
                WriteInt32(destination, offset + 8, commands[i].TargetId);
                offset += Size;
            }
            return needed;
        }

        public static byte[] Encode(ReadOnlySpan<BattleCommand> commands)
        {
            var buffer = new byte[EncodedSize(commands.Length)];
            Encode(commands, buffer);
            return buffer;
        }

        /// <summary>
        /// 解出指令流。长度不是 12 的整数倍就是坏数据，直接抛——
        /// 悄悄截掉尾巴会让「少了几条指令」变成一场看起来正常、实则不同的战斗。
        /// </summary>
        public static BattleCommand[] Decode(ReadOnlySpan<byte> encoded)
        {
            if (encoded.Length % Size != 0)
                throw new ArgumentException($"指令流长度 {encoded.Length} 不是 {Size} 的整数倍", nameof(encoded));

            var count = encoded.Length / Size;
            if (count > MaxCommands)
                throw new ArgumentException($"指令流包含 {count} 条指令，超过上限 {MaxCommands}", nameof(encoded));

            var commands = new BattleCommand[count];
            for (var i = 0; i < count; i++)
            {
                var offset = i * Size;
                commands[i] = new BattleCommand(
                    ReadInt32(encoded, offset),
                    ReadInt32(encoded, offset + 4),
                    ReadInt32(encoded, offset + 8));
            }
            return commands;
        }

        private static void WriteInt32(Span<byte> destination, int offset, int value)
        {
            var bits = (uint)value;
            destination[offset] = (byte)bits;
            destination[offset + 1] = (byte)(bits >> 8);
            destination[offset + 2] = (byte)(bits >> 16);
            destination[offset + 3] = (byte)(bits >> 24);
        }

        private static int ReadInt32(ReadOnlySpan<byte> source, int offset)
        {
            var bits = (uint)(source[offset]
                | (source[offset + 1] << 8)
                | (source[offset + 2] << 16)
                | (source[offset + 3] << 24));
            return unchecked((int)bits);
        }
    }
}
