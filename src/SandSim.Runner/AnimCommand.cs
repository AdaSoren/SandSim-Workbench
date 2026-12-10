using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SandSim.Core.Harness;
using SandSim.Workbench;
using SandSim.Workbench.Animation;

namespace SandSim.Runner;

/// <summary>
/// Headless "record an event and render it as an animation": the same SimSession path as the app (launch, Play to end
/// of event with the timeline recording, optionally adaptive), then an <see cref="AnimationClip"/> from a spec (or the
/// auto preset) exported with <see cref="AnimationExporter"/>, plus a few stills.
/// </summary>
public static class AnimCommand
{
    public sealed class Options
    {
        public string Model = ModelCatalog.StubName;
        public string? Scene;
        public string? Scenario;          // take the scene and the first event from a scenario file
        public string? SpecPath;          // animation spec JSON (keys / look / output); the auto preset if absent
        public string Out = "/workspace/sand-sim-workbench-shots/anim";
        public string Name = "anim";
        public int Width = 1280, Height = 720, Fps = 30;
        public double TargetS = 12;
        public double MaxSimS = 1.0;
        public double WallCapS = 540;     // stop recording after this much wall time (the sim step itself can't be cancelled)
        public double? FineStepS = 5e-5, FineSpanS = 3e-3;
        public double FrameStepS = 1e-3;
        public int FrameBudget = 1200;
        public int MemoryMb;              // timeline memory cap override (0 = the 256 MB default)
        public double AfterS;             // keep stepping and recording this long after the event settles
        public double? Speed, TargetX, TargetY, DirDeg;
        public bool Gif;
        public double[] Stills = { 0.15, 0.4, 0.75 };
        public OverlayKind? Overlay;
        public string? Preset;            // "auto" (default), "mover", "constant"; overrides the spec file's preset
        public double? RefSpeedMs, StillSpeedMs, RampVideoS;
        public string? MoverSource;
    }

