using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using SandSim.Workbench.Packages;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Workbench.Tests;

/// <summary>
/// The session journal (13 Dec 2026, Jon: "Save package" should carry his painting so a .sandpack shows exactly what he
/// did): every brush stamp, step and launch is recorded in order on the sim thread, saved as journal.json, and replayed
/// into a fresh scene to the same state bit for bit.
/// </summary>
[Collection("models")]
public class SessionJournalTests
{
    private readonly ITestOutputHelper _log;
    public SessionJournalTests(ITestOutputHelper log) { _log = log; }

    internal static SimSession StubSession()
    {
        var session = new SimSession(ModelCatalog.InProcess(("stub", () => new StubHarness())), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim, what: "load");
        return session;
    }

    private static LaserSpec Pulse() => new()
    {
        Name = "pulse", OriginXM = 0.2, OriginYM = 0.64, DirectionDeg = 0, PowerW = 1e4, BeamWidthM = 0.01, PulseDurationS = 0.02,
    };

    /// <summary>A session like Jon's: strokes of every tool, steps, Play, a launch, more strokes and steps.</summary>
    internal static void DoSomething(SimSession s)
    {
        double dt = s.Snapshot.SuggestedDt > 0 ? s.Snapshot.SuggestedDt : 1e-3;
        // A drag: three stamps of one stroke, loose material, Auto placement and a dust stroke.
        Assert.True(s.Paint(PaintOp.Material(10, 10, 2, 1, placement: PaintPlacement.Loose), stroke: 1).Wait(10000));
        Assert.True(s.Paint(PaintOp.Material(11, 10, 2, 1, placement: PaintPlacement.Loose), stroke: 1).Wait(10000));
        Assert.True(s.Paint(PaintOp.Material(12, 11, 2, 1, placement: PaintPlacement.Loose), stroke: 1).Wait(10000));
        Assert.True(s.Paint(PaintOp.Material(20, 8, 1, 2, placement: PaintPlacement.Auto), stroke: 2).Wait(10000));
        Assert.True(s.Paint(PaintOp.Material(25, 8, 1, 1, placement: PaintPlacement.Dust) with { DustKgM3 = 0.75 }, stroke: 3).Wait(10000));
        Assert.True(s.Step(dt, 3).Wait(10000));
        Assert.True(s.Paint(PaintOp.Heat(10, 10, 3, 250), stroke: 4).Wait(10000));
        Assert.True(s.Paint(PaintOp.Spark(12, 11, 1, 1500), stroke: 5).Wait(10000));
        Assert.True(s.Launch(Pulse()).Result.Ok);
        Assert.True(s.Step(dt * 0.5).Wait(10000));
        Assert.True(s.Paint(PaintOp.Vacuum(11, 10, 1), stroke: 6).Wait(10000));
        // Play for a moment (wall-time dependent steps: the journal keeps the dts actually taken).
        s.SimSpeed = 0.05;
        s.StepDt = dt;
        s.Playing = true;
        Paths.WaitUntil(() => s.Snapshot.SimTime > 0.0 && s.JournalCopy().StepCount > 8, what: "play");
        s.Playing = false;
        Paths.WaitUntil(() => s.Busy == null && s.PendingRequests == 0, what: "idle");
        Assert.True(s.Step(dt, 2).Wait(10000));
    }

