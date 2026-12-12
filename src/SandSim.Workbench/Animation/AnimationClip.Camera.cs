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

/// <summary>Where the tracking camera's target came from at one sample.</summary>
public enum ZoomTargetSource
{
    /// <summary>No moving body and no projectile in flight: the impact point (or the last tracked point).</summary>
    Anchor = 0,
    /// <summary>The incoming projectile's predicted flight position (<see cref="ProjectileTrack.PoseAt"/>).</summary>
    Projectile = 1,
    /// <summary>The energy-weighted centre of the most energetic moving bodies.</summary>
    Bodies = 2,
}

/// <summary>
/// The tracked point of the "zoom to event" camera, sampled every <see cref="StepS"/> video seconds from 0: the raw target
/// (<see cref="RawX"/>, <see cref="RawY"/>, cells) and the smoothed one the camera centres on (<see cref="X"/>, <see cref="Y"/>).
/// Precomputed once per clip, so preview, export, scrubbing and headless renders all see the same camera.
/// </summary>
public sealed class ZoomTrack
{
    public double StepS { get; }
    public double[] RawX { get; }
    public double[] RawY { get; }
    public double[] X { get; }
    public double[] Y { get; }
    public ZoomTargetSource[] Source { get; }

    public ZoomTrack(double stepS, double[] rawX, double[] rawY, double[] x, double[] y, ZoomTargetSource[] source)
    {
        StepS = stepS; RawX = rawX; RawY = rawY; X = x; Y = y; Source = source;
    }

    public int Count => X.Length;

    /// <summary>The smoothed target at a video time (linear between samples, clamped to the ends; NaN → the start).</summary>
    public (double X, double Y) At(double videoS)
    {
        int n = X.Length;
        if (n == 1 || !(videoS > 0)) return (X[0], Y[0]);
        double u = videoS / StepS;
        if (!(u < n - 1)) return (X[^1], Y[^1]);
        int i = (int)u;
        double f = u - i;
        return (X[i] + (X[i + 1] - X[i]) * f, Y[i] + (Y[i + 1] - Y[i]) * f);
    }
}

