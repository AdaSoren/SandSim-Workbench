using System;

namespace SandSim.Core.Harness;

/// <summary>
/// Default event-launcher values for the current scene: a body at least a few
/// cells across, starting on the grid and aimed at the first surface so a
/// "Launch now" produces a visible hit within a short play time.
/// </summary>
public static class LauncherDefaults
{
    /// <summary>Minimum cells across (diameter / width / length) for a default projectile.</summary>
    public const int MinCellsAcross = 3;

    /// <summary>
    /// Fill in start, size and aim from the grid (and optional solid-cell test).
    /// Existing size values that already meet the minimum are kept.
    /// </summary>
    public static void Apply(ProjectileSpec p, LaserSpec l, BlastSpec b, GridInfo g, Func<int, int, bool>? solid = null)
    {
        if (g.Width <= 0 || g.Height <= 0 || !(g.CellSizeM > 0))
            return;
        double cs = g.CellSizeM;
        p.RadiusM = Math.Max(MinCellsAcross * 0.5 * cs, p.RadiusM);
        p.LengthM = Math.Max(MinCellsAcross * cs, p.LengthM);
        p.WidthM = Math.Max(MinCellsAcross * cs, p.WidthM);
        p.Start = StartMode.DistanceBeforeTarget;
        p.DirectionDeg = 0;

        int midY = Math.Clamp(g.Height / 2, 0, g.Height - 1);
        int hitX = -1;
        if (solid != null)
        {
            for (int x = 0; x < g.Width; x++)
            {
                if (solid(x, midY)) { hitX = x; break; }
            }
        }
        if (hitX >= 0)
        {
            var (tx, ty) = g.CellCentreToWorld(hitX, midY);
            p.TargetXM = tx;
            p.TargetYM = ty;
        }
        else
        {
            p.TargetXM = g.OriginXM + g.WidthM * 0.5;
            p.TargetYM = g.OriginYM + g.HeightM * 0.5;
        }

        // A short hop in front of the target, long enough that the whole body sits on the grid.
        double half = Math.Max(p.RadiusM, p.LengthM * 0.5);
        double want = Math.Max(8 * cs, half + 4 * cs);
        double minStartX = g.OriginXM + half + cs;
        double startX = p.TargetXM - want; // direction is +x
        if (startX < minStartX)
            want = Math.Max(cs, p.TargetXM - minStartX);
        p.StartDistanceM = want;

        l.OriginXM = g.OriginXM + 2 * cs;
        l.OriginYM = p.TargetYM;
        l.DirectionDeg = 0;
        l.BeamWidthM = Math.Max(4 * cs, l.BeamWidthM);

        b.CenterXM = g.OriginXM + g.WidthM * 0.5;
        b.CenterYM = g.OriginYM + g.HeightM * 0.5;
        b.RadiusM = Math.Max(8 * cs, b.RadiusM);
    }
}
