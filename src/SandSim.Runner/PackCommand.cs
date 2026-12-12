using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using SandSim.Workbench.Packages;

namespace SandSim.Runner;

/// <summary>
/// Headless packages: <c>pack make</c> records a scene + launch spec through the same SimSession path as the app and
/// saves a .sandpack (then reloads it and checks the frames match); <c>pack export</c> writes PNGs of a package's frames;
/// <c>pack info</c> prints the manifest and frame list.
/// </summary>
public static class PackCommand
{
    public static readonly OverlayKind[] DefaultOverlays = { OverlayKind.Material, OverlayKind.Temperature, OverlayKind.Damage, OverlayKind.Speed };

    public sealed class MakeOptions
    {
        public string Model = ModelCatalog.StubName;
        public string? Scene;
        public string? Scenario;       // scene + events (launched at their atTimeS, in order)
        public string? LaunchPath;     // one event spec JSON (as saved by the Shot panel)
        public string Out = "/workspace/sand-sim-workbench-shots/packages/package.sandpack";
        public string? AnimPath;       // animation spec to store in the package
        public List<string> Attach = new();
        public double MaxSimS = 2.0;
        public double WallCapS = 900;
        public double? FrameStepS;     // null = the session default (as the app)
        public double? FineStepS, FineSpanS;
        public double AfterS;
        public int? FrameBudget;
        public int MemoryMb;
        public string? Note;
        public string? PngDir;         // write PNGs of the recording (live/) and of the reloaded package (loaded/), and compare them
        public OverlayKind[] Overlays = DefaultOverlays;
        public int Scale = 2;
        public double? ImpactSpanS;    // null = session default (0.25 ms); 0 = off (old stepping)
        public double? ImpactEase;
        public double? ApproachCells;
    }

