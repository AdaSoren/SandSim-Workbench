using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;

namespace SandSim.Workbench.Animation;

/// <summary>Where the fastest-mover speed of a frame came from.</summary>
public enum MoverSource
{
    /// <summary>No usable data (fewer than two frames, or nothing recorded): the clip plays at the fast rate.</summary>
    None = 0,
    /// <summary>The model's Speed overlay (m/s per cell), plus bodies when the model reports them.</summary>
    SpeedOverlay = 1,
    /// <summary>Body velocities only (the model reports bodies but no Speed overlay).</summary>
    Bodies = 2,
    /// <summary>Rough: how far changed cells reach between consecutive recorded frames (Material overlay), per second.</summary>
    Displacement = 3,
}

/// <summary>How the fastest-mover speed becomes a rate.</summary>
public enum MoverMapping
{
    /// <summary>Linear in log(speed) → log(rate) between the still speed (fastest rate) and the reference speed (slowest rate). Default.</summary>
    Log = 0,
    /// <summary>
    /// rate = screen speed / speed, clamped to [slowest, fastest]: the fastest mover always covers the same sim distance
    /// per video second, so it crosses the picture at a constant on-screen speed.
    /// </summary>
    ConstantScreenSpeed = 1,
}

/// <summary>Settings for the "mover" preset (see <see cref="FastestMover"/>). Stored in the spec so it can be re-applied.</summary>
public sealed class MoverPresetOptions
{
    /// <summary>Speed → rate mapping (A/B test requested by Jon, 10 Dec).</summary>
    public MoverMapping Mapping { get; set; } = MoverMapping.Log;
    /// <summary>
    /// <see cref="MoverMapping.ConstantScreenSpeed"/> only: sim metres the fastest mover covers per video second.
    /// 0 = slowest rate × reference speed (so the reference speed plays at the slowest rate). With
    /// <see cref="TargetDurationS"/> &gt; 0 it is solved to hit the target instead.
    /// </summary>
    public double ScreenSpeedMs { get; set; }
    /// <summary>Rate when the fastest mover is at or above <see cref="ReferenceSpeedMs"/>.</summary>
    public double SlowRate { get; set; } = 0.001;
    /// <summary>Rate when everything is at or below <see cref="StillSpeedMs"/> (unless <see cref="TargetDurationS"/> picks it).</summary>
    public double FastRate { get; set; } = 0.1;
    /// <summary>Speed (m/s) that gets the slow rate. 0 = the fastest launched projectile's speed, else <see cref="FastestMover.DefaultReferenceSpeedMs"/>.</summary>
    public double ReferenceSpeedMs { get; set; }
    /// <summary>
    /// Speed (m/s) at or below which things count as still (fast rate). 0 = the reference speed / 20 (50 m/s for a
    /// 1 km/s slug): in zero-G, debris keeps flying at hundreds of m/s for the whole clip, so a fixed 1 m/s never
    /// lets the clip speed up.
    /// </summary>
    public double StillSpeedMs { get; set; }
    /// <summary>
    /// Smoothing, as video seconds per decade of rate change: the rate eases at most one decade (×10) per this many
    /// seconds of video. Slow motion starts early enough to be fully slow when the fast thing appears and is never
    /// averaged away; the speed-up afterwards is gradual. 0 = no smoothing (the curve still eases between frames).
    /// </summary>
    public double RampVideoS { get; set; } = 0.5;
    /// <summary>Outliers: the reported speed is one that at least this many cells (or a body of at least this many cells) reach.</summary>
    public int MinCells { get; set; } = 4;
    /// <summary>Outliers: ...and at least this fraction of the moving cells (0.005 = the 99.5th percentile of moving cells).</summary>
    public double TopFraction { get; set; } = 0.005;
    /// <summary>"auto" (Speed overlay, else bodies, else displacement), "speed", "bodies" or "displacement".</summary>
    public string Source { get; set; } = "auto";
    /// <summary>Only count movers inside the framed region (the crop). Off = the whole grid.</summary>
    public bool CropOnly { get; set; } = true;
    /// <summary>
    /// If &gt; 0, the clip is made to last this long (video seconds): log mapping solves the fastest rate; constant
    /// screen speed solves the screen speed. 0 = use <see cref="FastRate"/> / <see cref="ScreenSpeedMs"/> as set.
    /// </summary>
    public double TargetDurationS { get; set; } = 10;
}

