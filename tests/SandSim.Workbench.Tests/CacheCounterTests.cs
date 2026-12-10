using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Runner;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>A counter source that returns scripted cumulative totals; no hardware needed.</summary>
internal sealed class FakeCounterSource : IStepCounterSource
{
    public long Misses, Refs, Cycles, Instr;
    public bool Mux;
    public bool Throw;
    public int Enables, Disables, Reads;
    public bool Disposed;
    public long PerReadMisses = 100, PerReadRefs = 400, PerReadCycles = 10_000, PerReadInstr = 20_000;

    public bool Available => true;
    public string? UnavailableReason => null;
    public string Description => "fake";

    public CounterValues Read(out bool multiplexed)
    {
        if (Throw) throw new InvalidOperationException("boom");
        Reads++;
        multiplexed = Mux;
        Misses += PerReadMisses; Refs += PerReadRefs; Cycles += PerReadCycles; Instr += PerReadInstr;
        return new CounterValues(Misses, Refs, Cycles, Instr);
    }

    public void Enable() => Enables++;
    public void Disable() => Disables++;
    public void Dispose() => Disposed = true;
}

public class CounterMathTests
{
    [Fact]
    public void Miss_rate_mpki_and_ipc()
    {
        // Jon's random-walk numbers from the Python test.
        var c = new CounterValues(40_490_556, 54_139_237, 200_000_000, 100_000_000);
        Assert.Equal(40_490_556.0 / 54_139_237, c.MissRate!.Value, 12);
        Assert.Equal(404.90556, c.MissesPerKiloInstructions!.Value, 9);
        Assert.Equal(0.5, c.InstructionsPerCycle!.Value, 12);
    }

    [Fact]
    public void Ratios_are_null_without_a_denominator_or_a_counter()
    {
        Assert.Null(new CounterValues(5, 0, 0, 0).MissRate);
        Assert.Null(new CounterValues(5, 10, 0, 0).MissesPerKiloInstructions);
        Assert.Null(new CounterValues(5, 10, 0, 7).InstructionsPerCycle);
        Assert.Null(new CounterValues(null, 10, 1, 1).MissRate);
        Assert.Null(new CounterValues(5, null, 1, 1).MissRate);
        Assert.Null(new CounterValues(5, 10, 1, null).MissesPerKiloInstructions);
        Assert.Null(default(CounterValues).MissRate);
        Assert.False(default(CounterValues).Any);
        Assert.Equal(0.0, new CounterValues(0, 10, 1, 1).MissRate);
    }

    [Fact]
    public void Delta_and_plus_handle_missing_and_backwards_counters()
    {
        var before = new CounterValues(100, 1000, null, 50);
        var after = new CounterValues(150, 1600, 7, 40);
        var d = CounterValues.Delta(after, before);
        Assert.Equal(50, d.CacheMisses);
        Assert.Equal(600, d.CacheReferences);
        Assert.Null(d.Cycles);        // missing before
        Assert.Null(d.Instructions);  // went backwards
        var sum = CounterValues.Zero.Plus(d).Plus(d);
        Assert.Equal(100, sum.CacheMisses);
        Assert.Equal(1200, sum.CacheReferences);
        Assert.Equal(0, sum.Cycles); // missing in the step keeps the other side
    }

