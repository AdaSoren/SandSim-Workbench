using System;
using System.Collections.Generic;
using System.Linq;

namespace SandSim.Workbench.Animation;

/// <summary>
/// One rate keyframe. <see cref="Rate"/> is sim seconds per output (video) second at <see cref="SimTimeS"/>:
/// 0.001 plays 1 ms of sim time per video second (slow motion), 10 plays 10 s per video second.
/// <see cref="HoldS"/> freezes sim time at this key for that many video seconds (a freeze frame) before
/// playing on.
/// </summary>
public sealed class RateKey
{
    public double SimTimeS { get; set; }
    public double Rate { get; set; } = 1;
    public double HoldS { get; set; }
    /// <summary>Optional label shown in the key list and on the scrub bar ("impact", "venting").</summary>
    public string? Label { get; set; }

    public RateKey() { }
    public RateKey(double simTimeS, double rate, double holdS = 0, string? label = null)
    {
        SimTimeS = simTimeS; Rate = rate; HoldS = holdS; Label = label;
    }

    public RateKey Clone() => new(SimTimeS, Rate, HoldS, Label);
    public override string ToString() => $"t={SimTimeS:G6}s x{Rate:G4}" + (HoldS > 0 ? $" hold {HoldS:G3}s" : "");
}

/// <summary>How the rate moves between two keys.</summary>
public enum RateEasing
{
    /// <summary>Log-rate follows a smoothstep between keys: no kink at a key, so the speed-up / slow-down is felt as a ramp. Default.</summary>
    Smooth = 0,
    /// <summary>Log-rate is linear in sim time between keys (exponential rate ramp).</summary>
    LogLinear = 1,
    /// <summary>Rate stays at the earlier key's value until the next key (hard cuts).</summary>
    Step = 2,
}

/// <summary>
/// Maps output (video) time to sim time and back. The curve is defined by rate keys placed on the sim-time axis
/// (the natural place: "x0.001 from the impact at 12.3 ms"). Between keys the log of the rate is interpolated
/// (eased by default), and video time is the integral of 1/rate over sim time, plus any holds.
///
/// Built once into a monotone table (sim time ↔ video time), so lookups are a binary search. Immutable.
/// </summary>
public sealed class TimeCurve
{
    public const double MinRate = 1e-7;
    public const double MaxRate = 1e4;
    /// <summary>Integration samples per key segment (Gauss-Legendre on a smooth log-rate; error far below a video frame).</summary>
    private const int SamplesPerSegment = 96;

    private readonly double[] _sim;    // table: sim time (non-decreasing; repeated at holds)
    private readonly double[] _video;  // table: video time (strictly increasing)
    private readonly RateKey[] _keys;

    public double StartSimS { get; }
    public double EndSimS { get; }
    public RateEasing Easing { get; }
    public IReadOnlyList<RateKey> Keys => _keys;
    /// <summary>Total output length, video seconds.</summary>
    public double DurationS => _video[^1];

    /// <param name="startSimS">First sim time shown (video time 0).</param>
    /// <param name="endSimS">Last sim time shown.</param>
    /// <param name="keys">Rate keys; keys outside the range still shape the rate inside it. No keys = rate 1.</param>
    public TimeCurve(double startSimS, double endSimS, IEnumerable<RateKey>? keys, RateEasing easing = RateEasing.Smooth)
    {
        if (!double.IsFinite(startSimS) || !double.IsFinite(endSimS))
            throw new ArgumentException("Sim range must be finite.");
        if (endSimS < startSimS) (startSimS, endSimS) = (endSimS, startSimS);
        StartSimS = startSimS;
        EndSimS = endSimS;
        Easing = easing;
        _keys = (keys ?? Array.Empty<RateKey>())
            .Where(k => double.IsFinite(k.SimTimeS) && double.IsFinite(k.Rate) && k.Rate > 0)
            .Select(k => new RateKey(k.SimTimeS, Math.Clamp(k.Rate, MinRate, MaxRate), double.IsFinite(k.HoldS) ? Math.Max(0, k.HoldS) : 0, k.Label))
            .OrderBy(k => k.SimTimeS)
            .ToArray();

        // Segment boundaries: range ends plus every key inside the range.
        var cuts = new List<double> { startSimS };
        foreach (var k in _keys)
            if (k.SimTimeS > startSimS && k.SimTimeS < endSimS && !SameTime(k.SimTimeS, startSimS) && !SameTime(k.SimTimeS, endSimS)
                && !SameTime(k.SimTimeS, cuts[^1])) cuts.Add(k.SimTimeS);
        cuts.Add(endSimS);

        var sim = new List<double>();
        var video = new List<double>();
        double v = 0;
        sim.Add(startSimS); video.Add(0);
        v = AddHolds(startSimS, v, sim, video);
        for (int c = 0; c + 1 < cuts.Count; c++)
        {
            double a = cuts[c], b = cuts[c + 1];
            if (b <= a) continue;
            int n = SamplesPerSegment;
            double h = (b - a) / n;
            for (int i = 1; i <= n; i++)
            {
                double t0 = a + (i - 1) * h, t1 = a + i * h;
                // Two-point Gauss-Legendre on 1/rate over [t0, t1]: never samples the ends, so a Step rate change at a
                // key (a segment boundary) is integrated exactly.
                double mid = 0.5 * (t0 + t1), off = 0.5 * (t1 - t0) / Math.Sqrt(3);
                v += 0.5 * (t1 - t0) * (1 / RateAt(mid - off) + 1 / RateAt(mid + off));
                sim.Add(t1); video.Add(v);
            }
            v = AddHolds(b, v, sim, video);
        }
        if (endSimS == startSimS && video[^1] <= 0)
        {
            // Zero-length range with no hold: give it one video frame's worth so callers never divide by zero.
            sim.Add(endSimS); video.Add(1e-6);
        }
        _sim = sim.ToArray();
        _video = video.ToArray();
    }