/// <summary>Fastest-mover speed at one recorded frame.</summary>
public readonly record struct MoverSample(double SimTimeS, double SpeedMs);

/// <summary>Per-frame fastest-mover speeds over a clip range, and where they came from.</summary>
public sealed class MoverTrack
{
    public MoverSource Source { get; init; }
    public IReadOnlyList<MoverSample> Samples { get; init; } = Array.Empty<MoverSample>();
    /// <summary>One line for the UI / log: which data was used and why.</summary>
    public string Note { get; init; } = "";
    public double MaxSpeedMs => Samples.Count == 0 ? 0 : Samples.Max(s => s.SpeedMs);
}

/// <summary>
/// "Fastest mover" time curve: the playback rate follows the fastest thing moving at each moment. Fast things give slow
/// motion, and the clip speeds up as things settle. The mapping is linear in log(speed) → log(rate), clamped between
/// <see cref="MoverPresetOptions.StillSpeedMs"/> (fast rate) and the reference speed (slow rate), then smoothed in video
/// time. One key per recorded frame (thinned where flat), eased by the spec's easing.
/// </summary>
public static class FastestMover
{
    /// <summary>Reference speed used when no projectile is known.</summary>
    public const double DefaultReferenceSpeedMs = 1000;
    /// <summary>Speeds above this are treated as bad data and ignored.</summary>
    public const double MaxPlausibleSpeedMs = 1e5;
    /// <summary>Cells at or below this speed do not count as moving when taking the percentile of the Speed overlay.</summary>
    public const double MovingSpeedMs = 1;
    /// <summary>Automatic still speed = reference speed / this.</summary>
    public const double AutoStillRatio = 20;

    /// <summary>"log" → Log; "inverse", "constant-screen-speed", "constantScreenSpeed", "screen" → ConstantScreenSpeed. Null if unknown.</summary>
    public static MoverMapping? ParseMapping(string? s) => (s ?? "").Trim().ToLowerInvariant().Replace("-", "").Replace("_", "") switch
    {
        "log" or "loglog" => MoverMapping.Log,
        "inverse" or "constantscreenspeed" or "screen" or "screenspeed" => MoverMapping.ConstantScreenSpeed,
        _ => null,
    };

    /// <summary>The still speed: the option if set, else reference / <see cref="AutoStillRatio"/>.</summary>
    public static double ResolveStillSpeed(MoverPresetOptions o, double refSpeed) =>
        o.StillSpeedMs > 0 && double.IsFinite(o.StillSpeedMs) ? o.StillSpeedMs : Math.Max(1e-6, refSpeed / AutoStillRatio);

    // ------------------------------------------------------------------ measurement

    /// <summary>The data source to use for these frames ("auto" picks the best one recorded).</summary>
    public static MoverSource PickSource(IReadOnlyList<TimelineFrame> frames, string? request)
    {
        if (frames.Count == 0) return MoverSource.None;
        bool speed = frames.Any(f => f.Snapshot.Overlays.ContainsKey(OverlayKind.Speed));
        bool bodies = frames.Any(f => f.Snapshot.Bodies.Count > 0);
        bool material = frames.Count >= 2 && frames.Any(f => f.Snapshot.Overlays.ContainsKey(OverlayKind.Material));
        string r = (request ?? "auto").Trim().ToLowerInvariant();
        if (r == "speed" && speed) return MoverSource.SpeedOverlay;
        if (r == "bodies" && bodies) return MoverSource.Bodies;
        if (r == "displacement" && material) return MoverSource.Displacement;
        if (speed) return MoverSource.SpeedOverlay;
        if (bodies) return MoverSource.Bodies;
        if (material) return MoverSource.Displacement;
        return MoverSource.None;
    }