    [Fact]
    public void Parses_the_24_byte_perf_read()
    {
        var buf = new byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, 2_301_864);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8), 5_000);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16), 4_000);
        Assert.True(PerfRawCount.TryParse(buf, out var r));
        Assert.Equal(new PerfRawCount(2_301_864, 5_000, 4_000), r);
        Assert.False(PerfRawCount.TryParse(buf.AsSpan(0, 16), out _));
    }

    [Fact]
    public void Scales_a_multiplexed_window_and_leaves_a_full_one_alone()
    {
        var a = new PerfRawCount(1000, 1000, 1000);
        Assert.Equal(500, PerfRawCount.ScaledDelta(a, new PerfRawCount(1500, 2000, 2000), out bool mux));
        Assert.False(mux);
        // On the hardware half the window: 500 counted -> estimate 1000.
        Assert.Equal(1000, PerfRawCount.ScaledDelta(a, new PerfRawCount(1500, 2000, 1500), out mux));
        Assert.True(mux);
        // Never got onto the hardware: nothing counted, flagged.
        Assert.Equal(0, PerfRawCount.ScaledDelta(a, new PerfRawCount(1000, 2000, 1000), out mux));
        Assert.True(mux);
        // Counter went backwards (shouldn't happen): no negative counts.
        Assert.Equal(0, PerfRawCount.ScaledDelta(a, new PerfRawCount(10, 2000, 2000), out _));
    }

    [Fact]
    public void Builds_a_counting_perf_event_attr()
    {
        var a = LinuxPerfCounters.BuildAttr(LinuxPerfCounters.PerfTypeHardware, LinuxPerfCounters.HwCacheMisses | (8UL << 32), disabled: true, inherit: true);
        Assert.Equal(LinuxPerfCounters.AttrSize, a.Length);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(a));                       // type
        Assert.Equal(112u, BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(4)));           // size
        Assert.Equal(3UL | (8UL << 32), BinaryPrimitives.ReadUInt64LittleEndian(a.AsSpan(8))); // config: cache misses on PMU type 8
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(a.AsSpan(16)));           // no sampling
        Assert.Equal(3UL, BinaryPrimitives.ReadUInt64LittleEndian(a.AsSpan(32)));           // time enabled + running
        ulong flags = BinaryPrimitives.ReadUInt64LittleEndian(a.AsSpan(40));
        Assert.Equal(1UL | 2UL | 32UL | 64UL, flags);                                       // disabled, inherit, exclude_kernel, exclude_hv
        var b = LinuxPerfCounters.BuildAttr(0, 1, disabled: false, inherit: false);
        Assert.Equal(32UL | 64UL, BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(40)));
    }

    [Fact]
    public void Formats_counts_percent_and_csv()
    {
        Assert.Equal("n/a", CounterFormat.Count(null));
        Assert.Equal("950", CounterFormat.Count(950));
        Assert.Equal("12.3 k", CounterFormat.Count(12_345));
        Assert.Equal("123 k", CounterFormat.Count(123_456));
        Assert.Equal("2.30 M", CounterFormat.Count(2_301_864));
        Assert.Equal("40.5 M", CounterFormat.Count(40_490_556));
        Assert.Equal("1.05 G", CounterFormat.Count(1_050_000_000));
        Assert.Equal("54.5%", CounterFormat.Percent(2_301_864.0 / 4_221_347));
        Assert.Equal("n/a", CounterFormat.Percent(null));
        Assert.Equal("n/a", CounterFormat.Number(double.NaN));

        var s = new StepCounterSample(3, 0.25, 0.002, new CounterValues(50, 200, null, 1000), true, 1e-5);
        string row = CounterFormat.CsvRow(s);
        Assert.Equal(CounterFormat.CsvHeader.Split(',').Length, row.Split(',').Length);
        Assert.StartsWith("3,0.25,0.002,50,200,0.25,,1000,50,,1,", row);
        Assert.Contains("cache misses 50 / refs 200 (25.0%)", CounterFormat.Line(s.Counts));
    }

    [Theory]
    [InlineData(2, "ENOENT")]
    [InlineData(13, "perf_event_paranoid is 3")]
    [InlineData(1, "EPERM")]
    [InlineData(38, "ENOSYS")]
    [InlineData(12345, "errno 12345")]
    public void Explains_open_errors(int errno, string expect) =>
        Assert.Contains(expect, LinuxPerfCounters.DescribeErrno(errno, "3"));
}

public class StepCounterRecorderTests
{
    [Fact]
    public void Off_by_default_and_records_nothing()
    {
        int opened = 0;
        using var r = new StepCounterRecorder(_ => { opened++; return new FakeCounterSource(); });
        r.BeforeStep();
        r.AfterStep(0.01, 1);
        Assert.Equal(0, opened);
        var st = r.Status();
        Assert.False(st.Enabled);
        Assert.Equal(0, st.Steps);
        Assert.Contains("off", CounterFormat.Summary(st));
    }