    public static int Make(ModelCatalog catalog, IReadOnlyList<WorkbenchScene> neutral, MakeOptions o, TextWriter log)
    {
        var wall = Stopwatch.StartNew();
        var entry = catalog.Find(o.Model) ?? throw new InvalidOperationException($"Unknown model '{o.Model}'.");
        if (entry.Problem != null) throw new InvalidOperationException($"Model '{o.Model}' is unavailable: {entry.Problem}");
        Scenario? scenario = o.Scenario != null ? Scenario.Load(o.Scenario) : null;
        string scene = o.Scene ?? scenario?.Scene ?? throw new InvalidOperationException("pack make needs --scene or --scenario.");
        var events = new List<EventSpec>();
        if (o.LaunchPath != null) events.Add(SpecJson.Deserialize<EventSpec>(File.ReadAllText(o.LaunchPath)));
        else if (scenario != null) events.AddRange(scenario.Events.OrderBy(e => e.AtTimeS));
        if (events.Count == 0) throw new InvalidOperationException("pack make needs --launch spec.json or a scenario with events.");

        using var s = new SimSession(catalog, neutral, RunnerHost.OfficialScenes());
        s.SwitchModel(entry, keepScene: false).Wait();
        s.LoadScene(scene).Wait();
        // A scenario only supplies the scene and the events here; they are launched below at their times (the launch log
        // records them), not by the scenario player.
        var snap = AnimCommand.Fresh(s);
        log.WriteLine($"model {entry.DisplayName} [{entry.SourceLabel}], scene {snap.CurrentSceneKey} ({snap.CurrentSceneId}) grid {snap.Grid.Width}x{snap.Grid.Height} @ {snap.Grid.CellSizeM * 100:0.##} cm; {snap.Status}");
        if (snap.Model == null || snap.Grid.CellCount == 0) throw new InvalidOperationException("model or scene did not load: " + snap.Status);

        if (o.FrameStepS is double fs) s.EventFrameStep = fs;
        if (o.FrameBudget is int fb) s.Timeline.FrameBudget = fb;
        if (o.MemoryMb > 0) s.Timeline.MemoryBudgetBytes = (long)o.MemoryMb * 1024 * 1024;
        if (o.FineStepS is double fine && o.FineSpanS is double span) s.AdaptiveStep = new AdaptiveFrameStep(true, fine, span);
        s.RecordAfterEventsS = o.AfterS;
        if (o.ImpactSpanS is double isp) s.ImpactFineSpanS = isp;
        if (o.ImpactEase is double ie) s.ImpactEaseFactor = ie;
        if (o.ApproachCells is double ac) s.ApproachCellsPerFrame = ac;
        log.WriteLine(FormattableString.Invariant($"stepping: approach {s.ApproachCellsPerFrame:G3} cells/frame, impact fine span {s.ImpactFineSpanS * 1e3:G4} ms{(s.ImpactFineSpanS > 0 ? $", ease x{s.ImpactEaseFactor:G3} per step" : " (off: original stepping)")}, event frame step {s.EventFrameStep * 1e3:G4} ms"));

        foreach (var ev in events)
        {
            double now = s.Snapshot.SimTime;
            if (ev.AtTimeS > now + 1e-12) s.Step(ev.AtTimeS - now).Wait();
            var launch = s.Launch(ev).Result;
            log.WriteLine($"launch {ev.Kind} '{ev.Name}' at t = {s.Snapshot.SimTime:G6} s: ok={launch.Ok} id={launch.Id} {launch.Error}");
            if (!launch.Ok) return 2;
        }
        foreach (var tr in s.Tracks)
            log.WriteLine(FormattableString.Invariant($"track #{tr.EventId}: start ({tr.StartXM:G5}, {tr.StartYM:G5}) m, v ({tr.VxMs:G5}, {tr.VyMs:G5}) m/s, predicted contact after {tr.ContactAfterS * 1e6:G5} us, exit after {tr.ExitAfterS * 1e6:G5} us, approach cap {tr.StepCap(tr.LaunchTimeS, s.ApproachCellsPerFrame) * 1e6:G4} us"));
        var play = s.PlayToEndOfEvent(o.MaxSimS);
        while (!play.IsCompleted)
        {
            if (wall.Elapsed.TotalSeconds > o.WallCapS) { s.Playing = false; log.WriteLine("wall-clock cap reached: pausing"); break; }
            System.Threading.Thread.Sleep(200);
        }
        var r = play.Result;
        if (o.AfterS > 0)
        {
            double until = s.Snapshot.SimTime + o.AfterS;
            while (s.Timeline.Recording && s.Snapshot.SimTime < until - 1e-9 && wall.Elapsed.TotalSeconds < o.WallCapS)
                if (!s.Step(Math.Max(s.EventFrameStep, 1e-4)).Result) break;
        }
        snap = AnimCommand.Fresh(s);
        var frames = s.Timeline.Published;
        log.WriteLine($"play-to-end: {r.Outcome} after {r.SimElapsedS:G4} s sim, {r.WallS:F1} s wall; {frames.Length} frames ({s.Timeline.Decimations} decimations)");
        if (s.ImpactNote != null) log.WriteLine("budget: " + s.ImpactNote);
        foreach (var tr in s.Tracks)
            if (s.ImpactSpanUsed(tr.EventId) is double used) log.WriteLine(FormattableString.Invariant($"event {tr.EventId}: impact at {tr.ImpactTimeS() * 1e6:G5} us (predicted), fine span used {used * 1e3:G4} ms"));
        var steps = s.StepLog;
        log.WriteLine($"outer steps: {steps.Length}");
        log.WriteLine("  #     start (us)      dt (us)   substeps  min dt (us)  wall (s)  events");
        for (int i = 0; i < steps.Length; i++)
        {
            var st = steps[i];
            log.WriteLine(FormattableString.Invariant($"  {i,-4} {st.SimTimeS * 1e6,12:F3} {st.DtS * 1e6,12:F3} {st.SubSteps,9} {st.MinDtS * 1e6,12:G4} {st.WallS,8:F2}  {st.Events}"));
        }
        string stepsCsv = Path.ChangeExtension(Path.GetFullPath(o.Out), null) + "-steps.csv";
        File.WriteAllText(stepsCsv, SimPackage.StepLogCsv(steps));
        log.WriteLine("step log: " + stepsCsv);
        if (frames.Length == 0) return 3;

        AnimationSpec? anim = null;
        if (o.AnimPath != null)
        {
            anim = AnimationSpec.Load(o.AnimPath);
            anim.Model ??= entry.DisplayName + (entry.SourceLabel != null ? $" [{entry.SourceLabel}]" : "");
            anim.Scene ??= snap.CurrentSceneId;
        }
        var attachments = o.Attach.Select(p => (Path.GetFileName(p), p)).ToArray();
        var pkg = SimPackage.FromSession(s, anim, attachments, note: o.Note);
        var sw = Stopwatch.StartNew();
        pkg.Save(o.Out);
        log.WriteLine($"saved {Path.GetFullPath(o.Out)}: {new FileInfo(o.Out).Length / (1024.0 * 1024.0):F2} MB in {sw.Elapsed.TotalSeconds:F1} s");
        PrintInfo(pkg.Manifest, pkg.Frames, log);

        // Round trip: reload and compare every frame with the live recording.
        sw.Restart();
        var back = SimPackage.Load(o.Out);
        var diffs = SimPackage.Compare(frames, back.Frames);
        log.WriteLine($"reloaded in {sw.Elapsed.TotalSeconds:F1} s; round trip: {(diffs.Count == 0 ? $"identical ({frames.Length} frames, every overlay bit for bit)" : "DIFFERENT")}");
        foreach (var d in diffs) log.WriteLine("  " + d);
        int code = diffs.Count == 0 ? 0 : 5;

        if (o.PngDir != null)
        {
            int a = ExportFrames(frames, snap.Materials, Path.Combine(o.PngDir, "live"), o.Overlays, null, o.Scale, log);
            int b = ExportFrames(back.Frames, back.Materials, Path.Combine(o.PngDir, "loaded"), o.Overlays, null, o.Scale, log);
            var (same, differ) = CompareDirs(Path.Combine(o.PngDir, "live"), Path.Combine(o.PngDir, "loaded"));
            log.WriteLine($"PNGs: {a} from the recording, {b} from the reloaded package; {same} byte-identical, {differ.Count} different");
            foreach (var f in differ.Take(10)) log.WriteLine("  differs: " + f);
            if (differ.Count > 0 || a != b) code = 6;
        }
        log.WriteLine($"total wall {wall.Elapsed.TotalSeconds:F0} s");
        return code;
    }

