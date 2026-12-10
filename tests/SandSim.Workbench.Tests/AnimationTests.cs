using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>Time curve, spec JSON, presets, frame sampling, adaptive recording density (pure, no models).</summary>
public class TimeCurveTests
{
    [Fact]
    public void Constant_rate_maps_video_time_linearly_to_sim_time()
    {
        var c = new TimeCurve(0.002, 0.012, new[] { new RateKey(0, 0.001) });
        Assert.Equal(10, c.DurationS, 6);
        Assert.Equal(0.002, c.SimTimeAt(0), 12);
        Assert.Equal(0.007, c.SimTimeAt(5), 9);
        Assert.Equal(0.012, c.SimTimeAt(10), 12);
        Assert.Equal(0.012, c.SimTimeAt(99), 12);   // clamped
        Assert.Equal(0.002, c.SimTimeAt(-1), 12);   // clamped
        Assert.Equal(5, c.VideoTimeAt(0.007), 6);
        Assert.Equal(0.001, c.RateAtVideo(3), 9);
    }

    [Fact]
    public void No_keys_means_real_time()
    {
        var c = new TimeCurve(1, 3, null);
        Assert.Equal(2, c.DurationS, 6);
        Assert.Equal(2, c.SimTimeAt(1), 9);
        Assert.Equal(1, c.RateAt(2), 12);
    }

    [Fact]
    public void Log_linear_ramp_matches_the_closed_form_integral()
    {
        // rate r0 * k^s over [0, T]: video = ∫ dt / r = T (1 - 1/k) / (r0 ln k).
        double r0 = 0.001, r1 = 1, T = 0.05;
        var c = new TimeCurve(0, T, new[] { new RateKey(0, r0), new RateKey(T, r1) }, RateEasing.LogLinear);
        double k = r1 / r0;
        double expected = T * (1 - 1 / k) / (r0 * Math.Log(k));
        Assert.Equal(expected, c.DurationS, 6);
    }

    [Fact]
    public void Mapping_is_monotone_and_round_trips_with_slow_and_fast_keys()
    {
        var keys = new[] { new RateKey(0.010, 0.001), new RateKey(0.012, 0.001), new RateKey(0.030, 2), new RateKey(0.5, 10) };
        var c = new TimeCurve(0.008, 1.0, keys);
        double prev = double.NegativeInfinity;
        for (int i = 0; i <= 400; i++)
        {
            double v = c.DurationS * i / 400;
            double t = c.SimTimeAt(v);
            Assert.True(t >= prev - 1e-15, $"not monotone at v={v}");
            prev = t;
            Assert.Equal(v, c.VideoTimeAt(t), 4);
        }
        // Slower than all-fast, faster than all-slow.
        Assert.True(c.DurationS > new TimeCurve(0.008, 1.0, new[] { new RateKey(0, 10) }).DurationS);
        Assert.True(c.DurationS < new TimeCurve(0.008, 1.0, new[] { new RateKey(0, 0.001) }).DurationS);
        // About 2 ms of slow motion at x0.001 (plus the lead-in) is at least 2 video seconds.
        Assert.True(c.VideoTimeAt(0.012) - c.VideoTimeAt(0.010) > 1.99);
    }

    [Fact]
    public void Smooth_easing_has_no_kink_at_keys_and_stays_between_neighbours()
    {
        var keys = new[] { new RateKey(0, 0.001), new RateKey(1, 1), new RateKey(2, 0.01) };
        var smooth = new TimeCurve(0, 2, keys, RateEasing.Smooth);
        var linear = new TimeCurve(0, 2, keys, RateEasing.LogLinear);
        double e = 1e-4;
        double SlopeLeft(TimeCurve c) => (Math.Log(c.RateAt(1)) - Math.Log(c.RateAt(1 - e))) / e;
        double SlopeRight(TimeCurve c) => (Math.Log(c.RateAt(1 + e)) - Math.Log(c.RateAt(1))) / e;
        Assert.True(Math.Abs(SlopeLeft(smooth)) < 0.01 && Math.Abs(SlopeRight(smooth)) < 0.01, "smooth easing should flatten at the key");
        Assert.True(Math.Abs(SlopeLeft(linear) - SlopeRight(linear)) > 1, "log-linear has a kink (sanity check of the test)");
        for (double t = 0; t <= 2; t += 0.01)
        {
            double r = smooth.RateAt(t);
            Assert.InRange(r, 0.001 * (1 - 1e-9), 1 * (1 + 1e-9));
        }
        Assert.Equal(1, smooth.RateAt(1), 9);
        Assert.Equal(0.001, smooth.RateAt(-5), 12);
        Assert.Equal(0.01, smooth.RateAt(5), 12);
    }

