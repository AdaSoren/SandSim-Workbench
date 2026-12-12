using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>
/// Synthetic regressions for the Tynan recording (Dec 2026): sparse frames either side of an impact cross-faded the
/// damage in from t = 0, the projectile's body marker lagged its predicted outline, the timeline lost every approach and
/// impact frame on a large grid, and the animation could not frame the whole ship or the current view.
/// </summary>
public class AnimationSyncFramingTests
{
    private static readonly GridInfo Grid = new(200, 100, 0.05);
    private const double ContactS = 2.045e-3;

    private static EventStatus Ev(EventState state, int id = 1) => new(id, "projectile", "projectile", state, 0, double.NaN, 0, false, false);

    private static TimelineFrame Frame(double t, float[] material, EventState state = EventState.Running, IEnumerable<BodyState>? bodies = null,
        TimelineFrameKind kind = TimelineFrameKind.Step, GridInfo? grid = null)
    {
        var snap = new FrameSnapshot(t, grid ?? Grid);
        snap.Overlays[OverlayKind.Material] = material;
        if (bodies != null) snap.Bodies.AddRange(bodies);
        return new TimelineFrame { Snapshot = snap, Events = new[] { Ev(state) }, Kind = kind, Bytes = TimelineFrame.EstimateBytes(snap, 1) };
    }

    private static float[] Ship(GridInfo? grid = null, bool damaged = false)
    {
        var g = grid ?? Grid;
        var m = new float[g.CellCount];
        for (int y = 20; y <= 60; y++)
            for (int x = 30; x <= 150; x++)
                m[y * g.Width + x] = 1;
        if (damaged)
            for (int y = 35; y < 45; y++)
                for (int x = 30; x < 50; x++)
                    m[y * g.Width + x] = 0;
        return m;
    }

    /// <summary>A rod launched at t = 0 from (0.5, 2.0) m at 10 km/s along +x, predicted to touch at <see cref="ContactS"/>.</summary>
    private static ProjectileTrack Track(int eventId = 1) => new()
    {
        EventId = eventId,
        Spec = new ProjectileSpec { Name = "rod", RadiusM = 0.075 },
        LaunchTimeS = 0,
        StartXM = 0.5,
        StartYM = 2.0,
        VxMs = 10000,
        VyMs = 0,
        ContactAfterS = ContactS,
        ExitAfterS = 0.01,
        CellSizeM = 0.05,
    };

    private static BodyState Body(int id, BodyKind kind, double x, double y, double vx = 0, int eventId = 1) =>
        new() { Id = id, Kind = kind, EventId = eventId, XM = x, YM = y, VxMs = vx, CellCount = 10 };

    /// <summary>The package's shape: launch frames at 0 (step + harness first), then post-impact frames at 4.267 and 7.267 ms.</summary>
    private static List<TimelineFrame> SparseRecording(bool bodiesInHarnessFrame = true)
    {
        var rod = Body(5, BodyKind.Projectile, 0.5, 2.0, 10000);
        var stopped = Body(5, BodyKind.Fragment, 22.1, 2.1, 30);
        var shard = Body(6, BodyKind.Fragment, 21.5, 2.4, 400); // a fragment of the same event, only after the impact
        return new List<TimelineFrame>
        {
            Frame(0, Ship(), EventState.Pending, new[] { rod }),
            Frame(0, Ship(), EventState.Pending, bodiesInHarnessFrame ? new[] { rod } : null, TimelineFrameKind.HarnessFirst),
            Frame(4.267e-3, Ship(damaged: true), EventState.Running, new[] { stopped, shard }),
            Frame(7.267e-3, Ship(damaged: true), EventState.Settled, new[] { stopped, shard }),
        };
    }

    private static AnimationSpec Spec(FrameInterpolation interp = FrameInterpolation.Blend) =>
        new() { Render = { Interpolation = interp, Width = 1280, Height = 720 } };

    // ------------------------------------------------------------------ 2. no cross-fade across impact