/// <summary>
/// The "zoom to event" camera move for one clip. Times are video seconds. The camera starts on <see cref="Wide"/> (the
/// whole ship), zooms over <see cref="InStartS"/> .. <see cref="InEndS"/> into a close-up <see cref="Factor"/> times closer
/// that follows <see cref="Track"/> (the incoming shot, then the most energetic moving bodies), holds and follows the
/// action, and eases back out over <see cref="OutStartS"/> .. <see cref="OutEndS"/>. <see cref="Close"/> is the close-up's
/// size, centred on the impact point. <see cref="Static"/>: no move, the camera stays on <see cref="Wide"/> (see
/// <see cref="Note"/> for why).
/// </summary>
public sealed record ZoomPlan(CameraRect Wide, CameraRect Close, double InStartS, double InEndS, double OutStartS, double OutEndS,
    bool Static, string Note, (int X, int Y, int W, int H) Bounds)
{
    /// <summary>Whole-ship height over close-up height (1 when static).</summary>
    public double Factor { get; init; } = 1;
    /// <summary>The tracked point (null when static).</summary>
    public ZoomTrack? Track { get; init; }

    /// <summary>0 = wide (whole ship), 1 = close-up, eased; never NaN.</summary>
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
    /// <summary>Below this ratio of whole-ship size to close-up size the camera doesn't move (a zoom would just wobble).</summary>
    public const double MinZoomFactor = 1.25;
    /// <summary>The close-up is never less than this many cells high (so a small grid isn't zoomed into a few cells).</summary>
    public const double MinCloseCells = 16;
    /// <summary>The zoom in takes at least this long (video s); with a shorter approach it starts before the launch.</summary>
    public const double MinZoomInS = 0.6;
    /// <summary>A move shorter than this (video s) would look like a snap: the camera starts on the close-up instead.</summary>
    public const double MinMoveS = 0.15;
    /// <summary>The camera is fully zoomed in this fraction of the approach (at most <see cref="LockLeadMaxS"/>) before contact.</summary>
    public const double LockLeadFraction = 0.15;
    public const double LockLeadMaxS = 0.3;
    /// <summary>The camera stays zoomed in at least this long (video s) after contact.</summary>
    public const double HoldMinS = 1.0;
    /// <summary>Length of the zoom out (video s), and the shortest one worth doing.</summary>
    public const double ZoomOutS = 1.2;
    public const double MinZoomOutS = 0.5;

    /// <summary>Bodies slower than this (m/s) count as stationary and are not tracked.</summary>
    public const double MinTrackSpeedMs = 1.0;
    /// <summary>Bodies with at least this share of the top kinetic energy pull on the camera (weight KE − share × top KE), so two fragments trading the top rank don't snap it.</summary>
    public const double TopEnergyShare = 0.5;
    /// <summary>A body with more cells than this share of the ship's cells is the hull drifting, not debris: not tracked.</summary>
    public const double MaxBodyShipShare = 0.25;
    /// <summary>Gaussian smoothing of the tracked point, sigma in video seconds (zero lag: the track is precomputed).</summary>
    public const double TrackSmoothS = 0.25;
    /// <summary>Track sample spacing (video s); coarser for very long clips (at most <see cref="MaxTrackSamples"/>).</summary>
    public const double TrackStepS = 1.0 / 60;
    public const int MaxTrackSamples = 4000;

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
        return CameraOf(Zoom(), videoS, Frames[^1].Grid);
    }

    /// <summary>The camera rectangle while sim time <paramref name="simTimeS"/> is shown (start of a hold there).</summary>
    public CameraRect CameraAtSim(double simTimeS) => CameraAt(Curve.VideoTimeAt(simTimeS));

    /// <summary>
    /// The plan's camera at a video time: the size goes from wide to close-up in log space with the eased zoom z; the
    /// tracked point's place in the frame goes from where it sits in the wide shot (z = 0) to the centre (z = 1), so the
    /// camera dives onto the target and it never leaves the frame. Then shifted inside the grid.
    /// </summary>
    private static CameraRect CameraOf(ZoomPlan p, double videoS, GridInfo g)
    {
        if (p.Static || p.Track == null) return p.Wide;
        double z = p.ZoomAt(videoS);
        if (!(z > 0)) return p.Wide;
        var a = p.Wide;
        double w = Math.Exp(Math.Log(a.W) + (Math.Log(p.Close.W) - Math.Log(a.W)) * z);
        double h = Math.Exp(Math.Log(a.H) + (Math.Log(p.Close.H) - Math.Log(a.H)) * z);
        var (tx, ty) = p.Track.At(videoS);
        double cx = tx - (1 - z) * (tx - a.CX) * (w / a.W);
        double cy = ty - (1 - z) * (ty - a.CY) * (h / a.H);
        var cam = KeepInGrid(CameraRect.FromCentre(cx, cy, w, h), g);
        return cam.IsValid ? cam : p.Wide;
    }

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
    /// Shift a camera so it stays inside the grid (never shrinking it); a side longer than the grid is centred on it.
    /// Continuous in the input (no snapping as the camera grows past the grid size).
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
    /// <item>Wide = the whole-ship crop. Close-up = the wide shot made <see cref="AnimationRenderOptions.ZoomCloseness"/>
    /// times smaller (same aspect; at least <see cref="MinCloseCells"/> high, at most the grid).</item>
    /// <item>Focus = the launched events in the clip (else its first event, as for slow motion), so a far-away secondary
    /// impact doesn't steal the camera. Zoom in from the first launch to just before the first predicted contact (at least
    /// <see cref="MinZoomInS"/>, starting earlier if the approach is shorter; from the clip start if the clip starts after
    /// the launch). Hold at least <see cref="HoldMinS"/> after contact and until the last focus event settles, then zoom
    /// out over <see cref="ZoomOutS"/>, ending by the clip end. If the clip ends too soon after contact, it ends zoomed in.</item>
    /// <item>Target (see <see cref="BuildTrack"/>): the focus projectile on its predicted flight, then the most energetic
    /// moving bodies; smoothed with a zero-lag Gaussian.</item>
    /// <item>No move (static whole ship) when there is no event or the close-up is less than <see cref="MinZoomFactor"/>
    /// times closer; a clip too short for a move stays on the close-up at the impact point.</item>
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

        // Close-up size: the wide shot divided by the closeness, kept between MinCloseCells high and the grid.
        double k = AnimationRenderOptions.ClampCloseness(r.ZoomCloseness);
        double ch = wide.H / k;
        ch = Math.Max(ch, Math.Min(MinCloseCells, g.Height));
        ch = Math.Min(ch, Math.Min(g.Height, g.Width / aspect));
        double cw = ch * aspect;
        double factor = wide.H / ch;
        var anchor = ImpactAnchor(g, ids, wide);
        var close = KeepInGrid(CameraRect.FromCentre(anchor.X, anchor.Y, cw, ch), g);
        if (!(factor >= MinZoomFactor))
            return Fixed(wide, shipInt, FormattableString.Invariant($"close-up nearly as large as the ship (x{factor:0.00}): whole ship"));

        double d = Curve.DurationS;
        if (!(d >= 2 * MinMoveS)) return Fixed(close, Bounds(close, g), "clip too short to move: close-up on the impact");

        double tL = focus.Min(m => m.LaunchS), tC = focus.Min(m => m.StartS), tS = focus.Max(m => m.EndS);
        double vL = Curve.VideoTimeAt(tL), vC = Curve.VideoTimeAt(tC), vS = Curve.VideoTimeAt(tS);
        if (!double.IsFinite(vL)) vL = 0;
        if (!double.IsFinite(vC)) vC = vL;
        if (!double.IsFinite(vS)) vS = vC;

        double lead = Math.Min(LockLeadMaxS, LockLeadFraction * Math.Max(0, vC - vL));
        double inEnd = vC - lead;
        double inStart = Math.Max(0, Math.Min(vL, inEnd - MinZoomInS));
        string note = FormattableString.Invariant($"x{factor:0.00} tracking event {string.Join("+", ids.OrderBy(i => i))}");
        if (inEnd - inStart < MinMoveS) { inStart = inEnd = 0; note += ", starts close"; }

        double lo = Math.Max(inEnd, vC) + HoldMinS, hi = d - ZoomOutS;
        double outStart, outEnd;
        if (lo <= hi) { outStart = Math.Clamp(vS, lo, hi); outEnd = outStart + ZoomOutS; }
        else if (d - lo >= MinZoomOutS) { outStart = lo; outEnd = d; }
        else { outStart = outEnd = double.PositiveInfinity; note += ", ends close"; }

        var track = BuildTrack(g, ids, anchor, shipInt);
        var plan = new ZoomPlan(wide, close, inStart, inEnd, outStart, outEnd, false, note, shipInt) { Factor = factor, Track = track };
        // Bounds: the ship box plus everything the camera shows at any sample (for the fastest-mover crop and the log).
        var b = shipInt;
        for (int i = 0; i < track.Count; i++) b = Union(b, Bounds(CameraOf(plan, i * track.StepS, g), g));
        b = Union(b, Bounds(CameraOf(plan, d, g), g));
        return plan with { Bounds = b };
    }

    /// <summary>Integer cell rectangle covering a camera, clipped to the grid.</summary>
    private static (int X, int Y, int W, int H) Bounds(CameraRect c, GridInfo g)
    {
        int x0 = Math.Clamp((int)Math.Floor(c.X), 0, g.Width - 1), y0 = Math.Clamp((int)Math.Floor(c.Y), 0, g.Height - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(c.X + c.W), x0 + 1, g.Width), y1 = Math.Clamp((int)Math.Ceiling(c.Y + c.H), y0 + 1, g.Height);
        return (x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// Where the action is when nothing is moving: the first focus projectile's predicted contact point; else the centre
    /// of the focus events' outlines; else the centre of the wide shot. In cells, inside the grid.
    /// </summary>
    private (double X, double Y) ImpactAnchor(GridInfo g, IReadOnlySet<int> ids, CameraRect wide)
    {
        foreach (var t in Tracks.Where(t => ids.Contains(t.EventId)).OrderBy(t => t.LaunchTimeS))
        {
            if (!double.IsFinite(t.FlightEndAfterS)) continue;
            var (x, y, _) = t.PoseAt(t.LaunchTimeS + t.FlightEndAfterS);
            var c = g.WorldToCell(x, y);
            if (double.IsFinite(c.X) && double.IsFinite(c.Y)) return ClampToGrid(c, g);
        }
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var f in Frames)
        {
            if (f.SimTime < StartSimS - 1e-12 || f.SimTime > EndSimS + 1e-12) continue;
            foreach (var rc in f.Snapshot.Rects)
                if (rc.Kind == DebugRectKind.EventFrame && ids.Contains(rc.Id))
                { x0 = Math.Min(x0, rc.X); y0 = Math.Min(y0, rc.Y); x1 = Math.Max(x1, rc.X + rc.W); y1 = Math.Max(y1, rc.Y + rc.H); }
        }
        if (x1 > x0) return ClampToGrid(((x0 + x1) * 0.5, (y0 + y1) * 0.5), g);
        return (wide.CX, wide.CY);
    }

    private static (double X, double Y) ClampToGrid((double X, double Y) c, GridInfo g) =>
        (Math.Clamp(c.X, 0, g.Width), Math.Clamp(c.Y, 0, g.Height));

    /// <summary>
    /// The tracked point over the clip, one sample every <see cref="TrackStepS"/> video seconds:
    /// <list type="bullet">
    /// <item>While a focus projectile is on its predicted flight (<see cref="ProjectileTrack.PoseAt"/>), the projectile
    /// (the most energetic one if several fly; mass from its spec's area, as only relative energy matters). Before the
    /// first focus launch, the first focus projectile's start point.</item>
    /// <item>Otherwise the moving bodies (<see cref="BodiesAt"/>: interpolated between recorded frames; speed at least
    /// <see cref="MinTrackSpeedMs"/>, inside the grid, not hull-sized): the kinetic-energy-weighted centre of those with
    /// KE above <see cref="TopEnergyShare"/> of the top one, weight KE − share × top KE. The weight goes to zero as a body
    /// drops out, so the point moves continuously when two fragments trade the top rank.</item>
    /// <item>No moving body: the last tracked point (the impact point until something has moved).</item>
    /// </list>
    /// The raw point is then smoothed with a Gaussian (sigma <see cref="TrackSmoothS"/> video seconds; edge-renormalised),
    /// which has no lag because the whole track is known in advance. Deterministic: depends only on the clip.
    /// </summary>
    private ZoomTrack BuildTrack(GridInfo g, IReadOnlySet<int> ids, (double X, double Y) anchor, (int X, int Y, int W, int H) shipBox)
    {
        double d = Math.Max(0, Curve.DurationS);
        double step = Math.Max(TrackStepS, d / (MaxTrackSamples - 1));
        int n = Math.Max(2, (int)Math.Ceiling(d / step) + 1);
        var rx = new double[n];
        var ry = new double[n];
        var src = new ZoomTargetSource[n];
        var tracks = Tracks.Where(t => ids.Contains(t.EventId)).OrderBy(t => t.LaunchTimeS).ToArray();
        double firstLaunch = tracks.Length > 0 ? tracks[0].LaunchTimeS : double.PositiveInfinity;
        int shipCells = Math.Max(1, ShipCellCount(g));
        var last = anchor;
        var lastSource = ZoomTargetSource.Anchor;
        for (int i = 0; i < n; i++)
        {
            double sim = Curve.SimTimeAt(Math.Min(i * step, d));
            var (p, s) = TargetAt(sim, g, tracks, firstLaunch, shipCells);
            // The shot just stopped and nothing moves (yet): its contact point, not the last in-flight sample.
            if (p == null && lastSource == ZoomTargetSource.Projectile && LastContact(sim, g, tracks) is { } contact) last = contact;
            if (p is { } q) { last = q; lastSource = s; }
            else lastSource = ZoomTargetSource.Anchor;
            (rx[i], ry[i], src[i]) = (last.X, last.Y, p == null ? ZoomTargetSource.Anchor : s);
        }
        return new ZoomTrack(step, rx, ry, Gaussian(rx, TrackSmoothS / step), Gaussian(ry, TrackSmoothS / step), src);
    }

    /// <summary>The contact point (cells) of the focus projectile whose flight ended last at or before <paramref name="sim"/>.</summary>
    private static (double X, double Y)? LastContact(double sim, GridInfo g, ProjectileTrack[] tracks)
    {
        ProjectileTrack? best = null;
        foreach (var t in tracks)
        {
            double end = t.LaunchTimeS + t.FlightEndAfterS;
            if (double.IsFinite(end) && end <= sim + 1e-12 && (best == null || end > best.LaunchTimeS + best.FlightEndAfterS)) best = t;
        }
        if (best == null) return null;
        var (x, y, _) = best.PoseAt(best.LaunchTimeS + best.FlightEndAfterS);
        var c = g.WorldToCell(x, y);
        return double.IsFinite(c.X) && double.IsFinite(c.Y) ? ClampToGrid(c, g) : null;
    }

    /// <summary>The raw target at a sim time (null = nothing to track: keep the last point).</summary>
    private ((double X, double Y)? P, ZoomTargetSource S) TargetAt(double sim, GridInfo g, ProjectileTrack[] tracks, double firstLaunch, int shipCells)
    {
        if (tracks.Length > 0 && sim < firstLaunch - 1e-12)
        {
            var c = g.WorldToCell(tracks[0].StartXM, tracks[0].StartYM);
            if (double.IsFinite(c.X) && double.IsFinite(c.Y)) return (ClampToGrid(c, g), ZoomTargetSource.Projectile);
        }
        ProjectileTrack? flying = null;
        double best = -1;
        foreach (var t in tracks)
        {
            var (_, _, inFlight) = t.PoseAt(sim);
            if (!inFlight) continue;
            double r = Math.Max(1e-6, t.Spec.RadiusM);
            double ke = r * r * (t.VxMs * t.VxMs + t.VyMs * t.VyMs);
            if (ke > best) { best = ke; flying = t; }
        }
        if (flying != null)
        {
            var (x, y, _) = flying.PoseAt(sim);
            var c = g.WorldToCell(x, y);
            if (double.IsFinite(c.X) && double.IsFinite(c.Y)) return (ClampToGrid(c, g), ZoomTargetSource.Projectile);
        }
        return (EnergeticCentre(BodiesAt(sim), g, shipCells), ZoomTargetSource.Bodies);
    }

    /// <summary>
    /// The kinetic-energy-weighted centre (cells) of the moving bodies with KE above <see cref="TopEnergyShare"/> of the
    /// top one (weight KE − share × top KE), or null if no body moves. Mass: MassKg, else the cell count. Bodies slower than
    /// <see cref="MinTrackSpeedMs"/>, outside the grid, or bigger than <see cref="MaxBodyShipShare"/> of the ship are skipped.
    /// </summary>
    public static (double X, double Y)? EnergeticCentre(IReadOnlyList<BodyState> bodies, GridInfo g, int shipCells = int.MaxValue)
    {
        Span<double> ke = bodies.Count <= 256 ? stackalloc double[bodies.Count] : new double[bodies.Count];
        Span<double> cx = bodies.Count <= 256 ? stackalloc double[bodies.Count] : new double[bodies.Count];
        Span<double> cy = bodies.Count <= 256 ? stackalloc double[bodies.Count] : new double[bodies.Count];
        double top = 0;
        double maxCells = shipCells >= int.MaxValue ? double.PositiveInfinity : MaxBodyShipShare * shipCells;
        for (int i = 0; i < bodies.Count; i++)
        {
            var b = bodies[i];
            ke[i] = 0;
            double v2 = b.VxMs * b.VxMs + b.VyMs * b.VyMs;
            if (!(v2 >= MinTrackSpeedMs * MinTrackSpeedMs) || !double.IsFinite(v2)) continue;
            if (b.CellCount > maxCells) continue;
            var (x, y) = g.WorldToCell(b.XM, b.YM);
            if (!(x >= 0 && x <= g.Width && y >= 0 && y <= g.Height)) continue;
            double m = b.MassKg > 0 && double.IsFinite(b.MassKg) ? b.MassKg : Math.Max(1, b.CellCount);
            ke[i] = 0.5 * m * v2;
            cx[i] = x; cy[i] = y;
            if (ke[i] > top) top = ke[i];
        }
        if (!(top > 0) || !double.IsFinite(top)) return null;
        double floor = TopEnergyShare * top, sw = 0, sx = 0, sy = 0;
        for (int i = 0; i < bodies.Count; i++)
        {
            double w = ke[i] - floor;
            if (!(w > 0)) continue;
            sw += w; sx += w * cx[i]; sy += w * cy[i];
        }
        return sw > 0 ? (sx / sw, sy / sw) : null;
    }

    /// <summary>Gaussian smoothing with sigma in samples; the kernel is renormalised at the ends (no pull towards zero).</summary>
    public static double[] Gaussian(double[] v, double sigma)
    {
        int n = v.Length;
        var o = new double[n];
        if (!(sigma > 0.5) || n < 3) { Array.Copy(v, o, n); return o; }
        int rad = (int)Math.Ceiling(3 * sigma);
        var k = new double[rad + 1];
        for (int j = 0; j <= rad; j++) k[j] = Math.Exp(-0.5 * j * j / (sigma * sigma));
        for (int i = 0; i < n; i++)
        {
            double s = 0, w = 0;
            for (int j = Math.Max(0, i - rad); j <= Math.Min(n - 1, i + rad); j++)
            {
                double kw = k[Math.Abs(j - i)];
                s += kw * v[j]; w += kw;
            }
            o[i] = s / w;
        }
        return o;
    }

    /// <summary>Ship cells (solid / liquid) at the clip start, for telling hull-sized bodies from debris.</summary>
    private int ShipCellCount(GridInfo g)
    {
        TimelineFrame? first = null;
        foreach (var f in Frames)
            if (f.SimTime >= StartSimS - 1e-12 && f.TryOverlay(OverlayKind.Material, out _)) { first = f; break; }
        first ??= Frames.FirstOrDefault(f => f.TryOverlay(OverlayKind.Material, out _));
        if (first == null || !first.TryOverlay(OverlayKind.Material, out var mat)) return g.CellCount;
        var phases = _phases;
        int n = Math.Min(mat.Length, g.CellCount), count = 0;
        for (int i = 0; i < n; i++)
        {
            float m = mat[i];
            if (!(m != 0) || !float.IsFinite(m)) continue;
            if (phases == null || phases.BasePhase((int)m) is CellPhase.Solid or CellPhase.Liquid) count++;
        }
        return count;
    }

    private static (int X, int Y, int W, int H) Union((int X, int Y, int W, int H) a, (int X, int Y, int W, int H) b)
    {
        int x0 = Math.Min(a.X, b.X), y0 = Math.Min(a.Y, b.Y);
        int x1 = Math.Max(a.X + a.W, b.X + b.W), y1 = Math.Max(a.Y + a.H, b.Y + b.H);
        return (x0, y0, x1 - x0, y1 - y0);
    }
}