    [Fact]
    public void Each_step_gets_its_own_delta_and_history_rolls()
    {
        var fake = new FakeCounterSource();
        using var r = new StepCounterRecorder(_ => fake, historyCapacity: 5);
        r.Configure(true, new CounterOptions());
        for (int i = 1; i <= 8; i++)
        {
            fake.PerReadMisses = i; // each Read adds i, so after - before = i (the before-read of step i also adds i)
            r.BeforeStep();
            r.AfterStep(0.001 * i, i * 0.1);
        }
        var st = r.Status();
        Assert.True(st.Enabled && st.Available);
        Assert.Null(st.Reason);
        Assert.Equal(8, st.Steps);
        Assert.Equal(5, st.History.Length);
        Assert.Equal(new long[] { 4, 5, 6, 7, 8 }, st.History.Select(h => h.Index).ToArray());
        Assert.Equal(new long?[] { 4, 5, 6, 7, 8 }, st.History.Select(h => h.Counts.CacheMisses).ToArray());
        Assert.Equal(400, st.Last!.Value.Counts.CacheReferences);
        Assert.Equal(0.8, st.Last.Value.SimTimeS, 12);
        Assert.Equal(8 * 1000.0 / 20_000, st.Last.Value.Counts.MissesPerKiloInstructions!.Value, 12);
        Assert.Equal(36, st.Totals.CacheMisses);           // 1+..+8
        Assert.Equal(8 * 400, st.Totals.CacheReferences);
        Assert.Equal(0.036, st.TotalWallS, 12);
        Assert.Equal(0, fake.Enables);                     // always-on mode never toggles
        Assert.Same(st, r.Status());                       // cached until something changes
    }

    [Fact]
    public void Only_during_steps_switches_counters_around_each_step()
    {
        var fake = new FakeCounterSource();
        using var r = new StepCounterRecorder(_ => fake);
        r.Configure(true, new CounterOptions(CounterScope.SimThread, OnlyDuringSteps: true));
        r.BeforeStep(); r.AfterStep(0.01, 1);
        r.BeforeStep(); r.AfterStep(0.01, 2);
        Assert.Equal(2, fake.Enables);
        Assert.Equal(2, fake.Disables);
        Assert.Equal(CounterScope.SimThread, r.Status().Options.Scope);
    }

    [Fact]
    public void Changing_options_reopens_and_clears_turning_off_closes()
    {
        var made = new List<FakeCounterSource>();
        using var r = new StepCounterRecorder(_ => { var f = new FakeCounterSource(); made.Add(f); return f; });
        var opts = new CounterOptions();
        r.Configure(true, opts);
        r.Configure(true, opts); // same options: no reopen
        Assert.Single(made);
        r.BeforeStep(); r.AfterStep(0.01, 1);
        Assert.Equal(1, r.Status().Steps);
        r.Configure(true, opts with { Scope = CounterScope.SimThread });
        Assert.Equal(2, made.Count);
        Assert.True(made[0].Disposed);
        Assert.Equal(0, r.Status().Steps);
        r.Configure(false, opts);
        Assert.True(made[1].Disposed);
        Assert.False(r.Status().Enabled);
    }

    [Fact]
    public void Multiplexing_is_flagged_on_the_step()
    {
        var fake = new FakeCounterSource { Mux = true };
        using var r = new StepCounterRecorder(_ => fake);
        r.Configure(true, new CounterOptions());
        r.BeforeStep(); r.AfterStep(0.01, 1);
        Assert.True(r.Last!.Value.Multiplexed);
    }