    [Fact]
    public void Step_easing_holds_the_earlier_rate()
    {
        var c = new TimeCurve(0, 2, new[] { new RateKey(0, 0.5), new RateKey(1, 2) }, RateEasing.Step);
        Assert.Equal(0.5, c.RateAt(0.99), 12);
        Assert.Equal(2, c.RateAt(1.5), 12);
        Assert.Equal(1 / 0.5 + 1 / 2.0, c.DurationS, 3);
    }

    [Fact]
    public void Holds_freeze_sim_time_and_add_video_time()
    {
        var keys = new[] { new RateKey(0, 0.01), new RateKey(0.005, 0.01, holdS: 1.5, label: "impact") };
        var c = new TimeCurve(0, 0.01, keys);
        Assert.Equal(1 + 1.5, c.DurationS, 6);
        double holdStart = c.VideoTimeAt(0.005);
        Assert.Equal(0.5, holdStart, 6);
        Assert.Equal(0.005, c.SimTimeAt(holdStart + 0.1), 12);
        Assert.Equal(0.005, c.SimTimeAt(holdStart + 1.4), 12);
        Assert.True(c.IsHolding(holdStart + 0.75));
        Assert.Equal(0, c.RateAtVideo(holdStart + 0.75));
        Assert.False(c.IsHolding(0.25));
        Assert.Equal(0.0075, c.SimTimeAt(holdStart + 1.5 + 0.25), 9);
        // A hold at the very start and at the end also count.
        var ends = new TimeCurve(0, 0.01, new[] { new RateKey(0, 0.01, 0.5), new RateKey(0.01, 0.01, 0.25) });
        Assert.Equal(1.75, ends.DurationS, 6);
        Assert.Equal(0, ends.SimTimeAt(0.4), 12);
        Assert.Equal(0.01, ends.SimTimeAt(1.6), 12);
    }

    [Fact]
    public void Frame_times_cover_the_clip_at_the_output_rate()
    {
        var c = new TimeCurve(0, 0.002, new[] { new RateKey(0, 0.001) }); // 2 s
        Assert.Equal(61, c.FrameCount(30));
        Assert.Equal(121, c.FrameCount(60));
        var t = c.FrameSimTimes(30);
        Assert.Equal(0, t[0], 12);
        Assert.Equal(0.002, t[^1], 9);
        Assert.Equal(0.001 / 30, t[1] - t[0], 9);
    }

    [Fact]
    public void Scale_to_duration_hits_the_target_and_keeps_holds()
    {
        var keys = new List<RateKey> { new(0, 0.001), new(0.004, 0.001, 0.5), new(0.02, 0.5) };
        var scaled = TimeCurve.ScaleToDuration(0, 0.2, keys, 8);
        var c = new TimeCurve(0, 0.2, scaled);
        Assert.Equal(8, c.DurationS, 3);
        Assert.Equal(0.5, scaled[1].HoldS);
        Assert.Equal(keys[2].Rate / keys[0].Rate, scaled[2].Rate / scaled[0].Rate, 6); // shape kept
        Assert.Equal(0.001, keys[0].Rate); // inputs untouched
    }

