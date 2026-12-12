using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;

namespace SandSim.Workbench.Animation;

/// <summary>Which recorded frames to draw for one sim time: <see cref="A"/>, and <see cref="B"/> at weight <see cref="Alpha"/> (0 = all A).</summary>
public readonly record struct FrameSample(int A, int B, double Alpha, double SimTimeS)
{
    /// <summary>Distance from the shown sim time to the nearest recorded frame, s (how much the picture is held or blended).</summary>
    public double StalenessS { get; init; }
}

/// <summary>
/// A spec resolved against a recording: the sim-time range, the recorded frames in it, the event moments, and the
/// time curve. Immutable; build a new one when the spec or the recording changes.
/// </summary>
public sealed partial class AnimationClip
{
    public AnimationSpec Spec { get; }
    /// <summary>Recorded frames, sorted by sim time (the whole recording; sampling clamps into it).</summary>
    public IReadOnlyList<TimelineFrame> Frames { get; }
    public IReadOnlyList<EventMoment> Moments { get; }
    public IReadOnlyList<ProjectileTrack> Tracks { get; }
    public double StartSimS { get; }
    public double EndSimS { get; }
    public TimeCurve Curve { get; }
    private readonly double[] _times;

    /// <summary>The moments the auto preset slows down for (see <see cref="AutoPresetOptions.SlowFor"/>).</summary>
    public IReadOnlyList<EventMoment> SlowMoments { get; }

    public AnimationClip(AnimationSpec spec, IReadOnlyList<TimelineFrame> frames, IEnumerable<ProjectileTrack>? tracks = null, IEnumerable<int>? launchedIds = null)
    {
        Spec = spec;
        var sorted = frames.ToArray();
        // The timeline is already in time order; a stable sort keeps step-then-harness order at equal times.
        if (!IsSorted(sorted)) sorted = sorted.OrderBy(f => f.SimTime).ToArray();
        Frames = sorted;
        _times = sorted.Select(f => f.SimTime).ToArray();
        Tracks = (tracks ?? Array.Empty<ProjectileTrack>()).ToArray();
        var all = EventMoment.FromTimeline(sorted, Tracks);
        Moments = spec.EventIds.Count == 0 ? all : all.Where(m => spec.EventIds.Contains(m.EventId)).ToList();
        SlowMoments = PickSlowMoments(Moments, spec.Auto.SlowFor, launchedIds);
        (StartSimS, EndSimS) = ResolveRange(spec, sorted, Moments);
        Curve = spec.BuildCurve(StartSimS, EndSimS);
        var launched = launchedIds?.ToHashSet();
        _launchedIds = launched is { Count: > 0 } ? launched.ToArray() : null;
        _noBlend = NoBlendGaps(sorted, all, launched is { Count: > 0 } ? launched : null);
        _projectileBodies = MatchProjectileBodies(sorted, Tracks);
    }

    /// <summary>A gap much larger than the gaps either side of it (this many times the larger neighbour) is not cross-faded.</summary>
    public const double LargeGapFactor = 4;

    /// <summary>
    /// For each frame index <c>a</c> that starts a gap (the last of equal times), whether blending to the next recorded time
    /// would fake the in-between: the gap spans a launch or an impact (event launch / start times, predicted contacts, or an
    /// event going from Pending to active between the two frames), or it is <see cref="LargeGapFactor"/> times longer than
    /// the gaps around it. Blend holds the earlier frame across such a gap instead of fading post-impact pixels in early.
    /// <paramref name="eventIds"/>: the events whose launch / impact count (the launched ones; null = every event), so the
    /// many small secondary impacts a v2 sim spawns from debris don't turn blend into hold.
    /// </summary>
    public static bool[] NoBlendGaps(IReadOnlyList<TimelineFrame> frames, IReadOnlyList<EventMoment> moments, IReadOnlySet<int>? eventIds = null)
    {
        int n = frames.Count;
        var flags = new bool[n];
        // Distinct-time gaps: (index of the last frame at a time, index of the last frame at the next time).
        var gaps = new List<(int A, int B)>();
        for (int i = 0; i < n; i++)
        {
            if (i + 1 < n && frames[i + 1].SimTime <= frames[i].SimTime) continue; // not the last at this time
            int b = i + 1;
            if (b >= n) break;
            while (b + 1 < n && frames[b + 1].SimTime <= frames[b].SimTime) b++;
            gaps.Add((i, b));
        }
        var boundaries = new List<double>();
        foreach (var m in moments)
            if (eventIds == null || eventIds.Contains(m.EventId)) { boundaries.Add(m.LaunchS); boundaries.Add(m.StartS); }
        for (int k = 0; k < gaps.Count; k++)
        {
            var (a, b) = gaps[k];
            double ta = frames[a].SimTime, tb = frames[b].SimTime, gap = tb - ta;
            bool hold = false;
            foreach (double tau in boundaries)
                if (tau > ta + 1e-15 && tau <= tb + 1e-15) { hold = true; break; }
            if (!hold) hold = EventStarted(frames[a], frames[b], eventIds);
            if (!hold)
            {
                double prev = k > 0 ? frames[gaps[k - 1].B].SimTime - frames[gaps[k - 1].A].SimTime : 0;
                double next = k + 1 < gaps.Count ? frames[gaps[k + 1].B].SimTime - frames[gaps[k + 1].A].SimTime : 0;
                double neighbour = Math.Max(prev, next);
                hold = neighbour > 0 && gap > LargeGapFactor * neighbour;
            }
            flags[a] = hold;
        }
        return flags;
    }

