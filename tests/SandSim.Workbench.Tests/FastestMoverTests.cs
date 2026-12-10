using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using Xunit;

namespace SandSim.Workbench.Tests;

public class FastestMoverMappingTests
{
    private const double Slow = 0.001, Fast = 0.1, Still = 1, Ref = 1000;

    [Fact]
    public void Rate_falls_monotonically_with_speed_and_is_clamped()
    {
        double prev = double.MaxValue;
        for (double lg = -3; lg <= 6; lg += 0.05)
        {
            double r = FastestMover.RateForSpeed(Math.Pow(10, lg), Slow, Fast, Still, Ref);
            Assert.True(r <= prev + 1e-15, $"rate rose at speed 1e{lg}");
            Assert.InRange(r, Slow - 1e-15, Fast + 1e-15);
            prev = r;
        }
        Assert.Equal(Fast, FastestMover.RateForSpeed(0, Slow, Fast, Still, Ref), 12);
        Assert.Equal(Fast, FastestMover.RateForSpeed(Still, Slow, Fast, Still, Ref), 12);
        Assert.Equal(Slow, FastestMover.RateForSpeed(Ref, Slow, Fast, Still, Ref), 12);
        Assert.Equal(Slow, FastestMover.RateForSpeed(5 * Ref, Slow, Fast, Still, Ref), 12);
        Assert.Equal(Fast, FastestMover.RateForSpeed(double.NaN, Slow, Fast, Still, Ref), 12);
    }

    [Fact]
    public void Mapping_is_linear_in_log_space()
    {
        // Halfway in log(speed) between still and reference is halfway in log(rate): sqrt(slow * fast).
        double mid = FastestMover.RateForSpeed(Math.Sqrt(Still * Ref), Slow, Fast, Still, Ref);
        Assert.Equal(Math.Sqrt(Slow * Fast), mid, 9);
    }

    [Fact]
    public void Fast_below_slow_is_clamped_to_slow()
    {
        Assert.Equal(0.01, FastestMover.RateForSpeed(0.1, 0.01, 0.001, Still, Ref), 12);
    }

    [Fact]
    public void Smoothing_widens_slow_motion_and_never_loses_it()
    {
        // 1 s of sim at 1 ms frames; a fast spike (slow rate) for 2 ms at t = 0.5 s.
        var t = Enumerable.Range(0, 1001).Select(i => i * 0.001).ToArray();
        var raw = t.Select(x => x >= 0.5 && x < 0.502 ? Slow : Fast).ToArray();
        var s = FastestMover.SmoothRates(t, raw, 0.5);
        // Still fully slow through the spike (smoothing only ever lowers the rate).
        Assert.Equal(Slow, s[500], 9);
        Assert.Equal(Slow, s[501], 9);
        // Slowing starts before the spike (two decades at 0.5 video s per decade) ...
        Assert.True(s[490] < Fast * 0.99, $"rate 10 ms before the spike: {s[490]}");
        // ... and far away it is back to fast.
        Assert.Equal(Fast, s[100], 9);
        Assert.Equal(Fast, s[900], 9);
        // Smoothed rates stay within the raw range.
        Assert.All(s, r => Assert.InRange(r, Slow - 1e-12, Fast + 1e-12));
    }

    [Fact]
    public void Smoothing_limits_the_rate_change_per_video_second_and_zero_is_identity()
    {
        var t = Enumerable.Range(0, 401).Select(i => i * 0.001).ToArray();
        // Fast, then a hard cut to slow for 50 ms, then a hard cut back to fast.
        var raw = t.Select(x => x >= 0.1 && x < 0.15 ? Slow : Fast).ToArray();
        Assert.Equal(raw, FastestMover.SmoothRates(t, raw, 0));

        const double perDecade = 0.4;
        var s = FastestMover.SmoothRates(t, raw, perDecade);
        for (int i = 0; i < s.Length; i++) Assert.True(s[i] <= raw[i] * (1 + 1e-12)); // only ever slower
        var keys = t.Select((x, i) => new RateKey(x, s[i])).ToList();
        var c = new TimeCurve(0, 0.4, keys, RateEasing.LogLinear);
        double maxSlope = 0, dv = 1.0 / 120;
        for (double v = 0; v + dv <= c.DurationS; v += dv)
            maxSlope = Math.Max(maxSlope, Math.Abs(Math.Log(c.RateAtVideo(v + dv) / c.RateAtVideo(v))) / dv);
        Assert.True(maxSlope <= Math.Log(10) / perDecade * 1.05, $"log-rate slope {maxSlope}/video s");
        Assert.Equal(Slow, c.RateAt(0.1), 9); // fully slow when the fast thing appears
        Assert.Equal(Slow, c.RateAt(0.149), 9);
    }