    public static int Run(ModelCatalog catalog, IReadOnlyList<WorkbenchScene> neutral, Options o, TextWriter log)
    {
        var wall = Stopwatch.StartNew();
        var entry = catalog.Find(o.Model) ?? throw new InvalidOperationException($"Unknown model '{o.Model}'.");
        Scenario? scenario = o.Scenario != null ? Scenario.Load(o.Scenario) : null;
        string scene = o.Scene ?? scenario?.Scene ?? throw new InvalidOperationException("anim needs --scene or --scenario.");
        using var s = new SimSession(catalog, neutral, RunnerHost.OfficialScenes());
        s.SwitchModel(entry, keepScene: false).Wait();
        s.LoadScene(scene).Wait();
        var snap = Fresh(s);
        log.WriteLine($"model {entry.DisplayName} [{entry.SourceLabel}], scene {snap.CurrentSceneKey} ({snap.CurrentSceneId}) grid {snap.Grid.Width}x{snap.Grid.Height} @ {snap.Grid.CellSizeM * 100:0.##} cm; {snap.Status}");
        if (snap.Model == null || snap.CurrentSceneId == null && snap.Grid.CellCount == 0)
            throw new InvalidOperationException("model or scene did not load: " + snap.Status);

        s.EventFrameStep = o.FrameStepS;
        s.Timeline.FrameBudget = o.FrameBudget;
        if (o.MemoryMb > 0) s.Timeline.MemoryBudgetBytes = (long)o.MemoryMb * 1024 * 1024;
        s.RecordAfterEventsS = o.AfterS;
        s.RecordAfterEventsStepS = 0; // the tail loop below spaces its own steps
        if (o.FineStepS is double fine && o.FineSpanS is double span)
            s.AdaptiveStep = new AdaptiveFrameStep(true, fine, span);

        EventSpec ev;
        if (scenario != null && scenario.Events.Count > 0) ev = scenario.Events[0];
        else
        {
            var p = new ProjectileSpec { Name = "slug" };
            var l = new LaserSpec(); var b = new BlastSpec();
            LauncherDefaults.Apply(p, l, b, snap.Grid, snap.IsSolid);
            ev = p;
        }
        if (ev is ProjectileSpec ps)
        {
            if (o.Speed is double sp) ps.SpeedMs = sp;
            if (o.TargetX is double tx) ps.TargetXM = tx;
            if (o.TargetY is double ty) ps.TargetYM = ty;
            if (o.DirDeg is double dd) ps.DirectionDeg = dd;
        }
        var launch = s.Launch(ev).Result;
        log.WriteLine($"launch {ev.Kind} '{ev.Name}': ok={launch.Ok} id={launch.Id} {launch.Error}");
        if (!launch.Ok) return 2;

        // Play to end of event, with a wall-clock cap: Pause stops it at the next step boundary.
        var play = s.PlayToEndOfEvent(o.MaxSimS);
        while (!play.IsCompleted)
        {
            if (wall.Elapsed.TotalSeconds > o.WallCapS) { s.Playing = false; log.WriteLine("wall-clock cap reached: pausing"); break; }
            System.Threading.Thread.Sleep(200);
        }
        var r = play.Result;
        snap = Fresh(s);
        if (o.AfterS > 0 && !snap.AnyEventActive)
        {
            // Settling after the event: steps that grow with the time since it ended (frames even in log time).
            double tEnd = snap.SimTime, until = tEnd + o.AfterS;
            int steps = 0;
            while (s.Snapshot.SimTime < until - 1e-9 && wall.Elapsed.TotalSeconds < o.WallCapS)
            {
                double t = s.Snapshot.SimTime;
                double dt = Math.Min(until - t, Math.Clamp(0.12 * (t - tEnd), o.FrameStepS, 0.02));
                if (!s.Step(dt).Result) { log.WriteLine("step failed during the tail"); break; }
                snap = Fresh(s);
                steps++;
            }
            log.WriteLine($"recorded {snap.SimTime - tEnd:G4} s after the event in {steps} steps ({wall.Elapsed.TotalSeconds:F0} s wall so far)");
        }
        var frames = s.Timeline.Published;
        log.WriteLine($"play-to-end: {r.Outcome} after {r.SimElapsedS:G4} s sim, {r.WallS:F1} s wall; {frames.Length} frames recorded ({s.Timeline.BytesUsed / (1024.0 * 1024.0):F0} MB, {s.Timeline.Decimations} decimations)");
        if (frames.Length == 0) return 3;

        var spec = o.SpecPath != null ? AnimationSpec.Load(o.SpecPath) : new AnimationSpec();
        if (o.SpecPath == null)
        {
            spec.Name = o.Name;
            spec.Render.Width = o.Width; spec.Render.Height = o.Height; spec.Render.Fps = o.Fps;
            spec.Auto.TargetDurationS = o.TargetS;
            spec.Mover.TargetDurationS = o.TargetS;
            spec.Output.Gif = o.Gif;
            if (o.Overlay is OverlayKind ov) spec.Render.Overlay = ov;
        }
        spec.Model = entry.DisplayName + (entry.SourceLabel != null ? $" [{entry.SourceLabel}]" : "");
        spec.Scene = snap.CurrentSceneId;
        spec.Output.Folder = o.Out;
        if (o.AfterS > 0 && o.SpecPath == null) spec.TailS = o.AfterS + 1e-9; // include the recorded settling
        if (o.Preset != null) spec.Preset = o.Preset.Trim().ToLowerInvariant();
        if (o.RefSpeedMs is double rs) spec.Mover.ReferenceSpeedMs = rs;
        if (o.StillSpeedMs is double st) spec.Mover.StillSpeedMs = st;
        if (o.RampVideoS is double rp) spec.Mover.RampVideoS = rp;
        if (o.MoverSource != null) spec.Mover.Source = o.MoverSource;
        spec.Normalise();
        var tracks = s.Tracks;
        var launched = s.LaunchedEventIds;
        if (spec.Preset == "auto")
        {
            var probe = new AnimationClip(spec, frames, tracks, launched);
            var (keys, fast) = spec.Auto.TargetDurationS > 0
                ? AnimationPresets.SolveFast(probe.SlowMoments, probe.StartSimS, probe.EndSimS, spec.Auto, spec.Easing)
                : (AnimationPresets.Auto(probe.SlowMoments, probe.StartSimS, probe.EndSimS, spec.Auto, spec.Easing), spec.Auto.FastRate);
            spec.Keys = keys;
            log.WriteLine($"auto preset: slow {TimeCurve.FormatRate(spec.Auto.SlowRate)}, fast {TimeCurve.FormatRate(fast)}; {keys.Count} keys");
        }
        else if (spec.Preset == "mover")
        {
            var probe = new AnimationClip(spec, frames, tracks, launched);
            var mw = Stopwatch.StartNew();
            var mv = FastestMover.ForClip(probe);
            spec.Keys = mv.Keys;
            log.WriteLine($"fastest-mover preset: speed from {mv.Track.Note}; fastest {mv.Track.MaxSpeedMs:0.#} m/s over {mv.Track.Samples.Count} frames; " +
                          $"reference {mv.ReferenceSpeedMs:0.#} m/s, still {mv.StillSpeedMs:0.###} m/s{(spec.Mover.StillSpeedMs > 0 ? "" : " (auto)")}; slow {TimeCurve.FormatRate(spec.Mover.SlowRate)}, fast {TimeCurve.FormatRate(mv.FastRate)}; " +
                          $"{mv.Keys.Count} keys ({mw.Elapsed.TotalSeconds:F1} s)");
            // The measured speeds and resulting rates, for checking.
            Directory.CreateDirectory(o.Out);
            var csv = new StringBuilder("sim_s,speed_ms,rate\n");
            var c = spec.BuildCurve(probe.StartSimS, probe.EndSimS);
            foreach (var smp in mv.Track.Samples)
                csv.Append(FormattableString.Invariant($"{smp.SimTimeS:R},{smp.SpeedMs:G6},{c.RateAt(smp.SimTimeS):G6}\n"));
            File.WriteAllText(Path.Combine(o.Out, "mover-speed.csv"), csv.ToString());
        }
        var clip = new AnimationClip(spec, frames, tracks, launched);
        log.WriteLine($"{clip.Moments.Count} events in the clip; slow motion for event(s) {string.Join(", ", clip.SlowMoments.Select(m => m.EventId))}");
        foreach (var m in clip.Moments.Take(8))
            log.WriteLine($"  {m.Label}: launch {TimeCurve.FormatSimTime(m.LaunchS)}, start {TimeCurve.FormatSimTime(m.StartS)}, end {TimeCurve.FormatSimTime(m.EndS)}");
        log.WriteLine($"clip {TimeCurve.FormatSimTime(clip.StartSimS)} → {TimeCurve.FormatSimTime(clip.EndSimS)}: {clip.FramesInRange} recorded frames, {clip.Curve.DurationS:0.00} s of video at {spec.Render.Fps} fps, crop {clip.CropRect()}");

        var phases = MaterialPhaseTable.For(entry, snap.Materials);
        var progress = new ExportProgress();
        var result = AnimationExporter.Run(clip, snap.Materials, phases, o.Out, progress);
        log.WriteLine("export: " + result);

        // Stills at fractions of the clip, full resolution.
        var renderer = new AnimationRenderer(clip, snap.Materials, phases);
        var canvas = new Canvas(spec.Render.Width, spec.Render.Height);
        for (int i = 0; i < o.Stills.Length; i++)
        {
            double v = Math.Clamp(o.Stills[i], 0, 1) * clip.Curve.DurationS;
            renderer.Render(v, canvas);
            var info = renderer.Info(v);
            string path = Path.Combine(o.Out, $"still-{i + 1}.png");
            PngEncoder.Write(path, canvas.Pixels, canvas.Width, canvas.Height, System.IO.Compression.CompressionLevel.Optimal);
            log.WriteLine($"still {path}: video {v:0.00} s, sim {TimeCurve.FormatSimTime(info.SimTimeS)}, rate {TimeCurve.FormatRate(info.Holding ? 0 : info.Rate)}");
        }
        log.WriteLine($"total wall {wall.Elapsed.TotalSeconds:F0} s");
        return result.Ok ? 0 : 4;
    }

    private static SimSnapshot Fresh(SimSession s)
    {
        long v = s.Snapshot.Version;
        s.RequestPublish();
        var until = DateTime.UtcNow.AddSeconds(60);
        while (s.Snapshot.Version == v && DateTime.UtcNow < until) System.Threading.Thread.Sleep(5);
        while ((s.PendingRequests > 0 || s.Busy != null) && DateTime.UtcNow < until) System.Threading.Thread.Sleep(5);
        return s.Snapshot;
    }
}
