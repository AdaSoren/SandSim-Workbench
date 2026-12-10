using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace SandSim.Workbench;

/// <summary>
/// One reading (or a difference between two readings) of the four generic hardware counters.
/// A null field means that counter could not be opened on this machine.
/// See docs/cache-counters.md for what each number means.
/// </summary>
public readonly record struct CounterValues(long? CacheMisses, long? CacheReferences, long? Cycles, long? Instructions)
{
    /// <summary>All four counters present and zero (the start of a running total).</summary>
    public static CounterValues Zero => new(0, 0, 0, 0);

    /// <summary>Cache misses / cache references (0..1, can exceed 1 slightly when counters were multiplexed). Null if either is missing or there were no references.</summary>
    public double? MissRate => Ratio(CacheMisses, CacheReferences);

    /// <summary>Cache misses per 1000 instructions retired (MPKI). Null if either is missing or no instructions ran.</summary>
    public double? MissesPerKiloInstructions =>
        CacheMisses is long m && Instructions is long i && i > 0 ? m * 1000.0 / i : null;

    /// <summary>Instructions per cycle. Null if either is missing or no cycles were counted.</summary>
    public double? InstructionsPerCycle => Ratio(Instructions, Cycles);

    public bool Any => CacheMisses.HasValue || CacheReferences.HasValue || Cycles.HasValue || Instructions.HasValue;

    /// <summary><paramref name="after"/> minus <paramref name="before"/>, per counter. A counter that went backwards or is missing in either gives null.</summary>
    public static CounterValues Delta(CounterValues after, CounterValues before) =>
        new(D(after.CacheMisses, before.CacheMisses), D(after.CacheReferences, before.CacheReferences),
            D(after.Cycles, before.Cycles), D(after.Instructions, before.Instructions));

    /// <summary>Per-counter sum; a counter missing on one side keeps the other side's value.</summary>
    public CounterValues Plus(CounterValues o) =>
        new(S(CacheMisses, o.CacheMisses), S(CacheReferences, o.CacheReferences), S(Cycles, o.Cycles), S(Instructions, o.Instructions));

    private static long? D(long? a, long? b) => a is long x && b is long y && x >= y ? x - y : null;
    private static long? S(long? a, long? b) => a is null ? b : b is null ? a : a + b;
    private static double? Ratio(long? num, long? den) => num is long n && den is long d && d > 0 ? (double)n / d : null;
}

/// <summary>Which threads the counters follow.</summary>
public enum CounterScope
{
    /// <summary>Every thread of the process (UI, render, sim, thread pool), plus threads they start later.</summary>
    Process,
    /// <summary>The thread that opens the counters (the sim thread) plus threads it starts later. Excludes the UI and threads that already existed.</summary>
    SimThread,
}

/// <param name="Scope">Which threads to follow.</param>
/// <param name="OnlyDuringSteps">Counters are switched on just before each step and off right after, so running totals cover sim steps only.</param>
public readonly record struct CounterOptions(CounterScope Scope = CounterScope.Process, bool OnlyDuringSteps = false);

/// <summary>Something that reads cumulative counter totals. The Linux implementation is <see cref="LinuxPerfCounters"/>; tests use fakes.</summary>
public interface IStepCounterSource : IDisposable
{
    bool Available { get; }
    /// <summary>Why <see cref="Available"/> is false (or which individual counters are missing). Null when everything opened.</summary>
    string? UnavailableReason { get; }
    /// <summary>One line on what is being counted, e.g. "process, 38 threads, PMUs cpu_core+cpu_atom".</summary>
    string Description { get; }
    /// <summary>Cumulative totals since the counters were opened (scaled when the kernel multiplexed them). Never throws.</summary>
    CounterValues Read(out bool multiplexed);
    void Enable();
    void Disable();
}

/// <summary>A source that never counts; carries the reason.</summary>
public sealed class UnavailableCounterSource : IStepCounterSource
{
    public UnavailableCounterSource(string reason) => UnavailableReason = reason;
    public bool Available => false;
    public string? UnavailableReason { get; }
    public string Description => "unavailable";
    public CounterValues Read(out bool multiplexed) { multiplexed = false; return default; }
    public void Enable() { }
    public void Disable() { }
    public void Dispose() { }
}