    /// <summary>
    /// Fastest-mover speed at every recorded frame in [start, end] (frames at the same sim time are merged, taking the
    /// faster). <paramref name="region"/> limits it to a cell rectangle (null = whole grid).
    /// </summary>
    public static MoverTrack Measure(IReadOnlyList<TimelineFrame> frames, double startSimS, double endSimS,
        (int X, int Y, int W, int H)? region, MoverPresetOptions o)
    {
        var source = PickSource(frames, o.Source);
        string requested = (o.Source ?? "auto").Trim().ToLowerInvariant();
        var samples = new List<MoverSample>();
        var scratch = new List<float>();
        int minCells = Math.Max(1, o.MinCells);
        int prev = -1;
        for (int i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            if (f.SimTime < startSimS - 1e-12 || f.SimTime > endSimS + 1e-12) { if (f.SimTime < startSimS) prev = i; continue; }
            var snap = f.Snapshot;
            var g = snap.Grid;
            var rect = ClampRegion(region, g);
            double v = 0;
            switch (source)
            {
                case MoverSource.SpeedOverlay:
                    // A frame without the overlay is skipped (reading it as "still" would flash the fast rate).
                    if (!snap.Overlays.TryGetValue(OverlayKind.Speed, out var sp)) continue;
                    v = FastestInOverlay(sp, g, rect, minCells, o.TopFraction, MovingSpeedMs, scratch);
                    v = Math.Max(v, FastestBody(snap.Bodies, g, rect, minCells));
                    break;
                case MoverSource.Bodies:
                    v = FastestBody(snap.Bodies, g, rect, minCells);
                    break;
                case MoverSource.Displacement:
                    if (prev >= 0)
                    {
                        var pf = frames[prev];
                        double dt = f.SimTime - pf.SimTime;
                        if (dt > 0 && pf.Snapshot.Grid.Width == g.Width && pf.Snapshot.Grid.Height == g.Height
                            && pf.Snapshot.Overlays.TryGetValue(OverlayKind.Material, out var ma) && snap.Overlays.TryGetValue(OverlayKind.Material, out var mb))
                            v = FastestByDisplacement(ma, mb, g, rect, dt, minCells, scratch);
                        else if (samples.Count > 0 && dt <= 0)
                            v = samples[^1].SpeedMs; // same-time duplicate: keep the speed measured for that time
                    }
                    break;
            }
            if (!double.IsFinite(v) || v < 0) v = 0;
            if (samples.Count > 0 && Math.Abs(samples[^1].SimTimeS - f.SimTime) <= 1e-12)
                samples[^1] = samples[^1] with { SpeedMs = Math.Max(samples[^1].SpeedMs, v) };
            else
                samples.Add(new MoverSample(f.SimTime, v));
            // Displacement needs a frame strictly earlier in time.
            if (prev < 0 || frames[prev].SimTime < f.SimTime) prev = i;
        }

        string note = source switch
        {
            MoverSource.SpeedOverlay => "Speed overlay" + (frames.Any(f => f.Snapshot.Bodies.Count > 0) ? " and body velocities" : ""),
            MoverSource.Bodies => "body velocities (this model records no Speed overlay)",
            MoverSource.Displacement => "rough: cell displacement between recorded frames (this model records no Speed overlay or bodies)",
            _ => "no data: playing at the fast rate",
        };
        if (requested != "auto" && SourceName(source) != requested)
            note += $" ('{requested}' not recorded)";
        return new MoverTrack { Source = source, Samples = samples, Note = note };
    }

    public static string SourceName(MoverSource s) => s switch
    {
        MoverSource.SpeedOverlay => "speed",
        MoverSource.Bodies => "bodies",
        MoverSource.Displacement => "displacement",
        _ => "none",
    };

