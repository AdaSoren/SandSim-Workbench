using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SandSim.Core.Harness;
using SandSim.Workbench;

namespace SandSim.Runner;

/// <summary>
/// Headless "scene at rest" check: load a scene, step it with no events, and log how much gas stays where, how many
/// solid cells moved, step wall time and process memory. Used for the planet-city variants (docs/planet-city-variants.md)
/// to measure atmosphere drain, dome and cavern hold.
/// </summary>
public static class Hold
{
    public sealed class Region
    {
        public string Name = "";
        public double X0, Y0, X1, Y1; // metres, scene coordinates (y up)
    }

    public sealed class Options
    {
        public string Model = "claude-v2-gas-leftovers";
        public string Scene = "";
        public double Seconds = 1;      // sim time to run
        public double? Dt;               // default: the model's suggested dt
        public double ReportEveryS = 0.25;
        public string? PngDir;           // material / pressure / game PNGs at load and at the end
        public Region? Crop;             // also save a cropped close-up (metres)
        public int CropScale = 2;
        public List<Region> Regions = new();
        public double WallCapS = 0;      // stop early after this much wall time (0 = no cap)
        public List<string> Metrics = new(); // model metric keys (ReadMetrics) to add to each report row
    }

    /// <summary>Gas cells (not a material that was solid or liquid at load, pressure above 0), air mass (kg per metre of depth, ideal gas p / (R T), R of air) and pressure range in a region.</summary>
    readonly record struct GasStat(int Cells, double MassKg, double MeanPa, double MinPa, double MaxPa);

    const double RAir = 287.05;

    public static string Run(ModelCatalog catalog, IReadOnlyList<WorkbenchScene> neutral, Options o, Action<string>? live = null)
    {
        var sb = new StringBuilder();
        void Say(string s) { sb.AppendLine(s); live?.Invoke(s); }
        var entry = catalog.Find(o.Model) ?? throw new InvalidOperationException("no model " + o.Model);
        long rss0 = Rss();
        var sw = Stopwatch.StartNew();
        using var m = catalog.Load(entry);
        var sim = m.Harness;
        var report = RunnerHost.LoadScene(sim, entry, neutral, o.Scene);
        double loadS = sw.Elapsed.TotalSeconds;
        var g = sim.Grid;
        int n = g.CellCount;
        double cell = g.CellSizeM;
        GC.Collect();
        long rssLoad = Rss();
        double dt = o.Dt ?? (sim.SuggestedDt > 0 ? sim.SuggestedDt : 1e-3);
        var phases = MaterialPhaseTable.For(entry, sim.Materials);
        Say($"== hold {entry.Name} / {o.Scene}: grid {g.Width}x{g.Height} ({n:N0} cells) @ {cell * 100:0.##} cm, dt {dt:G4} s, "
            + $"load {loadS:F1} s, RSS {Mb(rss0)} -> {Mb(rssLoad)} MB after load (GC heap {Mb(GC.GetTotalMemory(false))} MB)"
            + (entry.HasSimOptions ? $", gas options: {m.Options.ActiveLabel}" : ""));
        var spec = RunnerHost.OfficialScenes().FirstOrDefault(s => s.Id == sim.CurrentSceneId || s.Id == o.Scene);
        if (spec?.Boundary != null) Say($"   boundary: {spec.Boundary} ({(sim.SupportsAmbientBoundary ? "supported by this model" : "not supported: vacuum edges")})");
        if (report != null && report.Warnings.Count > 0) Say("   load warnings: " + string.Join("; ", report.Warnings));

        float[] Read(OverlayKind k, float[] buf)
        {
            if (!sim.SupportedOverlays.Contains(k) || !sim.ReadOverlay(k, buf)) Array.Fill(buf, float.NaN);
            return buf;
        }
        var mat = new float[n]; var pr = new float[n]; var tk = new float[n]; var de = new float[n];
        var ph = new CellPhase[n];
        void ReadAll()
        {
            Read(OverlayKind.Material, mat); Read(OverlayKind.Pressure, pr); Read(OverlayKind.Temperature, tk);
            if (!sim.SupportedOverlays.Contains(OverlayKind.Pressure)) Read(OverlayKind.Density, de); else Array.Fill(de, float.NaN);
            CompositeViews.ComputePhases(phases, mat, pr, de, ph, phases.UsesTemperature ? tk : default);
        }

        var all = new Region { Name = "all", X0 = g.OriginXM, Y0 = g.OriginYM, X1 = g.OriginXM + g.Width * cell, Y1 = g.OriginYM + g.Height * cell };
        var regions = new List<Region> { all };
        regions.AddRange(o.Regions);
        HashSet<int>? condensedIds = null;
        bool IsCondensed(int i) => float.IsFinite(mat[i]) && mat[i] > 0 && condensedIds!.Contains((int)mat[i]);
        GasStat Stat(Region r)
        {
            int x0 = Math.Clamp((int)Math.Floor((r.X0 - g.OriginXM) / cell), 0, g.Width), x1 = Math.Clamp((int)Math.Ceiling((r.X1 - g.OriginXM) / cell), 0, g.Width);
            // Grid row 0 is the top of the scene (y up in metres, rows down).
            int y0 = Math.Clamp(g.Height - (int)Math.Ceiling((r.Y1 - g.OriginYM) / cell), 0, g.Height), y1 = Math.Clamp(g.Height - (int)Math.Floor((r.Y0 - g.OriginYM) / cell), 0, g.Height);
            int c = 0; double mass = 0, psum = 0, pmin = double.MaxValue, pmax = 0;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int i = y * g.Width + x;
                    // Gas = not a condensed material from load, with pressure. Not the phase table: v2 models report gas
                    // species as material ids, and air that cools below its melting point while expanding into vacuum
                    // would read as solid there.
                    if (IsCondensed(i)) continue;
                    double p = pr[i];
                    if (!double.IsFinite(p) || p <= 0) continue;
                    double t = double.IsFinite(tk[i]) && tk[i] > 1 ? tk[i] : 293;
                    c++; psum += p; mass += p / (RAir * t) * cell * cell;
                    pmin = Math.Min(pmin, p); pmax = Math.Max(pmax, p);
                }
            return new GasStat(c, mass, c > 0 ? psum / c : 0, c > 0 ? pmin : 0, pmax);
        }