    [Fact]
    public void Keys_make_a_continuous_curve_that_is_slow_while_fast_things_fly()
    {
        var track = new MoverTrack
        {
            Source = MoverSource.SpeedOverlay,
            Samples = Enumerable.Range(0, 101).Select(i => new MoverSample(i * 0.01, i < 10 ? 1000 : 1000 * Math.Exp(-(i - 10) * 0.2))).ToList(),
        };
        var o = new MoverPresetOptions { SlowRate = Slow, FastRate = Fast, StillSpeedMs = Still, RampVideoS = 0, TargetDurationS = 0 };
        var (keys, fast) = FastestMover.Build(track, 0, 1, o, Ref);
        Assert.Equal(Fast, fast);
        var c = new TimeCurve(0, 1, keys);
        Assert.Equal(Slow, c.RateAt(0.05), 9);
        Assert.Equal(Fast, c.RateAt(0.95), 9);
        // Monotonic speed fall → rate never falls afterwards.
        double prev = 0;
        for (double x = 0; x <= 1; x += 0.001) { double r = c.RateAt(x); Assert.True(r >= prev * (1 - 1e-12)); prev = r; }
        Assert.True(keys.Count < track.Samples.Count + 2);
    }

    [Fact]
    public void Target_length_solves_the_fast_rate_and_keeps_the_slow_rate()
    {
        var track = new MoverTrack
        {
            Source = MoverSource.Bodies,
            // Something at 2 km/s for the first 1 ms (about 1 s of video at the slow rate), then still.
            Samples = Enumerable.Range(0, 1001).Select(i => new MoverSample(i * 0.001, i < 2 ? 2000 : 0.1)).ToList(),
        };
        var o = new MoverPresetOptions { SlowRate = Slow, StillSpeedMs = Still, RampVideoS = 0.3, TargetDurationS = 8 };
        var (keys, fast) = FastestMover.Build(track, 0, 1, o, Ref);
        var c = new TimeCurve(0, 1, keys);
        Assert.Equal(8, c.DurationS, 1);
        Assert.True(fast > Slow);
        Assert.Equal(Slow, c.RateAt(0.0005), 9);
        Assert.Equal(fast, c.RateAt(0.9), 6);
    }

    [Fact]
    public void Reference_speed_comes_from_the_option_then_the_projectile_then_the_default()
    {
        var tr = new ProjectileTrack
        {
            EventId = 1, Spec = new ProjectileSpec(), LaunchTimeS = 0, StartXM = 0, StartYM = 0, VxMs = 600, VyMs = 800,
            ContactAfterS = 0.001, ExitAfterS = 0.01, CellSizeM = 0.02,
        };
        Assert.Equal(250, FastestMover.ResolveReferenceSpeed(new MoverPresetOptions { ReferenceSpeedMs = 250 }, new[] { tr }));
        Assert.Equal(1000, FastestMover.ResolveReferenceSpeed(new MoverPresetOptions(), new[] { tr }), 9);
        Assert.Equal(FastestMover.DefaultReferenceSpeedMs, FastestMover.ResolveReferenceSpeed(new MoverPresetOptions(), null));
    }