    public static int Info(string path, TextWriter log, bool listJournal = false)
    {
        var pkg = SimPackage.Load(path);
        log.WriteLine($"{Path.GetFullPath(path)}: {new FileInfo(path).Length / (1024.0 * 1024.0):F2} MB");
        PrintInfo(pkg.Manifest, pkg.Frames, log);
        if (pkg.FinalFrame is { } fin) log.WriteLine($"final state: t {fin.SimTime:R} s, overlays {string.Join(", ", fin.Snapshot.Overlays.Keys)}");
        if (pkg.Journal is { } j)
        {
            log.WriteLine($"journal: {j.Summary()}; model {j.Model}, scene {j.SceneKey} ({j.SceneId}){(j.ScenarioJson != null ? ", with a scenario" : "")}, sim options {j.ModelOptions ?? "?"}");
            if (listJournal) foreach (var e in j.Entries) log.WriteLine("  " + DescribeEntry(e));
            else log.WriteLine("  (--journal lists every entry)");
        }
        else log.WriteLine("journal: none (package saved before journals, or nothing was done)");
        if (pkg.SceneJson != null)
        {
            try { log.WriteLine(SandSim.Workbench.GravityText.Describe(SceneSpec.Parse(pkg.SceneJson).Gravity)); }
            catch (Exception) { log.WriteLine("gravity: scene.json is not an official scene spec"); }
        }
        if (pkg.Animation is { } a) log.WriteLine($"animation: '{a.Name}' preset {a.Preset}, {a.Keys.Count} keys, {a.Render.Width}x{a.Render.Height} @ {a.Render.Fps} fps");
        return 0;
    }

    public static string DescribeEntry(JournalEntry e) => e.Kind switch
    {
        JournalKind.Step => FormattableString.Invariant($"[{e.Seq,5}] t {e.SimTimeS,12:G8} step #{e.StepIndex}: {e.Count} x dt {e.DtS:R} s"),
        JournalKind.Brush => FormattableString.Invariant($"[{e.Seq,5}] t {e.SimTimeS,12:G8} {e.Tool} stroke {e.Stroke} at cell ({e.X}, {e.Y}) = ({e.XM:G6}, {e.YM:G6}) m, r {e.RadiusCells}") +
                             (e.Tool == BrushTool.Paint ? FormattableString.Invariant($", {e.Material ?? "?"} (id {e.MaterialId}) {e.Placement}{(e.Resolved is { } r ? " -> " + r : "")}{(e.Placement == PaintPlacement.Dust || e.Resolved == PaintPlacement.Dust ? $", dust {e.DustKgM3:G4} kg/m3" : "")}") : "") +
                             (e.Tool == BrushTool.Heat ? FormattableString.Invariant($", dT {e.HeatDeltaK:+0.###;-0.###} K") : "") +
                             (e.Tool == BrushTool.Spark ? FormattableString.Invariant($", {e.SparkK:0} K") : "") + $"; {e.Cells} cells",
        JournalKind.Launch => FormattableString.Invariant($"[{e.Seq,5}] t {e.SimTimeS,12:G8} launch event {e.EventId}: {e.SpecJson?.Length ?? 0} chars of spec"),
        _ => FormattableString.Invariant($"[{e.Seq,5}] t {e.SimTimeS,12:G8} {e.Kind} (wall {e.WallS:F1} s)"),
    };