    [Theory]
    [InlineData(0.001, "x0.001")]
    [InlineData(0.0025, "x0.0025")]
    [InlineData(0.25, "x0.25")]
    [InlineData(1, "x1")]
    [InlineData(2.5, "x2.5")]
    [InlineData(10, "x10")]
    [InlineData(250, "x250")]
    [InlineData(0, "hold")]
    public void Rate_readout_format(double rate, string text)
    {
        Assert.Equal(text, TimeCurve.FormatRate(rate));
        foreach (char ch in text) Assert.True(BitmapFont.Has(ch), $"font lacks '{ch}'");
    }

    [Fact]
    public void Sim_time_format_picks_units()
    {
        Assert.Equal("12.35 ms", TimeCurve.FormatSimTime(0.012345));
        Assert.Equal("850.0 us", TimeCurve.FormatSimTime(0.00085));
        Assert.Equal("1.204 s", TimeCurve.FormatSimTime(1.2042));
        Assert.Equal("0 ms", TimeCurve.FormatSimTime(0));
    }
}

public class AnimationSpecTests
{
    private static AnimationSpec Sample() => new()
    {
        Name = "hull hit",
        EventIds = { 1, 3 },
        StartSimS = 0.001,
        LeadS = 0.002,
        Easing = RateEasing.LogLinear,
        Preset = "manual",
        Keys = { new RateKey(0.01, 0.001, 0.5, "impact"), new RateKey(0.05, 10) },
        Render = { Overlay = OverlayKind.Phase, Width = 1920, Height = 1080, Fps = 60, Interpolation = FrameInterpolation.Hold, Crop = CropMode.Manual, CropX = 4, CropY = 5, CropW = 60, CropH = 40, Effects = { Dial = false, TrailShutterS = 0.5 } },
        Output = { Folder = "/tmp/x", Gif = true, KeepPngs = false },
        Model = "claude-code-v2",
        Scene = "ship-modular",
    };

