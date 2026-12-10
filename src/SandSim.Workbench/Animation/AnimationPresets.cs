using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;

namespace SandSim.Workbench.Animation;

/// <summary>
/// Where an event is interesting on the sim-time axis. <see cref="LaunchS"/> is the harness T0 (a projectile is
/// launched a little before it reaches anything); <see cref="StartS"/> is when it starts doing something (predicted
/// contact, or the first recorded frame where the event is Running); <see cref="EndS"/> is when it settled (or the last
/// recorded frame while it was still active).
/// </summary>
public readonly record struct EventMoment(int EventId, string Label, double LaunchS, double StartS, double EndS)
{
    public double DurationS => Math.Max(0, EndS - StartS);

    /// <summary>Moments for every event seen in the recording, sorted by start.</summary>
    public static List<EventMoment> FromTimeline(IReadOnlyList<TimelineFrame> frames, IEnumerable<ProjectileTrack>? tracks = null)
    {
        var result = new List<EventMoment>();
        if (frames.Count == 0) return result;
        var trackById = new Dictionary<int, ProjectileTrack>();
        if (tracks != null) foreach (var t in tracks) trackById[t.EventId] = t;

        // Union of event ids over the recording (an event may appear only in later frames).
        var latest = new Dictionary<int, EventStatus>();
        foreach (var f in frames)
            foreach (var e in f.Events)
                latest[e.Id] = e;

        double lastFrame = frames[^1].SimTime;
        foreach (var e in latest.Values.OrderBy(e => e.T0).ThenBy(e => e.Id))
        {
            double launch = double.IsFinite(e.T0) ? e.T0 : frames[0].SimTime;
            double start = launch;
            if (trackById.TryGetValue(e.Id, out var tr) && tr.HitsSomething)
                start = tr.LaunchTimeS + tr.ContactAfterS;
            else
            {
                // First recorded frame where it is Running after having been Pending.
                bool sawPending = false;
                foreach (var f in frames)
                {
                    foreach (var fe in f.Events)
                    {
                        if (fe.Id != e.Id) continue;
                        if (fe.State == EventState.Pending) sawPending = true;
                        else if (fe.State == EventState.Running && sawPending) { start = f.SimTime; goto found; }
                    }
                }
                found:;
            }
            double end;
            if (double.IsFinite(e.TEnd) && e.TEnd >= start) end = e.TEnd;
            else
            {
                end = start;
                foreach (var f in frames)
                    foreach (var fe in f.Events)
                        if (fe.Id == e.Id && SimSession.IsEventActive(fe.State)) end = Math.Max(end, f.SimTime);
                if (SimSession.IsEventActive(e.State)) end = Math.Max(end, lastFrame);
            }
            string label = $"event {e.Id}" + (string.IsNullOrWhiteSpace(e.Name) ? $" {e.Kind}".TrimEnd() : $" {e.Name}");
            result.Add(new EventMoment(e.Id, label, launch, Math.Max(start, launch), Math.Max(end, start)));
        }
        result.Sort((a, b) => a.StartS.CompareTo(b.StartS));
        return result;
    }
}

/// <summary>Ready-made rate curves.</summary>
public static class AnimationPresets
{
    /// <summary>
    /// The preset to start with when nobody chose one: "mover" (fastest mover, Jon 10 Dec) when the recording has real
    /// speed data (a Speed overlay or bodies), else "auto" (the mover would only have the rough displacement estimate;
    /// question 21 is still open).
    /// </summary>
    public static string DefaultFor(IReadOnlyList<TimelineFrame> frames) =>
        FastestMover.PickSource(frames, "auto") is MoverSource.SpeedOverlay or MoverSource.Bodies ? "mover" : "auto";

    /// <summary>One rate for the whole clip.</summary>
    public static List<RateKey> Constant(double startSimS, double rate) => new() { new RateKey(startSimS, rate) };

    /// <summary>
    /// "Auto: slow at event starts, fast between". Around each event start the rate is <see cref="AutoPresetOptions.SlowRate"/>
    /// (from <see cref="AutoPresetOptions.SlowLeadS"/> before it to <see cref="AutoPresetOptions.SlowSpanS"/> after), then
    /// ramps (eased) over <see cref="AutoPresetOptions.RampS"/> to the fast rate for settling / venting and the stretch to
    /// the next event, where it ramps back down. Gaps with no active event are crossed in about
    /// <see cref="AutoPresetOptions.GapVideoS"/>. If <see cref="AutoPresetOptions.TargetDurationS"/> &gt; 0 the fast rate is
    /// solved (bisection) so the clip lasts that long; the slow parts are never sped up to fit.
    /// </summary>
    public static List<RateKey> Auto(IReadOnlyList<EventMoment> moments, double startSimS, double endSimS, AutoPresetOptions o, RateEasing easing = RateEasing.Smooth)
    {
        if (o.TargetDurationS > 0)
        {
            var (keys, _) = SolveFast(moments, startSimS, endSimS, o, easing);
            return keys;
        }
        return Build(moments, startSimS, endSimS, o, o.FastRate);
    }

