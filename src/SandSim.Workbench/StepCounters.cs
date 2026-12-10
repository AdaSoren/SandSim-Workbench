using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SandSim.Workbench;

/// <summary>Hardware counters for one sim step.</summary>
/// <param name="Index">1-based step number since counting started.</param>
/// <param name="SimTimeS">Sim time after the step.</param>
/// <param name="WallS">Wall time of the step itself.</param>
/// <param name="Counts">Counts during the step (after minus before).</param>
/// <param name="Multiplexed">The kernel time-shared at least one counter during the step, so its count is a scaled estimate.</param>
/// <param name="OverheadS">Wall time spent reading (and switching) the counters around this step.</param>
public readonly record struct StepCounterSample(long Index, double SimTimeS, double WallS, CounterValues Counts, bool Multiplexed, double OverheadS);

/// <summary>Immutable picture of step counting, safe to hand to the UI.</summary>
public sealed class CounterStatus
{
    public static readonly CounterStatus Off = new();

    /// <summary>Counting was asked for.</summary>
    public bool Enabled { get; init; }
    /// <summary>Counters are open and reading.</summary>
    public bool Available { get; init; }
    /// <summary>Why counting can't happen, or which counters are missing. Null when all is well or counting is off.</summary>
    public string? Reason { get; init; }
    public string Description { get; init; } = "";
    public CounterOptions Options { get; init; }
    /// <summary>Steps measured since counting started (or history was cleared).</summary>
    public long Steps { get; init; }
    public StepCounterSample? Last { get; init; }
    /// <summary>Most recent steps, oldest first (at most <see cref="StepCounterRecorder.HistoryCapacity"/>).</summary>
    public StepCounterSample[] History { get; init; } = Array.Empty<StepCounterSample>();
    /// <summary>Sum over all measured steps.</summary>
    public CounterValues Totals { get; init; }
    /// <summary>Total wall time of the measured steps.</summary>
    public double TotalWallS { get; init; }
}

/// <summary>
/// Reads the counters just before and just after each sim step and keeps the last step and a rolling history.
/// Call everything from one thread (the sim thread). Nothing here throws: a source that fails turns into
/// "unavailable" with a reason.
/// </summary>
public sealed class StepCounterRecorder : IDisposable
{
    public const int DefaultHistory = 200;

    private readonly Func<CounterOptions, IStepCounterSource> _open;
    private readonly StepCounterSample[] _ring;
    private IStepCounterSource? _source;
    private bool _enabled;
    private CounterOptions _options;
    private int _head, _count;
    private long _steps;
    private CounterValues _totals = CounterValues.Zero;
    private double _totalWall;
    private StepCounterSample? _last;
    private CounterValues _before;
    private bool _beforeMux, _inStep;
    private long _overheadTicks;
    private long _version, _statusVersion = -1;
    private CounterStatus _status = CounterStatus.Off;

    public StepCounterRecorder(Func<CounterOptions, IStepCounterSource>? open = null, int historyCapacity = DefaultHistory)
    {
        _open = open ?? LinuxPerfCounters.Open;
        _ring = new StepCounterSample[Math.Max(1, historyCapacity)];
    }

    public int HistoryCapacity => _ring.Length;
    public bool Enabled => _enabled;
    public bool Counting => _enabled && _source is { Available: true };
    /// <summary>The most recently measured step (cheap; <see cref="Status"/> copies the history).</summary>
    public StepCounterSample? Last => _last;

    /// <summary>Turn counting on or off, or change options. Opening happens here (on the calling thread). Changing options clears the history.</summary>
    public void Configure(bool enabled, CounterOptions options)
    {
        if (!enabled)
        {
            if (_enabled || _source != null)
            {
                CloseSource();
                _enabled = false;
                _version++;
            }
            return;
        }
        if (_enabled && _source != null && options == _options) return;
        CloseSource();
        _enabled = true;
        _options = options;
        try { _source = _open(options) ?? new UnavailableCounterSource("No counter source."); }
        catch (Exception e) { _source = new UnavailableCounterSource($"Couldn't open counters: {e.GetType().Name}: {e.Message}"); }
        ClearHistory();
    }

