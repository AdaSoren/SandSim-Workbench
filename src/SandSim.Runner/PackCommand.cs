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

        foreach (var ev in events)
        {
            double now = s.Snapshot.SimTime;
            if (ev.AtTimeS > now + 1e-12) s.Step(ev.AtTimeS - now).Wait();
            var launch = s.Launch(ev).Result;
            log.WriteLine($"launch {ev.Kind} '{ev.Name}' at t = {s.Snapshot.SimTime:G6} s: ok={launch.Ok} id={launch.Id} {launch.Error}");
            if (!launch.Ok) return 2;
        }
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

    public static int Info(string path, TextWriter log)
    {
        var pkg = SimPackage.Load(path);
        log.WriteLine($"{Path.GetFullPath(path)}: {new FileInfo(path).Length / (1024.0 * 1024.0):F2} MB");
        PrintInfo(pkg.Manifest, pkg.Frames, log);
        if (pkg.Animation is { } a) log.WriteLine($"animation: '{a.Name}' preset {a.Preset}, {a.Keys.Count} keys, {a.Render.Width}x{a.Render.Height} @ {a.Render.Fps} fps");
        return 0;
    }

    private static void PrintInfo(PackageManifest m, IReadOnlyList<TimelineFrame> frames, TextWriter log)
    {
        log.WriteLine($"format {m.Format}, saved {m.SavedUtc:yyyy-MM-dd HH:mm:ss} UTC, workbench {m.WorkbenchCommit ?? "?"}{(m.WorkbenchDirty == true ? " (dirty)" : "")}");
        log.WriteLine($"model {m.ModelDisplayName ?? m.Model} ({m.Model}) commit {m.ModelCommit ?? "?"} {m.ModelSource}; scene {m.SceneKey} ({m.SceneId}, {m.SceneSource}){(m.SceneFile != null ? ", scene.json stored" + (m.SceneNote != null ? " (" + m.SceneNote + ")" : "") : ", no scene file")}");
        var st = m.Settings;
        log.WriteLine(FormattableString.Invariant($"settings: step dt {st.StepDtS:G4} s, event frame step {st.EventFrameStepS:G4} s, approach {st.ApproachCellsPerFrame:G4} cells/frame, adaptive {(st.AdaptiveStep ? $"{st.AdaptiveFineStepS:G3} s for {st.AdaptiveFineSpanS:G3} s" : "off")}, after {st.RecordAfterEventsS:G3} s, budget {st.FrameBudget} frames / {st.MemoryBudgetBytes / (1024 * 1024)} MB, decimations {st.Decimations}"));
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

    /// <summary>One PNG per frame per overlay: DIR/&lt;overlay&gt;/f00012.png (+ frames.csv). Frames without the overlay are skipped.</summary>
    public static int ExportFrames(IReadOnlyList<TimelineFrame> frames, IReadOnlyList<MaterialInfo> materials, string outDir,
        IReadOnlyList<OverlayKind> overlays, int[]? which, int scale, TextWriter log)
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
                if (!f.TryOverlay(kind, out var data)) continue;
                var (mn, mx, lg) = OverlayColorizer.DefaultRange(kind);
                OverlayColorizer.Render(kind, data, materials, mn, mx, lg, rgba);
                string dir = Path.Combine(outDir, kind.ToString().ToLowerInvariant());
                Directory.CreateDirectory(dir);
                PngWriter.Write(Path.Combine(dir, $"f{i:00000}.png"), OverlayColorizer.Upscale(rgba, g.Width, g.Height, scale), g.Width * Math.Max(1, scale), g.Height * Math.Max(1, scale));
                written++;
            }
        }
        File.WriteAllText(Path.Combine(outDir, "frames.csv"), csv.ToString());
        log.WriteLine($"wrote {written} PNGs for {which.Length} frames to {Path.GetFullPath(outDir)}");
        return written;
    }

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