    /// <summary>
    /// <c>pack replay</c>: load the package's model and scene in a fresh session, play the journal back (steps, brush
    /// stamps, launches in order, recorded dts), compare the end state with the package's final state bit for bit, and
    /// optionally save the replay as a package and PNGs of both end states. 0 = identical, 5 = different, 2 = the
    /// replay failed, 3 = no journal.
    /// </summary>
    public static int Replay(ModelCatalog catalog, IReadOnlyList<WorkbenchScene> neutral, string path, string? model, string? outPath, string? pngDir,
        IReadOnlyList<OverlayKind> overlays, int scale, TextWriter log, int memoryMb = 0)
    {
        var pkg = SimPackage.Load(path);
        if (pkg.Journal is not { } j) { log.WriteLine($"{path}: no journal to replay (older package, or nothing was done in the session)."); return 3; }
        if (model != null) j.Model = model;
        log.WriteLine($"replaying {Path.GetFileName(path)}: {j.Summary()}; model {j.Model}, scene {j.SceneKey}, recorded with sim options {j.ModelOptions ?? "?"}");
        using var s = new SimSession(catalog, neutral, RunnerHost.OfficialScenes());
        var st = pkg.Manifest.Settings;
        if (st.EventFrameStepS > 0) s.EventFrameStep = st.EventFrameStepS;
        if (st.FrameBudget > 0) s.Timeline.FrameBudget = st.FrameBudget;
        // The memory cap only decides which frames are kept, never the steps (the journal has them). The old fixed 256 MB
        // default is taken as "the default" (now sized to the machine); --mem-mb overrides.
        if (memoryMb > 0) s.Timeline.MemoryBudgetBytes = (long)memoryMb * 1024 * 1024;
        else if (st.MemoryBudgetBytes > 0 && st.MemoryBudgetBytes != EventTimeline.LegacyMemoryBudgetBytes) s.Timeline.MemoryBudgetBytes = st.MemoryBudgetBytes;
        log.WriteLine($"timeline: budget {s.Timeline.FrameBudget} frames / {s.Timeline.MemoryBudgetBytes / (1024 * 1024)} MB (recorded with {st.MemoryBudgetBytes / (1024 * 1024)} MB)");
        s.ApproachCellsPerFrame = st.ApproachCellsPerFrame;
        if (st.ImpactFineSpanS is double isp) s.ImpactFineSpanS = isp;
        if (st.ImpactEaseFactor is double ie) s.ImpactEaseFactor = ie;
        s.RecordAfterEventsS = st.RecordAfterEventsS;
        if (st.RecordAfterEventsStepS > 0) s.RecordAfterEventsStepS = st.RecordAfterEventsStepS;
        if (st.AdaptiveStep) s.AdaptiveStep = new AdaptiveFrameStep(true, st.AdaptiveFineStepS, st.AdaptiveFineSpanS);
        var wall = Stopwatch.StartNew();
        double lastNote = 0;
        var r = s.Replay(j, msg => { if (wall.Elapsed.TotalSeconds - lastNote >= 5) { lastNote = wall.Elapsed.TotalSeconds; log.WriteLine($"  {wall.Elapsed.TotalSeconds,6:F0} s wall: {msg}"); } }).Result;
        log.WriteLine(FormattableString.Invariant($"replay {(r.Ok ? "done" : "STOPPED")}: {r.Steps} steps, {r.Stamps} brush stamps, {r.Launches} launches to t = {r.SimTimeS:R} s in {r.WallS:F1} s wall"));
        foreach (var n in r.Notes) log.WriteLine("  note: " + n);
        if (!r.Ok) return 2;
        var state = s.CaptureState().Result;
        int code = 0;
        if (pkg.FinalFrame is { } final)
        {
            var diffs = SimPackage.Compare(new[] { final }, new[] { state.Frame });
            log.WriteLine(diffs.Count == 0
                ? $"end state: identical to the package's final state (t {final.SimTime:R} s, {final.Snapshot.Overlays.Count} overlays bit for bit)"
                : "end state: DIFFERENT from the package's final state:");
            foreach (var d in diffs) log.WriteLine("  " + d);
            if (diffs.Count > 0) code = 5;
        }
        else log.WriteLine("end state: the package has no final state to compare with.");
        if (outPath != null)
        {
            var back = SimPackage.FromSession(s, note: $"replay of {Path.GetFileName(path)}", state: state);
            back.Save(outPath);
            log.WriteLine($"saved the replay to {Path.GetFullPath(outPath)} ({new FileInfo(outPath).Length / (1024.0 * 1024.0):F2} MB)");
        }
        if (pngDir != null)
        {
            var phases = PhasesFor(pkg, catalog);
            ExportFrames(new[] { state.Frame }, s.Snapshot.Materials, Path.Combine(pngDir, "replayed"), overlays, null, scale, log, phases);
            if (pkg.FinalFrame != null) ExportFrames(new[] { pkg.FinalFrame }, pkg.Materials, Path.Combine(pngDir, "recorded"), overlays, null, scale, log, phases);
        }
        return code;
    }