    /// <summary>Forget the measured steps (the counters stay open).</summary>
    public void ClearHistory()
    {
        _head = _count = 0;
        _steps = 0;
        _totals = CounterValues.Zero;
        _totalWall = 0;
        _last = null;
        _inStep = false;
        _version++;
    }

    /// <summary>Call right before the model's step.</summary>
    public void BeforeStep()
    {
        _inStep = false;
        if (!Counting) return;
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            if (_options.OnlyDuringSteps) _source!.Enable();
            _before = _source!.Read(out _beforeMux);
            _inStep = true;
        }
        catch (Exception e) { Fail(e); }
        _overheadTicks = Stopwatch.GetTimestamp() - t0;
    }

    /// <summary>Call right after the model's step returns (also after a failed step).</summary>
    public void AfterStep(double wallS, double simTimeS)
    {
        if (!_inStep || !Counting) { _inStep = false; return; }
        _inStep = false;
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            var after = _source!.Read(out bool mux);
            if (_options.OnlyDuringSteps) _source.Disable();
            long overhead = _overheadTicks + (Stopwatch.GetTimestamp() - t0);
            Add(CounterValues.Delta(after, _before), wallS, simTimeS, mux || _beforeMux, overhead / (double)Stopwatch.Frequency);
        }
        catch (Exception e) { Fail(e); }
    }

    /// <summary>Record a step's counts directly (what <see cref="AfterStep"/> does after reading). Exposed for tests.</summary>
    public void Add(CounterValues delta, double wallS, double simTimeS, bool multiplexed = false, double overheadS = 0)
    {
        var s = new StepCounterSample(++_steps, simTimeS, wallS, delta, multiplexed, overheadS);
        _ring[_head] = s;
        _head = (_head + 1) % _ring.Length;
        if (_count < _ring.Length) _count++;
        _totals = _totals.Plus(delta);
        _totalWall += wallS;
        _last = s;
        _version++;
    }

    private void Fail(Exception e)
    {
        CloseSource();
        _source = new UnavailableCounterSource($"Counters stopped working: {e.GetType().Name}: {e.Message}");
        _inStep = false;
        _version++;
    }

    private void CloseSource()
    {
        try { _source?.Dispose(); } catch { }
        _source = null;
        _inStep = false;
    }

    /// <summary>Current state (cached until something changes).</summary>
    public CounterStatus Status()
    {
        if (_statusVersion == _version) return _status;
        if (!_enabled) { _status = new CounterStatus { Options = _options, History = CopyHistory(), Last = _last, Steps = _steps, Totals = _totals, TotalWallS = _totalWall }; }
        else
        {
            var src = _source;
            _status = new CounterStatus
            {
                Enabled = true,
                Available = src is { Available: true },
                Reason = src?.UnavailableReason,
                Description = src?.Description ?? "",
                Options = _options,
                Steps = _steps,
                Last = _last,
                History = CopyHistory(),
                Totals = _totals,
                TotalWallS = _totalWall,
            };
        }
        _statusVersion = _version;
        return _status;
    }

    private StepCounterSample[] CopyHistory()
    {
        var a = new StepCounterSample[_count];
        int start = (_head - _count + _ring.Length) % _ring.Length;
        for (int i = 0; i < _count; i++) a[i] = _ring[(start + i) % _ring.Length];
        return a;
    }

    public void Dispose() => CloseSource();
}

