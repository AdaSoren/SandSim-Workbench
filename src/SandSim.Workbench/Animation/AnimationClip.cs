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
public sealed class AnimationClip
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
    }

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
    public FrameSample Sample(double simTimeS) => Sample(_times, simTimeS, Spec.Render.Interpolation);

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
    /// Bodies present in only one frame are shown from that frame.
    /// </summary>
    public List<BodyState> BodiesAt(double simTimeS)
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

    /// <summary>The crop rectangle in cells for the spec's crop mode (computed once per clip).</summary>
    public (int X, int Y, int W, int H) CropRect() => _crop ??= ComputeCrop();

    private (int X, int Y, int W, int H) ComputeCrop()
    {
        if (Frames.Count == 0) return (0, 0, 1, 1);
        var g = Frames[^1].Grid;
        var r = Spec.Render;
        if (r.Crop == CropMode.Manual && r.CropW > 0 && r.CropH > 0)
        {
            int x = Math.Clamp(r.CropX, 0, g.Width - 1), y = Math.Clamp(r.CropY, 0, g.Height - 1);
            return (x, y, Math.Clamp(r.CropW, 1, g.Width - x), Math.Clamp(r.CropH, 1, g.Height - y));
        }
        if (r.Crop == CropMode.Full) return (0, 0, g.Width, g.Height);
        return EventCrop(g, r.CropMargin);
    }

    private (int X, int Y, int W, int H) EventCrop(GridInfo g, double marginFrac)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        void Grow(int x, int y) { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        var ids = new HashSet<int>(Moments.Select(m => m.EventId));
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
        if (first != null && last != null && first.TryOverlay(OverlayKind.Material, out var ma) && last.TryOverlay(OverlayKind.Material, out var mb))
        {
            int n = Math.Min(ma.Length, mb.Length);
            for (int i = 0; i < n; i++)
                if (ma[i] != mb[i]) Grow(i % g.Width, i / g.Width);
        }
        if (x1 < x0) return (0, 0, g.Width, g.Height);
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

    /// <summary>Shift a rectangle inside the grid (shrinking it only if it is bigger than the grid).</summary>
    private static (int X, int Y, int W, int H) FitInGrid(int x, int y, int w, int h, GridInfo g)
    {
        w = Math.Min(w, g.Width); h = Math.Min(h, g.Height);
        x = Math.Clamp(x, 0, g.Width - w); y = Math.Clamp(y, 0, g.Height - h);
        return (x, y, w, h);
    }
}