    /// <summary>An event is in <paramref name="b"/> but was not yet in <paramref name="a"/>, or went from Pending to anything else.</summary>
    private static bool EventStarted(TimelineFrame a, TimelineFrame b, IReadOnlySet<int>? eventIds)
    {
        foreach (var eb in b.Events)
        {
            if (eventIds != null && !eventIds.Contains(eb.Id)) continue;
            bool found = false;
            foreach (var ea in a.Events)
            {
                if (ea.Id != eb.Id) continue;
                found = true;
                if (ea.State == EventState.Pending && eb.State != EventState.Pending) return true;
                break;
            }
            if (!found) return true;
        }
        return false;
    }

    private readonly bool[] _noBlend;

    /// <summary>Whether blend mode holds across the gap that starts at frame <paramref name="a"/> (see <see cref="NoBlendGaps"/>).</summary>
    public bool HoldsAcrossGap(int a) => (uint)a < (uint)_noBlend.Length && _noBlend[a];

    /// <summary>
    /// Body id → the track of the projectile it is: bodies with the track's event id (BodyState.EventId) seen in flight
    /// (launch ≤ t &lt; predicted contact). Projectile-kind bodies win; if the sim reports none, any body of that event
    /// recorded in flight (it can only be the projectile: fragments come from the impact).
    /// </summary>
    public static Dictionary<int, ProjectileTrack> MatchProjectileBodies(IReadOnlyList<TimelineFrame> frames, IReadOnlyList<ProjectileTrack> tracks)
    {
        var map = new Dictionary<int, ProjectileTrack>();
        foreach (var tr in tracks)
        {
            double end = tr.LaunchTimeS + tr.FlightEndAfterS;
            var projectiles = new HashSet<int>();
            var others = new HashSet<int>();
            foreach (var f in frames)
            {
                if (f.SimTime < tr.LaunchTimeS - 1e-12 || !(f.SimTime < end)) continue;
                foreach (var b in f.Snapshot.Bodies)
                    if (b.EventId == tr.EventId)
                        (b.Kind == BodyKind.Projectile ? projectiles : others).Add(b.Id);
            }
            foreach (int id in projectiles.Count > 0 ? projectiles : others) map.TryAdd(id, tr);
        }
        return map;
    }

    private readonly Dictionary<int, ProjectileTrack> _projectileBodies;

    /// <summary>Body ids drawn on a predicted projectile track while it flies.</summary>
    public IReadOnlyDictionary<int, ProjectileTrack> ProjectileBodies => _projectileBodies;

    /// <summary>"all" → every moment; else the launched ones, or the first moment when none of them is known to be launched.</summary>
    public static IReadOnlyList<EventMoment> PickSlowMoments(IReadOnlyList<EventMoment> moments, string? slowFor, IEnumerable<int>? launchedIds)
    {
        if (moments.Count == 0 || string.Equals(slowFor, "all", StringComparison.OrdinalIgnoreCase)) return moments;
        var ids = launchedIds != null ? new HashSet<int>(launchedIds) : new HashSet<int>();
        var picked = moments.Where(m => ids.Contains(m.EventId)).ToList();
        return picked.Count > 0 ? picked : new List<EventMoment> { moments.OrderBy(m => m.LaunchS).ThenBy(m => m.EventId).First() };
    }