        ReadAll();
        var mat0 = (float[])mat.Clone();
        // Material ids that are solid or liquid at load (rock, steel, water, ...).
        var condensed = new HashSet<int>();
        for (int i = 0; i < n; i++)
            if (ph[i] is CellPhase.Solid or CellPhase.Liquid && float.IsFinite(mat[i]) && mat[i] > 0) condensed.Add((int)mat[i]);
        condensedIds = condensed;
        int solid0 = 0; for (int i = 0; i < n; i++) if (IsCondensed(i)) solid0++;
        var stat0 = regions.Select(Stat).ToArray();
        if (o.PngDir != null) Pngs(o, entry, sim, g, mat, pr, de, ph, "load");
        string Row(double wallPerStep, int steps)
        {
            var parts = new List<string>();
            for (int k = 0; k < regions.Count; k++)
            {
                var s = Stat(regions[k]);
                double keep = stat0[k].MassKg > 0 ? s.MassKg / stat0[k].MassKg : double.NaN;
                parts.Add($"{regions[k].Name}: {s.Cells:N0} gas cells, {s.MassKg:G4} kg/m ({keep:P1}), p {s.MinPa:G3}..{s.MaxPa:G3} mean {s.MeanPa:G4} Pa");
            }
            int moved = 0, solid = 0;
            for (int i = 0; i < n; i++)
            {
                bool now = IsCondensed(i);
                if (now) solid++;
                bool was = float.IsFinite(mat0[i]) && mat0[i] > 0 && condensedIds!.Contains((int)mat0[i]);
                if (was != now || (was && mat[i] != mat0[i])) moved++;
            }
            return $"t={sim.SimTime:F3} s steps {steps} wall/step {wallPerStep * 1000:F0} ms RSS {Mb(Rss())} MB peak {Mb(Process.GetCurrentProcess().PeakWorkingSet64)} MB; "
                 + $"solid+liquid {solid:N0} (load {solid0:N0}), condensed cells changed {moved:N0}; audit mass {sim.ReadAudit().MassKg:G9} kg; " + string.Join("; ", parts)
                 + MetricText();
        }
        string MetricText()
        {
            if (o.Metrics.Count == 0) return "";
            var md = new Dictionary<string, double>();
            sim.ReadMetrics(md);
            return "; metrics " + string.Join(", ", o.Metrics.Select(k => $"{k} {(md.TryGetValue(k, out double v) ? v.ToString("G6", CultureInfo.InvariantCulture) : "n/a")}"));
        }
        Say("   " + Row(0, 0));