    private static (int X, int Y, int W, int H) ClampRegion((int X, int Y, int W, int H)? region, GridInfo g)
    {
        if (region is not { } r) return (0, 0, g.Width, g.Height);
        int x0 = Math.Clamp(r.X, 0, g.Width), y0 = Math.Clamp(r.Y, 0, g.Height);
        int x1 = Math.Clamp(r.X + r.W, x0, g.Width), y1 = Math.Clamp(r.Y + r.H, y0, g.Height);
        return (x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// The speed reached by the k-th fastest moving cell in the region, k = max(minCells, topFraction × moving cells);
    /// cells at or below <paramref name="stillSpeed"/> do not count as moving. 0 if fewer than k cells move.
    /// </summary>
    public static double FastestInOverlay(float[] speed, GridInfo g, (int X, int Y, int W, int H) rect, int minCells, double topFraction, double stillSpeed, List<float>? scratch = null)
    {
        scratch ??= new List<float>();
        scratch.Clear();
        float still = (float)Math.Max(0, stillSpeed);
        for (int y = rect.Y; y < rect.Y + rect.H; y++)
        {
            int row = y * g.Width;
            for (int x = rect.X; x < rect.X + rect.W; x++)
            {
                int i = row + x;
                if (i >= speed.Length) break;
                float v = speed[i];
                if (v > still && v < MaxPlausibleSpeedMs) scratch.Add(v);
            }
        }
        int k = Math.Max(Math.Max(1, minCells), (int)Math.Ceiling(Math.Max(0, topFraction) * scratch.Count));
        if (scratch.Count < k) return 0;
        scratch.Sort();
        return scratch[scratch.Count - k];
    }

    /// <summary>
    /// Fastest body with at least <paramref name="minCells"/> cells whose centre is in the region. 0 if none. A body
    /// reported with 0 cells (size unknown, e.g. the stub's projectile, which is not drawn as cells) counts.
    /// </summary>
    public static double FastestBody(IEnumerable<BodyState> bodies, GridInfo g, (int X, int Y, int W, int H) rect, int minCells)
    {
        double best = 0;
        foreach (var b in bodies)
        {
            if (b.CellCount > 0 && b.CellCount < minCells) continue;
            var (cx, cy) = g.WorldToCell(b.XM, b.YM);
            if (!(cx >= rect.X && cx < rect.X + rect.W && cy >= rect.Y && cy < rect.Y + rect.H)) continue;
            double s = b.Speed;
            if (double.IsFinite(s) && s < MaxPlausibleSpeedMs) best = Math.Max(best, s);
        }
        return best;
    }

    /// <summary>
    /// Rough speed from two Material frames. A block moving d cells along x leaves runs of about d changed cells along
    /// its rows (and runs as long as the block is tall down its columns), so the distance is taken as the smaller of the
    /// typical row run and the typical column run (each the k-th longest, k = minCells, to skip lone flickering cells).
    /// Capped by the mover's own size, so fast small things read low; melting or burning reads as motion.
    /// </summary>
    public static double FastestByDisplacement(float[] a, float[] b, GridInfo g, (int X, int Y, int W, int H) rect, double dtS, int minCells, List<float>? scratch = null)
    {
        if (!(dtS > 0)) return 0;
        scratch ??= new List<float>();
        int n = Math.Min(a.Length, b.Length);
        bool Changed(int x, int y) { int i = y * g.Width + x; return i < n && a[i] != b[i]; }
        int k = Math.Max(1, minCells);
        double KthLongest()
        {
            if (scratch.Count == 0) return 0;
            scratch.Sort();
            return scratch[Math.Max(0, scratch.Count - k)];
        }
        scratch.Clear();
        for (int y = rect.Y; y < rect.Y + rect.H; y++)
        {
            int run = 0, best = 0;
            for (int x = rect.X; x < rect.X + rect.W; x++) { run = Changed(x, y) ? run + 1 : 0; if (run > best) best = run; }
            if (best > 0) scratch.Add(best);
        }
        if (scratch.Count < k) return 0; // fewer than k rows changed at all: noise
        double rowRun = KthLongest();
        scratch.Clear();
        for (int x = rect.X; x < rect.X + rect.W; x++)
        {
            int run = 0, best = 0;
            for (int y = rect.Y; y < rect.Y + rect.H; y++) { run = Changed(x, y) ? run + 1 : 0; if (run > best) best = run; }
            if (best > 0) scratch.Add(best);
        }
        if (scratch.Count < k) return 0;
        double cells = Math.Min(rowRun, KthLongest());
        return Math.Min(MaxPlausibleSpeedMs, cells * g.CellSizeM / dtS);
    }

    /// <summary>The reference speed: the option if set, else the fastest projectile launched, else <see cref="DefaultReferenceSpeedMs"/>.</summary>
    public static double ResolveReferenceSpeed(MoverPresetOptions o, IEnumerable<ProjectileTrack>? tracks)
    {
        if (o.ReferenceSpeedMs > 0 && double.IsFinite(o.ReferenceSpeedMs)) return o.ReferenceSpeedMs;
        double best = 0;
        if (tracks != null)
            foreach (var t in tracks)
                if (double.IsFinite(t.Speed)) best = Math.Max(best, t.Speed);
        return best > 0 ? best : DefaultReferenceSpeedMs;
    }

    // ------------------------------------------------------------------ mapping

    /// <summary>
    /// Speed → rate. At or below <paramref name="stillSpeed"/>: <paramref name="fast"/>; at or above
    /// <paramref name="refSpeed"/>: <paramref name="slow"/>; between: linear in log(speed) → log(rate). Never increases
    /// with speed; always within [slow, fast].
    /// </summary>
    public static double RateForSpeed(double speed, double slow, double fast, double stillSpeed, double refSpeed)
    {
        slow = Math.Clamp(slow, TimeCurve.MinRate, TimeCurve.MaxRate);
        fast = Math.Clamp(Math.Max(fast, slow), TimeCurve.MinRate, TimeCurve.MaxRate);
        stillSpeed = Math.Max(1e-9, stillSpeed);
        if (!(speed > stillSpeed)) return fast;
        if (!(refSpeed > stillSpeed) || speed >= refSpeed) return slow;
        double f = Math.Log(speed / stillSpeed) / Math.Log(refSpeed / stillSpeed);
        return Math.Exp(Math.Log(fast) + f * (Math.Log(slow) - Math.Log(fast)));
    }

    /// <summary>
    /// Constant screen speed: rate = <paramref name="screenSpeed"/> / speed (sim metres per video second divided by
    /// m/s), clamped to [slow, fast]. Within the clamp, rate × speed is the same for every speed, so the fastest mover
    /// crosses the picture at the same pace. Never increases with speed. Still (0 or NaN) → fast.
    /// </summary>
    public static double RateForSpeedInverse(double speed, double slow, double fast, double screenSpeed)
    {
        slow = Math.Clamp(slow, TimeCurve.MinRate, TimeCurve.MaxRate);
        fast = Math.Clamp(Math.Max(fast, slow), TimeCurve.MinRate, TimeCurve.MaxRate);
        if (!(speed > 0) || !(screenSpeed > 0)) return !(screenSpeed > 0) ? slow : fast;
        return Math.Clamp(screenSpeed / speed, slow, fast);
    }

    /// <summary>The screen speed for the inverse mapping when not solved: the option if set, else slow × reference.</summary>
    public static double ResolveScreenSpeed(MoverPresetOptions o, double refSpeed) =>
        o.ScreenSpeedMs > 0 && double.IsFinite(o.ScreenSpeedMs) ? o.ScreenSpeedMs : Math.Clamp(o.SlowRate, TimeCurve.MinRate, TimeCurve.MaxRate) * refSpeed;

    /// <summary>
    /// Ease per-frame rates so log(rate) changes by at most one decade per <paramref name="videoSPerDecade"/> seconds of
    /// the resulting video. Only ever lowers rates: a backward pass starts slow motion early enough to reach the slow
    /// rate by the time the fast thing appears, a forward pass lets the rate climb back gradually. So slow motion is
    /// never averaged away, and the rate is continuous in video time. Video time is measured with the eased rates
    /// themselves (log-rate linear between samples), so the ramps last as long on screen as asked. 0 = no easing.
    /// </summary>
    public static double[] SmoothRates(IReadOnlyList<double> simTimes, IReadOnlyList<double> rates, double videoSPerDecade)
    {
        int n = rates.Count;
        var log = new double[n];
        for (int i = 0; i < n; i++) log[i] = Math.Log(Math.Clamp(rates[i], TimeCurve.MinRate, TimeCurve.MaxRate));
        if (n < 2 || !(videoSPerDecade > 0)) return rates.Select(r => Math.Clamp(r, TimeCurve.MinRate, TimeCurve.MaxRate)).ToArray();
        double slew = Math.Log(10) / videoSPerDecade; // max |d log(rate) / d video s|

        // Backward: rate may rise going back in time only as fast as the slew allows (slowing down ahead of a fast thing).
        for (int i = n - 2; i >= 0; i--)
            log[i] = Math.Min(log[i], MaxRise(log[i + 1], log[i], simTimes[i + 1] - simTimes[i], slew));
        // Forward: rate rises after a fast thing has gone only as fast as the slew allows.
        for (int i = 1; i < n; i++)
            log[i] = Math.Min(log[i], MaxRise(log[i - 1], log[i], simTimes[i] - simTimes[i - 1], slew));
        return log.Select(Math.Exp).ToArray();
    }

    /// <summary>
    /// Largest log-rate b in [from, toward] reachable from <paramref name="from"/> over <paramref name="dtSim"/> of sim.
    /// With log(rate) linear in sim time between samples, d log(rate)/d video = (b − from) / dt × rate, steepest at the
    /// fast end, so the limit is (b − from) × e^b ≤ slew × dt. Returns <paramref name="toward"/> when it is not above
    /// <paramref name="from"/>.
    /// </summary>
    private static double MaxRise(double from, double toward, double dtSim, double slew)
    {
        if (toward <= from || !(dtSim > 0)) return toward <= from ? toward : from;
        double budget = slew * dtSim;
        if ((toward - from) * Math.Exp(toward) <= budget) return toward;
        double lo = from, hi = toward; // (b − from)·e^b rises with b
        for (int k = 0; k < 50; k++)
        {
            double mid = 0.5 * (lo + hi);
            if ((mid - from) * Math.Exp(mid) <= budget) lo = mid; else hi = mid;
        }
        return lo;
    }

    // ------------------------------------------------------------------ keys

    /// <summary>What the preset produced for a clip (the UI shows the source, the solved fast rate and the speed line).</summary>
    /// <remarks><see cref="ScreenSpeedMs"/> is the constant-screen-speed mapping's sim m per video s (NaN for the log mapping).</remarks>
    public sealed record Result(List<RateKey> Keys, double FastRate, double ReferenceSpeedMs, double StillSpeedMs, MoverTrack Track, double ScreenSpeedMs = double.NaN);

    /// <summary>
    /// Run the preset against a clip built from the spec (its range, crop and projectile tracks are used; its keys are
    /// not). Options come from <see cref="AnimationSpec.Mover"/>.
    /// </summary>
    public static Result ForClip(AnimationClip probe) => ForClip(probe, MeasureClip(probe));

    /// <summary>Same, with a measurement made earlier by <see cref="MeasureClip"/> (it only depends on <see cref="MeasureKey"/>).</summary>
    public static Result ForClip(AnimationClip probe, MoverTrack track)
    {
        var o = probe.Spec.Mover;
        var ids = new HashSet<int>(probe.Moments.Select(m => m.EventId));
        double refSpeed = ResolveReferenceSpeed(o, probe.Tracks.Where(t => ids.Count == 0 || ids.Contains(t.EventId)));
        if (o.Mapping == MoverMapping.ConstantScreenSpeed)
        {
            var (ik, ifast, screen) = BuildInverse(track, probe.StartSimS, probe.EndSimS, o, refSpeed, probe.Spec.Easing);
            return new Result(ik, ifast, refSpeed, ResolveStillSpeed(o, refSpeed), track, screen);
        }
        var (keys, fast) = Build(track, probe.StartSimS, probe.EndSimS, o, refSpeed, probe.Spec.Easing);
        return new Result(keys, fast, refSpeed, ResolveStillSpeed(o, refSpeed), track);
    }

    /// <summary>Measure the fastest mover over a clip's range (inside its crop if <see cref="MoverPresetOptions.CropOnly"/>).</summary>
    public static MoverTrack MeasureClip(AnimationClip probe)
    {
        var o = probe.Spec.Mover;
        (int, int, int, int)? region = o.CropOnly ? probe.CropRect() : null;
        return Measure(probe.Frames, probe.StartSimS, probe.EndSimS, region, o);
    }

    /// <summary>Everything a measurement depends on besides the frames themselves (for caching).</summary>
    public static string MeasureKey(AnimationClip probe)
    {
        var o = probe.Spec.Mover;
        var r = o.CropOnly ? probe.CropRect() : (0, 0, 0, 0);
        return FormattableString.Invariant($"{probe.Frames.Count}|{probe.StartSimS:R}|{probe.EndSimS:R}|{r}|{o.Source}|{o.MinCells}|{o.TopFraction:R}|{o.CropOnly}");
    }

    /// <summary>
    /// Keys for a given fast rate: one per sample (rates smoothed), flat runs thinned, plus keys at the range ends.
    /// <paramref name="screenSpeed"/> &gt; 0 selects the constant-screen-speed mapping with that screen speed; otherwise
    /// the log mapping.
    /// </summary>
    public static List<RateKey> BuildKeys(MoverTrack track, double startSimS, double endSimS, MoverPresetOptions o, double refSpeed, double fast, double screenSpeed = 0)
    {
        double slow = Math.Clamp(o.SlowRate, TimeCurve.MinRate, TimeCurve.MaxRate);
        fast = Math.Clamp(Math.Max(fast, slow), TimeCurve.MinRate, TimeCurve.MaxRate);
        var s = track.Samples.Where(x => x.SimTimeS >= startSimS - 1e-12 && x.SimTimeS <= endSimS + 1e-12).ToList();
        if (s.Count == 0) return new List<RateKey> { new(startSimS, fast) };
        var times = s.Select(x => x.SimTimeS).ToArray();
        double still = ResolveStillSpeed(o, refSpeed);
        var raw = screenSpeed > 0
            ? s.Select(x => RateForSpeedInverse(x.SpeedMs, slow, fast, screenSpeed)).ToArray()
            : s.Select(x => RateForSpeed(x.SpeedMs, slow, fast, still, refSpeed)).ToArray();
        var rates = SmoothRates(times, raw, o.RampVideoS);

        var keys = new List<RateKey>();
        if (times[0] > startSimS + 1e-12) keys.Add(new RateKey(startSimS, rates[0]));
        for (int i = 0; i < times.Length; i++)
        {
            // Thin: drop a key whose rate matches both neighbours (within 0.5 %); the curve is unchanged.
            if (i > 0 && i + 1 < times.Length && Math.Abs(Math.Log(rates[i] / rates[i - 1])) < 0.005 && Math.Abs(Math.Log(rates[i + 1] / rates[i])) < 0.005)
                continue;
            keys.Add(new RateKey(times[i], rates[i]));
        }
        if (times[^1] < endSimS - 1e-12) keys.Add(new RateKey(endSimS, rates[^1]));
        return keys;
    }

    /// <summary>
    /// Keys for the "mover" preset. If <see cref="MoverPresetOptions.TargetDurationS"/> &gt; 0 the fast rate is solved
    /// (bisection in log space) so the clip lasts that long; the slow rate is never changed to fit.
    /// </summary>
    public static (List<RateKey> Keys, double FastRate) Build(MoverTrack track, double startSimS, double endSimS, MoverPresetOptions o, double refSpeed, RateEasing easing = RateEasing.Smooth)
    {
        double slow = Math.Clamp(o.SlowRate, TimeCurve.MinRate, TimeCurve.MaxRate);
        if (!(o.TargetDurationS > 0))
        {
            double f = Math.Max(slow, o.FastRate);
            return (BuildKeys(track, startSimS, endSimS, o, refSpeed, f), f);
        }
        double Duration(double fast) => new TimeCurve(startSimS, endSimS, BuildKeys(track, startSimS, endSimS, o, refSpeed, fast), easing).DurationS;
        double lo = slow, hi = Math.Max(slow, 1e3), target = o.TargetDurationS;
        if (Duration(lo) <= target) return (BuildKeys(track, startSimS, endSimS, o, refSpeed, lo), lo);
        if (Duration(hi) >= target) return (BuildKeys(track, startSimS, endSimS, o, refSpeed, hi), hi);
        for (int i = 0; i < 60; i++)
        {
            double mid = Math.Sqrt(lo * hi);
            if (Duration(mid) > target) lo = mid; else hi = mid;
            if (hi / lo < 1 + 1e-4) break;
        }
        double fastRate = Math.Sqrt(lo * hi);
        return (BuildKeys(track, startSimS, endSimS, o, refSpeed, fastRate), fastRate);
    }

    /// <summary>
    /// Keys for the constant-screen-speed mapping, clamped to [slowest, fastest] as set. Without a target the screen
    /// speed comes from <see cref="ResolveScreenSpeed"/>. With <see cref="MoverPresetOptions.TargetDurationS"/> &gt; 0
    /// the screen speed is solved (bisection in log space) so the clip lasts that long; the clamp stays as set (a still
    /// moment would otherwise map to the ceiling and flash by). So, unlike the log mapping, a short target can make the
    /// impact itself play faster than the slowest rate. If even all-slow or all-fast cannot reach the target, the
    /// nearest end is used.
    /// </summary>
    public static (List<RateKey> Keys, double FastRate, double ScreenSpeedMs) BuildInverse(MoverTrack track, double startSimS, double endSimS, MoverPresetOptions o, double refSpeed, RateEasing easing = RateEasing.Smooth)
    {
        double slow = Math.Clamp(o.SlowRate, TimeCurve.MinRate, TimeCurve.MaxRate);
        double fast = Math.Max(slow, o.FastRate);
        if (!(o.TargetDurationS > 0))
        {
            double d0 = ResolveScreenSpeed(o, refSpeed);
            return (BuildKeys(track, startSimS, endSimS, o, refSpeed, fast, d0), fast, d0);
        }
        double Duration(double d) => new TimeCurve(startSimS, endSimS, BuildKeys(track, startSimS, endSimS, o, refSpeed, fast, d), easing).DurationS;
        // Below slow × slowest moving speed everything moving is at the slowest rate; above fast × fastest speed
        // everything is at the fastest rate: nothing changes outside that range.
        var moving = track.Samples.Where(x => x.SimTimeS >= startSimS - 1e-12 && x.SimTimeS <= endSimS + 1e-12 && x.SpeedMs > 0).Select(x => x.SpeedMs).ToList();
        double lo = moving.Count > 0 ? slow * moving.Min() : 1e-9, hi = moving.Count > 0 ? fast * moving.Max() : 1e9, target = o.TargetDurationS;
        if (!(hi > lo)) hi = lo * 2;
        // Duration falls as the screen speed rises. At the ends the clamp takes over (all slow / all fast).
        if (Duration(lo) <= target) return (BuildKeys(track, startSimS, endSimS, o, refSpeed, fast, lo), fast, lo);
        if (Duration(hi) >= target) return (BuildKeys(track, startSimS, endSimS, o, refSpeed, fast, hi), fast, hi);
        for (int i = 0; i < 80; i++)
        {
            double mid = Math.Sqrt(lo * hi);
            if (Duration(mid) > target) lo = mid; else hi = mid;
            if (hi / lo < 1 + 1e-4) break;
        }
        double d = Math.Sqrt(lo * hi);
        return (BuildKeys(track, startSimS, endSimS, o, refSpeed, fast, d), fast, d);
    }
}