    private static bool IsSorted(TimelineFrame[] f)
    {
        for (int i = 1; i < f.Length; i++) if (f[i].SimTime < f[i - 1].SimTime) return false;
        return true;
    }

    /// <summary>
    /// Explicit range from the spec if set; else first launch − lead .. last end + tail over the chosen events; clamped to
    /// the recording. No frames: 0..0.
    /// </summary>
    public static (double Start, double End) ResolveRange(AnimationSpec spec, IReadOnlyList<TimelineFrame> frames, IReadOnlyList<EventMoment> moments)
    {
        if (frames.Count == 0) return (spec.StartSimS ?? 0, spec.EndSimS ?? spec.StartSimS ?? 0);
        double r0 = frames[0].SimTime, r1 = frames[^1].SimTime;
        double start, end;
        if (moments.Count > 0)
        {
            start = moments.Min(m => m.LaunchS) - spec.LeadS;
            end = moments.Max(m => m.EndS) + spec.TailS;
        }
        else
        {
            start = r0; end = r1;
        }
        if (spec.StartSimS is double s) start = s;
        if (spec.EndSimS is double e) end = e;
        start = Math.Clamp(start, r0, r1);
        end = Math.Clamp(end, r0, r1);
        if (end < start) (start, end) = (end, start);
        return (start, end);
    }

    /// <summary>Frames that fall inside the clip range (for counts and density readouts).</summary>
    public int FramesInRange
    {
        get
        {
            int n = 0;
            foreach (double t in _times) if (t >= StartSimS - 1e-15 && t <= EndSimS + 1e-15) n++;
            return n;
        }
    }

    /// <summary>Pick the recorded frame(s) for a sim time.</summary>
    public FrameSample Sample(double simTimeS)
    {
        var s = Sample(_times, simTimeS, Spec.Render.Interpolation);
        // Blend never fades across a launch / impact or an abnormally long gap: it holds the earlier frame there.
        if (s.B != s.A && s.Alpha > 0 && HoldsAcrossGap(s.A))
            s = new FrameSample(s.A, s.A, 0, simTimeS) { StalenessS = simTimeS - _times[s.A] };
        return s;
    }

