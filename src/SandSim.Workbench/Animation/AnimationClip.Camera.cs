using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;

namespace SandSim.Workbench.Animation;

/// <summary>A camera rectangle in cells (fractional). For the moving camera it always has the output aspect.</summary>
public readonly record struct CameraRect(double X, double Y, double W, double H)
{
    public double CX => X + W * 0.5;
    public double CY => Y + H * 0.5;
    public static CameraRect FromCentre(double cx, double cy, double w, double h) => new(cx - w * 0.5, cy - h * 0.5, w, h);
    public bool IsValid => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(W) && double.IsFinite(H) && W > 0 && H > 0;
}

/// <summary>
/// The "zoom to event" camera move for one clip. Times are video seconds. The camera starts on <see cref="Wide"/> (the
/// whole ship), eases to <see cref="Close"/> (the event box) over <see cref="InStartS"/> .. <see cref="InEndS"/>, holds,
/// and eases back over <see cref="OutStartS"/> .. <see cref="OutEndS"/>. <see cref="Static"/>: no move, the camera stays
/// on <see cref="Wide"/> (see <see cref="Note"/> for why).
/// </summary>
public sealed record ZoomPlan(CameraRect Wide, CameraRect Close, double InStartS, double InEndS, double OutStartS, double OutEndS,
    bool Static, string Note, (int X, int Y, int W, int H) Bounds)
{
    /// <summary>0 = wide (whole ship), 1 = close (event box), eased; never NaN.</summary>
    public double ZoomAt(double videoS)
    {
        if (Static) return 0;
        double v = double.IsNaN(videoS) ? 0 : videoS;
        double zin = InEndS > InStartS ? Ease((v - InStartS) / (InEndS - InStartS)) : v >= InEndS ? 1 : 0;
        if (!(OutEndS > OutStartS) || v <= OutStartS) return zin;
        return zin * (1 - Ease((v - OutStartS) / (OutEndS - OutStartS)));
    }

    /// <summary>Cubic ease-in-out (smoothstep) of a fraction clamped to 0..1.</summary>
    public static double Ease(double u)
    {
        if (!(u > 0)) return 0;
        if (u >= 1) return 1;
        return u * u * (3 - 2 * u);
    }

    public override string ToString() => Static
        ? $"static {Note}"
        : FormattableString.Invariant($"zoom in {InStartS:0.00}-{InEndS:0.00} s, out {(double.IsFinite(OutStartS) ? $"{OutStartS:0.00}-{OutEndS:0.00} s" : "none")} ({Note})");
}

public sealed partial class AnimationClip
{
    /// <summary>Below this ratio of whole-ship size to event-box size the camera doesn't move (a zoom would just wobble).</summary>
    public const double MinZoomFactor = 1.25;
    /// <summary>The zoom in takes at least this long (video s); with a shorter approach it starts before the launch.</summary>
    public const double MinZoomInS = 0.6;
    /// <summary>A move shorter than this (video s) would look like a snap: the camera starts on the event box instead.</summary>
    public const double MinMoveS = 0.15;
    /// <summary>The camera locks on the event box this fraction of the approach (at most <see cref="LockLeadMaxS"/>) before contact.</summary>
    public const double LockLeadFraction = 0.15;
    public const double LockLeadMaxS = 0.3;
    /// <summary>The camera stays on the event box at least this long (video s) after contact.</summary>
    public const double HoldMinS = 1.0;
    /// <summary>Length of the zoom out (video s), and the shortest one worth doing.</summary>
    public const double ZoomOutS = 1.2;
    public const double MinZoomOutS = 0.5;

    private ZoomPlan? _zoom;
    private readonly int[]? _launchedIds;

    /// <summary>True when the framing changes over the clip (<see cref="CropMode.ZoomToEvent"/>).</summary>
    public bool MovingCamera => Spec.Render.Crop == CropMode.ZoomToEvent && Frames.Count > 0;

