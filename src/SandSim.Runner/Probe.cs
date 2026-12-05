using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SandSim.Core.Harness;
using SandSim.Workbench;

namespace SandSim.Runner;

/// <summary>
/// Headless projectile probe through <see cref="SimSession"/>, the same path the UI uses:
/// load scene, launcher defaults from the snapshot, Launch, then Step (the Step button) or Play to end.
/// Logs event states, sim time and how the material overlay changes per step.
/// </summary>
public static class Probe
{
    public sealed class Options
    {
        public string Model = "grok-build";
        public string Scene = "bullet-plate";
        public string Shape = "default"; // default | circle | rect
        public double? Size;              // circle radius or rect length (m)
        public double? Width;             // rect width (m)
        public double Speed = 300;
        public double? DistFraction;      // fraction of the start-distance slider max
        public int Steps = 40;
        public bool PlayToEnd;
        public string? Png;
        public int Repeat = 1;
        public double? FrameStep;
        public double? DirDeg, TargetX, TargetY;
        public bool ThenPlay;
        public int After;
    }

    public static string Run(ModelCatalog catalog, IReadOnlyList<WorkbenchScene> neutral, Options o)
    {
        var sb = new StringBuilder();
        var entry = catalog.Find(o.Model) ?? throw new InvalidOperationException("no model " + o.Model);
        using var s = new SimSession(catalog, neutral);
        s.SwitchModel(entry, keepScene: false).Wait();
        for (int rep = 0; rep < o.Repeat; rep++)
        {
            s.LoadScene(o.Scene).Wait();
            s.Step(0, 0).Wait();
            if (o.FrameStep is double fs) s.EventFrameStep = fs;
            var snap = WaitFresh(s);
            var g = snap.Grid;
            var p = new ProjectileSpec { Name = "probe" };
            var l = new LaserSpec(); var b = new BlastSpec();
            if (o.Shape == "rect") { p.Shape = ProjectileShape.Rectangle; p.LengthM = o.Size ?? 0.3; p.WidthM = o.Width ?? 0.1; }
            else if (o.Shape == "circle") { p.Shape = ProjectileShape.Circle; p.RadiusM = o.Size ?? 0.05; }
            LauncherDefaults.Apply(p, l, b, g, snap.IsSolid);
            p.SpeedMs = o.Speed;
            if (o.DirDeg is double dd) p.DirectionDeg = dd;
            if (o.TargetX is double tx0) p.TargetXM = tx0;
            if (o.TargetY is double ty0) p.TargetYM = ty0;
            double max = EventGeometry.MaxDistanceBeforeTargetInside(p, g);
            if (o.DistFraction is double f) p.StartDistanceM = Math.Clamp(f * max, 0, max);
            var (sx, sy) = EventGeometry.ProjectileStart(p);
            sb.AppendLine($"== {o.Model} / {o.Scene} rep {rep}: grid {g.Width}x{g.Height} @ {g.CellSizeM * 100:0.##} cm; {p.Shape} r={p.RadiusM:G3} L={p.LengthM:G3} W={p.WidthM:G3} {p.Material} {p.SpeedMs} m/s; target ({p.TargetXM:G4},{p.TargetYM:G4}) dist {p.StartDistanceM:G4} (slider max {max:G4}) start ({sx:G4},{sy:G4}); StepDt {s.StepDt:G4} EventFrameStep {s.EventFrameStep:G4}");
            var before = (float[])snap.MaterialField.Clone();
            var launch = s.Launch(p).Result;
            sb.AppendLine($"   launch ok={launch.Ok} id={launch.Id} err={launch.Error}");
            if (!launch.Ok) continue;
            var frames = new List<(double T, float[] Mat)>();
            snap = WaitFresh(s);
            Log(sb, snap, before, "launch");
            frames.Add((snap.SimTime, (float[])snap.MaterialField.Clone()));
            if (o.PlayToEnd)
            {
                var r = s.PlayToEndOfEvent(2.0).Result;
                snap = WaitFresh(s);
                Log(sb, snap, before, $"play-to-end {r.Outcome} {r.SimElapsedS:G4}s wall {r.WallS:F1}s");
                sb.AppendLine("      peek: " + s.Invoke("peek", Peek).Result);
                frames.Add((snap.SimTime, (float[])snap.MaterialField.Clone()));
            }
            else
            {
                for (int i = 0; i < o.Steps; i++)
                {
                    s.Step(s.StepDt).Wait();
                    snap = WaitFresh(s);
                    Log(sb, snap, before, $"step {i + 1}");
                    if (Environment.GetEnvironmentVariable("PROBE_PEEK") == "1") sb.AppendLine("      peek: " + s.Invoke("peek", Peek).Result);
                    if (Environment.GetEnvironmentVariable("PROBE_VEL") == "1")
                    {
                        var m = snap.MaterialField; var bf = before;
                        sb.AppendLine("      vel: " + s.Invoke("vel", h =>
                        {
                            double vx = 0, mx = double.MinValue; int n = 0, ev = 0;
                            for (int i = 0; i < m.Length; i++)
                            {
                                if (m[i] == 0 || m[i] == bf[i] && bf[i] != 0) continue;
                                var c = h!.InspectCell(i % g.Width, i / g.Width);
                                vx += c.VelocityXMs; mx = Math.Max(mx, c.VelocityXMs); n++; if (c.EventId != 0) ev++;
                            }
                            return n == 0 ? "-" : $"new cells {n}: mean vx {vx / n:G4} max {mx:G4} m/s, {ev} owned by an event";
                        }).Result);
                    }
                    frames.Add((snap.SimTime, (float[])snap.MaterialField.Clone()));
                    if (!snap.AnyEventActive && i > 2) break;
                }
            }
            if (o.ThenPlay && snap.AnyEventActive)
            {
                var r2 = s.PlayToEndOfEvent(2.0).Result;
                snap = WaitFresh(s);
                Log(sb, snap, before, $"then play-to-end {r2.Outcome} {r2.SimElapsedS:G4}s wall {r2.WallS:F1}s");
                frames.Add((snap.SimTime, (float[])snap.MaterialField.Clone()));
            }
            for (int a = 0; a < o.After; a++)
            {
                s.Step(s.StepDt).Wait();
                snap = WaitFresh(s);
                if (a == o.After - 1) { Log(sb, snap, before, $"after {o.After} steps"); frames.Add((snap.SimTime, (float[])snap.MaterialField.Clone())); }
            }
            var tl = s.Timeline.Published;
            sb.AppendLine($"   timeline frames {tl.Length}: " + string.Join(" ", tl.Take(12).Select(fr => fr.SimTime.ToString("G4", CultureInfo.InvariantCulture))) + (tl.Length > 12 ? " ..." : ""));
            var tracks = s.Tracks;
            foreach (var tr in tracks)
                sb.AppendLine($"   track #{tr.EventId}: start ({tr.StartXM:G4},{tr.StartYM:G4}) v ({tr.VxMs:G4},{tr.VyMs:G4}) contact after {tr.ContactAfterS * 1000:G4} ms, exits after {tr.ExitAfterS * 1000:G4} ms, step cap {tr.StepCap(tr.LaunchTimeS) * 1000:G3} ms");
            if (o.Png != null && rep == 0) WriteStrip(o.Png, g, snap.Materials, frames, before, tracks);
        }
        return sb.ToString();
    }