    [Fact]
    public void Blend_holds_the_pre_impact_frame_across_a_sparse_gap_until_the_next_recorded_frame()
    {
        var clip = new AnimationClip(Spec(), SparseRecording(), new[] { Track() }, new[] { 1 });
        foreach (double t in new[] { 0.5e-3, 1.5e-3, ContactS - 1e-6, ContactS + 1e-6, 4.0e-3 })
        {
            var s = clip.Sample(t);
            Assert.Equal(s.A, s.B);
            Assert.Equal(0, s.Alpha);
            Assert.Equal(0, clip.Frames[s.A].SimTime); // still the launch frame: no post-impact pixels before 4.267 ms
        }
        // Both frames after the impact: blended as before.
        var after = clip.Sample(5.767e-3);
        Assert.Equal(2, after.A);
        Assert.Equal(3, after.B);
        Assert.Equal(0.5, after.Alpha, 6);
    }

    [Fact]
    public void Blend_holds_across_an_event_going_active_even_without_a_predicted_contact()
    {
        // No track: the boundary comes from the event states recorded on the frames (Pending → Running).
        var frames = new List<TimelineFrame>
        {
            Frame(0, Ship(), EventState.Pending),
            Frame(1e-3, Ship(), EventState.Pending),
            Frame(5e-3, Ship(damaged: true), EventState.Running),
            Frame(6e-3, Ship(damaged: true), EventState.Running),
        };
        var clip = new AnimationClip(Spec(), frames);
        Assert.True(clip.HoldsAcrossGap(1));
        var s = clip.Sample(3e-3);
        Assert.Equal((1, 1, 0.0), (s.A, s.B, s.Alpha));
        Assert.Equal(0.5, clip.Sample(0.5e-3).Alpha, 6); // pending → pending blends
        Assert.Equal(0.5, clip.Sample(5.5e-3).Alpha, 6); // running → running blends
    }

    [Fact]
    public void Blend_stays_smooth_where_frames_are_dense_and_holds_an_abnormally_long_gap()
    {
        var frames = new List<TimelineFrame>();
        // Dense: every 10 us through the impact (the gap containing the contact is one 10 us gap).
        for (int i = 0; i <= 400; i++) frames.Add(Frame(i * 1e-5, Ship(damaged: i * 1e-5 >= ContactS), i * 1e-5 >= ContactS ? EventState.Running : EventState.Pending));
        // Then a 20 ms hole, then 1 ms frames.
        for (int i = 0; i < 5; i++) frames.Add(Frame(24e-3 + i * 1e-3, Ship(damaged: true)));
        var clip = new AnimationClip(Spec(), frames, new[] { Track() }, new[] { 1 });

        var mid = clip.Sample(1.005e-3);
        Assert.NotEqual(mid.A, mid.B);
        Assert.Equal(0.5, mid.Alpha, 3);
        var post = clip.Sample(3.005e-3);
        Assert.Equal(0.5, post.Alpha, 3);
        // Only the single 10 us gap that contains the contact is held.
        int held = Enumerable.Range(0, 400).Count(clip.HoldsAcrossGap);
        Assert.Equal(1, held);
        // The 4 ms → 24 ms hole is 20x its neighbours: held, not cross-faded.
        var hole = clip.Sample(14e-3);
        Assert.Equal(hole.A, hole.B);
        Assert.Equal(4e-3, clip.Frames[hole.A].SimTime, 9);
        Assert.Equal(0.5, clip.Sample(25.5e-3).Alpha, 3);
    }

    [Fact]
    public void Hold_and_nearest_are_unchanged()
    {
        var frames = SparseRecording();
        var times = frames.Select(f => f.SimTime).ToArray();
        foreach (var mode in new[] { FrameInterpolation.Hold, FrameInterpolation.Nearest })
        {
            var clip = new AnimationClip(Spec(mode), frames, new[] { Track() }, new[] { 1 });
            foreach (double t in new[] { 0.5e-3, 1.5e-3, 3e-3, 4.0e-3, 5e-3, 7e-3 })
                Assert.Equal(AnimationClip.Sample(times, t, mode), clip.Sample(t));
        }
        // Nearest still jumps to the post-impact frame past the gap's midpoint (that is what nearest means).
        var near = new AnimationClip(Spec(FrameInterpolation.Nearest), frames, new[] { Track() }, new[] { 1 });
        Assert.Equal(2, near.Sample(3e-3).A);
    }