    [Fact]
    public void Inverse_mapping_is_monotonic_clamped_and_keeps_screen_speed_constant()
    {
        const double screen = 2.0; // sim m per video s
        double prev = double.MaxValue;
        for (double lg = -3; lg <= 6; lg += 0.05)
        {
            double v = Math.Pow(10, lg);
            double r = FastestMover.RateForSpeedInverse(v, Slow, Fast, screen);
            Assert.True(r <= prev + 1e-15, $"rate rose at speed {v}");
            Assert.InRange(r, Slow - 1e-15, Fast + 1e-15);
            prev = r;
            // Inside the clamp (20 m/s .. 2000 m/s here) the fastest mover covers the same sim distance per video second.
            if (v > screen / Fast * 1.001 && v < screen / Slow * 0.999) Assert.Equal(screen, r * v, 9);
        }
        Assert.Equal(Fast, FastestMover.RateForSpeedInverse(0, Slow, Fast, screen));
        Assert.Equal(Fast, FastestMover.RateForSpeedInverse(double.NaN, Slow, Fast, screen));
        Assert.Equal(Slow, FastestMover.RateForSpeedInverse(1e5, Slow, Fast, screen));
        Assert.Equal(0.05, FastestMover.RateForSpeedInverse(1000, 0.05, 0.01, screen)); // fast below slow → slow
    }

    [Fact]
    public void Inverse_default_screen_speed_plays_the_reference_at_the_slowest_rate()
    {
        var o = new MoverPresetOptions { Mapping = MoverMapping.ConstantScreenSpeed, SlowRate = Slow };
        double d = FastestMover.ResolveScreenSpeed(o, Ref);
        Assert.Equal(Slow * Ref, d, 12);
        Assert.Equal(Slow, FastestMover.RateForSpeedInverse(Ref, Slow, Fast, d), 12);
        Assert.Equal(7, FastestMover.ResolveScreenSpeed(new MoverPresetOptions { ScreenSpeedMs = 7 }, Ref));
    }

    [Fact]
    public void Inverse_with_a_target_solves_the_screen_speed()
    {
        // Debris that never stops (zero-G): 1000 m/s at first, then 300 m/s for the rest of the second.
        var track = new MoverTrack
        {
            Source = MoverSource.SpeedOverlay,
            Samples = Enumerable.Range(0, 1001).Select(i => new MoverSample(i * 0.001, i < 3 ? 1000 : 300)).ToList(),
        };
        var o = new MoverPresetOptions { Mapping = MoverMapping.ConstantScreenSpeed, SlowRate = Slow, FastRate = Fast, TargetDurationS = 12, RampVideoS = 0.5 };
        var (keys, fast, screen) = FastestMover.BuildInverse(track, 0, 1, o, Ref);
        var c = new TimeCurve(0, 1, keys);
        Assert.Equal(12, c.DurationS, 1);
        Assert.Equal(Fast, fast);
        Assert.Equal(screen / 300, c.RateAt(0.5), 6); // constant screen speed in the 300 m/s stretch
        // Without a target: the default screen speed, so the 300 m/s stretch is much slower and the clip much longer.
        var (k0, _, d0) = FastestMover.BuildInverse(track, 0, 1, new MoverPresetOptions { Mapping = MoverMapping.ConstantScreenSpeed, SlowRate = Slow, FastRate = Fast, TargetDurationS = 0 }, Ref);
        Assert.Equal(Slow * Ref, d0, 12);
        Assert.True(new TimeCurve(0, 1, k0).DurationS > 100);
    }

    [Fact]
    public void Mapping_names_parse()
    {
        Assert.Equal(MoverMapping.Log, FastestMover.ParseMapping("log"));
        Assert.Equal(MoverMapping.ConstantScreenSpeed, FastestMover.ParseMapping("inverse"));
        Assert.Equal(MoverMapping.ConstantScreenSpeed, FastestMover.ParseMapping("constant-screen-speed"));
        Assert.Equal(MoverMapping.ConstantScreenSpeed, FastestMover.ParseMapping("constantScreenSpeed"));
        Assert.Null(FastestMover.ParseMapping("sideways"));
    }