        int stepsDone = 0; double nextReport = o.ReportEveryS; var wall = Stopwatch.StartNew(); double windowWall = 0; int windowSteps = 0;
        double totalStepWall = 0, maxStep = 0;
        string status = "ok";
        while (sim.SimTime < o.Seconds - 1e-9)
        {
            var t0 = wall.Elapsed.TotalSeconds;
            var r = sim.Step(dt);
            double w = wall.Elapsed.TotalSeconds - t0;
            if (r.Status != StepStatus.Ok) { status = $"step {stepsDone} returned {r.Status}"; break; }
            stepsDone++; windowSteps++; windowWall += w; totalStepWall += w; maxStep = Math.Max(maxStep, w);
            bool cap = o.WallCapS > 0 && wall.Elapsed.TotalSeconds > o.WallCapS;
            if (sim.SimTime >= nextReport - 1e-9 || sim.SimTime >= o.Seconds - 1e-9 || cap)
            {
                ReadAll();
                Say("   " + Row(windowWall / Math.Max(1, windowSteps), stepsDone));
                windowWall = 0; windowSteps = 0;
                while (nextReport <= sim.SimTime + 1e-9) nextReport += o.ReportEveryS;
            }
            if (cap) { status = $"wall cap {o.WallCapS:F0} s reached"; break; }
        }
        ReadAll();
        if (o.PngDir != null) Pngs(o, entry, sim, g, mat, pr, de, ph, $"t{sim.SimTime:F2}s");
        var a = sim.ReadAudit();
        long heapBefore = GC.GetTotalMemory(false), rssBefore = Rss();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Say($"   memory: GC heap {Mb(heapBefore)} MB, {Mb(GC.GetTotalMemory(false))} MB live after a full collect; RSS {Mb(rssBefore)} -> {Mb(Rss())} MB");
        Say($"   done: {status}; {stepsDone} steps to t={sim.SimTime:F3} s in {totalStepWall:F1} s step wall (mean {totalStepWall / Math.Max(1, stepsDone) * 1000:F0} ms, max {maxStep * 1000:F0} ms); "
            + $"peak RSS {Mb(Process.GetCurrentProcess().PeakWorkingSet64)} MB; audit mass {a.MassKg:G8} kg");
        return sb.ToString();
    }

    static void Pngs(Options o, ModelEntry entry, ISimHarness sim, GridInfo g, float[] mat, float[] pr, float[] de, CellPhase[] ph, string when)
    {
        Directory.CreateDirectory(o.PngDir!);
        int w = g.Width, h = g.Height, n = w * h;
        string tag = $"{o.Scene.Replace(':', '-').Replace('/', '-')}_{entry.Name}_{when}";
        var rgba = new byte[n * 4];
        void Save(string name)
        {
            // Grid row 0 is the top of the scene, like a PNG.
            PngWriter.Write(Path.Combine(o.PngDir!, $"{tag}_{name}.png"), rgba, w, h);
            if (o.Crop is Region c)
            {
                int x0 = Math.Clamp((int)((c.X0 - g.OriginXM) / g.CellSizeM), 0, w - 1), x1 = Math.Clamp((int)((c.X1 - g.OriginXM) / g.CellSizeM), x0 + 1, w);
                int y0 = Math.Clamp(h - (int)((c.Y1 - g.OriginYM) / g.CellSizeM), 0, h - 1), y1 = Math.Clamp(h - (int)((c.Y0 - g.OriginYM) / g.CellSizeM), y0 + 1, h);
                int cw = x1 - x0, ch = y1 - y0;
                var crop = new byte[cw * ch * 4];
                for (int y = 0; y < ch; y++)
                    Array.Copy(rgba, ((y0 + y) * w + x0) * 4, crop, y * cw * 4, cw * 4);
                var up = OverlayColorizer.Upscale(crop, cw, ch, o.CropScale);
                PngWriter.Write(Path.Combine(o.PngDir!, $"{tag}_{name}_crop.png"), up, cw * o.CropScale, ch * o.CropScale);
            }
        }
        OverlayColorizer.Render(OverlayKind.Material, mat, sim.Materials, 0, 1, false, rgba);
        Save("material");
        var (pmin, pmax, plog) = OverlayColorizer.DefaultRange(OverlayKind.Pressure);
        OverlayColorizer.Render(OverlayKind.Pressure, pr, sim.Materials, pmin, pmax, plog, rgba);
        Save("pressure");
        CompositeViews.Render(OverlayKind.Game, w, h, mat, pr, de, ph, ReadOnlySpan<CellPhase>.Empty, sim.Materials, rgba);
        Save("game");
    }

    static long Rss() { var p = Process.GetCurrentProcess(); p.Refresh(); return p.WorkingSet64; }
    static long Mb(long bytes) => bytes / (1024 * 1024);

    /// <summary>Parse "name=x0,y0,x1,y1" (metres).</summary>
    public static Region ParseRegion(string s)
    {
        string name = "crop", rest = s;
        int eq = s.IndexOf('=');
        if (eq > 0) { name = s[..eq]; rest = s[(eq + 1)..]; }
        var v = rest.Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        if (v.Length != 4) throw new ArgumentException($"region '{s}': want name=x0,y0,x1,y1 in metres");
        return new Region { Name = name, X0 = Math.Min(v[0], v[2]), Y0 = Math.Min(v[1], v[3]), X1 = Math.Max(v[0], v[2]), Y1 = Math.Max(v[1], v[3]) };
    }
}
