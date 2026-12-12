using System;
using System.IO;
using System.Linq;
using System.Threading;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Workbench.Tests;

/// <summary>
/// Benchmark, not a test (does nothing unless SANDPACK_BENCH=1): Jon's planet-city-atmosphere session through the
/// workbench's own path (SimSession, the claude-v2-c plugin, Play as fast as the sim goes with 1 ms steps), clean and
/// burning (loose water, wood, RP-1 and LH2 dropped, the RP-1 sparked), with the audit scanned after every step (before)
/// and at most every 0.5 s while playing (after). Splits wall time into model steps and workbench overhead (audit
/// scans, snapshots). SANDPACK_BENCH_WALL = wall seconds of Play per phase (default 20); output also appended to
/// SANDPACK_BENCH_OUT (default runner-output/sandpack-bench.log).
/// </summary>
[Collection("models")]
public class SessionSpeedBench
{
    private readonly ITestOutputHelper _out;
    public SessionSpeedBench(ITestOutputHelper log) { _out = log; }

    private void Log(string s)
    {
        _out.WriteLine(s);
        string f = Environment.GetEnvironmentVariable("SANDPACK_BENCH_OUT") ?? Path.Combine(Paths.Root, "runner-output", "sandpack-bench.log");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.AppendAllText(f, s + "\n");
    }

    [Fact]
    public void Planet_city_play_speed_with_and_without_audit_throttling()
    {
        if (Environment.GetEnvironmentVariable("SANDPACK_BENCH") != "1") return;
        double wallS = double.TryParse(Environment.GetEnvironmentVariable("SANDPACK_BENCH_WALL"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w) ? w : 20;
        var entry = Paths.Catalog.Find("claude-v2-c");
        Assert.True(entry is { Problem: null }, "claude-v2-c plugin not available");
        Log($"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss} planet-city-atmosphere through SimSession, claude-v2-c {entry!.Build?.Commit?[..Math.Min(7, entry.Build.Commit.Length)]} ({entry.SourceLabel}), {wallS} s of Play per phase");
        foreach (double interval in new[] { 0.0, 0.5 })
        {
            using var s = new SimSession(Paths.Catalog, Paths.Neutral, V2.Scenes) { AuditIntervalWhilePlayingS = interval };
            Assert.True(s.SwitchModel(entry, keepScene: false).Wait(120000));
            Assert.True(s.LoadScene("v2:" + PlanetCityVariantSceneTests.Atmosphere).Wait(120000));
            Paths.WaitUntil(() => s.Snapshot.CurrentSceneId == PlanetCityVariantSceneTests.Atmosphere && s.Busy == null, timeoutS: 120);
            string mode = interval > 0 ? $"audit every {interval} s" : "audit every step";
            s.StepDt = 1e-3;
            s.SimSpeed = 1000; // as fast as the sim goes
            Phase(s, $"clean,   {mode}", wallS);

            // Jon's blobs, 2 m above open ground left of the lake, then 0.3 s of steps so they land and the LH2 boils.
            var snap = s.Snapshot;
            var g = snap.Grid;
            int Id(string n) => snap.Materials.First(m => m.Name == n).Id;
            (int, int) Cell(double xM, double yM) => ((int)((xM - g.OriginXM) / g.CellSizeM), g.Height - 1 - (int)((yM - g.OriginYM) / g.CellSizeM));
            int stroke = 0;
            foreach (var (name, x) in new[] { ("water", 60.0), ("wood", 75.0), ("rp1", 90.0), ("lh2", 105.0) })
            {
                var (cx, cy) = Cell(x, 135);
                Assert.True(s.Paint(PaintOp.Material(cx, cy, 8, Id(name), placement: PaintPlacement.Loose), ++stroke).Wait(60000));
            }
            Assert.True(s.Step(1e-3, 300).Wait(600000));
            Paths.WaitUntil(() => s.Busy == null && s.PendingRequests == 0, timeoutS: 60);
            snap = s.Snapshot;
            int rp1 = Id("rp1");
            var (lx, _) = Cell(84, 0); var (rx, _) = Cell(96, 0);
            (int X, int Y)? top = null;
            for (int y = 0; y < g.Height && top == null; y++)
                for (int x = lx; x <= rx; x++)
                    if ((int)snap.MaterialField[y * g.Width + x] == rp1) { top = (x, y); break; }
            Assert.True(top != null, "no rp1 to spark");
            Assert.True(s.Paint(PaintOp.Spark(top.Value.X, top.Value.Y, 2, 1400), ++stroke).Wait(60000));
            Phase(s, $"burning, {mode}", wallS);
            Log("  journal: " + s.JournalCopy().Summary());
        }
    }

    private void Phase(SimSession s, string label, double wallS)
    {
        double t0 = s.Snapshot.SimTime;
        long steps0 = s.JournalCopy().StepCount;
        var (scans0, _) = s.AuditCounts;
        long v0 = s.Snapshot.Version;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        s.Playing = true;
        Thread.Sleep(TimeSpan.FromSeconds(wallS));
        s.Playing = false;
        Paths.WaitUntil(() => s.Busy == null, timeoutS: 120);
        double wall = sw.Elapsed.TotalSeconds;
        var snap = s.Snapshot;
        double sim = snap.SimTime - t0;
        long steps = s.JournalCopy().StepCount - steps0;
        var log = s.StepLog.Where(e => e.SimTimeS >= t0 - 1e-12).ToArray();
        double model = log.Sum(e => e.WallS);
        double subs = log.Length > 0 ? log.Average(e => e.SubSteps) : 0;
        var (scans, skipped) = s.AuditCounts;
        long snaps = snap.Version - v0;
        var pp = s.LastPublishParts;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        Log(string.Create(ci,
            $"  {label}: {steps} steps, {sim:F4} sim s in {wall:F1} s wall = {sim / wall:F4} sim s per wall s; {wall * 1e3 / Math.Max(1, steps):F1} ms wall per step = " +
            $"model {model * 1e3 / Math.Max(1, steps):F1} + workbench {(wall - model) * 1e3 / Math.Max(1, steps):F1} ms; {subs:F1} sub-steps/step; " +
            $"audit scans {scans - scans0} ({s.LastAuditCostS * 1e3:F1} ms each, {skipped} skipped so far); {snaps} snapshots, last {pp.TotalMs:F0} ms " +
            $"(material {pp.MaterialMs:F0}, audit+mass table {pp.MassTableMs:F0}, view overlay {pp.FieldMs:F0}, metrics {pp.MetricsMs:F0})"));
    }
}