    [Fact]
    public void Still_speed_defaults_to_a_twentieth_of_the_reference()
    {
        Assert.Equal(50, FastestMover.ResolveStillSpeed(new MoverPresetOptions(), 1000), 9);
        Assert.Equal(3, FastestMover.ResolveStillSpeed(new MoverPresetOptions { StillSpeedMs = 3 }, 1000));
        // Zero-G debris at 300 m/s for the rest of the clip: the automatic still speed puts it 60 % of the way to the
        // slow end in log space, where a fixed 1 m/s put it at 82 %, so it plays about 3x faster.
        double auto = FastestMover.RateForSpeed(300, Slow, Fast, FastestMover.ResolveStillSpeed(new MoverPresetOptions(), Ref), Ref);
        double fixed1 = FastestMover.RateForSpeed(300, Slow, Fast, 1, Ref);
        Assert.True(auto > 2.5 * fixed1, $"rate at 300 m/s: auto still {auto}, 1 m/s still {fixed1}");
    }
}

public class FastestMoverMeasureTests
{
    private static readonly GridInfo G = new(20, 10, 0.1);

    private static TimelineFrame Frame(double t, float[]? speed = null, float[]? material = null, params BodyState[] bodies)
    {
        var snap = new FrameSnapshot(t, G);
        snap.Overlays[OverlayKind.Material] = material ?? new float[G.CellCount];
        if (speed != null) snap.Overlays[OverlayKind.Speed] = speed;
        snap.Bodies.AddRange(bodies);
        return new TimelineFrame { Snapshot = snap, Events = Array.Empty<EventStatus>() };
    }

    [Fact]
    public void Overlay_ignores_lone_outlier_cells_and_cells_outside_the_region()
    {
        var sp = new float[G.CellCount];
        sp[0] = 9000;                                        // one bad cell: ignored (MinCells 4)
        for (int x = 10; x < 16; x++) sp[5 * G.Width + x] = 300; // six cells at 300 m/s
        sp[5 * G.Width + 10] = 320;
        Assert.Equal(300, FastestMover.FastestInOverlay(sp, G, (0, 0, 20, 10), 4, 0.005, 1));
        Assert.Equal(0, FastestMover.FastestInOverlay(sp, G, (0, 0, 5, 5), 4, 0.005, 1)); // only the outlier is in there
        Assert.Equal(9000, FastestMover.FastestInOverlay(sp, G, (0, 0, 20, 10), 1, 0, 1));
    }

    [Fact]
    public void Picks_speed_overlay_then_bodies_then_displacement_and_says_so()
    {
        var o = new MoverPresetOptions { CropOnly = false };
        var sp = Enumerable.Repeat(50f, G.CellCount).ToArray();
        var withSpeed = new[] { Frame(0, sp), Frame(0.1, sp) };
        var m = FastestMover.Measure(withSpeed, 0, 1, null, o);
        Assert.Equal(MoverSource.SpeedOverlay, m.Source);
        Assert.Equal(50, m.Samples[1].SpeedMs, 3);

        var body = new BodyState { Id = 1, XM = 1.0, YM = 0.5, VxMs = 30, VyMs = 40, CellCount = 10 };
        var tiny = new BodyState { Id = 2, XM = 1.0, YM = 0.5, VxMs = 900, CellCount = 1 }; // below MinCells
        var away = new BodyState { Id = 3, XM = 50, YM = 0.5, VxMs = 700, CellCount = 10 };  // off the grid
        var unsized = new BodyState { Id = 4, XM = 1.0, YM = 0.5, VxMs = 80, CellCount = 0 }; // size not reported: counts
        var withBodies = new[] { Frame(0, null, null, body, tiny, away), Frame(0.1, null, null, body, tiny, unsized) };
        m = FastestMover.Measure(withBodies, 0, 1, null, o);
        Assert.Equal(MoverSource.Bodies, m.Source);
        Assert.Equal(50, m.Samples[0].SpeedMs, 9);
        Assert.Equal(80, m.Samples[1].SpeedMs, 9);
        Assert.Contains("no Speed overlay", m.Note);

        // A 3-cell-wide block moves 2 cells to the right in 0.01 s: 2 cells x 0.1 m / 0.01 s = 20 m/s.
        var a = new float[G.CellCount];
        var b = new float[G.CellCount];
        for (int y = 2; y < 8; y++) { for (int x = 5; x < 8; x++) a[y * G.Width + x] = 1; for (int x = 7; x < 10; x++) b[y * G.Width + x] = 1; }
        var moving = new[] { Frame(0, null, a), Frame(0.01, null, b), Frame(0.02, null, b) };
        m = FastestMover.Measure(moving, 0, 1, null, o);
        Assert.Equal(MoverSource.Displacement, m.Source);
        Assert.Equal(20, m.Samples[1].SpeedMs, 6);
        Assert.Equal(0, m.Samples[2].SpeedMs);  // nothing changed: still
        Assert.Contains("rough", m.Note);

        Assert.Equal(MoverSource.None, FastestMover.Measure(Array.Empty<TimelineFrame>(), 0, 1, null, o).Source);
    }