    private double AddHolds(double at, double v, List<double> sim, List<double> video)
    {
        double hold = 0;
        foreach (var k in _keys)
            if (SameTime(k.SimTimeS, at))
                hold += k.HoldS;
        if (hold > 0)
        {
            v += hold;
            sim.Add(at); video.Add(v);
        }
        return v;
    }

    /// <summary>Rate (sim s per video s) at a sim time, eased between keys. Ignores holds.</summary>
    public double RateAt(double simTimeS)
    {
        var k = _keys;
        if (k.Length == 0) return 1;
        if (simTimeS <= k[0].SimTimeS) return k[0].Rate;
        if (simTimeS >= k[^1].SimTimeS) return k[^1].Rate;
        // First key with SimTimeS >= t (binary search: the fastest-mover preset makes hundreds of keys).
        int lo0 = 1, hi = k.Length - 1;
        while (lo0 < hi)
        {
            int mid = (lo0 + hi) >> 1;
            if (k[mid].SimTimeS < simTimeS) lo0 = mid + 1; else hi = mid;
        }
        var a = k[hi - 1];
        var b = k[hi];
        double span = b.SimTimeS - a.SimTimeS;
        if (span <= 0) return b.Rate;
        double s = (simTimeS - a.SimTimeS) / span;
        double la = Math.Log(a.Rate), lb = Math.Log(b.Rate);
        double w = Easing switch
        {
            RateEasing.Step => 0,
            RateEasing.LogLinear => s,
            _ => s * s * (3 - 2 * s),
        };
        return Math.Exp(la + (lb - la) * w);
    }

    /// <summary>Sim time shown at a video time. Clamped to the range. Flat during holds.</summary>
    public double SimTimeAt(double videoS)
    {
        if (!(videoS > 0)) return _sim[0];
        if (videoS >= _video[^1]) return _sim[^1];
        int i = Array.BinarySearch(_video, videoS);
        if (i >= 0) return _sim[i];
        i = ~i; // first index with _video[i] > videoS; i >= 1 here
        double v0 = _video[i - 1], v1 = _video[i];
        double s0 = _sim[i - 1], s1 = _sim[i];
        if (s1 == s0) return s0; // hold
        // Inside one integration sample the rate is nearly constant: invert by linear interpolation.
        return s0 + (s1 - s0) * (videoS - v0) / (v1 - v0);
    }