    [Fact]
    public void Every_brush_stamp_step_and_launch_is_journalled_in_order_with_its_settings()
    {
        using var s = StubSession();
        DoSomething(s);
        var j = s.JournalCopy();
        _log.WriteLine(j.Summary());
        Assert.Equal("stub", j.Model);
        Assert.NotNull(j.SceneKey);
        Assert.True(j.Grid.CellCount > 0);

        var brush = j.Entries.Where(e => e.Kind == JournalKind.Brush).ToList();
        Assert.Equal(8, brush.Count);
        Assert.Equal(new[] { BrushTool.Paint, BrushTool.Paint, BrushTool.Paint, BrushTool.Paint, BrushTool.Paint, BrushTool.Heat, BrushTool.Spark, BrushTool.Erase },
            brush.Take(8).Select(e => e.Tool!.Value));
        var first = brush[0];
        Assert.Equal((10, 10, 2, 1, PaintPlacement.Loose, 1), (first.X, first.Y, first.RadiusCells, first.MaterialId, first.Placement, first.Stroke));
        Assert.Equal(s.Snapshot.Materials.First(m => m.Id == 1).Name, first.Material);
        Assert.Equal(0, first.StepIndex);
        Assert.Equal(0.0, first.SimTimeS);
        Assert.NotNull(first.XM);
        Assert.Equal(new[] { 1, 1, 1 }, brush.Take(3).Select(e => e.Stroke!.Value));
        Assert.Equal(PaintPlacement.Auto, brush[3].Placement);
        Assert.Equal(PaintPlacement.Dust, brush[4].Placement);
        Assert.Equal(0.75, brush[4].DustKgM3);
        Assert.Equal(250, brush[5].HeatDeltaK);
        Assert.Equal(1500, brush[6].SparkK);
        // The heat stamp came after the 3 steps: its step index and sim time say so.
        Assert.Equal(3, brush[5].StepIndex);
        Assert.True(brush[5].SimTimeS > 0);

        // Order: strokes, 3 steps (one run-length entry), heat, spark, launch, half step, erase, Play, ..., Pause, 2 steps.
        var kinds = j.Entries.Select(e => e.Kind).ToList();
        int launch = kinds.IndexOf(JournalKind.Launch), erase = j.Entries.IndexOf(brush[7]);
        Assert.True(launch > j.Entries.IndexOf(brush[6]) && launch < erase);
        var steps0 = j.Entries.First(e => e.Kind == JournalKind.Step);
        Assert.Equal(3, steps0.Count);
        Assert.Contains(JournalKind.Play, kinds);
        Assert.True(kinds.IndexOf(JournalKind.Play) < kinds.LastIndexOf(JournalKind.Pause));
        Assert.Equal(j.StepCount, j.Entries.Where(e => e.Kind == JournalKind.Step).Sum(e => (long)e.Count!.Value));
        // Steps tile time: each run starts where the previous ended.
        double t = 0;
        foreach (var e in j.Entries.Where(e => e.Kind == JournalKind.Step))
        {
            Assert.Equal(t, e.SimTimeS, 12);
            t += e.DtS!.Value * e.Count!.Value;
        }
        Assert.Equal(s.Snapshot.SimTime, t, 9);
    }

    [Fact]
    public void Loading_a_scene_starts_a_new_journal()
    {
        using var s = StubSession();
        Assert.True(s.Paint(PaintOp.Material(10, 10, 2, 1)).Wait(10000));
        Assert.True(s.JournalCopy().HasActions);
        Assert.True(s.LoadScene(s.Snapshot.CurrentSceneKey!).Wait(10000));
        Assert.False(s.JournalCopy().HasActions);
    }