    [Fact]
    public void A_requested_source_that_was_not_recorded_falls_back_and_says_so()
    {
        var frames = new[] { Frame(0), Frame(0.1) };
        var m = FastestMover.Measure(frames, 0, 1, null, new MoverPresetOptions { Source = "speed" });
        Assert.Equal(MoverSource.Displacement, m.Source);
        Assert.Contains("'speed' not recorded", m.Note);
    }
}

public class FastestMoverSpecTests
{
    [Fact]
    public void Mover_preset_round_trips_through_json()
    {
        var spec = new AnimationSpec
        {
            Preset = "mover",
            Mover = { SlowRate = 0.0005, FastRate = 0.3, ReferenceSpeedMs = 800, StillSpeedMs = 2, RampVideoS = 0.25, MinCells = 9, TopFraction = 0.01, Source = "bodies", CropOnly = false, TargetDurationS = 14 },
        };
        string json = spec.ToJson();
        Assert.Contains("\"preset\": \"mover\"", json);
        Assert.Contains("\"mover\": {", json);
        var back = AnimationSpec.FromJson(json);
        Assert.Equal(json, back.ToJson());
        Assert.Equal("mover", back.Preset);
        Assert.Equal(0.0005, back.Mover.SlowRate);
        Assert.Equal(0.3, back.Mover.FastRate);
        Assert.Equal(800, back.Mover.ReferenceSpeedMs);
        Assert.Equal(2, back.Mover.StillSpeedMs);
        Assert.Equal(0.25, back.Mover.RampVideoS);
        Assert.Equal(9, back.Mover.MinCells);
        Assert.Equal(0.01, back.Mover.TopFraction);
        Assert.Equal("bodies", back.Mover.Source);
        Assert.False(back.Mover.CropOnly);
        Assert.Equal(14, back.Mover.TargetDurationS);
        Assert.Equal(MoverMapping.Log, back.Mover.Mapping); // default
    }

    [Fact]
    public void Inverse_mapping_round_trips_through_json()
    {
        var spec = new AnimationSpec { Preset = "mover", Mover = { Mapping = MoverMapping.ConstantScreenSpeed, ScreenSpeedMs = 2.5 }, Render = { Interpolation = FrameInterpolation.Hold } };
        string json = spec.ToJson();
        Assert.Contains("\"mapping\": \"constantScreenSpeed\"", json);
        var back = AnimationSpec.FromJson(json);
        Assert.Equal(json, back.ToJson());
        Assert.Equal(MoverMapping.ConstantScreenSpeed, back.Mover.Mapping);
        Assert.Equal(2.5, back.Mover.ScreenSpeedMs);
        Assert.Equal(FrameInterpolation.Hold, back.Render.Interpolation);
        // Hand edits: negative screen speed → automatic; integer mapping accepted; unknown number → log.
        var h = AnimationSpec.FromJson("""{ "mover": { "mapping": 1, "screenSpeedMs": -3 } }""");
        Assert.Equal(MoverMapping.ConstantScreenSpeed, h.Mover.Mapping);
        Assert.Equal(0, h.Mover.ScreenSpeedMs);
        Assert.Equal(MoverMapping.Log, AnimationSpec.FromJson("""{ "mover": { "mapping": 9 } }""").Mover.Mapping);
    }