    /// <summary>The fast rate the auto preset picked to hit the target duration, and the keys.</summary>
    public static (List<RateKey> Keys, double FastRate) SolveFast(IReadOnlyList<EventMoment> moments, double startSimS, double endSimS, AutoPresetOptions o, RateEasing easing = RateEasing.Smooth)
    {
        double slow = Math.Clamp(o.SlowRate, TimeCurve.MinRate, TimeCurve.MaxRate);
        double Duration(double fast) => new TimeCurve(startSimS, endSimS, Build(moments, startSimS, endSimS, o, fast), easing).DurationS;
        double lo = slow, hi = Math.Max(slow, 1e3);
        double target = o.TargetDurationS;
        // Duration falls as the fast rate rises. If even the slowest fast rate is too short, use it (clip is short);
        // if even the fastest is too long, the slow parts alone exceed the target: use the fastest.
        if (Duration(lo) <= target) return (Build(moments, startSimS, endSimS, o, lo), lo);
        if (Duration(hi) >= target) return (Build(moments, startSimS, endSimS, o, hi), hi);
        for (int i = 0; i < 60; i++)
        {
            double mid = Math.Sqrt(lo * hi); // bisect in log space
            if (Duration(mid) > target) lo = mid; else hi = mid;
            if (hi / lo < 1 + 1e-6) break;
        }
        double fastRate = Math.Sqrt(lo * hi);
        return (Build(moments, startSimS, endSimS, o, fastRate), fastRate);
    }

    private static List<RateKey> Build(IReadOnlyList<EventMoment> moments, double start, double end, AutoPresetOptions o, double fast)
    {
        double slow = Math.Clamp(o.SlowRate, TimeCurve.MinRate, TimeCurve.MaxRate);
        fast = Math.Clamp(Math.Max(fast, slow), TimeCurve.MinRate, TimeCurve.MaxRate);
        double lead = Math.Max(0, o.SlowLeadS), span = Math.Max(0, o.SlowSpanS), ramp = Math.Max(1e-9, o.RampS);
        var ms = moments.Where(m => m.StartS <= end && m.EndS >= start - lead).OrderBy(m => m.StartS).ToList();
        var keys = new List<RateKey>();
        if (ms.Count == 0)
        {
            keys.Add(new RateKey(start, fast));
            return keys;
        }

        void Add(double t, double rate, string? label = null)
        {
            // Keys must not go backwards; a later key at (almost) the same time replaces the rate (slow wins).
            if (keys.Count > 0 && t <= keys[^1].SimTimeS + 1e-12)
            {
                if (t >= keys[^1].SimTimeS - 1e-12)
                {
                    keys[^1].Rate = Math.Min(keys[^1].Rate, rate);
                    keys[^1].Label ??= label;
                }
                return;
            }
            keys.Add(new RateKey(t, rate, 0, label));
        }

        // Before the first event: approach at the slow rate (a projectile in flight is worth seeing).
        double first = ms[0].StartS - lead;
        if (first > start + ramp)
        {
            Add(start, fast);
            Add(first - ramp, fast);
        }
        for (int i = 0; i < ms.Count; i++)
        {
            var m = ms[i];
            double slowFrom = m.StartS - lead, slowTo = m.StartS + span;
            Add(Math.Max(start, slowFrom), slow, m.Label);
            Add(slowTo, slow);
            double nextSlow = i + 1 < ms.Count ? ms[i + 1].StartS - lead : double.PositiveInfinity;
            double fastFrom = slowTo + ramp;
            if (fastFrom + ramp >= nextSlow) continue; // next event too close: stay slow through it
            Add(fastFrom, fast);
            double activeEnd = Math.Max(fastFrom, m.EndS);
            if (i + 1 < ms.Count)
            {
                double gapFrom = activeEnd, gapTo = nextSlow - ramp;
                double gap = gapTo - gapFrom;
                if (gap > 0 && o.GapVideoS > 0 && gap / fast > o.GapVideoS)
                {
                    double gapRate = Math.Min(TimeCurve.MaxRate, gap / o.GapVideoS);
                    Add(gapFrom, fast);
                    Add(gapFrom + Math.Min(ramp, gap * 0.25), gapRate);
                    Add(gapTo - Math.Min(ramp, gap * 0.25), gapRate);
                }
                Add(gapTo, fast);
            }
            else
            {
                // After the last event: settling / venting plays at the fast rate to the end of the clip.
                Add(Math.Max(fastFrom, Math.Min(end, activeEnd)), fast);
            }
        }
        return keys;
    }
}