    // ------------------------------------------------------------------ 3. projectile marker on the track

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the held harness frame reports no bodies: the marker is still drawn on the track
    public void Projectile_body_marker_rides_the_predicted_track_during_flight(bool bodiesInHarnessFrame)
    {
        var track = Track();
        var clip = new AnimationClip(Spec(), SparseRecording(bodiesInHarnessFrame), new[] { track }, new[] { 1 });
        Assert.Equal(new[] { 5 }, clip.ProjectileBodies.Keys.ToArray()); // #6 is a fragment from the impact, not the rod
        foreach (double t in new[] { 0.1e-3, 1.0e-3, 1.93e-3, ContactS - 1e-7 })
        {
            var b = clip.BodiesAt(t).Single(q => q.Id == 5);
            var (x, y, inFlight) = track.PoseAt(t);
            Assert.True(inFlight);
            Assert.Equal(x, b.XM, 9);
            Assert.Equal(y, b.YM, 9);
            Assert.Equal(10000, b.VxMs, 6);
        }
        // Linear interpolation of the recorded positions would have been at about half the distance by 1 ms.
        Assert.True(clip.BodiesAt(1e-3).Single(q => q.Id == 5).XM > 10);
    }

    [Fact]
    public void After_contact_the_marker_moves_from_the_contact_point_to_the_recorded_position()
    {
        var track = Track();
        var clip = new AnimationClip(Spec(), SparseRecording(), new[] { track }, new[] { 1 });
        var contact = track.PoseAt(ContactS + 1);
        double recorded = 22.1;
        var atContact = clip.BodiesAt(ContactS + 1e-9).Single(q => q.Id == 5);
        Assert.Equal(contact.X, atContact.XM, 3);
        var halfway = clip.BodiesAt((ContactS + 4.267e-3) / 2).Single(q => q.Id == 5);
        Assert.Equal((contact.X + recorded) / 2, halfway.XM, 3);
        // At and after the next recorded frame: as recorded (blended between post-impact frames).
        Assert.Equal(recorded, clip.BodiesAt(4.267e-3).Single(q => q.Id == 5).XM, 9);
        Assert.Equal(recorded, clip.BodiesAt(6e-3).Single(q => q.Id == 5).XM, 9);
        // The post-impact fragment of the same event keeps its recorded position.
        Assert.Equal(21.5, clip.BodiesAt(6e-3).Single(q => q.Id == 6).XM, 9);
        Assert.DoesNotContain(clip.BodiesAt(1e-3), q => q.Id == 6);
    }

    [Fact]
    public void Bodies_of_other_events_or_without_a_track_are_left_as_recorded()
    {
        var frames = new List<TimelineFrame>
        {
            Frame(0, Ship(), EventState.Pending, new[] { Body(7, BodyKind.Projectile, 1, 1, 100, eventId: 2) }),
            Frame(4e-3, Ship(), EventState.Running, new[] { Body(7, BodyKind.Projectile, 3, 1, 100, eventId: 2) }),
        };
        var clip = new AnimationClip(Spec(), frames, new[] { Track(eventId: 1) }, new[] { 1 });
        Assert.Empty(clip.ProjectileBodies);
        Assert.Equal(1, clip.BodiesAt(0).Single().XM, 9);
    }

    // ------------------------------------------------------------------ 1. timeline keeps approach and impact frames

    /// <summary>A step frame on a "large" grid: <paramref name="seed"/> changes the material so frames are not shared.</summary>
    private static FrameSnapshot Snap(GridInfo g, double t, int seed, int overlays = 3)
    {
        var s = new FrameSnapshot(t, g);
        for (int k = 0; k < overlays; k++)
        {
            var a = new float[g.CellCount];
            a[seed % a.Length] = seed + 1;
            a[(seed * 7 + k) % a.Length] = k + 1;
            s.Overlays[(OverlayKind)k] = a;
        }
        return s;
    }