/// <summary>One raw perf_event read: the count and how long the counter was enabled and actually on the hardware (ns).</summary>
public readonly record struct PerfRawCount(ulong Value, ulong TimeEnabled, ulong TimeRunning)
{
    /// <summary>Size of a read with PERF_FORMAT_TOTAL_TIME_ENABLED | PERF_FORMAT_TOTAL_TIME_RUNNING (no group).</summary>
    public const int ReadSize = 24;

    /// <summary>Parse the 24-byte read buffer (three native-endian u64). Returns false if it is too short.</summary>
    public static bool TryParse(ReadOnlySpan<byte> buf, out PerfRawCount raw)
    {
        raw = default;
        if (buf.Length < ReadSize) return false;
        raw = BitConverter.IsLittleEndian
            ? new(BinaryPrimitives.ReadUInt64LittleEndian(buf), BinaryPrimitives.ReadUInt64LittleEndian(buf[8..]), BinaryPrimitives.ReadUInt64LittleEndian(buf[16..]))
            : new(BinaryPrimitives.ReadUInt64BigEndian(buf), BinaryPrimitives.ReadUInt64BigEndian(buf[8..]), BinaryPrimitives.ReadUInt64BigEndian(buf[16..]));
        return true;
    }

    /// <summary>
    /// Events counted between two reads of the same counter. When the kernel time-shared the hardware counter
    /// with other events (running time &lt; enabled time in that window) the count is scaled up by enabled/running,
    /// the same estimate `perf stat` prints, and <paramref name="multiplexed"/> is set.
    /// </summary>
    public static double ScaledDelta(PerfRawCount prev, PerfRawCount cur, out bool multiplexed)
    {
        multiplexed = false;
        double dv = cur.Value >= prev.Value ? cur.Value - prev.Value : 0;
        double de = cur.TimeEnabled >= prev.TimeEnabled ? cur.TimeEnabled - prev.TimeEnabled : 0;
        double dr = cur.TimeRunning >= prev.TimeRunning ? cur.TimeRunning - prev.TimeRunning : 0;
        if (dr <= 0)
        {
            multiplexed = de > 0; // enabled but never got onto the hardware in this window
            return dv;
        }
        if (dr < de)
        {
            multiplexed = true;
            return dv * (de / dr);
        }
        return dv;
    }
}

/// <summary>
/// Linux hardware counters through perf_event_open: cache misses, cache references, cycles and instructions
/// (the kernel's generic PERF_COUNT_HW_* events; on Intel the cache pair is last-level cache). User space only
/// (exclude_kernel), which is what perf_event_paranoid = 2 allows. <see cref="Open"/> never throws: anything that
/// goes wrong gives <see cref="Available"/> = false and a reason.
///
/// Process scope opens a counter per existing thread with inherit set (threads started later are counted by
/// their parent's counter). On hybrid Intel chips the generic event is opened once per core-type PMU
/// (cpu_core, cpu_atom) and summed, so a thread is counted on both performance and efficiency cores.
/// </summary>
public sealed class LinuxPerfCounters : IStepCounterSource
{
    // perf_event_attr (PERF_ATTR_SIZE_VER5 = 112 bytes; the kernel accepts older sizes and zero-fills the rest).
    public const int AttrSize = 112;
    public const uint PerfTypeHardware = 0;
    public const ulong HwCpuCycles = 0, HwInstructions = 1, HwCacheReferences = 2, HwCacheMisses = 3;
    public const ulong FormatTotalTimeEnabled = 1, FormatTotalTimeRunning = 2;
    public const ulong FlagDisabled = 1UL << 0, FlagInherit = 1UL << 1, FlagExcludeKernel = 1UL << 5, FlagExcludeHv = 1UL << 6;
    private const ulong PerfFlagFdCloexec = 8;
    private const ulong IocEnable = 0x2400, IocDisable = 0x2401;
    private const int ENOENT = 2, ESRCH = 3, EINVAL = 22;

    /// <summary>The four events in the order of <see cref="CounterValues"/>.</summary>
    public static readonly (string Name, ulong Config)[] Events =
    {
        ("cache-misses", HwCacheMisses), ("cache-references", HwCacheReferences), ("cycles", HwCpuCycles), ("instructions", HwInstructions),
    };