    private static void PrintInfo(PackageManifest m, IReadOnlyList<TimelineFrame> frames, TextWriter log)
    {
        log.WriteLine($"format {m.Format}, saved {m.SavedUtc:yyyy-MM-dd HH:mm:ss} UTC, workbench {m.WorkbenchCommit ?? "?"}{(m.WorkbenchDirty == true ? " (dirty)" : "")}");
        log.WriteLine($"model {m.ModelDisplayName ?? m.Model} ({m.Model}) commit {m.ModelCommit ?? "?"} {m.ModelSource}; scene {m.SceneKey} ({m.SceneId}, {m.SceneSource}){(m.SceneFile != null ? ", scene.json stored" + (m.SceneNote != null ? " (" + m.SceneNote + ")" : "") : ", no scene file")}");
        var st = m.Settings;
        log.WriteLine(FormattableString.Invariant($"settings: step dt {st.StepDtS:G4} s, event frame step {st.EventFrameStepS:G4} s, approach {st.ApproachCellsPerFrame:G4} cells/frame, impact fine span {(st.ImpactFineSpanS is double ifs ? $"{ifs * 1e3:G4} ms" : "n/a")}, adaptive {(st.AdaptiveStep ? $"{st.AdaptiveFineStepS:G3} s for {st.AdaptiveFineSpanS:G3} s" : "off")}, after {st.RecordAfterEventsS:G3} s, budget {st.FrameBudget} frames / {st.MemoryBudgetBytes / (1024 * 1024)} MB, decimations {st.Decimations}"));
        foreach (var l in m.Launches) log.WriteLine($"launch: event {l.EventId} {l.Kind} '{l.Name}' at t = {l.SimTimeS:G6} s");
        log.WriteLine($"{m.FrameCount} frames, grid {m.Grid.Width}x{m.Grid.Height}, overlays {string.Join(", ", m.Overlays)}; animation {(m.HasAnimation ? "yes" : "no")}{(m.Attachments.Count > 0 ? "; " + string.Join(", ", m.Attachments) : "")}");
        for (int i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            string ev = string.Join(" ", f.Events.Select(e => $"#{e.Id}:{e.State}"));
            log.WriteLine(FormattableString.Invariant($"  [{i,4}] t {f.SimTime,12:G8} s  {f.KindLabel,-16} {ev}"));
        }
    }