    [Fact]
    public void Save_and_load_round_trip()
    {
        var spec = Sample();
        string dir = Path.Combine(Path.GetTempPath(), "anim-spec-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "sub", "spec.json");
        try
        {
            spec.Save(path);
            string text = File.ReadAllText(path);
            Assert.Contains("\"easing\": \"logLinear\"", text);
            Assert.Contains("\"overlay\": \"phase\"", text);
            Assert.Contains("\"interpolation\": \"hold\"", text);
            Assert.DoesNotContain("\"endSimS\"", text); // nulls are left out
            var back = AnimationSpec.Load(path);
            Assert.Equal(spec.ToJson(), back.ToJson());
            Assert.Equal(new[] { 1, 3 }, back.EventIds);
            Assert.Equal(0.001, back.StartSimS);
            Assert.Null(back.EndSimS);
            Assert.Equal(RateEasing.LogLinear, back.Easing);
            Assert.Equal(2, back.Keys.Count);
            Assert.Equal("impact", back.Keys[0].Label);
            Assert.Equal(0.5, back.Keys[0].HoldS);
            Assert.Equal(OverlayKind.Phase, back.Render.Overlay);
            Assert.Equal(60, back.Render.Fps);
            Assert.False(back.Render.Effects.Dial);
            Assert.Equal(0.5, back.Render.Effects.TrailShutterS);
            Assert.True(back.Output.Gif);
            Assert.False(back.Output.KeepPngs);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Load_tolerates_hand_edits_and_fills_defaults()
    {
        string json = """
        {
          // comment
          "name": "  ",
          "keys": [ { "simTimeS": 0.05, "rate": 2 }, { "simTimeS": 0.01, "rate": -1 }, { "simTimeS": 0.0, "rate": 0.001, "holdS": -3 } ],
          "render": { "width": 1281, "height": 9999, "fps": 500, "overlay": 6 },
          "someFutureField": true,
        }
        """;
        var s = AnimationSpec.FromJson(json);
        Assert.Equal("event", s.Name);
        Assert.Equal(2, s.Keys.Count);                 // the negative rate is dropped
        Assert.Equal(0.0, s.Keys[0].SimTimeS);         // sorted
        Assert.Equal(0, s.Keys[0].HoldS);              // negative hold cleared
        Assert.Equal(1280, s.Render.Width);            // even
        Assert.Equal(4320, s.Render.Height);
        Assert.Equal(120, s.Render.Fps);
        Assert.Equal(OverlayKind.Speed, s.Render.Overlay); // integer enum accepted
        Assert.True(s.Render.Effects.RateReadout);     // defaults
        Assert.Equal("auto", s.Preset);
    }

    [Fact]
    public void Newer_versions_are_refused()
    {
        Assert.Throws<InvalidDataException>(() => AnimationSpec.FromJson("{\"version\": 99}"));
    }
}

public class AnimationPresetTests
{
    private static readonly AutoPresetOptions Opts = new() { SlowRate = 0.001, FastRate = 0.1, SlowLeadS = 0.0005, SlowSpanS = 0.002, RampS = 0.01, TargetDurationS = 0 };

    [Fact]
    public void Auto_is_slow_at_the_event_start_and_fast_through_settling()
    {
        var m = new[] { new EventMoment(1, "event 1", 0.008, 0.010, 0.2) };
        var keys = AnimationPresets.Auto(m, 0.007, 0.25, Opts);
        var c = new TimeCurve(0.007, 0.25, keys);
        Assert.Equal(0.001, c.RateAt(0.010), 9);
        Assert.Equal(0.001, c.RateAt(0.0115), 9);
        Assert.Equal(0.1, c.RateAt(0.15), 9);
        // Eased: in the middle of the ramp the rate is between the two.
        double mid = c.RateAt(0.012 + 0.005);
        Assert.InRange(mid, 0.0011, 0.09);
        Assert.Contains(keys, k => k.Label == "event 1");
    }

    [Fact]
    public void Auto_with_a_target_duration_solves_the_fast_rate()
    {
        var m = new[] { new EventMoment(1, "event 1", 0.008, 0.010, 0.2) };
        var o = new AutoPresetOptions { TargetDurationS = 9, SlowRate = 0.001, SlowSpanS = 0.002, SlowLeadS = 0.0005, RampS = 0.01 };
        var (keys, fast) = AnimationPresets.SolveFast(m, 0.007, 0.25, o);
        var c = new TimeCurve(0.007, 0.25, keys);
        Assert.Equal(9, c.DurationS, 2);
        Assert.True(fast > o.SlowRate);
        Assert.Equal(0.001, c.RateAt(0.010), 9); // the slow part is never sped up to fit
    }

    [Fact]
    public void Auto_crosses_quiet_gaps_quickly_and_slows_again_for_the_next_event()
    {
        var m = new[] { new EventMoment(1, "a", 0.0, 0.001, 0.05), new EventMoment(2, "b", 3.0, 3.001, 3.05) };
        var keys = AnimationPresets.Auto(m, 0, 3.1, Opts);
        var c = new TimeCurve(0, 3.1, keys);
        Assert.Equal(0.001, c.RateAt(3.001), 9);
        Assert.True(c.RateAt(1.5) > 1, $"gap rate {c.RateAt(1.5)}");
        double gapVideo = c.VideoTimeAt(2.9) - c.VideoTimeAt(0.1);
        Assert.True(gapVideo < 2, $"gap takes {gapVideo} s of video");
        for (int i = 1; i < keys.Count; i++) Assert.True(keys[i].SimTimeS > keys[i - 1].SimTimeS);
    }

    [Fact]
    public void Settling_after_the_last_event_plays_at_the_fast_rate()
    {
        var m = new[] { new EventMoment(1, "a", 0.0, 0.001, 0.002) };
        var keys = AnimationPresets.Auto(m, 0, 1.0, Opts);
        var c = new TimeCurve(0, 1.0, keys);
        Assert.Equal(0.1, c.RateAt(0.5), 9);
        Assert.Equal(0.1, c.RateAt(1.0), 9);
    }

    [Fact]
    public void Slow_motion_goes_to_launched_events_not_sim_spawned_ones()
    {
        var m = new List<EventMoment>
        {
            new(1, "slug", 0, 0.001, 0.002), new(2, "impact of body 1", 0.0035, 0.0035, 0.0045), new(3, "impact of body 11", 0.006, 0.006, 0.012),
        };
        Assert.Equal(new[] { 1 }, AnimationClip.PickSlowMoments(m, "launched", new[] { 1 }).Select(x => x.EventId));
        Assert.Equal(new[] { 1 }, AnimationClip.PickSlowMoments(m, "launched", null).Select(x => x.EventId)); // fallback: first
        Assert.Equal(new[] { 1, 2, 3 }, AnimationClip.PickSlowMoments(m, "all", new[] { 1 }).Select(x => x.EventId));
        var few = new TimeCurve(0, 1, AnimationPresets.Auto(AnimationClip.PickSlowMoments(m, "launched", new[] { 1 }), 0, 1, Opts));
        var many = new TimeCurve(0, 1, AnimationPresets.Auto(m, 0, 1, Opts));
        Assert.True(few.DurationS < many.DurationS);
    }

    [Fact]
    public void Constant_preset_is_one_key()
    {
        var k = AnimationPresets.Constant(0.5, 0.25);
        Assert.Single(k);
        Assert.Equal(0.25, new TimeCurve(0.5, 1, k).RateAt(0.7));
    }
}

public class FrameSamplingTests
{
    private static readonly double[] Times = { 0, 1, 2, 2, 4 };

    [Fact]
    public void Blend_picks_the_bracketing_frames_and_weight()
    {
        var s = AnimationClip.Sample(Times, 0.25, FrameInterpolation.Blend);
        Assert.Equal((0, 1), (s.A, s.B));
        Assert.Equal(0.25, s.Alpha, 12);
        s = AnimationClip.Sample(Times, 3, FrameInterpolation.Blend);
        Assert.Equal((3, 4), (s.A, s.B)); // the later of two frames at the same time
        Assert.Equal(0.5, s.Alpha, 12);
        Assert.Equal(1, s.StalenessS, 12);
    }

    [Fact]
    public void Hold_and_nearest()
    {
        var h = AnimationClip.Sample(Times, 1.9, FrameInterpolation.Hold);
        Assert.Equal((1, 1, 0.0), (h.A, h.B, h.Alpha));
        var n = AnimationClip.Sample(Times, 1.6, FrameInterpolation.Nearest);
        Assert.Equal(3, n.A);
        n = AnimationClip.Sample(Times, 1.4, FrameInterpolation.Nearest);
        Assert.Equal(1, n.A);
    }

    [Fact]
    public void Outside_the_recording_clamps()
    {
        Assert.Equal(0, AnimationClip.Sample(Times, -1, FrameInterpolation.Blend).A);
        Assert.Equal(4, AnimationClip.Sample(Times, 9, FrameInterpolation.Blend).A);
        Assert.Equal(-1, AnimationClip.Sample(Array.Empty<double>(), 1, FrameInterpolation.Blend).A);
    }
}

public class AdaptiveFrameStepTests
{
    [Fact]
    public void Cap_is_fine_at_the_start_then_grows_to_the_max()
    {
        var a = new AdaptiveFrameStep(true, 1e-4, 5e-3);
        Assert.Equal(1e-4, a.Cap(-0.001, 1e-3), 12);
        Assert.Equal(1e-4, a.Cap(0.004, 1e-3), 12);
        Assert.Equal(2e-4, a.Cap(0.010, 1e-3), 12);
        Assert.Equal(1e-3, a.Cap(1.0, 1e-3), 12);
        Assert.Equal(1e-4, a.Cap(1.0, 1e-5), 12); // never below fine
    }

    [Fact]
    public void Frame_estimate_matches_stepping()
    {
        var a = new AdaptiveFrameStep(true, 1e-4, 5e-3);
        foreach (double d in new[] { 0.003, 0.05, 0.25, 2.0 })
        {
            int steps = 0;
            for (double t = 0; t < d; t += Math.Min(a.Cap(t, 1e-3), d - t)) steps++;
            double est = a.EstimateFrames(d, 1e-3);
            Assert.InRange(est, steps * 0.93, steps * 1.07);
        }
        Assert.Equal(250, new AdaptiveFrameStep(false).EstimateFrames(0.25, 1e-3), 6);
    }
}