    [Fact]
    public void Unavailable_source_gives_a_reason_and_no_steps()
    {
        using var r = new StepCounterRecorder(_ => new UnavailableCounterSource("no PMU here"));
        r.Configure(true, new CounterOptions());
        r.BeforeStep(); r.AfterStep(0.01, 1);
        var st = r.Status();
        Assert.True(st.Enabled);
        Assert.False(st.Available);
        Assert.Equal("no PMU here", st.Reason);
        Assert.Equal(0, st.Steps);
        Assert.Contains("unavailable: no PMU here", CounterFormat.Summary(st));
    }

    [Fact]
    public void A_throwing_open_or_read_becomes_unavailable_never_an_exception()
    {
        using var r = new StepCounterRecorder(_ => throw new DllNotFoundException("libc"));
        r.Configure(true, new CounterOptions());
        Assert.Contains("DllNotFoundException", r.Status().Reason);

        var fake = new FakeCounterSource();
        using var r2 = new StepCounterRecorder(_ => fake);
        r2.Configure(true, new CounterOptions());
        r2.BeforeStep(); r2.AfterStep(0.01, 1);
        fake.Throw = true;
        r2.BeforeStep(); r2.AfterStep(0.01, 2);
        var st = r2.Status();
        Assert.False(st.Available);
        Assert.Contains("stopped working", st.Reason);
        Assert.Equal(1, st.Steps); // the good step is kept
        Assert.True(fake.Disposed);
    }

    [Fact]
    public void Summary_shows_totals_and_per_step_means()
    {
        var fake = new FakeCounterSource();
        using var r = new StepCounterRecorder(_ => fake);
        r.Configure(true, new CounterOptions());
        r.Add(new CounterValues(100, 400, 1000, 2000), 0.01, 1);
        r.Add(new CounterValues(300, 400, 1000, 2000), 0.01, 2);
        string s = CounterFormat.Summary(r.Status());
        Assert.Contains("over 2 steps", s);
        Assert.Contains("total: cache misses 400 / refs 800 (50.0%)", s);
        Assert.Contains("per step (mean): cache misses 200 / refs 400 (50.0%)", s);
        Assert.Contains("misses/1k instr 100.00", s);
    }
}

public class LinuxPerfCounterTests
{
    /// <summary>
    /// Real perf_event_open. In the CI container it fails (ENOENT); on Jon's laptop it opens. Either way it must
    /// not throw, and the state has to be consistent.
    /// </summary>
    [Theory]
    [InlineData(CounterScope.Process, false)]
    [InlineData(CounterScope.SimThread, true)]
    public void Open_never_throws_and_reports_why_when_unavailable(CounterScope scope, bool onlyDuringSteps)
    {
        using var src = LinuxPerfCounters.Open(new CounterOptions(scope, onlyDuringSteps));
        if (!src.Available)
        {
            Assert.False(string.IsNullOrWhiteSpace(src.UnavailableReason));
            Assert.False(src.Read(out _).Any);
            return;
        }
        src.Enable();
        var a = src.Read(out _);
        long sum = 0;
        for (int i = 0; i < 1_000_000; i++) sum += i ^ (sum >> 3);
        var b = src.Read(out _);
        src.Disable();
        Assert.True(a.Any && b.Any, sum.ToString());
        var d = CounterValues.Delta(b, a);
        if (d.Instructions is long ins) Assert.True(ins > 0);
    }

    [Fact]
    public void Hybrid_pmu_scan_reads_type_files_and_ignores_missing_ones()
    {
        string root = Path.Combine(Path.GetTempPath(), "pmu-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "cpu_core"));
            File.WriteAllText(Path.Combine(root, "cpu_core", "type"), "4\n");
            Directory.CreateDirectory(Path.Combine(root, "cpu_atom"));
            File.WriteAllText(Path.Combine(root, "cpu_atom", "type"), "8\n");
            Assert.Equal(new[] { ("cpu_core", 4u), ("cpu_atom", 8u) }, LinuxPerfCounters.HybridPmus(root).ToArray());
            Assert.Empty(LinuxPerfCounters.HybridPmus(Path.Combine(root, "nope")));
        }
        finally { Directory.Delete(root, true); }
    }
}

