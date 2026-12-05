using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>
/// The workbench's own record of a projectile it launched. <see cref="ISimHarness"/> has no
/// call that reports a projectile's position, shape or velocity, and neither entrant paints a
/// flying projectile into its overlays (Claude keeps it as a point/indenter source, Grok keeps
/// it in an event lattice whose displacement is not drawn). So the workbench predicts the
/// straight-line flight from the launch spec up to first contact with matter that was there
/// before the launch, and draws that as "predicted". Gravity is ignored (every bullet scene is
/// zero-G or the flight is a few ms); nothing after contact is predicted.
/// </summary>
public sealed class ProjectileTrack
{
    public required int EventId { get; init; }
    public required ProjectileSpec Spec { get; init; }
    public required double LaunchTimeS { get; init; }
    public required double StartXM { get; init; }
    public required double StartYM { get; init; }
    public required double VxMs { get; init; }
    public required double VyMs { get; init; }
    /// <summary>Predicted time of first contact after launch, s (∞ if it leaves the scene untouched).</summary>
    public required double ContactAfterS { get; init; }
    /// <summary>Predicted time it leaves the scene after launch, s.</summary>
    public required double ExitAfterS { get; init; }
    public required double CellSizeM { get; init; }

    public double Speed => Math.Sqrt(VxMs * VxMs + VyMs * VyMs);
    public bool HitsSomething => double.IsFinite(ContactAfterS);
    /// <summary>Predicted flight ends at contact or when it leaves the scene.</summary>
    public double FlightEndAfterS => Math.Min(ContactAfterS, ExitAfterS);

    /// <summary>Predicted centre at sim time t, clamped to the flight (start .. contact / exit).</summary>
    public (double X, double Y, bool InFlight) PoseAt(double simTimeS)
    {
        double dt = simTimeS - LaunchTimeS;
        bool inFlight = dt >= -1e-12 && dt < FlightEndAfterS;
        dt = Math.Clamp(dt, 0, double.IsFinite(FlightEndAfterS) ? FlightEndAfterS : 0);
        return (StartXM + VxMs * dt, StartYM + VyMs * dt, inFlight);
    }

    public List<(double X, double Y)> OutlineAt(double simTimeS)
    {
        var (x, y, _) = PoseAt(simTimeS);
        double spin = Spec.SpinRadS * Math.Max(0, Math.Min(simTimeS - LaunchTimeS, FlightEndAfterS));
        return EventGeometry.WorldOutline(Spec, x, y, spin);
    }

    /// <summary>
    /// Largest outer step that keeps the frame-to-frame jump of this projectile at or under
    /// <paramref name="cellsPerFrame"/> cells, while it is predicted in flight (plus a short margin
    /// past contact so the impact itself gets fine frames). Null when no cap applies.
    /// </summary>
    public double? StepCap(double simTimeS, double cellsPerFrame = 2, double minStepS = 1e-6)
    {
        double v = Speed;
        if (!(v > 0) || !(CellSizeM > 0)) return null;
        double cap = Math.Max(minStepS, cellsPerFrame * CellSizeM / v);
        double end = LaunchTimeS + FlightEndAfterS + 8 * cap; // a few fine frames past contact
        if (!double.IsFinite(end) || simTimeS >= end) return null;
        return cap;
    }

    /// <summary>
    /// Build a track from a spec at launch. <paramref name="solidBefore"/> is the material field
    /// before the launch (so a sim that stamps the projectile into cells doesn't count as contact).
    /// </summary>
    public static ProjectileTrack Create(int eventId, ProjectileSpec spec, double launchTimeS, GridInfo g, Func<int, int, bool> solidBefore)
    {
        var (sx, sy) = EventGeometry.ProjectileStart(spec);
        var (vx, vy) = EventGeometry.ProjectileVelocity(spec);
        double speed = Math.Sqrt(vx * vx + vy * vy);
        double contact = double.PositiveInfinity, exit = double.PositiveInfinity;
        if (speed > 0 && g.CellSizeM > 0)
        {
            double ds = 0.5 * g.CellSizeM;
            double diag = Math.Sqrt(g.WidthM * g.WidthM + g.HeightM * g.HeightM);
            double extent = Math.Max(spec.RadiusM, Math.Max(spec.LengthM, spec.WidthM));
            int n = (int)Math.Ceiling((diag + 2 * extent) / ds) + 1;
            var cells = new List<(int X, int Y)>();
            for (int k = 0; k <= n; k++)
            {
                double s = k * ds;
                double cx = sx + vx / speed * s, cy = sy + vy / speed * s;
                double t = s / speed;
                var outline = EventGeometry.WorldOutline(spec, cx, cy, spec.SpinRadS * t);
                cells.Clear();
                EventGeometry.CellsInPolygon(outline, g, cells);
                if (cells.Count == 0)
                {
                    if (k > 0) { exit = t; break; }
                    continue;
                }
                bool hit = false;
                foreach (var (x, y) in cells)
                    if (solidBefore(x, y)) { hit = true; break; }
                if (hit) { contact = Math.Max(0, (k - 1) * ds / speed); break; }
            }
        }
        return new ProjectileTrack
        {
            EventId = eventId,
            Spec = spec,
            LaunchTimeS = launchTimeS,
            StartXM = sx,
            StartYM = sy,
            VxMs = vx,
            VyMs = vy,
            ContactAfterS = contact,
            ExitAfterS = exit,
            CellSizeM = g.CellSizeM,
        };
    }

    /// <summary>Smallest step cap over the tracks at sim time t, or null.</summary>
    public static double? StepCap(IEnumerable<ProjectileTrack> tracks, double simTimeS, double cellsPerFrame = 2)
    {
        double? best = null;
        foreach (var t in tracks)
            if (t.StepCap(simTimeS, cellsPerFrame) is double c)
                best = best is double b ? Math.Min(b, c) : c;
        return best;
    }
}

/// <summary>Launcher warnings read from what the harness publishes.</summary>
public static class StructureWarnings
{
    /// <summary>Bond-count metrics the current models publish (Claude: bonds_intact, Grok: bonds).</summary>
    public static readonly string[] BondMetrics = { "bonds_intact", "bonds" };

    /// <summary>
    /// A warning when the scene has solid cells but the model reports zero bonds: painted
    /// structure in a model whose Paint doesn't bond cells (Claude), or only rigid bodies.
    /// A projectile can then pass through or stop without breaking anything. Null if fine or unknown.
    /// </summary>
    public static string? Unbonded(IReadOnlyDictionary<string, double> metrics, float[] materialField)
    {
        double? bonds = null;
        foreach (var k in BondMetrics)
            if (metrics.TryGetValue(k, out double v)) { bonds = v; break; }
        if (bonds is not double b || b > 0) return null;
        foreach (float m in materialField)
            if (m != 0)
                return "This model reports 0 bonds in this scene: its solid cells are unbonded (e.g. painted by a workbench scene in a model whose Paint doesn't create bonds) or rigid bodies. A projectile may pass through, or stop dead, without breaking anything.";
        return null;
    }
}