    /// <summary>Parse a --frames list: "all", "harness", "ends", or comma-separated indices (negative counts from the end) and a..b ranges.</summary>
    public static int[] ParseFrames(string? spec, IReadOnlyList<TimelineFrame> frames)
    {
        int n = frames.Count;
        if (string.IsNullOrWhiteSpace(spec) || spec == "all") return Enumerable.Range(0, n).ToArray();
        var set = new SortedSet<int>();
        foreach (var raw in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw == "harness") { for (int i = 0; i < n; i++) if (frames[i].Kind != TimelineFrameKind.Step) set.Add(i); continue; }
            if (raw == "ends") { if (n > 0) { set.Add(0); set.Add(n - 1); } continue; }
            int Idx(string t) { int v = int.Parse(t, CultureInfo.InvariantCulture); return v < 0 ? n + v : v; }
            int dots = raw.IndexOf("..", StringComparison.Ordinal);
            if (dots > 0) { for (int i = Idx(raw[..dots]); i <= Idx(raw[(dots + 2)..]); i++) set.Add(i); }
            else set.Add(Idx(raw));
        }
        return set.Where(i => i >= 0 && i < n).ToArray();
    }

    /// <summary>Phase table for a package's materials (materials.json of the recorded model when it is installed, else guessed from names).</summary>
    /// <summary>
    /// <c>pack anim</c>: render a package's recording (its frames and tracks) as an animation, from its stored spec, or
    /// <c>--spec</c>, with optional overrides; same export and stills as <c>anim</c>.
    /// </summary>
    public static int Anim(ModelCatalog catalog, string path, AnimCommand.Options o, int? width, int? height, int? fps, TextWriter log)
    {
        var pkg = SimPackage.Load(path);
        log.WriteLine($"{Path.GetFileName(path)}: {pkg.Frames.Count} frames, {pkg.Tracks.Count} tracks, grid {pkg.Grid.Width}x{pkg.Grid.Height}; spec from {(o.SpecPath ?? (pkg.Animation != null ? "the package" : "defaults"))}");
        if (pkg.Frames.Count == 0) return 3;
        var spec = o.SpecPath != null ? AnimationSpec.Load(o.SpecPath) : pkg.Animation?.Clone() ?? new AnimationSpec();
        if (!string.IsNullOrWhiteSpace(o.Name)) spec.Name = o.Name;
        if (width is int w) spec.Render.Width = w;
        if (height is int h) spec.Render.Height = h;
        if (fps is int f) spec.Render.Fps = f;
        if (o.Interp != null) spec.Render.Interpolation = Enum.Parse<FrameInterpolation>(o.Interp, ignoreCase: true);
        if (o.Preset != null) spec.Preset = o.Preset.Trim().ToLowerInvariant();
        AnimCommand.ApplyCrop(spec, o.Crop, o.ZoomCloseness);
        spec.Model ??= pkg.Manifest.ModelDisplayName ?? pkg.Manifest.Model;
        spec.Scene ??= pkg.Manifest.SceneId;
        spec.Normalise();
        var (_, result) = AnimCommand.RenderOne(spec, pkg.Frames, pkg.Tracks, pkg.LaunchedEventIds, pkg.Materials, PhasesFor(pkg, catalog), o.Out, o, log);
        return result.Ok ? 0 : 4;
    }

    public static MaterialPhaseTable PhasesFor(SimPackage pkg, ModelCatalog? catalog) =>
        MaterialPhaseTable.For(pkg.Manifest.Model is { } m ? catalog?.Find(m) : null, pkg.Materials);

    /// <summary>
    /// Colour one frame's overlay into <paramref name="rgba"/> (grid width × height × 4). Game / Phase are built from
    /// Material + Pressure (or Density) + Temperature like the app does; Phase has no previous frame here, so nothing is
    /// highlighted. False when the frame lacks the data.
    /// </summary>
    public static bool RenderFrame(TimelineFrame f, OverlayKind kind, IReadOnlyList<MaterialInfo> materials, MaterialPhaseTable? phases,
        GasColourMode gas, byte[] rgba)
    {
        var g = f.Grid;
        if (CompositeViews.IsComposite(kind))
        {
            if (phases == null || !f.TryOverlay(OverlayKind.Material, out var mat) || mat.Length < g.CellCount) return false;
            var ov = f.Snapshot.Overlays;
            ov.TryGetValue(OverlayKind.Pressure, out var p);
            ov.TryGetValue(OverlayKind.Density, out var d);
            ov.TryGetValue(OverlayKind.Temperature, out var tmp);
            var dd = p == null ? d : null;
            var cur = new CellPhase[g.CellCount];
            CompositeViews.ComputePhases(phases, mat, p ?? ReadOnlySpan<float>.Empty, dd ?? ReadOnlySpan<float>.Empty, cur, tmp ?? ReadOnlySpan<float>.Empty);
            CompositeViews.Render(kind, g.Width, g.Height, mat, p ?? ReadOnlySpan<float>.Empty, dd ?? ReadOnlySpan<float>.Empty, cur,
                ReadOnlySpan<CellPhase>.Empty, materials, rgba, gas);
            return true;
        }
        if (!f.TryOverlay(kind, out var data)) return false;
        if (kind == OverlayKind.Dust && f.TryOverlay(OverlayKind.Material, out var under) && under.Length >= data.Length)
        {
            // dust is see-through: material view underneath, dust blended over it
            OverlayColorizer.Render(OverlayKind.Material, under.AsSpan(0, data.Length), materials, 0, 1, false, rgba);
            OverlayColorizer.BlendDust(data, materials, rgba);
            return true;
        }
        var (mn, mx, lg) = OverlayColorizer.DefaultRange(kind);
        OverlayColorizer.Render(kind, data, materials, mn, mx, lg, rgba);
        return true;
    }

    /// <summary>Folder / label name for an overlay, with the gas mode for the Game view (game, game-alpha, ...).</summary>
    public static string ViewName(OverlayKind kind, GasColourMode gas) =>
        kind == OverlayKind.Game && gas != GasColourMode.Heat ? "game-" + gas.ToString().ToLowerInvariant() : kind.ToString().ToLowerInvariant();

    /// <summary>One PNG per frame per overlay: DIR/&lt;overlay&gt;/f00012.png (+ frames.csv). Frames without the overlay are skipped.</summary>
    public static int ExportFrames(IReadOnlyList<TimelineFrame> frames, IReadOnlyList<MaterialInfo> materials, string outDir,
        IReadOnlyList<OverlayKind> overlays, int[]? which, int scale, TextWriter log, MaterialPhaseTable? phases = null,
        GasColourMode gas = GasColourMode.Heat)
    {
        Directory.CreateDirectory(outDir);
        which ??= Enumerable.Range(0, frames.Count).ToArray();
        int written = 0;
        var csv = new System.Text.StringBuilder("frame,sim_s,kind,event_id,events\n");
        foreach (int i in which)
        {
            var f = frames[i];
            var g = f.Grid;
            csv.Append(FormattableString.Invariant($"{i},{f.SimTime:R},{f.Kind},{f.EventId},\"{string.Join(";", f.Events.Select(e => $"{e.Id}:{e.State}"))}\"\n"));
            var rgba = new byte[g.CellCount * 4];
            foreach (var kind in overlays)
            {
                if (!RenderFrame(f, kind, materials, phases, gas, rgba)) continue;
                string dir = Path.Combine(outDir, ViewName(kind, gas));
                Directory.CreateDirectory(dir);
                PngWriter.Write(Path.Combine(dir, $"f{i:00000}.png"), OverlayColorizer.Upscale(rgba, g.Width, g.Height, scale), g.Width * Math.Max(1, scale), g.Height * Math.Max(1, scale));
                written++;
            }
        }
        File.WriteAllText(Path.Combine(outDir, "frames.csv"), csv.ToString());
        log.WriteLine($"wrote {written} PNGs for {which.Length} frames to {Path.GetFullPath(outDir)}");
        return written;
    }

    /// <summary>
    /// Contact sheet: one row per package, one column per sim time; each cell is the latest frame at or before that
    /// time (so a coarse recording visibly repeats a frame), cropped to a world-space box and labelled.
    /// </summary>
    public static int Sheet(IReadOnlyList<(string Label, string Path)> packages, double[] timesS, OverlayKind overlay,
        (double X0, double Y0, double X1, double Y1)? cropM, int cellPx, string outPath, TextWriter log,
        IReadOnlyList<GasColourMode>? gasModes = null, ModelCatalog? catalog = null)
    {
        // One row per package, or per package × gas mode for the Game view with several modes.
        var modes = overlay == OverlayKind.Game && gasModes is { Count: > 0 } ? gasModes : new[] { gasModes is { Count: > 0 } ? gasModes[0] : GasColourMode.Heat };
        var loaded = packages.Select(p => (p.Label, Pkg: SimPackage.Load(p.Path))).ToList();
        var pkgs = loaded.SelectMany(p => modes.Select(m => (Label: modes.Count > 1 || m != GasColourMode.Heat ? $"{p.Label} / gas {GasLabel(m)}" : p.Label,
            p.Pkg, Gas: m, Phases: PhasesFor(p.Pkg, catalog)))).ToList();
        if (pkgs.Count == 0 || timesS.Length == 0) throw new ArgumentException("pack sheet needs --pkg and --times");
        var g0 = pkgs[0].Pkg.Grid;
        var (x0, y0, x1, y1) = cropM ?? (g0.OriginXM, g0.OriginYM, g0.OriginXM + g0.WidthM, g0.OriginYM + g0.HeightM);
        double aspect = (y1 - y0) / (x1 - x0);
        int cw = cellPx, ch = Math.Max(8, (int)Math.Round(cellPx * aspect));
        const int pad = 6, labelH = 22, headH = 30;
        int rowLabelW = Math.Max(150, pkgs.Max(p => p.Label.Length) * 7 + 2 * pad);
        int w = rowLabelW + timesS.Length * (cw + pad) + pad, h = headH + pkgs.Count * (ch + labelH + pad) + pad;
        var canvas = new Canvas(w, h);
        canvas.Clear(new Rgb(18, 18, 24));
        canvas.Text(pad, 8, $"{overlay}   crop x {x0:0.##}..{x1:0.##} m, y {y0:0.##}..{y1:0.##} m   (each cell: latest recorded frame at or before the column time)", 1, Rgb.White);
        for (int r = 0; r < pkgs.Count; r++)
        {
            var (label, pkg, gas, phases) = pkgs[r];
            int top = headH + r * (ch + labelH + pad);
            canvas.Text(pad, top + ch / 2 - 4, label, 1, Rgb.White);
            canvas.Text(pad, top + ch / 2 + 8, $"{pkg.Frames.Count} frames", 1, new Rgb(170, 170, 190));
            var steps = Enumerable.Range(0, pkg.Frames.Count).Where(i => pkg.Frames[i].Kind == TimelineFrameKind.Step).ToArray();
            byte[] rgba = Array.Empty<byte>();
            int prevFrame = -1;
            for (int c = 0; c < timesS.Length; c++)
            {
                int left = rowLabelW + c * (cw + pad);
                int fi = steps.LastOrDefault(i => pkg.Frames[i].SimTime <= timesS[c] + 1e-12, -1);
                if (fi < 0) { canvas.Text(left, top + ch / 2, "(none)", 1, Rgb.White); continue; }
                var f = pkg.Frames[fi];
                var g = f.Grid;
                if (rgba.Length != g.CellCount * 4) rgba = new byte[g.CellCount * 4];
                if (!RenderFrame(f, overlay, pkg.Materials, phases, gas, rgba)) { canvas.Text(left, top + ch / 2, "(no overlay)", 1, Rgb.White); continue; }
                for (int py = 0; py < ch; py++)
                {
                    double wy = y1 - (py + 0.5) / ch * (y1 - y0);
                    for (int px = 0; px < cw; px++)
                    {
                        double wx = x0 + (px + 0.5) / cw * (x1 - x0);
                        var (fx, fy) = g.WorldToCell(wx, wy);
                        int ix = (int)Math.Floor(fx), iy = (int)Math.Floor(fy);
                        if ((uint)ix >= (uint)g.Width || (uint)iy >= (uint)g.Height) continue;
                        int o = (iy * g.Width + ix) * 4;
                        canvas.Set(left + px, top + py, new Rgb(rgba[o], rgba[o + 1], rgba[o + 2]));
                    }
                }
                bool repeat = fi == prevFrame;
                if (repeat) canvas.StrokeRect(left + 0.5, top + 0.5, left + cw - 0.5, top + ch - 0.5, new Rgb(255, 80, 80), 1, 2);
                prevFrame = fi;
                canvas.Text(left, top + ch + 4, FormattableString.Invariant($"{(c == 0 || r == 0 ? "" : "")}f{fi} t={f.SimTime * 1e6:0.#}us{(repeat ? " (same)" : "")}"), 1, repeat ? new Rgb(255, 120, 120) : Rgb.White);
            }
        }
        for (int c = 0; c < timesS.Length; c++)
            canvas.Text(rowLabelW + c * (cw + pad), headH - 12, FormattableString.Invariant($"<= {timesS[c] * 1e6:0.#} us"), 1, new Rgb(255, 210, 120));
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        PngEncoder.Write(outPath, canvas.Pixels, w, h, System.IO.Compression.CompressionLevel.Optimal);
        log.WriteLine($"wrote {Path.GetFullPath(outPath)} ({w}x{h}, {pkgs.Count} rows x {timesS.Length} columns)");
        return 0;
    }

    public static string GasLabel(GasColourMode m) => m switch
    {
        GasColourMode.Brightness => "material/brightness",
        GasColourMode.Alpha => "material/alpha",
        _ => "heat (pressure)",
    };

    /// <summary>Comma list of gas colour modes (heat, brightness, alpha); empty / null = none.</summary>
    public static List<GasColourMode> ParseGasModes(string? s) =>
        (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => Enum.TryParse<GasColourMode>(x, true, out var m) ? m : throw new ArgumentException($"unknown gas colour '{x}' (heat|brightness|alpha)"))
            .ToList();

    private static (int Same, List<string> Differ) CompareDirs(string a, string b)
    {
        int same = 0; var differ = new List<string>();
        foreach (var fa in Directory.GetFiles(a, "*.png", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
        {
            string rel = Path.GetRelativePath(a, fa), fb = Path.Combine(b, rel);
            if (File.Exists(fb) && File.ReadAllBytes(fa).AsSpan().SequenceEqual(File.ReadAllBytes(fb))) same++;
            else differ.Add(rel);
        }
        return (same, differ);
    }
}