    [Fact]
    public void Default_preset_is_mover_with_speed_data_and_auto_without()
    {
        var g = new GridInfo(8, 4, 0.1);
        TimelineFrame F(double t, bool speed, bool body)
        {
            var snap = new FrameSnapshot(t, g);
            snap.Overlays[OverlayKind.Material] = new float[g.CellCount];
            if (speed) snap.Overlays[OverlayKind.Speed] = new float[g.CellCount];
            if (body) snap.Bodies.Add(new BodyState { Id = 1, CellCount = 5 });
            return new TimelineFrame { Snapshot = snap, Events = Array.Empty<EventStatus>() };
        }
        Assert.Equal("mover", AnimationPresets.DefaultFor(new[] { F(0, true, false), F(1, true, false) }));
        Assert.Equal("mover", AnimationPresets.DefaultFor(new[] { F(0, false, true), F(1, false, true) }));
        Assert.Equal("auto", AnimationPresets.DefaultFor(new[] { F(0, false, false), F(1, false, false) })); // displacement only
        Assert.Equal("auto", AnimationPresets.DefaultFor(Array.Empty<TimelineFrame>()));
        // The spec class itself still defaults to auto, so saved specs without "preset" load as before.
        Assert.Equal("auto", new AnimationSpec().Preset);
    }

    [Fact]
    public void Older_specs_without_mover_settings_load_unchanged()
    {
        var s = AnimationSpec.FromJson("""{ "preset": "auto", "auto": { "slowRate": 0.002 }, "keys": [ { "simTimeS": 0, "rate": 0.5 } ] }""");
        Assert.Equal("auto", s.Preset);
        Assert.Equal(0.002, s.Auto.SlowRate);
        Assert.NotNull(s.Mover);
        Assert.Equal("auto", s.Mover.Source);
        Assert.Equal(0.001, s.Mover.SlowRate);
    }

    [Fact]
    public void Hand_edited_mover_settings_are_clamped()
    {
        var s = AnimationSpec.FromJson("""{ "preset": "mover", "mover": { "stillSpeedMs": -1, "minCells": 0, "topFraction": 3, "source": " Speed ", "rampVideoS": -2 } }""");
        Assert.Equal(0, s.Mover.StillSpeedMs); // back to automatic
        Assert.Equal(1, s.Mover.MinCells);
        Assert.Equal(1, s.Mover.TopFraction);
        Assert.Equal("speed", s.Mover.Source);
        Assert.Equal(0, s.Mover.RampVideoS);
    }

    [Fact]
    public void Rate_lookup_matches_a_linear_scan_for_many_keys()
    {
        // RateAt uses a binary search now; existing presets must see exactly the same rates.
        var rng = new Random(7);
        var keys = Enumerable.Range(0, 300).Select(i => new RateKey(i * 0.01 + rng.NextDouble() * 0.005, Math.Pow(10, rng.NextDouble() * 6 - 4))).ToList();
        foreach (var easing in new[] { RateEasing.Smooth, RateEasing.LogLinear, RateEasing.Step })
        {
            var c = new TimeCurve(0, 3, keys, easing);
            var sorted = c.Keys;
            for (int n = 0; n < 2000; n++)
            {
                double t = rng.NextDouble() * 3.2 - 0.1;
                Assert.Equal(LinearRate(sorted, t, easing), c.RateAt(t), 12);
            }
        }
    }

    private static double LinearRate(IReadOnlyList<RateKey> k, double t, RateEasing easing)
    {
        if (t <= k[0].SimTimeS) return k[0].Rate;
        if (t >= k[^1].SimTimeS) return k[^1].Rate;
        int hi = 1;
        while (hi < k.Count && k[hi].SimTimeS < t) hi++;
        var a = k[hi - 1]; var b = k[hi];
        double span = b.SimTimeS - a.SimTimeS;
        if (span <= 0) return b.Rate;
        double s = (t - a.SimTimeS) / span;
        double w = easing switch { RateEasing.Step => 0, RateEasing.LogLinear => s, _ => s * s * (3 - 2 * s) };
        return Math.Exp(Math.Log(a.Rate) + (Math.Log(b.Rate) - Math.Log(a.Rate)) * w);
    }
}