    [Fact]
    public void Timeline_keeps_dense_approach_and_impact_frames_under_a_tight_memory_budget()
    {
        var g = new GridInfo(1000, 100, 0.05); // 100k cells, 3 overlays: ~1.2 MB a frame
        var tl = new EventTimeline();
        long perFrame = TimelineFrame.EstimateBytes(Snap(g, 0, 0), 1);
        tl.MemoryBudgetBytes = perFrame * 40; // about 40 frames fit
        tl.AddFocus(1, 0, ContactS, ContactS + 1e-3);
        var ev = new[] { Ev(EventState.Pending) };
        int seed = 0;
        for (double t = 0; t < 3.1e-3; t += 1e-5) tl.Append(Snap(g, t, seed++), ev);   // ~310 approach + impact frames
        for (double t = 4e-3; t < 0.25; t += 1e-3) tl.Append(Snap(g, t, seed++), ev);  // ~250 settling frames
        var frames = tl.Published;

        Assert.True(tl.BytesUsed <= tl.MemoryBudgetBytes, $"{tl.BytesUsed} > {tl.MemoryBudgetBytes}");
        Assert.True(tl.Decimations > 0);
        Assert.Equal(0, frames[0].SimTime);
        Assert.True(frames[^1].SimTime > 0.24);
        int inFocus = frames.Count(f => f.SimTime <= ContactS + 1e-3);
        int approach = frames.Count(f => f.SimTime > 0 && f.SimTime < ContactS);
        Assert.True(inFocus >= frames.Length / 2, $"{inFocus} of {frames.Length} frames in the approach/impact window");
        Assert.True(approach >= 8, $"only {approach} approach frames");
        // The frames either side of the contact survive, 10 us apart.
        var before = frames.Last(f => f.SimTime < ContactS);
        var after = frames.First(f => f.SimTime >= ContactS);
        Assert.True(after.SimTime - before.SimTime <= 1.01e-5);
        // Some frames are still kept after the window.
        Assert.True(frames.Count(f => f.SimTime > 5e-3) >= EventTimeline.MinOutsideFrames / 2);
    }

    [Fact]
    public void Without_a_focus_window_decimation_is_the_original_every_other_frame()
    {
        var g = new GridInfo(100, 10, 0.05);
        var tl = new EventTimeline { FrameBudget = 20 };
        var ev = new[] { Ev(EventState.Running) };
        for (int i = 0; i < 100; i++) tl.Append(Snap(g, i * 1e-3, i), ev);
        var frames = tl.Published;
        Assert.True(frames.Length <= 20);
        Assert.Equal(0, frames[0].SimTime);
        Assert.Equal(99e-3, frames[^1].SimTime, 12);
        // Exactly the frames the original Trim kept: drop every other interior frame, newest first, until within budget.
        var reference = new List<int>();
        for (int i = 0; i < 100; i++)
        {
            reference.Add(i);
            while (reference.Count > 20)
            {
                int eligible = 0;
                for (int k = reference.Count - 2; k > 0; k--)
                {
                    if ((eligible & 1) == 1) reference.RemoveAt(k);
                    eligible++;
                }
                if (eligible < 2) break;
            }
        }
        Assert.Equal(reference.Select(i => i * 1e-3).ToArray(), frames.Select(f => f.SimTime).ToArray());
    }

    [Fact]
    public void Protected_frames_over_budget_degrade_without_failing()
    {
        var g = new GridInfo(1000, 100, 0.05);
        var tl = new EventTimeline { MemoryBudgetBytes = 1 }; // nothing fits
        tl.AddFocus(1, 0, ContactS, ContactS + 1e-3);
        var ev = new[] { Ev(EventState.Running) };
        int seed = 0;
        for (double t = 0; t < 3e-3; t += 1e-4) tl.Append(Snap(g, t, seed++), ev);
        var frames = tl.Published;
        // First, last and the two frames around the contact are kept; everything else went.
        Assert.InRange(frames.Length, 3, 6);
        Assert.Equal(0, frames[0].SimTime);
        Assert.Contains(frames, f => f.SimTime < ContactS && f.SimTime > ContactS - 1.01e-4);
        Assert.Contains(frames, f => f.SimTime >= ContactS && f.SimTime < ContactS + 1.01e-4);
    }