    /// <summary>Video time at which a sim time is first shown (start of a hold there). Clamped.</summary>
    public double VideoTimeAt(double simTimeS)
    {
        if (simTimeS <= _sim[0]) return 0;
        if (simTimeS >= _sim[^1])
        {
            // First index of the final sim time (before any trailing hold).
            int j = _sim.Length - 1;
            while (j > 0 && _sim[j - 1] >= _sim[^1]) j--;
            return _video[j];
        }
        int lo = 0, hi = _sim.Length - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (_sim[mid] < simTimeS) lo = mid; else hi = mid;
        }
        double s0 = _sim[lo], s1 = _sim[hi];
        if (s1 <= s0) return _video[hi];
        return _video[lo] + (_video[hi] - _video[lo]) * (simTimeS - s0) / (s1 - s0);
    }

    /// <summary>
    /// Effective rate at a video time: 0 inside a hold, else the eased key rate. This is what the readout shows.
    /// </summary>
    public double RateAtVideo(double videoS)
    {
        if (IsHolding(videoS)) return 0;
        return RateAt(SimTimeAt(videoS));
    }

    /// <summary>True while a hold (freeze frame) is playing at this video time.</summary>
    public bool IsHolding(double videoS)
    {
        if (videoS < 0 || videoS > _video[^1]) return false;
        int i = Array.BinarySearch(_video, videoS);
        if (i < 0) i = ~i;
        if (i <= 0 || i >= _video.Length) return false;
        return _sim[i] == _sim[i - 1] && _video[i] > _video[i - 1];
    }

    /// <summary>Sim times for every output frame at <paramref name="fps"/> (frame n shows video time n / fps). At least one frame.</summary>
    public double[] FrameSimTimes(double fps)
    {
        int n = FrameCount(fps);
        var a = new double[n];
        for (int i = 0; i < n; i++) a[i] = SimTimeAt(i / fps);
        return a;
    }

    /// <summary>Number of output frames: covers the whole duration, the last frame landing on or just before the end.</summary>
    public int FrameCount(double fps)
    {
        if (!(fps > 0)) throw new ArgumentOutOfRangeException(nameof(fps));
        return Math.Max(1, (int)Math.Floor(DurationS * fps + 1e-9) + 1);
    }

    /// <summary>
    /// Keys with every rate multiplied by one factor so that the playing part (holds excluded) lasts
    /// <paramref name="targetS"/> video seconds. Holds keep their length. Returns copies.
    /// </summary>
    public static List<RateKey> ScaleToDuration(double startSimS, double endSimS, IEnumerable<RateKey> keys, double targetS, RateEasing easing = RateEasing.Smooth)
    {
        var list = keys.Select(k => k.Clone()).ToList();
        if (!(targetS > 0)) return list;
        if (list.Count == 0) list.Add(new RateKey(startSimS, 1));
        double holds = HoldsInRange(startSimS, endSimS, list);
        double playing = Math.Max(1e-9, targetS - holds);
        // Video time scales as 1 / factor; one pass is exact, a second absorbs the rate clamps.
        for (int pass = 0; pass < 2; pass++)
        {
            var c = new TimeCurve(startSimS, endSimS, list, easing);
            double play = c.DurationS - holds;
            if (!(play > 0)) break;
            double factor = play / playing;
            if (Math.Abs(factor - 1) < 1e-9) break;
            foreach (var k in list) k.Rate = Math.Clamp(k.Rate * factor, MinRate, MaxRate);
        }
        return list;
    }

    private static bool SameTime(double a, double b) => Math.Abs(a - b) <= 1e-12 * Math.Max(1e-3, Math.Abs(b));

    /// <summary>Total hold time of the keys that fall inside [start, end] (the ones the curve plays).</summary>
    public static double HoldsInRange(double start, double end, IEnumerable<RateKey> keys)
    {
        double h = 0;
        foreach (var k in keys)
        {
            if (!(k.HoldS > 0)) continue;
            bool inside = (k.SimTimeS > start && k.SimTimeS < end) || SameTime(k.SimTimeS, start) || SameTime(k.SimTimeS, end);
            if (inside) h += k.HoldS;
        }
        return h;
    }

    /// <summary>"x0.001", "x2.5", "x10", "x1e-05", "hold": the rate as the readout shows it.</summary>
    public static string FormatRate(double rate)
    {
        if (rate <= 0) return "hold";
        if (rate >= 1000 || rate < 1e-4) return "x" + rate.ToString("0.#e0", System.Globalization.CultureInfo.InvariantCulture);
        if (rate >= 1) return "x" + rate.ToString(rate >= 100 ? "0" : rate >= 10 ? "0.#" : "0.##", System.Globalization.CultureInfo.InvariantCulture);
        // Below 1: show significant digits only ("x0.001", "x0.0025", "x0.25").
        return "x" + rate.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
    }

    /// <summary>"12.35 ms", "1.204 s", "850 us": sim time for readouts.</summary>
    public static string FormatSimTime(double s)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        double a = Math.Abs(s);
        if (a == 0) return "0 ms";
        if (a < 1e-3) return (s * 1e6).ToString("0.0", ci) + " us";
        if (a < 1) return (s * 1e3).ToString(a < 0.01 ? "0.000" : a < 0.1 ? "0.00" : "0.0", ci) + " ms";
        return s.ToString(a < 10 ? "0.000" : "0.00", ci) + " s";
    }
}