    [Fact]
    public void Journal_json_round_trips_every_field()
    {
        using var s = StubSession();
        DoSomething(s);
        var j = s.JournalCopy();
        string json = j.ToJson();
        var back = SessionJournal.FromJson(json);
        Assert.Equal(json, back.ToJson());
        Assert.Equal(j.StepCount, back.StepCount);
        Assert.Equal(j.Entries.Count, back.Entries.Count);
        for (int i = 0; i < j.Entries.Count; i++)
            Assert.Equal(JsonSerializer.Serialize(j.Entries[i]), JsonSerializer.Serialize(back.Entries[i]));
        // dts survive bit for bit (they are replayed as is).
        Assert.Equal(j.Entries.Where(e => e.DtS != null).Select(e => BitConverter.DoubleToInt64Bits(e.DtS!.Value)),
            back.Entries.Where(e => e.DtS != null).Select(e => BitConverter.DoubleToInt64Bits(e.DtS!.Value)));
        Assert.Throws<InvalidOperationException>(() => SessionJournal.FromJson(json.Replace("\"format\": 1", "\"format\": 99")));
    }

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "journal-" + Guid.NewGuid().ToString("N") + SimPackage.Extension);

    [Fact]
    public void A_package_carries_the_journal_and_the_final_state_and_loads_them_back()
    {
        using var s = StubSession();
        DoSomething(s);
        var state = s.CaptureState().Result;
        string path = TempFile();
        try
        {
            var pkg = SimPackage.FromSession(s, state: state);
            pkg.Save(path);
            var back = SimPackage.Load(path);
            Assert.NotNull(back.Journal);
            Assert.Equal(state.Journal.ToJson(), back.Journal!.ToJson());
            Assert.NotNull(back.FinalFrame);
            Assert.Empty(SimPackage.Compare(new[] { state.Frame }, new[] { back.FinalFrame! }));
            Assert.Equal("journal.json", back.Manifest.JournalFile);
            Assert.Equal("final/index.json", back.Manifest.FinalFrameFile);
            Assert.Contains("brush stamps", back.Manifest.JournalSummary);
            // The timeline (the laser event) is still there as before.
            Assert.Empty(SimPackage.Compare(s.Timeline.Published, back.Frames));
            using var zip = ZipFile.OpenRead(path);
            var names = zip.Entries.Select(e => e.FullName).ToHashSet();
            Assert.Contains("journal.json", names);
            Assert.Contains("final/index.json", names);
            Assert.Contains("final/material.f32", names);
            using var r = new StreamReader(zip.GetEntry("README.txt")!.Open());
            Assert.Contains("pack replay", r.ReadToEnd());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_painting_only_session_with_no_event_recording_can_be_saved()
    {
        using var s = StubSession();
        Assert.True(s.Paint(PaintOp.Material(10, 10, 2, 1), stroke: 1).Wait(10000));
        Assert.True(s.Step(1e-3, 2).Wait(10000));
        Assert.Empty(s.Timeline.Published);
        var state = s.CaptureState().Result;
        string path = TempFile();
        try
        {
            SimPackage.FromSession(s, state: state).Save(path);
            var back = SimPackage.Load(path);
            Assert.Empty(back.Frames);
            Assert.NotNull(back.FinalFrame);
            Assert.Equal(state.Frame.Grid, back.Grid);
            Assert.Contains(OverlayKind.Material, back.Manifest.Overlays);
            Assert.Equal(1, back.Journal!.BrushCount);
        }
        finally { File.Delete(path); }
    }

    /// <summary>The package as an older workbench wrote it: no journal.json, no final/, no new manifest fields.</summary>
    [Fact]
    public void Older_packages_without_a_journal_still_load()
    {
        using var s = StubSession();
        Assert.True(s.Launch(Pulse()).Result.Ok);
        Assert.Equal("settled", s.PlayToEndOfEvent(2).Result.Outcome);
        string path = TempFile();
        try
        {
            SimPackage.FromSession(s, state: s.CaptureState().Result).Save(path);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                foreach (var e in zip.Entries.Where(e => e.FullName == "journal.json" || e.FullName.StartsWith("final/")).ToList()) e.Delete();
                var me = zip.GetEntry("manifest.json")!;
                string json;
                using (var r = new StreamReader(me.Open())) json = r.ReadToEnd();
                var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
                foreach (var k in new[] { "journalFile", "journalSummary", "finalFrameFile", "finalSimTimeS" }) node.Remove(k);
                me.Delete();
                using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
                w.Write(node.ToJsonString());
            }
            var back = SimPackage.Load(path);
            Assert.Null(back.Journal);
            Assert.Null(back.FinalFrame);
            Assert.Empty(SimPackage.Compare(s.Timeline.Published, back.Frames));
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// A package with a journal in an older reader: the format number is unchanged, every older entry is where it was,
    /// and the manifest deserialises into the older manifest shape (System.Text.Json skips the new properties).
    /// </summary>
    [Fact]
    public void Packages_with_a_journal_keep_the_older_layout_for_older_readers()
    {
        using var s = StubSession();
        DoSomething(s);
        string path = TempFile();
        try
        {
            SimPackage.FromSession(s, state: s.CaptureState().Result).Save(path);
            using var zip = ZipFile.OpenRead(path);
            string json;
            using (var r = new StreamReader(zip.GetEntry("manifest.json")!.Open())) json = r.ReadToEnd();
            var old = JsonSerializer.Deserialize<OlderManifest>(json, SimPackageJson)!;
            Assert.Equal(PackageManifest.KindName, old.Kind);
            Assert.Equal(1, old.Format);
            Assert.Equal("f32le-byteplanes", old.OverlayEncoding);
            var names = zip.Entries.Select(e => e.FullName).ToHashSet();
            foreach (var n in new[] { "README.txt", "manifest.json", "materials.json", "tracks.json", "frames/index.json", "steps.csv" }) Assert.Contains(n, names);
        }
        finally { File.Delete(path); }
    }

    private static readonly JsonSerializerOptions SimPackageJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, IncludeFields = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true) },
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>The manifest's shape before journals (subset that an older reader checks).</summary>
    private sealed class OlderManifest
    {
        public string Kind { get; set; } = "";
        public int Format { get; set; }
        public string? Model { get; set; }
        public string? SceneKey { get; set; }
        public GridInfo Grid { get; set; }
        public int FrameCount { get; set; }
        public string OverlayEncoding { get; set; } = "";
        public List<OverlayKind> Overlays { get; set; } = new();
    }

    [Fact]
    public void Replaying_a_saved_package_reproduces_the_session_bit_for_bit()
    {
        string path = TempFile();
        try
        {
            SimSession.CapturedState original;
            TimelineFrame[] timeline;
            using (var s = StubSession())
            {
                DoSomething(s);
                original = s.CaptureState().Result;
                timeline = s.Timeline.Published;
                SimPackage.FromSession(s, state: original).Save(path);
            }
            var pkg = SimPackage.Load(path);
            using var r = StubSession();
            var res = r.Replay(pkg.Journal!).Result;
            Assert.True(res.Ok, string.Join("; ", res.Notes));
            Assert.Empty(res.Notes);
            Assert.Equal(original.Journal.StepCount, res.Steps);
            Assert.Equal(8, res.Stamps);
            Assert.Equal(1, res.Launches);
            var replayed = r.CaptureState().Result;
            Assert.Equal(original.Frame.SimTime, replayed.Frame.SimTime);
            Assert.Empty(SimPackage.Compare(new[] { pkg.FinalFrame! }, new[] { replayed.Frame }));
            Assert.Empty(SimPackage.Compare(new[] { original.Frame }, new[] { replayed.Frame }));
            // The replay is journalled too: same steps, stamps and launches in the same order.
            static string Actions(SessionJournal j) => string.Join("\n", j.Entries.Where(e => e.Kind is JournalKind.Step or JournalKind.Brush or JournalKind.Launch)
                .Select(e => { var c = e.Clone(); c.Seq = 0; c.WallS = 0; return JsonSerializer.Serialize(c); }));
            Assert.Equal(Actions(original.Journal), Actions(replayed.Journal));
            // And the event timeline it re-records matches the original's frames.
            Assert.Empty(SimPackage.Compare(timeline, r.Timeline.Published));
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// The real thing with the claude-v2-c plugin (C kernels, gas, gravity): loose water and RP-1 dropped, wood dust, the
    /// RP-1 heated and sparked, Play, then a replay of the saved package ends in the same state bit for bit.
    /// </summary>
    [Fact]
    public void Replay_with_the_claude_v2_c_plugin_reproduces_the_state_bit_for_bit()
    {
        var cat = Paths.Catalog;
        if (cat.Find("claude-v2-c") is not { Problem: null } entry) { _log.WriteLine("claude-v2-c plugin not built: skipped"); return; }
        string path = TempFile();
        try
        {
            SimSession.CapturedState original;
            using (var s = new SimSession(cat, Paths.Neutral, V2.Scenes))
            {
                Assert.True(s.SwitchModel(entry, keepScene: false).Wait(120000));
                Assert.True(s.LoadScene("v2:column").Wait(120000));
                Paths.WaitUntil(() => s.Snapshot.CurrentSceneId == "column" && s.Busy == null, timeoutS: 120);
                var snap = s.Snapshot;
                int Id(string n) => snap.Materials.First(m => m.Name == n).Id;
                var g = snap.Grid;
                _log.WriteLine($"column: {g.Width}x{g.Height} @ {g.CellSizeM} m");
                int cx = g.Width / 2, top = g.Height / 6;
                for (int k = 0; k < 4; k++) Assert.True(s.Paint(PaintOp.Material(cx - 6 + k, top, 2, Id("water"), placement: PaintPlacement.Loose), 1).Wait(30000));
                Assert.True(s.Paint(PaintOp.Material(cx + 6, top, 2, Id("rp1"), placement: PaintPlacement.Loose), 2).Wait(30000));
                Assert.True(s.Paint(PaintOp.Material(cx, top + 4, 2, Id("wood"), placement: PaintPlacement.Dust) with { DustKgM3 = 0.5 }, 3).Wait(30000));
                double dt = snap.SuggestedDt > 0 ? Math.Min(snap.SuggestedDt, 1e-3) : 1e-3;
                Assert.True(s.Step(dt, 5).Wait(120000));
                Assert.True(s.Paint(PaintOp.Heat(cx + 6, top, 2, 400), 4).Wait(30000));
                Assert.True(s.Paint(PaintOp.Spark(cx + 6, top, 1, 1500), 5).Wait(30000));
                s.SimSpeed = 0.02; s.StepDt = dt;
                s.Playing = true;
                Paths.WaitUntil(() => s.JournalCopy().StepCount >= 12, timeoutS: 120, what: "play");
                s.Playing = false;
                Paths.WaitUntil(() => s.Busy == null && s.PendingRequests == 0, timeoutS: 120);
                Assert.True(s.Step(dt, 3).Wait(120000));
                original = s.CaptureState().Result;
                SimPackage.FromSession(s, state: original).Save(path);
                _log.WriteLine(original.Journal.Summary());
                // SANDPACK_KEEP_PACKAGE=<file>: keep a copy to try `pack replay` on from the runner.
                if (Environment.GetEnvironmentVariable("SANDPACK_KEEP_PACKAGE") is { Length: > 0 } keep) File.Copy(path, keep, overwrite: true);
            }
            var pkg = SimPackage.Load(path);
            using var r = new SimSession(cat, Paths.Neutral, V2.Scenes);
            var res = r.Replay(pkg.Journal!).Result;
            Assert.True(res.Ok, string.Join("; ", res.Notes));
            var replayed = r.CaptureState().Result;
            var diffs = SimPackage.Compare(new[] { pkg.FinalFrame! }, new[] { replayed.Frame });
            Assert.True(diffs.Count == 0, string.Join("\n", diffs));
        }
        finally { File.Delete(path); }
    }
}

/// <summary>Audit sampling while playing (SimSession.AuditIntervalWhilePlayingS): fewer full-grid scans, always current when paused.</summary>
[Collection("models")]
public class AuditThrottleTests
{
    private static (SimSession Session, GatedHarness Sim) Gated()
    {
        var sim = new GatedHarness();
        var session = new SimSession(ModelCatalog.InProcess(("gated", () => sim)), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim, what: "first snapshot");
        return (session, sim);
    }

    private static List<AuditTotals> Drain(SimSession s, ref int cursor)
    {
        var l = new List<AuditTotals>();
        s.DrainAudit(ref cursor, l);
        return l;
    }

    [Fact]
    public void By_default_every_step_is_audited_as_before()
    {
        var (s, sim) = Gated();
        using var owned = s;
        int cursor = 0; Drain(s, ref cursor);
        s.SimSpeed = 1000; s.StepDt = sim.SuggestedDt;
        s.Playing = true;
        Thread.Sleep(300);
        s.Playing = false;
        Paths.WaitUntil(() => s.Busy == null && s.PendingRequests == 0);
        Thread.Sleep(50);
        int steps; lock (sim.Log) steps = sim.StepDts.Count;
        var a = Drain(s, ref cursor);
        Assert.True(steps > 10);
        Assert.Equal(0, s.AuditCounts.Skipped);
        Assert.InRange(a.Count, steps, steps + 2); // one per step (no extra scans on redraw)
    }

    [Fact]
    public void While_playing_the_audit_is_scanned_at_most_once_per_interval_and_once_more_on_pause()
    {
        var (s, sim) = Gated();
        using var owned = s;
        s.AuditIntervalWhilePlayingS = 0.4;
        int cursor = 0; Drain(s, ref cursor);
        s.SimSpeed = 1000; s.StepDt = sim.SuggestedDt;
        s.Playing = true;
        Thread.Sleep(1000);
        s.Playing = false;
        Paths.WaitUntil(() => s.Busy == null && s.PendingRequests == 0);
        Paths.WaitUntil(() => s.Snapshot.Audit.SimTimeS == s.Snapshot.SimTime, timeoutS: 5, what: "the audit on pause");
        int steps; lock (sim.Log) steps = sim.StepDts.Count;
        var a = Drain(s, ref cursor);
        Assert.True(steps > 20, $"{steps} steps");
        // ~1 s of play at 0.4 s: a handful of scans (interval, redraw catch-up, pause), not one per step.
        Assert.InRange(a.Count, 2, 8);
        Assert.True(s.AuditCounts.Skipped >= steps - a.Count);
        // The last sample is the paused state: same sim time, and its totals are the model's now.
        Assert.Equal(s.Snapshot.SimTime, a[^1].SimTimeS);
        Assert.Equal(sim.ReadAudit().MassKg, a[^1].MassKg);
    }

    [Fact]
    public void Single_steps_and_refresh_always_scan()
    {
        var (s, sim) = Gated();
        using var owned = s;
        s.AuditIntervalWhilePlayingS = 10;
        int cursor = 0; Drain(s, ref cursor);
        Assert.True(s.Step(sim.SuggestedDt, 3).Wait(10000));
        Assert.Equal(3, Drain(s, ref cursor).Count); // paused: every step
        long scans = s.AuditCounts.Scans;
        Assert.True(s.RefreshAudit().Wait(10000));
        Assert.Equal(scans + 1, s.AuditCounts.Scans);
        Assert.Single(Drain(s, ref cursor));
        Assert.True(s.LastAuditCostS >= 0);
    }

    [Fact]
    public void Brush_batches_while_playing_follow_the_interval_and_the_injected_totals_still_add_up()
    {
        var (s, sim) = Gated();
        using var owned = s;
        s.AuditIntervalWhilePlayingS = 5;
        int cursor = 0; Drain(s, ref cursor);
        s.SimSpeed = 1000; s.StepDt = sim.SuggestedDt;
        s.Playing = true;
        Thread.Sleep(100);
        for (int k = 0; k < 20; k++) { Assert.True(s.Paint(PaintOp.Material(5 + k, 5, 1, 1)).Wait(10000)); Thread.Sleep(5); }
        s.Playing = false;
        Paths.WaitUntil(() => s.Busy == null && s.PendingRequests == 0);
        Paths.WaitUntil(() => s.Snapshot.Audit.SimTimeS == s.Snapshot.SimTime, timeoutS: 5);
        var a = Drain(s, ref cursor);
        Assert.InRange(a.Count, 1, 5); // the pause sample, plus the mass-by-material refresh (every 0.5 s) at most
        Assert.Equal(sim.ReadAudit().InjectedMassKg, a[^1].InjectedMassKg); // cumulative: nothing lost between scans
    }
}

/// <summary>The Audit panel's "Mass by material" table (garbled in Jon's screenshot by printf-style ImGui text).</summary>
public class MaterialMassTextTests
{
    [Fact]
    public void Cells_are_plain_strings_with_a_literal_percent_sign()
    {
        var c = MaterialMassText.Row(new MaterialMassRow(7, "water", 100, 101.5));
        Assert.Equal(("water", "100", "101.5", "+1.5", 1, "+1.5%", false), (c.Name, c.AtLoad, c.Now, c.Change, c.ChangeSign, c.Percent, c.PercentDim));
        var down = MaterialMassText.Row(new MaterialMassRow(3, "air", 2000, 1990));
        Assert.Equal(("-10", -1, "-0.5%"), (down.Change, down.ChangeSign, down.Percent));
        var same = MaterialMassText.Row(new MaterialMassRow(3, "rock", 5, 5));
        Assert.Equal(("0", 0, "0%", true), (same.Change, same.ChangeSign, same.Percent, same.PercentDim));
        var fresh = MaterialMassText.Row(new MaterialMassRow(16, "rp1", 0, 6.25));
        Assert.Equal(("new", true), (fresh.Percent, fresh.PercentDim));
        var r = new MaterialMassReport { Available = true, GridTotalNowKg = 90, AuditMassNowKg = 100 };
        Assert.Equal("View grid accounts for 90% of the audit total (rest is off the view grid or not drawn into it).", MaterialMassText.CoverageWarning(r));
        Assert.Null(MaterialMassText.CoverageWarning(r with { GridTotalNowKg = 100 }));
    }

    /// <summary>
    /// ImGui.Text, TextDisabled, TextColored, TextWrapped and SetTooltip take a printf format: a "%" in the text reads
    /// stray memory. No call in the app may pass a string literal holding a "%" to them (format strings of sliders and
    /// drags are fine; text goes through PlainText* / PlainTooltip / TextUnformatted).
    /// </summary>
    [Fact]
    public void No_printf_style_ImGui_text_call_in_the_app_carries_a_literal_percent()
    {
        var bad = new List<string>();
        var call = new System.Text.RegularExpressions.Regex(@"ImGui\.(Text|TextDisabled|TextColored|TextWrapped|SetTooltip|BulletText)\((.*)$");
        foreach (var f in Directory.GetFiles(Path.Combine(Paths.Root, "src", "SandSim.App"), "*.cs"))
        {
            var lines = File.ReadAllLines(f);
            for (int i = 0; i < lines.Length; i++)
            {
                var m = call.Match(lines[i]);
                if (!m.Success) continue;
                // A literal "%" (not "%%") anywhere in the call's string literals on this line.
                foreach (System.Text.RegularExpressions.Match lit in System.Text.RegularExpressions.Regex.Matches(m.Groups[2].Value, "\"(?:[^\"\\\\]|\\\\.)*\""))
                    if (lit.Value.Replace("%%", "").Contains('%')) bad.Add($"{Path.GetFileName(f)}:{i + 1}: {lines[i].Trim()}");
            }
        }
        Assert.True(bad.Count == 0, "printf-style ImGui text with a literal %:\n" + string.Join("\n", bad));
    }
}