    /// <summary>The zoom-to-event camera plan (computed once per clip; thread-safe).</summary>
    public ZoomPlan Zoom() { lock (_cropGate) return ZoomPlanLocked(); }

    private ZoomPlan ZoomPlanLocked() => _zoom ??= BuildZoomPlan();

    /// <summary>
    /// The camera rectangle at a video time. For <see cref="CropMode.ZoomToEvent"/> it moves (output aspect, inside the
    /// grid where it fits); for every other mode it is <see cref="CropRect"/>.
    /// </summary>
    public CameraRect CameraAt(double videoS)
    {
        if (Frames.Count == 0) return new CameraRect(0, 0, 1, 1);
        if (Spec.Render.Crop != CropMode.ZoomToEvent)
        {
            var (x, y, w, h) = CropRect();
            return new CameraRect(x, y, w, h);
        }
        var p = Zoom();
        return Interpolate(p.Wide, p.Close, p.ZoomAt(videoS), Frames[^1].Grid);
    }

    /// <summary>The camera rectangle while sim time <paramref name="simTimeS"/> is shown (start of a hold there).</summary>
    public CameraRect CameraAtSim(double simTimeS) => CameraAt(Curve.VideoTimeAt(simTimeS));

    /// <summary>Between two cameras: centre linearly, size in log space (constant aspect), then kept inside the grid.</summary>
    public static CameraRect Interpolate(CameraRect a, CameraRect b, double z, GridInfo g)
    {
        z = double.IsFinite(z) ? Math.Clamp(z, 0, 1) : 0;
        double cx = a.CX + (b.CX - a.CX) * z, cy = a.CY + (b.CY - a.CY) * z;
        double w = Math.Exp(Math.Log(a.W) + (Math.Log(b.W) - Math.Log(a.W)) * z);
        double h = Math.Exp(Math.Log(a.H) + (Math.Log(b.H) - Math.Log(a.H)) * z);
        return KeepInGrid(CameraRect.FromCentre(cx, cy, w, h), g);
    }

    /// <summary>
    /// Shift a camera so it stays inside the grid; a side longer than the grid is centred on it. Continuous in the input
    /// (no snapping as the camera grows past the grid size).
    /// </summary>
    public static CameraRect KeepInGrid(CameraRect r, GridInfo g)
    {
        static double Fit(double c, double size, double grid) => size >= grid ? grid * 0.5 : Math.Clamp(c, size * 0.5, grid - size * 0.5);
        return CameraRect.FromCentre(Fit(r.CX, r.W, g.Width), Fit(r.CY, r.H, g.Height), r.W, r.H);
    }

    /// <summary>A cell rectangle grown on its short side to <paramref name="aspect"/> (w / h) about its centre, kept in the grid.</summary>
    public static CameraRect ToCamera((int X, int Y, int W, int H) r, double aspect, GridInfo g)
    {
        double w = Math.Max(1, r.W), h = Math.Max(1, r.H);
        if (!(aspect > 0) || !double.IsFinite(aspect)) aspect = 16.0 / 9;
        if (w < h * aspect) w = h * aspect; else h = w / aspect;
        return KeepInGrid(CameraRect.FromCentre(r.X + r.W * 0.5, r.Y + r.H * 0.5, w, h), g);
    }