    [Fact]
    public void Unchanged_overlays_are_shared_and_counted_once()
    {
        var g = new GridInfo(300, 100, 0.05);
        var tl = new EventTimeline();
        var ev = new[] { Ev(EventState.Pending) };
        var a = Snap(g, 0, 1);
        var b = Snap(g, 1e-4, 1); // same content, new arrays
        b.Overlays[OverlayKind.Temperature] = new float[g.CellCount]; // one overlay differs
        b.Overlays[OverlayKind.Temperature][5] = 300;
        tl.Append(a, ev);
        tl.Append(b, ev);
        var frames = tl.Published;
        Assert.Same(frames[0].Snapshot.Overlays[OverlayKind.Material], frames[1].Snapshot.Overlays[OverlayKind.Material]);
        Assert.NotSame(frames[0].Snapshot.Overlays[OverlayKind.Temperature], frames[1].Snapshot.Overlays[OverlayKind.Temperature]);
        long arrays = TimelineFrame.OverlayBytes(new float[g.CellCount]);
        Assert.Equal(TimelineFrame.DistinctBytes(frames), tl.BytesUsed);
        Assert.Equal(frames.Sum(f => f.Bytes) - 2 * arrays, tl.BytesUsed); // two of b's three overlays are a's
        Assert.Equal(2 * arrays, tl.SharedBytes);
        // Bit-for-bit: -0 is not +0.
        var c = Snap(g, 2e-4, 1);
        c.Overlays[OverlayKind.Material] = (float[])frames[1].Snapshot.Overlays[OverlayKind.Material].Clone();
        c.Overlays[OverlayKind.Material][3] = -0f;
        tl.Append(c, ev);
        Assert.NotSame(frames[1].Snapshot.Overlays[OverlayKind.Material], tl.Published[2].Snapshot.Overlays[OverlayKind.Material]);
    }

    [Fact]
    public void Automatic_memory_cap_is_a_sixteenth_of_memory_between_256_MB_and_1_GB()
    {
        Assert.Equal(EventTimeline.LegacyMemoryBudgetBytes, EventTimeline.AutoMemoryBudget(0));
        Assert.Equal(EventTimeline.LegacyMemoryBudgetBytes, EventTimeline.AutoMemoryBudget(2L << 30));
        Assert.Equal(512L << 20, EventTimeline.AutoMemoryBudget(8L << 30));
        Assert.Equal(1L << 30, EventTimeline.MaxAutoMemoryBudgetBytes);
        Assert.Equal(EventTimeline.MaxAutoMemoryBudgetBytes, EventTimeline.AutoMemoryBudget(64L << 30));
        Assert.InRange(EventTimeline.DefaultMemoryBudgetBytes, EventTimeline.LegacyMemoryBudgetBytes, EventTimeline.MaxAutoMemoryBudgetBytes);
    }

    // ------------------------------------------------------------------ 4. framing

    private static readonly MaterialInfo[] Materials = { new(0, "vacuum", 0), new(1, "steel", 0x808080FF), new(2, "air", 0x202040FF) };

    private static float[] ShipInAir()
    {
        var m = Ship();
        for (int y = 5; y < 95; y++)
            for (int x = 5; x < 195; x++)
                if (m[y * Grid.Width + x] == 0) m[y * Grid.Width + x] = 2; // air around (and inside) the ship
        return m;
    }

    [Fact]
    public void Whole_ship_crop_bounds_the_solid_cells_plus_a_margin_at_the_output_aspect()
    {
        var spec = Spec();
        spec.Render.Crop = CropMode.Ship;
        spec.Render.Width = 200; spec.Render.Height = 100; // 2:1 output, so the ship's box only grows in height
        var frames = new List<TimelineFrame> { Frame(0, ShipInAir()), Frame(1e-3, ShipInAir()) };
        var clip = new AnimationClip(spec, frames) { Phases = MaterialPhaseTable.For(null, Materials) };
        // Ship cells x 30..150, y 20..60; margin 4% (min 8 cells) → x 22..158, y 12..68; height grown to 2:1 → 69, centred.
        Assert.Equal((22, 6, 137, 69), clip.CropRect());
        // Without phases every non-empty cell counts, so the air makes it nearly the whole grid.
        var noPhases = new AnimationClip(spec, frames).CropRect();
        Assert.True(noPhases.W > 180);
    }

    [Fact]
    public void Whole_ship_crop_falls_back_to_the_whole_grid_without_a_ship()
    {
        var spec = Spec();
        spec.Render.Crop = CropMode.Ship;
        var empty = new float[Grid.CellCount];
        var clip = new AnimationClip(spec, new[] { Frame(0, empty) });
        Assert.Equal((0, 0, Grid.Width, Grid.Height), clip.CropRect());
        var airOnly = new float[Grid.CellCount];
        Array.Fill(airOnly, 2f);
        Assert.Equal((0, 0, Grid.Width, Grid.Height), new AnimationClip(spec, new[] { Frame(0, airOnly) }) { Phases = MaterialPhaseTable.For(null, Materials) }.CropRect());
    }