    /// <summary>Diagnostic only (PROBE_PEEK=1): read model-internal projectile state by reflection. Never used by the UI.</summary>
    static string Peek(ISimHarness? h)
    {
        if (h == null) return "";
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        object? Get(object? o, string name) => o == null ? null : (object?)o.GetType().GetField(name, F)?.GetValue(o) ?? o.GetType().GetProperty(name, F)?.GetValue(o);
        var sim = Get(h, "_sim");
        var frames = Get(sim, "Frames") as System.Collections.IEnumerable;
        if (frames == null) return "(no _sim.Frames)";
        var parts = new List<string>();
        foreach (var f in frames)
        {
            if (Get(f, "Projectiles") is not System.Collections.IEnumerable ps) continue;
            foreach (var pr in ps)
                parts.Add($"f{Get(f, "Id")}:{Get(f, "Status")} p({Get(pr, "X"):G4},{Get(pr, "Y"):G4}) v({Get(pr, "Vx"):G4},{Get(pr, "Vy"):G4}) {Get(pr, "State")} contacts={Get(pr, "Contacts")} offs={(Get(pr, "Offsets") as System.Collections.ICollection)?.Count} m={Get(pr, "MassKg"):G4}");
        }
        return string.Join(" | ", parts);
    }

    static SimSnapshot WaitFresh(SimSession s)
    {
        long v = s.Snapshot.Version;
        s.RequestPublish();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (s.Snapshot.Version == v && DateTime.UtcNow < until) System.Threading.Thread.Sleep(2);
        while (s.PendingRequests > 0 || s.Busy != null) System.Threading.Thread.Sleep(2);
        return s.Snapshot;
    }

    static void Log(StringBuilder sb, SimSnapshot snap, float[] before, string label)
    {
        int changed = 0, added = 0, removed = 0; double cx = 0, cy = 0; int minX = int.MaxValue, maxX = -1;
        var g = snap.Grid; var m = snap.MaterialField;
        for (int i = 0; i < Math.Min(m.Length, before.Length); i++)
        {
            if (m[i] == before[i]) continue;
            changed++;
            if (before[i] == 0) added++; else if (m[i] == 0) removed++;
            int x = i % g.Width, y = i / g.Width; cx += x; cy += y; minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
        }
        string ev = string.Join(",", snap.Events.Select(e => $"{e.Id}:{e.Kind}:{e.State}"));
        string where = changed > 0 ? $"centroid ({cx / changed:F1},{cy / changed:F1}) x {minX}..{maxX}" : "";
        string[] keys = { "bonds_intact", "bonds", "rigid_bodies", "shards", "shard_ke_j", "refined_windows" };
        string met = string.Join(" ", keys.Where(k => snap.Metrics.ContainsKey(k)).Select(k => $"{k}={snap.Metrics[k]:G4}"));
        sb.AppendLine($"   {label,-14} t={snap.SimTime * 1000:F3} ms  events[{ev}]  changed {changed} (+{added} -{removed}) {where}  rects {snap.Rects.Count(r => r.Kind == DebugRectKind.EventFrame)}ev/{snap.Rects.Count(r => r.Kind == DebugRectKind.RefinedWindow)}ref  {met}");
    }