    /// <summary>Pure sampling over sorted frame times (exposed for tests).</summary>
    public static FrameSample Sample(IReadOnlyList<double> times, double t, FrameInterpolation mode)
    {
        int n = times.Count;
        if (n == 0) return new FrameSample(-1, -1, 0, t) { StalenessS = double.PositiveInfinity };
        if (t <= times[0]) return new FrameSample(0, 0, 0, t) { StalenessS = times[0] - t };
        if (t >= times[n - 1]) return new FrameSample(n - 1, n - 1, 0, t) { StalenessS = t - times[n - 1] };
        // Last index with times[i] <= t (the last one of equal times, so a harness frame tagged at the same time wins).
        int lo = 0, hi = n - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (times[mid] <= t) lo = mid; else hi = mid;
        }
        while (lo + 1 < n && times[lo + 1] <= t) lo++;
        int b = Math.Min(n - 1, lo + 1);
        while (b + 1 < n && times[b + 1] <= times[b]) b++;
        double ta = times[lo], tb = times[b];
        double stale = Math.Min(t - ta, tb - t);
        double alpha = tb > ta ? (t - ta) / (tb - ta) : 0;
        return mode switch
        {
            FrameInterpolation.Hold => new FrameSample(lo, lo, 0, t) { StalenessS = t - ta },
            FrameInterpolation.Nearest => alpha < 0.5 ? new FrameSample(lo, lo, 0, t) { StalenessS = stale } : new FrameSample(b, b, 0, t) { StalenessS = stale },
            _ => new FrameSample(lo, b, alpha, t) { StalenessS = stale },
        };
    }

    /// <summary>
    /// Body positions at a sim time: from the bracketing frames, matched by id and interpolated linearly (or held).
    /// Bodies present in only one frame are shown from that frame. A launched projectile's body (see
    /// <see cref="ProjectileBodies"/>) rides its predicted track while in flight, so its marker stays with the predicted
    /// outline; after contact it moves from the contact point to its next recorded position.
    /// </summary>
    public List<BodyState> BodiesAt(double simTimeS)
    {
        var list = RecordedBodiesAt(simTimeS);
        if (_projectileBodies.Count == 0) return list;
        HashSet<int>? seen = null;
        for (int i = 0; i < list.Count; i++)
        {
            if (!_projectileBodies.TryGetValue(list[i].Id, out var tr)) continue;
            (seen ??= new()).Add(list[i].Id);
            if (OnTrack(list[i], tr, simTimeS, shown: true) is { } b) list[i] = b;
        }
        // Not in the frame being shown (e.g. held on a frame recorded before the sim reported it) but in flight, or recorded
        // again later: add it.
        foreach (var (id, tr) in _projectileBodies)
        {
            if (seen != null && seen.Contains(id)) continue;
            if (FirstRecorded(id) is not { } template) continue;
            if (OnTrack(template, tr, simTimeS, shown: false) is { } b) list.Add(b);
        }
        return list;
    }

    private BodyState? FirstRecorded(int id)
    {
        foreach (var f in Frames)
            foreach (var b in f.Snapshot.Bodies)
                if (b.Id == id) return b;
        return null;
    }

    /// <summary>
    /// The body placed on its track at <paramref name="t"/>: on the predicted pose in flight; after the flight ends, eased
    /// from the contact pose to the next recorded position (null for "leave as recorded": before launch, or when both
    /// bracketing frames are already after contact). <paramref name="shown"/>: the body is in the recorded frame being shown;
    /// if not, it is only placed while in flight or when a later frame records it again.
    /// </summary>
    private BodyState? OnTrack(BodyState b, ProjectileTrack tr, double t, bool shown)
    {
        if (t < tr.LaunchTimeS - 1e-12) return null;
        var (x, y, inFlight) = tr.PoseAt(t);
        if (inFlight)
        {
            b.XM = x; b.YM = y; b.VxMs = tr.VxMs; b.VyMs = tr.VyMs;
            return b;
        }
        double end = tr.LaunchTimeS + tr.FlightEndAfterS;
        if (!double.IsFinite(end)) return null;
        var s = Sample(_times, t, FrameInterpolation.Hold);
        if (s.A >= 0 && _times[s.A] >= end - 1e-12) return null; // recorded after contact on both sides: as recorded (or gone)
        // Next recorded position at or after t.
        for (int k = Math.Max(0, s.A); k < Frames.Count; k++)
        {
            if (_times[k] < t) continue;
            foreach (var rb in Frames[k].Snapshot.Bodies)
            {
                if (rb.Id != b.Id) continue;
                double span = _times[k] - end;
                double w = span > 0 ? Math.Clamp((t - end) / span, 0, 1) : 1;
                var m = rb;
                m.XM = x + (rb.XM - x) * w;
                m.YM = y + (rb.YM - y) * w;
                m.VxMs = tr.VxMs + (rb.VxMs - tr.VxMs) * w;
                m.VyMs = tr.VyMs + (rb.VyMs - tr.VyMs) * w;
                return m;
            }
        }
        if (!shown) return null;
        // Never recorded again: it stopped (or was destroyed) at the contact point.
        b.XM = x; b.YM = y; b.VxMs = 0; b.VyMs = 0;
        return b;
    }

    private List<BodyState> RecordedBodiesAt(double simTimeS)
    {
        var s = Sample(simTimeS);
        var list = new List<BodyState>();
        if (s.A < 0) return list;
        var a = Frames[s.A].Snapshot.Bodies;
        if (s.B == s.A || s.Alpha <= 0)
        {
            list.AddRange(a);
            return list;
        }
        var bById = new Dictionary<int, BodyState>();
        foreach (var bb in Frames[s.B].Snapshot.Bodies) bById[bb.Id] = bb;
        foreach (var ba in a)
        {
            if (bById.TryGetValue(ba.Id, out var bb))
            {
                var m = ba;
                double w = s.Alpha;
                m.XM = ba.XM + (bb.XM - ba.XM) * w;
                m.YM = ba.YM + (bb.YM - ba.YM) * w;
                m.AngleRad = ba.AngleRad + (bb.AngleRad - ba.AngleRad) * w;
                m.VxMs = ba.VxMs + (bb.VxMs - ba.VxMs) * w;
                m.VyMs = ba.VyMs + (bb.VyMs - ba.VyMs) * w;
                list.Add(m);
                bById.Remove(ba.Id);
            }
            else if (s.Alpha < 0.5) list.Add(ba);
        }
        if (s.Alpha >= 0.5) list.AddRange(bById.Values);
        return list;
    }

    /// <summary>Recorded frame density near a sim time: recorded frames per video second at the current rate (≥ fps means no holding).</summary>
    public double RecordedFramesPerVideoSecond(double simTimeS, double rate)
    {
        var s = Sample(_times, simTimeS, FrameInterpolation.Blend);
        if (s.A < 0 || s.B == s.A) return 0;
        double gap = _times[s.B] - _times[s.A];
        return gap > 0 ? rate / gap : double.PositiveInfinity;
    }

    private (int X, int Y, int W, int H)? _crop;
    private MaterialPhaseTable? _phases;

    /// <summary>
    /// Material phases for the "whole ship" crop (gas materials such as air are not ship). Null = every non-empty cell is
    /// ship. The renderer sets it from its own table; setting it recomputes the crop.
    /// </summary>
    public MaterialPhaseTable? Phases
    {
        get { lock (_cropGate) return _phases; }
        set { lock (_cropGate) { if (ReferenceEquals(_phases, value)) return; _phases = value; _crop = null; _zoom = null; } }
    }

    private readonly object _cropGate = new();

    /// <summary>The crop rectangle in cells for the spec's crop mode (computed once per clip; thread-safe).</summary>
    public (int X, int Y, int W, int H) CropRect() { lock (_cropGate) return _crop ??= ComputeCrop(); }

    private (int X, int Y, int W, int H) ComputeCrop()
    {
        if (Frames.Count == 0) return (0, 0, 1, 1);
        var g = Frames[^1].Grid;
        var r = Spec.Render;
        if (r.Crop is CropMode.Manual or CropMode.View && r.CropW > 0 && r.CropH > 0)
        {
            int x = Math.Clamp(r.CropX, 0, g.Width - 1), y = Math.Clamp(r.CropY, 0, g.Height - 1);
            return (x, y, Math.Clamp(r.CropW, 1, g.Width - x), Math.Clamp(r.CropH, 1, g.Height - y));
        }
        if (r.Crop is CropMode.Full or CropMode.View) return (0, 0, g.Width, g.Height); // a view never captured: whole grid
        if (r.Crop == CropMode.Ship) return ShipCrop(g);
        if (r.Crop == CropMode.ZoomToEvent) return ZoomPlanLocked().Bounds;
        return EventCrop(g, r.CropMargin);
    }

    /// <summary>The ship's bounding box at the start of the clip plus <see cref="AnimationRenderOptions.ShipMargin"/>, fitted to the output aspect; whole grid if no ship.</summary>
    private (int X, int Y, int W, int H) ShipCrop(GridInfo g)
    {
        TimelineFrame? first = null;
        foreach (var f in Frames)
            if (f.SimTime >= StartSimS - 1e-12 && f.TryOverlay(OverlayKind.Material, out _)) { first = f; break; }
        first ??= Frames.FirstOrDefault(f => f.TryOverlay(OverlayKind.Material, out _));
        if (first == null || !first.TryOverlay(OverlayKind.Material, out var mat)) return (0, 0, g.Width, g.Height);
        var phases = _phases; // under _cropGate (called from CropRect)
        Func<int, bool> isShip = phases == null ? id => id != 0 : id => id != 0 && phases.BasePhase(id) is CellPhase.Solid or CellPhase.Liquid;
        if (ShipBounds(mat, g, isShip) is not { } b) return (0, 0, g.Width, g.Height);
        return FitAspect(b.X0, b.Y0, b.X1, b.Y1, Spec.Render.ShipMargin, g);
    }

    /// <summary>Bounding box (inclusive cells) of the cells whose material id passes <paramref name="isShip"/>, or null if none.</summary>
    public static (int X0, int Y0, int X1, int Y1)? ShipBounds(ReadOnlySpan<float> material, GridInfo g, Func<int, bool> isShip)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        int n = Math.Min(material.Length, g.Width * g.Height);
        var cache = new Dictionary<int, bool>();
        for (int i = 0; i < n; i++)
        {
            float m = material[i];
            if (!(m != 0) || !float.IsFinite(m)) continue;
            int id = (int)m;
            if (!cache.TryGetValue(id, out bool ship)) cache[id] = ship = isShip(id);
            if (!ship) continue;
            int x = i % g.Width, y = i / g.Width;
            if (x < x0) x0 = x;
            if (x > x1) x1 = x;
            if (y < y0) y0 = y;
            if (y > y1) y1 = y;
        }
        return x1 < x0 ? null : (x0, y0, x1, y1);
    }

    /// <summary>Inclusive cell box plus a margin (fraction of its size, min 8 cells), grown on the short side to the output aspect, then fitted to the grid.</summary>
    private (int X, int Y, int W, int H) FitAspect(int x0, int y0, int x1, int y1, double marginFrac, GridInfo g)
    {
        int w = x1 - x0 + 1, h = y1 - y0 + 1;
        int mx = Math.Max(8, (int)Math.Round(w * marginFrac)), my = Math.Max(8, (int)Math.Round(h * marginFrac));
        x0 -= mx; y0 -= my; x1 += mx; y1 += my;
        // Grow the short side to the output aspect so the picture fills the frame (no side bars), then fit the grid.
        double aspect = (double)Math.Max(1, Spec.Render.Width) / Math.Max(1, Spec.Render.Height);
        w = x1 - x0 + 1; h = y1 - y0 + 1;
        if (w < h * aspect) { int nw = (int)Math.Ceiling(h * aspect); x0 -= (nw - w) / 2; x1 = x0 + nw - 1; }
        else { int nh = (int)Math.Ceiling(w / aspect); y0 -= (nh - h) / 2; y1 = y0 + nh - 1; }
        return FitInGrid(x0, y0, x1 - x0 + 1, y1 - y0 + 1, g);
    }

    private (int X, int Y, int W, int H) EventCrop(GridInfo g, double marginFrac) => EventCrop(g, marginFrac, null);

    /// <summary>
    /// Event crop over <paramref name="only"/> (null = every event in the clip, i.e. "around the events"). With a subset,
    /// only those events' outlines and projectile paths count: changed cells can't be told apart by event.
    /// </summary>
    private (int X, int Y, int W, int H) EventCrop(GridInfo g, double marginFrac, IReadOnlySet<int>? only)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        void Grow(int x, int y) { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        var ids = only != null ? new HashSet<int>(only) : new HashSet<int>(Moments.Select(m => m.EventId));
        TimelineFrame? first = null, last = null;
        foreach (var f in Frames)
        {
            if (f.SimTime < StartSimS - 1e-12 || f.SimTime > EndSimS + 1e-12) continue;
            first ??= f;
            last = f;
            foreach (var rc in f.Snapshot.Rects)
                if (rc.Kind == DebugRectKind.EventFrame && (ids.Count == 0 || ids.Contains(rc.Id)))
                { Grow(rc.X, rc.Y); Grow(rc.X + rc.W - 1, rc.Y + rc.H - 1); }
        }
        foreach (var t in Tracks)
        {
            if (ids.Count > 0 && !ids.Contains(t.EventId)) continue;
            foreach (var p in new[] { (t.StartXM, t.StartYM), (t.PoseAt(t.LaunchTimeS + t.FlightEndAfterS).X, t.PoseAt(t.LaunchTimeS + t.FlightEndAfterS).Y) })
            {
                var (cx, cy) = g.WorldToCell(p.Item1, p.Item2);
                if (double.IsFinite(cx) && double.IsFinite(cy)) Grow(Math.Clamp((int)cx, 0, g.Width - 1), Math.Clamp((int)cy, 0, g.Height - 1));
            }
        }
        // Cells that changed material over the clip.
        if (only == null && first != null && last != null && first.TryOverlay(OverlayKind.Material, out var ma) && last.TryOverlay(OverlayKind.Material, out var mb))
        {
            int n = Math.Min(ma.Length, mb.Length);
            for (int i = 0; i < n; i++)
                if (ma[i] != mb[i]) Grow(i % g.Width, i / g.Width);
        }
        if (x1 < x0) return (0, 0, g.Width, g.Height);
        return FitAspect(x0, y0, x1, y1, marginFrac, g);
    }

    /// <summary>Shift a rectangle inside the grid (shrinking it only if it is bigger than the grid).</summary>
    public static (int X, int Y, int W, int H) FitInGrid(int x, int y, int w, int h, GridInfo g)
    {
        w = Math.Min(w, g.Width); h = Math.Min(h, g.Height);
        x = Math.Clamp(x, 0, g.Width - w); y = Math.Clamp(y, 0, g.Height - h);
        return (x, y, w, h);
    }
}
