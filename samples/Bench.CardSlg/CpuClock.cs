using System;
using System.Runtime.InteropServices;

namespace Apex.Bench
{
    /// <summary>
    /// 线程 CPU 时间。用来把「引擎自己算了多久」与「操作系统把线程挂起了多久」分开。
    ///
    /// <para>
    /// 为什么必须分开：这台开发机是共享的，负载会到几十。同一份代码的 wall-clock p99
    /// 在两次进程运行之间能差 70 倍（实测 0.066ms → 5.0ms），而 p50 稳定在 0.01ms——
    /// 那是调度造成的长尾，不是引擎的长尾。拿 wall-clock p99 当引擎指标，等于在
    /// 优化别的进程。
    /// </para>
    /// <para>
    /// <c>clock_gettime(CLOCK_THREAD_CPUTIME_ID)</c> 只计入本线程实际占用 CPU 的时间，
    /// 被抢占的时间不计。macOS 与 Linux 的时钟 id 不同（16 / 3）。
    /// </para>
    /// </summary>
    internal static class CpuClock
    {
        private const int ThreadCpuTimeIdMacOs = 16;
        private const int ThreadCpuTimeIdLinux = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct Timespec
        {
            public long Seconds;
            public long Nanoseconds;
        }

        [DllImport("libc", EntryPoint = "clock_gettime", SetLastError = true)]
        private static extern int ClockGetTime(int clockId, out Timespec tp);

        private static readonly int ThreadClockId =
            OperatingSystem.IsMacOS() ? ThreadCpuTimeIdMacOs :
            OperatingSystem.IsLinux() ? ThreadCpuTimeIdLinux : -1;

        private static readonly bool ProbeOk = Probe();

        /// <summary>一次真实的调用试探：符号缺失时 DllImport 抛异常而不是返回码，只看平台名会把「不支持」变成进程崩。</summary>
        private static bool Probe()
        {
            if (ThreadClockId < 0) return false;
            try
            {
                return ClockGetTime(ThreadClockId, out _) == 0;
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                return false;
            }
        }

        /// <summary>当前平台能否读到线程 CPU 时间。</summary>
        public static bool Available => ProbeOk;

        /// <summary>
        /// 当前线程累计 CPU 时间（纳秒）。读不到时返回 <b>-1</b>：返回 0 会和「运算几乎不花时间」
        /// 混成一回事，而两者结论正好相反。
        /// </summary>
        public static long Nanoseconds()
        {
            if (!ProbeOk) return -1;
            return ClockGetTime(ThreadClockId, out var ts) == 0
                ? ts.Seconds * 1_000_000_000L + ts.Nanoseconds
                : -1;
        }
    }
}