/// <summary>Text for counter numbers (UI, runner output, CSV).</summary>
public static class CounterFormat
{
    /// <summary>"n/a", "950", "12.3 k", "4.22 M", "1.05 G".</summary>
    public static string Count(long? v)
    {
        if (v is not long n) return "n/a";
        double a = Math.Abs((double)n);
        var ci = CultureInfo.InvariantCulture;
        if (a < 1e4) return n.ToString(ci);
        if (a < 1e6) return (n / 1e3).ToString(a < 1e5 ? "F1" : "F0", ci) + " k";
        if (a < 1e9) return (n / 1e6).ToString(a < 1e7 ? "F2" : a < 1e8 ? "F1" : "F0", ci) + " M";
        return (n / 1e9).ToString(a < 1e10 ? "F2" : a < 1e11 ? "F1" : "F0", ci) + " G";
    }

    /// <summary>"54.5%" or "n/a".</summary>
    public static string Percent(double? v) => v is double d && double.IsFinite(d) ? (d * 100).ToString("F1", CultureInfo.InvariantCulture) + "%" : "n/a";

    /// <summary>Fixed decimals or "n/a".</summary>
    public static string Number(double? v, int decimals = 2) =>
        v is double d && double.IsFinite(d) ? d.ToString("F" + decimals, CultureInfo.InvariantCulture) : "n/a";

    public const string CsvHeader = "step,t_s,wall_s,cache_misses,cache_references,miss_rate,cycles,instructions,misses_per_1k_instr,ipc,multiplexed,overhead_s";

    public static string CsvRow(in StepCounterSample s)
    {
        var ci = CultureInfo.InvariantCulture;
        string L(long? v) => v?.ToString(ci) ?? "";
        string D(double? v) => v is double d && double.IsFinite(d) ? d.ToString("G6", ci) : "";
        var c = s.Counts;
        return new StringBuilder()
            .Append(s.Index.ToString(ci)).Append(',').Append(s.SimTimeS.ToString("G9", ci)).Append(',').Append(s.WallS.ToString("G6", ci)).Append(',')
            .Append(L(c.CacheMisses)).Append(',').Append(L(c.CacheReferences)).Append(',').Append(D(c.MissRate)).Append(',')
            .Append(L(c.Cycles)).Append(',').Append(L(c.Instructions)).Append(',').Append(D(c.MissesPerKiloInstructions)).Append(',')
            .Append(D(c.InstructionsPerCycle)).Append(',').Append(s.Multiplexed ? 1 : 0).Append(',').Append(s.OverheadS.ToString("G4", ci))
            .ToString();
    }

    /// <summary>One line: "cache misses 2.30 M / refs 4.22 M (54.5%), 1.2 M cycles, ... MPKI 3.10, IPC 1.85".</summary>
    public static string Line(CounterValues c) =>
        $"cache misses {Count(c.CacheMisses)} / refs {Count(c.CacheReferences)} ({Percent(c.MissRate)}), " +
        $"cycles {Count(c.Cycles)}, instructions {Count(c.Instructions)}, misses/1k instr {Number(c.MissesPerKiloInstructions)}, IPC {Number(c.InstructionsPerCycle)}";

    /// <summary>Summary for a run: totals and per-step averages, or the unavailable reason.</summary>
    public static string Summary(CounterStatus s)
    {
        if (!s.Enabled) return "Hardware counters: off.";
        if (!s.Available) return "Hardware counters unavailable: " + (s.Reason ?? "unknown reason.");
        var sb = new StringBuilder();
        sb.Append($"Hardware counters over {s.Steps} steps ({s.Description}):\n  total: {Line(s.Totals)}");
        if (s.Steps > 0)
        {
            var avg = new CounterValues(Div(s.Totals.CacheMisses, s.Steps), Div(s.Totals.CacheReferences, s.Steps), Div(s.Totals.Cycles, s.Steps), Div(s.Totals.Instructions, s.Steps));
            sb.Append($"\n  per step (mean): {Line(avg)}");
        }
        if (s.Reason != null) sb.Append("\n  note: ").Append(s.Reason);
        return sb.ToString();
    }

    private static long? Div(long? v, long n) => v is long x && n > 0 ? x / n : null;
}
