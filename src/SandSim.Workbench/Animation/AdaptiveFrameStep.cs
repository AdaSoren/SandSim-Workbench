using System;

namespace SandSim.Workbench.Animation;

/// <summary>
/// Adaptive recording density: while an event is active the outer step (and so the timeline's frame spacing) is
/// <see cref="FineStepS"/> for the first <see cref="FineSpanS"/> after the event starts, then grows in proportion to
/// the time since the start (frames evenly spaced in log time) up to the normal event frame step. That is the spacing a
/// slow-at-the-start animation wants: many frames around the impact, few through settling.
/// Immutable settings; the session reads a reference.
/// </summary>
public sealed record AdaptiveFrameStep(bool Enabled = false, double FineStepS = 1e-4, double FineSpanS = 5e-3)
{
    public static readonly AdaptiveFrameStep Off = new();

    /// <summary>
    /// Step cap at <paramref name="elapsedS"/> after the event start (negative = still approaching: fine).
    /// Never larger than <paramref name="maxStepS"/> and never smaller than the fine step.
    /// </summary>
    public double Cap(double elapsedS, double maxStepS)
    {
        double fine = Math.Max(1e-9, FineStepS), span = Math.Max(fine, FineSpanS);
        double cap = elapsedS <= span ? fine : fine * elapsedS / span;
        return Math.Min(Math.Max(fine, maxStepS), cap);
    }

    /// <summary>
    /// About how many frames an event lasting <paramref name="durationS"/> records: span / fine in the fine part, then
    /// (span / fine) · ln(t / span) while the step grows, then (remaining time) / max once it is capped.
    /// </summary>
    public double EstimateFrames(double durationS, double maxStepS)
    {
        if (!(durationS > 0)) return 0;
        double fine = Math.Max(1e-9, FineStepS), span = Math.Max(fine, FineSpanS), max = Math.Max(fine, maxStepS);
        if (!Enabled) return durationS / max;
        if (durationS <= span) return durationS / fine;
        double k = span / fine;              // frames per e-fold of time while growing
        double tm = max * span / fine;      // where the cap reaches max
        double grow = k * Math.Log(Math.Min(durationS, tm) / span);
        double flat = Math.Max(0, durationS - tm) / max;
        return k + grow + flat;
    }
}