    /// <summary>Build a perf_event_attr for a counting (not sampling) event. Exposed for tests.</summary>
    public static byte[] BuildAttr(uint type, ulong config, bool disabled, bool inherit)
    {
        var a = new byte[AttrSize];
        var s = a.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s[0..], type);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], AttrSize);
        BinaryPrimitives.WriteUInt64LittleEndian(s[8..], config);
        // 16 sample_period, 24 sample_type: 0 (counting only)
        BinaryPrimitives.WriteUInt64LittleEndian(s[32..], FormatTotalTimeEnabled | FormatTotalTimeRunning);
        ulong flags = FlagExcludeKernel | FlagExcludeHv;
        if (disabled) flags |= FlagDisabled;
        if (inherit) flags |= FlagInherit;
        BinaryPrimitives.WriteUInt64LittleEndian(s[40..], flags);
        return a; // little-endian: the only architectures wired up (x64, arm64) are LE
    }

    /// <summary>Plain-words reason for a perf_event_open errno.</summary>
    public static string DescribeErrno(int errno, string? paranoid = null) => errno switch
    {
        ENOENT => "the kernel or CPU doesn't offer this hardware event (ENOENT). Usual inside containers and many VMs, which don't pass the CPU's performance counters through.",
        1 or 13 => $"not permitted ({(errno == 1 ? "EPERM" : "EACCES")}). kernel.perf_event_paranoid is {paranoid ?? "unknown"}; counting your own process in user space needs 2 or lower (sudo sysctl kernel.perf_event_paranoid=2), or CAP_PERFMON.",
        38 => "this kernel has no perf events support (ENOSYS).",
        95 => "hardware counters aren't supported here (EOPNOTSUPP).",
        19 => "no such performance-monitoring unit (ENODEV).",
        24 => "too many open files (EMFILE); the process ran out of file descriptors.",
        EINVAL => "the kernel rejected the counter settings (EINVAL).",
        ESRCH => "the thread exited before its counter could be opened (ESRCH).",
        _ => $"perf_event_open failed (errno {errno}).",
    };

    private readonly List<int>[] _fds = { new(), new(), new(), new() };
    private readonly Dictionary<int, PerfRawCount> _prev = new();
    private readonly double[] _totals = new double[4];
    private readonly byte[] _buf = new byte[PerfRawCount.ReadSize];
    private bool _disposed;

    public bool Available { get; private set; }
    public string? UnavailableReason { get; private set; }
    public string Description { get; private set; } = "";

    private LinuxPerfCounters() { }

    /// <summary>Open the four counters. Never throws. For <see cref="CounterScope.SimThread"/>, call it on the sim thread.</summary>
    public static IStepCounterSource Open(CounterOptions options)
    {
        try
        {
            if (!OperatingSystem.IsLinux())
                return new UnavailableCounterSource($"Hardware cache counters use Linux perf_event_open; this is {RuntimeInformation.OSDescription}. Windows and macOS have no equivalent a normal program can call.");
            if (PerfEventOpenSyscall() is not long nr)
                return new UnavailableCounterSource($"perf_event_open isn't wired up for {RuntimeInformation.ProcessArchitecture} (only x64 and arm64).");
            var c = new LinuxPerfCounters();
            c.OpenAll(options, nr);
            if (!c.Available)
            {
                string reason = c.UnavailableReason ?? "no counter could be opened.";
                c.Dispose();
                return new UnavailableCounterSource(reason);
            }
            return c;
        }
        catch (Exception e)
        {
            // DllNotFound, EntryPointNotFound, anything else: never let it reach the UI.
            return new UnavailableCounterSource($"Couldn't open hardware counters: {e.GetType().Name}: {e.Message}");
        }
    }

    private static long? PerfEventOpenSyscall() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 298,
        Architecture.Arm64 => 241,
        _ => null,
    };

    /// <summary>The hybrid core-type PMUs (cpu_core, cpu_atom) and their perf type ids; empty on a non-hybrid CPU.</summary>
    public static List<(string Name, uint Type)> HybridPmus(string root = "/sys/bus/event_source/devices")
    {
        var list = new List<(string, uint)>();
        foreach (var name in new[] { "cpu_core", "cpu_atom" })
        {
            try
            {
                string f = Path.Combine(root, name, "type");
                if (File.Exists(f) && uint.TryParse(File.ReadAllText(f).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint t))
                    list.Add((name, t));
            }
            catch { }
        }
        return list;
    }

    private static string? ReadParanoid()
    {
        try { return File.ReadAllText("/proc/sys/kernel/perf_event_paranoid").Trim(); } catch { return null; }
    }

    private static List<int> ProcessThreadIds()
    {
        var ids = new List<int>();
        foreach (var d in Directory.GetDirectories("/proc/self/task"))
            if (int.TryParse(Path.GetFileName(d), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tid)) ids.Add(tid);
        return ids;
    }

    private void OpenAll(CounterOptions options, long perfNr)
    {
        bool disabled = options.OnlyDuringSteps;
        // pid 0 = the calling thread; a tid = that thread. cpu -1 = whichever core it runs on.
        List<int> tids = options.Scope == CounterScope.Process ? ProcessThreadIds() : new List<int> { 0 };
        if (tids.Count == 0) tids.Add(0);

        // Hybrid chip: the generic event without a PMU type only counts on one core type, so open it per PMU
        // (extended type in config bits 32-63). Fall back to the plain event if the kernel refuses that.
        var pmus = HybridPmus();
        var targets = new List<(string Name, ulong TypeBits)>();
        foreach (var p in pmus) targets.Add((p.Name, (ulong)p.Type << 32));
        if (targets.Count > 0)
        {
            if (TryOpen(perfNr, BuildAttr(PerfTypeHardware, HwCpuCycles | targets[0].TypeBits, true, false), 0, out int probe, out int perr))
                close(probe);
            else if (perr is EINVAL or ENOENT)
                targets.Clear();
        }
        if (targets.Count == 0) targets.Add(("cpu", 0));

        var missing = new List<string>();
        string? firstReason = null;
        string? paranoid = null;
        for (int k = 0; k < Events.Length; k++)
        {
            int? err = null;
            foreach (var t in targets)
            {
                var attr = BuildAttr(PerfTypeHardware, Events[k].Config | t.TypeBits, disabled, inherit: true);
                foreach (int tid in tids)
                {
                    if (TryOpen(perfNr, attr, tid, out int fd, out int e)) { _fds[k].Add(fd); continue; }
                    if (e == ESRCH) continue;  // thread exited meanwhile
                    err ??= e;
                    break;                     // same error for every thread; don't try them all
                }
            }
            if (_fds[k].Count == 0)
            {
                paranoid ??= ReadParanoid();
                string why = err is int en ? DescribeErrno(en, paranoid) : "no thread to count.";
                firstReason ??= why;
                missing.Add($"{Events[k].Name}: {why}");
            }
        }

        int open = 0;
        foreach (var l in _fds) open += l.Count;
        Available = open > 0;
        if (!Available) UnavailableReason = firstReason;
        else if (missing.Count > 0) UnavailableReason = "Some counters are missing. " + string.Join(" ", missing);
        string threads = options.Scope == CounterScope.Process ? $"process ({tids.Count} threads at open, plus threads they start)" : "sim thread (plus threads it starts)";
        Description = $"{threads}; PMU {string.Join("+", targets.ConvertAll(t => t.Name))}; {open} counters; user space only"
                      + (options.OnlyDuringSteps ? "; on only during steps" : "");
        if (Available) Read(out _); // prime the previous-read table
    }

    private static bool TryOpen(long perfNr, byte[] attr, int pid, out int fd, out int errno)
    {
        var mem = Marshal.AllocHGlobal(attr.Length);
        try
        {
            Marshal.Copy(attr, 0, mem, attr.Length);
            long r = SyscallPerfOpen(perfNr, mem, pid, -1, -1, PerfFlagFdCloexec);
            errno = r < 0 ? Marshal.GetLastPInvokeError() : 0;
            fd = (int)r;
            return r >= 0;
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    public CounterValues Read(out bool multiplexed)
    {
        multiplexed = false;
        if (_disposed || !Available) return default;
        var r = new long?[4];
        for (int k = 0; k < 4; k++)
        {
            if (_fds[k].Count == 0) continue;
            foreach (int fd in _fds[k])
            {
                long n;
                try { n = (long)read(fd, _buf, PerfRawCount.ReadSize); } catch { n = -1; }
                if (n != PerfRawCount.ReadSize || !PerfRawCount.TryParse(_buf, out var cur)) continue;
                _prev.TryGetValue(fd, out var prev);
                _totals[k] += PerfRawCount.ScaledDelta(prev, cur, out bool mux);
                multiplexed |= mux;
                _prev[fd] = cur;
            }
            r[k] = (long)Math.Round(_totals[k]);
        }
        return new CounterValues(r[0], r[1], r[2], r[3]);
    }

    public void Enable() => Ioctl(IocEnable);
    public void Disable() => Ioctl(IocDisable);

    private void Ioctl(ulong req)
    {
        if (_disposed) return;
        foreach (var l in _fds)
            foreach (int fd in l)
                try { ioctl(fd, req, 0); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var l in _fds)
        {
            foreach (int fd in l)
                try { close(fd); } catch { }
            l.Clear();
        }
    }

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long SyscallPerfOpen(long number, IntPtr attr, int pid, int cpu, int groupFd, ulong flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, ulong request, ulong arg);

    [DllImport("libc", SetLastError = true)]
    private static extern nint read(int fd, byte[] buf, nint count);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}