    static void WriteStrip(string path, GridInfo g, IReadOnlyList<MaterialInfo> mats, List<(double T, float[] Mat)> frames, float[] before, ProjectileTrack[] tracks)
    {
        var pick = frames.Count <= 7 ? frames : Enumerable.Range(0, 7).Select(i => frames[i * (frames.Count - 1) / 6]).ToList();
        int gw = g.Width, gh = g.Height;
        var col = mats.ToDictionary(m => m.Id, m => m.ColorRgba);
        // Region of interest: every changed cell and every predicted outline, plus a margin.
        int x0 = gw, y0 = gh, x1 = -1, y1 = -1;
        void Grow(int x, int y) { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        var outlines = new List<(int Frame, HashSet<(int, int)> Cells, bool InFlight)>();
        for (int k = 0; k < pick.Count; k++)
        {
            for (int i = 0; i < pick[k].Mat.Length; i++) if (pick[k].Mat[i] != before[i]) Grow(i % gw, i / gw);
            foreach (var tr in tracks)
            {
                if (pick[k].T < tr.LaunchTimeS - 1e-12) continue;
                var (_, _, inFlight) = tr.PoseAt(pick[k].T);
                if (!inFlight && !tr.HitsSomething) continue;
                var cells = new List<(int X, int Y)>();
                EventGeometry.CellsInPolygon(tr.OutlineAt(pick[k].T), g, cells);
                foreach (var c in cells) Grow(c.X, c.Y);
                outlines.Add((k, new HashSet<(int, int)>(cells), inFlight));
            }
        }
        if (x1 < 0) { x0 = 0; y0 = 0; x1 = gw - 1; y1 = gh - 1; }
        int m = 24;
        x0 = Math.Max(0, x0 - m); y0 = Math.Max(0, y0 - m); x1 = Math.Min(gw - 1, x1 + m); y1 = Math.Min(gh - 1, y1 + m);
        int w = x1 - x0 + 1, h = y1 - y0 + 1;
        int s = Math.Max(1, Math.Min(6, 220 / h));
        int gap = 6, n = pick.Count, W = n * w * s + (n - 1) * gap, H = h * s;
        var rgba = new byte[W * H * 4];
        for (int k = 0; k < n; k++)
        {
            var mat = pick[k].Mat;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y + y0) * gw + (x + x0);
                    int id = (int)mat[i];
                    uint c = id == 0 ? 0x101018FFu : col.TryGetValue(id, out var cc) ? cc : 0xFF00FFFFu;
                    if (mat[i] != before[i]) c = id == 0 ? 0xFF3030FFu : 0x30FF60FFu; // red = removed, green = new
                    foreach (var ol in outlines)
                    {
                        if (ol.Frame != k || !ol.Cells.Contains((x + x0, y + y0))) continue;
                        bool edge = !ol.Cells.Contains((x + x0 + 1, y + y0)) || !ol.Cells.Contains((x + x0 - 1, y + y0)) || !ol.Cells.Contains((x + x0, y + y0 + 1)) || !ol.Cells.Contains((x + x0, y + y0 - 1));
                        if (edge) c = ol.InFlight ? 0xFFAA28FFu : 0x8A5A20FFu; // orange = predicted outline
                    }
                    for (int sy = 0; sy < s; sy++)
                        for (int sx = 0; sx < s; sx++)
                        {
                            int o = (((y * s + sy) * W) + k * (w * s + gap) + x * s + sx) * 4;
                            rgba[o] = (byte)(c >> 24); rgba[o + 1] = (byte)(c >> 16); rgba[o + 2] = (byte)(c >> 8); rgba[o + 3] = 255;
                        }
                }
            for (int x = 0; x < Math.Min(w * s, 6 + 10 * k); x++) for (int yy = 0; yy < 3; yy++) { int o = (yy * W + k * (w * s + gap) + x) * 4; rgba[o] = rgba[o + 1] = rgba[o + 2] = 230; }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        PngWriter.Write(path, rgba, W, H);
        File.WriteAllText(Path.ChangeExtension(path, ".frames.txt"), string.Join("\n", pick.Select((f, i) => $"panel {i + 1}: t = {f.T * 1000:G5} ms")) + $"\ncrop cells x {x0}..{x1}, y {y0}..{y1}; scale {s}x\n");
    }
}