    [Fact]
    public void Current_view_crop_is_the_visible_cells_and_survives_a_spec_round_trip()
    {
        // Grid 200x100 drawn 2000x1000 px at (-100, -50) in a 1000x500 window: cells 10..109 x 5..54 are visible.
        var cells = AnimationRenderOptions.VisibleCells(-100, -50, 2000, 1000, 1000, 500, 200, 100);
        Assert.Equal((10, 5, 100, 50), cells);
        // Zoomed out: clamped to the grid.
        Assert.Equal((0, 0, 200, 100), AnimationRenderOptions.VisibleCells(100, 50, 500, 250, 1000, 500, 200, 100));
        var spec = Spec();
        spec.Render.CaptureView(cells);
        var back = AnimationSpec.FromJson(spec.ToJson());
        Assert.Contains("\"view\"", spec.ToJson());
        Assert.Equal(CropMode.View, back.Render.Crop);
        Assert.Equal((10, 5, 100, 50), new AnimationClip(back, new[] { Frame(0, Ship()) }).CropRect());
        // A view never captured falls back to the whole grid.
        var blank = Spec();
        blank.Render.Crop = CropMode.View;
        Assert.Equal((0, 0, 200, 100), new AnimationClip(blank, new[] { Frame(0, Ship()) }).CropRect());
    }

    [Fact]
    public void Old_crop_modes_are_unchanged()
    {
        var frames = new List<TimelineFrame>();
        var g = new GridInfo(400, 200, 0.05);
        var first = new float[g.CellCount];
        var last = new float[g.CellCount];
        for (int y = 50; y < 60; y++)
            for (int x = 100; x < 120; x++)
                last[y * g.Width + x] = 1;
        frames.Add(Frame(0, first, grid: g));
        frames.Add(Frame(1e-3, last, grid: g));
        AnimationClip Clip(Action<AnimationRenderOptions> set) { var s = Spec(); set(s.Render); return new AnimationClip(s, frames); }
        // Event: changed cells 100..119 x 50..59, margin max(8, 35%) = 8 → 92..127 x 42..67, widened to 16:9 → 47 wide.
        Assert.Equal((87, 42, 47, 26), Clip(r => r.Crop = CropMode.Event).CropRect());
        Assert.Equal((0, 0, 400, 200), Clip(r => r.Crop = CropMode.Full).CropRect());
        Assert.Equal((4, 5, 60, 40), Clip(r => { r.Crop = CropMode.Manual; r.CropX = 4; r.CropY = 5; r.CropW = 60; r.CropH = 40; }).CropRect());
        Assert.Equal((390, 190, 10, 10), Clip(r => { r.Crop = CropMode.Manual; r.CropX = 390; r.CropY = 190; r.CropW = 60; r.CropH = 40; }).CropRect());
    }

    [Fact]
    public void Crop_option_text_parses_every_mode()
    {
        var r = new AnimationRenderOptions();
        Assert.True(r.TryApplyCrop("ship")); Assert.Equal(CropMode.Ship, r.Crop);
        Assert.True(r.TryApplyCrop("full")); Assert.Equal(CropMode.Full, r.Crop);
        Assert.True(r.TryApplyCrop("event")); Assert.Equal(CropMode.Event, r.Crop);
        Assert.True(r.TryApplyCrop("4,5,60,40")); Assert.Equal((CropMode.Manual, 4, 5, 60, 40), (r.Crop, r.CropX, r.CropY, r.CropW, r.CropH));
        Assert.True(r.TryApplyCrop("view:10,5,100,50")); Assert.Equal((CropMode.View, 10, 5, 100, 50), (r.Crop, r.CropX, r.CropY, r.CropW, r.CropH));
        Assert.False(r.TryApplyCrop("sideways"));
        Assert.False(r.TryApplyCrop("1,2,0,4"));
    }

    [Fact]
    public void Old_specs_without_the_new_fields_load_with_their_crop()
    {
        const string json = "{ \"version\": 1, \"name\": \"event\", \"render\": { \"crop\": \"manual\", \"cropX\": 1, \"cropY\": 2, \"cropW\": 3, \"cropH\": 4 } }";
        var spec = AnimationSpec.FromJson(json);
        Assert.Equal(CropMode.Manual, spec.Render.Crop);
        Assert.Equal(0.04, spec.Render.ShipMargin);
        Assert.Equal(CropMode.Event, AnimationSpec.FromJson("{ \"render\": { \"crop\": 1 } }").Render.Crop);
    }
}