    /// <summary>
    /// Plan the zoom-to-event move. Rules:
    /// <list type="bullet">
    /// <item>Wide = the whole-ship crop; close = the event box of the focus events: the launched events in the clip (else its
    /// first event, as for slow motion). When they are all of the clip's events, the close box is exactly "around the
    /// events"; otherwise it covers only their outlines and projectile paths, so a far-away secondary impact doesn't widen it.
    /// Several launched events: the union of their boxes, zooming in for the first contact and out after the last settles.</item>
    /// <item>Zoom in from the first launch to just before the first predicted contact (at least <see cref="MinZoomInS"/>,
    /// starting earlier if the approach is shorter; from the clip start if the clip starts after the launch).</item>
    /// <item>Hold at least <see cref="HoldMinS"/> after contact and until the last focus event settles, then zoom out over
    /// <see cref="ZoomOutS"/>, ending by the clip end. If the clip ends too soon after contact, it ends zoomed in.</item>
    /// <item>No move (static) when there is no event, the clip is too short for a move, or the whole-ship view is less than
    /// <see cref="MinZoomFactor"/> times the event box: then the larger of the two is shown throughout.</item>
    /// </list>
    /// </summary>
    private ZoomPlan BuildZoomPlan()
    {
        var g = Frames[^1].Grid;
        var r = Spec.Render;
        double aspect = (double)Math.Max(1, r.Width) / Math.Max(1, r.Height);
        var shipInt = ShipCrop(g);
        var wide = ToCamera(shipInt, aspect, g);
        ZoomPlan Fixed(CameraRect cam, (int, int, int, int) bounds, string note) =>
            new(cam, cam, 0, 0, double.PositiveInfinity, double.PositiveInfinity, true, note, bounds);

        var focus = PickSlowMoments(Moments, "launched", _launchedIds);
        if (focus.Count == 0) return Fixed(wide, shipInt, "no event in the clip: whole ship");
        var ids = new HashSet<int>(focus.Select(m => m.EventId));
        bool all = ids.SetEquals(Moments.Select(m => m.EventId));
        var eventInt = EventCrop(g, r.CropMargin, all ? null : ids);
        var close = ToCamera(eventInt, aspect, g);
        var bounds = Union(shipInt, eventInt);

        double factor = wide.H / close.H;
        if (!(factor >= MinZoomFactor))
            return factor >= 1 || !double.IsFinite(factor)
                ? Fixed(wide, shipInt, FormattableString.Invariant($"event box nearly as large as the ship (x{factor:0.00}): whole ship"))
                : Fixed(close, eventInt, FormattableString.Invariant($"event box larger than the ship (x{factor:0.00}): around the event"));

        double d = Curve.DurationS;
        if (!(d >= 2 * MinMoveS)) return Fixed(close, eventInt, "clip too short to move: around the event");

        double tL = focus.Min(m => m.LaunchS), tC = focus.Min(m => m.StartS), tS = focus.Max(m => m.EndS);
        double vL = Curve.VideoTimeAt(tL), vC = Curve.VideoTimeAt(tC), vS = Curve.VideoTimeAt(tS);
        if (!double.IsFinite(vL)) vL = 0;
        if (!double.IsFinite(vC)) vC = vL;
        if (!double.IsFinite(vS)) vS = vC;

        double lead = Math.Min(LockLeadMaxS, LockLeadFraction * Math.Max(0, vC - vL));
        double inEnd = vC - lead;
        double inStart = Math.Max(0, Math.Min(vL, inEnd - MinZoomInS));
        string note = FormattableString.Invariant($"x{factor:0.00} into event {string.Join("+", ids.OrderBy(i => i))}");
        if (inEnd - inStart < MinMoveS) { inStart = inEnd = 0; note += ", starts on the event"; }

        double lo = Math.Max(inEnd, vC) + HoldMinS, hi = d - ZoomOutS;
        double outStart, outEnd;
        if (lo <= hi) { outStart = Math.Clamp(vS, lo, hi); outEnd = outStart + ZoomOutS; }
        else if (d - lo >= MinZoomOutS) { outStart = lo; outEnd = d; }
        else { outStart = outEnd = double.PositiveInfinity; note += ", ends on the event"; }
        return new ZoomPlan(wide, close, inStart, inEnd, outStart, outEnd, false, note, bounds);
    }

    private static (int X, int Y, int W, int H) Union((int X, int Y, int W, int H) a, (int X, int Y, int W, int H) b)
    {
        int x0 = Math.Min(a.X, b.X), y0 = Math.Min(a.Y, b.Y);
        int x1 = Math.Max(a.X + a.W, b.X + b.W), y1 = Math.Max(a.Y + a.H, b.Y + b.H);
        return (x0, y0, x1 - x0, y1 - y0);
    }
}