[Collection("models")]
public class CounterSessionTests
{
    [Fact]
    public void Session_measures_each_step_when_turned_on()
    {
        var fake = new FakeCounterSource();
        using var session = new SimSession(ModelCatalog.InProcess(("stub", () => new StubHarness())), Paths.Neutral, counterSource: _ => fake);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim, what: "load");
        double dt = session.Snapshot.SuggestedDt > 0 ? session.Snapshot.SuggestedDt : 0.01;

        Assert.True(session.Step(dt).Wait(10000));
        Paths.WaitUntil(() => session.Busy == null);
        Assert.False(session.Snapshot.Counters.Enabled);
        Assert.Equal(0, fake.Reads);

        session.CountersEnabled = true;
        Assert.True(session.Step(dt, 3).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.Counters.Steps == 3, what: "3 counted steps");
        var c = session.Snapshot.Counters;
        Assert.True(c.Available);
        Assert.Equal(3, c.History.Length);
        Assert.Equal(100, c.Last!.Value.Counts.CacheMisses);
        Assert.True(c.Last.Value.SimTimeS > 0);

        session.ClearCounterHistory();
        Paths.WaitUntil(() => session.Snapshot.Counters.Steps == 0, what: "cleared");
        session.CountersEnabled = false;
        Paths.WaitUntil(() => !session.Snapshot.Counters.Enabled, what: "off");
        Assert.True(fake.Disposed);
    }

    [Fact]
    public void Session_with_real_counters_shows_a_reason_when_unavailable()
    {
        using var session = new SimSession(ModelCatalog.InProcess(("stub", () => new StubHarness())), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        session.CountersEnabled = true;
        Assert.True(session.Step(0.01).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.Counters.Enabled, what: "enabled");
        var c = session.Snapshot.Counters;
        if (c.Available) Paths.WaitUntil(() => session.Snapshot.Counters.Steps >= 1, what: "a counted step");
        else Assert.False(string.IsNullOrWhiteSpace(c.Reason));
    }

    [Fact]
    public void Runner_writes_counters_csv_and_summary()
    {
        var fake = new FakeCounterSource();
        using var rec = new StepCounterRecorder(_ => fake);
        rec.Configure(true, new CounterOptions());
        using var sim = new StubHarness();
        var scenario = new Scenario { Name = "counters", Scene = sim.Scenes[0].Id, DurationS = 0.05, StepDtS = 0.01, SnapshotOverlays = { OverlayKind.Material } };
        string dir = Path.Combine(Path.GetTempPath(), "counters-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new List<string>();
            var summary = ScenarioRunner.Run(sim, scenario, dir, log.Add, loadScene: true, counters: rec);
            Assert.True(summary.CountersEnabled && summary.CountersAvailable);
            var lines = File.ReadAllLines(Path.Combine(dir, "counters.csv"));
            Assert.Equal(CounterFormat.CsvHeader, lines[0]);
            Assert.Equal(summary.OuterSteps, lines.Length - 1);
            Assert.Equal(100L * summary.OuterSteps, summary.CounterTotals!.Value.CacheMisses);
            Assert.Contains(log, l => l.StartsWith("Hardware counters over"));
            Assert.Contains("\"counterTotals\"", File.ReadAllText(Path.Combine(dir, "summary.json")));

            var off = ScenarioRunner.Run(new StubHarness(), scenario, dir + "-u", null, loadScene: true,
                counters: Unavailable());
            Assert.True(off.CountersEnabled);
            Assert.False(off.CountersAvailable);
            Assert.Equal("nope", off.CountersReason);
            Assert.False(File.Exists(Path.Combine(dir + "-u", "counters.csv")));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            if (Directory.Exists(dir + "-u")) Directory.Delete(dir + "-u", true);
        }
    }

    private static StepCounterRecorder Unavailable()
    {
        var r = new StepCounterRecorder(_ => new UnavailableCounterSource("nope"));
        r.Configure(true, new CounterOptions());
        return r;
    }
}
