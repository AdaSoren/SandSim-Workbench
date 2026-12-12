using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>
/// The "zoom to event" moving camera (AT-43), on synthetic data: a long thin ship on a 400x200 grid (so, like the Tynan,
/// "whole ship" at 16:9 is limited by the grid height), a rod launched at 1 ms that hits at 2 ms, and an event that
/// settles at 6 ms. At a constant x0.001 one ms of sim is one second of video, so video and sim times read the same.
/// </summary>
public class AnimationZoomToEventTests
{
    private static readonly GridInfo Grid = new(400, 200, 0.05);
    private const double LaunchS = 1e-3, ContactS = 2e-3, SettleS = 6e-3, EndS = 8e-3;
    private static readonly MaterialInfo[] Materials = { new(0, "vacuum", 0), new(1, "steel", 0x808080FF), new(2, "marker", 0xFF0000FF) };

    private static float[] ShipMaterial(bool damaged = false, bool marker = false)
    {
        var m = new float[Grid.CellCount];
        for (int y = 60; y <= 140; y++)
            for (int x = 20; x <= 380; x++)
                m[y * Grid.Width + x] = 1;
        if (marker) // a red block at the event box centre (cells 36..44 x 96..104)
            for (int y = 96; y <= 104; y++)
                for (int x = 36; x <= 44; x++)
                    m[y * Grid.Width + x] = 2;
        if (damaged)
            for (int y = 95; y < 105; y++)
                for (int x = 50; x < 58; x++)
                    m[y * Grid.Width + x] = 0;
        return m;
    }

    /// <summary>Rod from cell (20, 100) along +x at 1 km/s, launched at 1 ms; contact 1 ms later at cell 40.</summary>
    private static ProjectileTrack Track(int eventId = 1, double launch = LaunchS, double contactAfter = ContactS - LaunchS) => new()
    {
        EventId = eventId,
        Spec = new ProjectileSpec { Name = "rod", RadiusM = 0.05 },
        LaunchTimeS = launch,
        StartXM = 1.0,
        StartYM = 5.0,
        VxMs = 1000,
        VyMs = 0,
        ContactAfterS = contactAfter,
        ExitAfterS = 1,
        CellSizeM = 0.05,
    };

    private sealed record EventDef(int Id, double Launch, double Contact, double Settle, DebugRect Box);

    private static readonly EventDef Main = new(1, LaunchS, ContactS, SettleS, new DebugRect(40, 90, 20, 20, DebugRectKind.EventFrame, 1));

    /// <summary>Frames every 0.1 ms over 0..<paramref name="end"/>; each event is Pending until contact, Running until it settles.</summary>
    private static List<TimelineFrame> Recording(double end = EndS, bool marker = false, EventDef[]? events = null)
    {
        events ??= new[] { Main };
        var undamaged = ShipMaterial(marker: marker);
        var damaged = ShipMaterial(damaged: true, marker: marker);
        var list = new List<TimelineFrame>();
        int n = (int)Math.Round(end / 1e-4);
        for (int i = 0; i <= n; i++)
        {
            double t = i * 1e-4;
            var snap = new FrameSnapshot(t, Grid);
            bool hit = events.Any(e => t >= e.Contact - 1e-12);
            snap.Overlays[OverlayKind.Material] = hit ? damaged : undamaged;
            var evs = new List<EventStatus>();
            foreach (var e in events)
            {
                var state = t < e.Contact - 1e-12 ? EventState.Pending : t < e.Settle - 1e-12 ? EventState.Running : EventState.Settled;
                evs.Add(new EventStatus(e.Id, "projectile", "rod", state, e.Launch, e.Settle, 0, false, false));
                if (state != EventState.Pending) snap.Rects.Add(e.Box);
            }
            list.Add(new TimelineFrame { Snapshot = snap, Events = evs.ToArray(), Kind = TimelineFrameKind.Step, Bytes = TimelineFrame.EstimateBytes(snap, 1) });
        }
        return list;
    }

    private static AnimationSpec Spec(CropMode crop = CropMode.ZoomToEvent)
    {
        var s = new AnimationSpec { Preset = "constant", TailS = EndS - SettleS, Render = { Crop = crop, Width = 1280, Height = 720 } };
        s.Keys.Add(new RateKey(0, 0.001));
        return s;
    }

    private static AnimationClip Clip(AnimationSpec? spec = null, List<TimelineFrame>? frames = null, IEnumerable<ProjectileTrack>? tracks = null, IEnumerable<int>? launched = null) =>
        new(spec ?? Spec(), frames ?? Recording(), tracks ?? new[] { Track() }, launched ?? new[] { 1 });

    private static void Near(CameraRect expected, CameraRect actual, double tol = 1e-6)
    {
        Assert.True(Math.Abs(expected.X - actual.X) <= tol && Math.Abs(expected.Y - actual.Y) <= tol
                    && Math.Abs(expected.W - actual.W) <= tol && Math.Abs(expected.H - actual.H) <= tol,
            $"expected {expected}, got {actual}");
    }

    private static void Valid(CameraRect c, double aspect = 1280.0 / 720)
    {
        Assert.True(c.IsValid, $"invalid camera {c}");
        Assert.Equal(aspect, c.W / c.H, 9);
        if (c.W <= Grid.Width) Assert.True(c.X >= -1e-9 && c.X + c.W <= Grid.Width + 1e-9, $"camera {c} leaves the grid in x");
        if (c.H <= Grid.Height) Assert.True(c.Y >= -1e-9 && c.Y + c.H <= Grid.Height + 1e-9, $"camera {c} leaves the grid in y");
    }

    [Fact]
    public void Camera_starts_on_the_whole_ship_zooms_in_for_the_contact_holds_and_zooms_back_out()
    {
        var clip = Clip();
        Assert.Equal(8.0, clip.Curve.DurationS, 6);
        Assert.True(clip.MovingCamera);
        var plan = clip.Zoom();
        Assert.False(plan.Static, plan.ToString());

        // The two ends are exactly the "whole ship" and "around the events" crops, grown to 16:9 and kept in the grid.
        var shipInt = Clip(Spec(CropMode.Ship)).CropRect();
        var eventInt = Clip(Spec(CropMode.Event)).CropRect();
        Assert.Equal((6, 0, 389, 200), shipInt);      // like the Tynan: the 16:9 height is limited by the grid
        Near(AnimationClip.ToCamera(shipInt, 1280.0 / 720, Grid), plan.Wide);
        Near(AnimationClip.ToCamera(eventInt, 1280.0 / 720, Grid), plan.Close);
        Assert.True(plan.Wide.H > 4 * plan.Close.H);

        // Timing: zoom in from the launch (1 s) to 0.15 of the approach before contact (1.85 s); hold; zoom out at the settle (6 s) over 1.2 s.
        Assert.Equal(1.0, plan.InStartS, 6);
        Assert.Equal(1.85, plan.InEndS, 6);
        Assert.Equal(6.0, plan.OutStartS, 6);
        Assert.Equal(6.0 + AnimationClip.ZoomOutS, plan.OutEndS, 6);

        // Start: whole ship.
        Near(plan.Wide, clip.CameraAt(0));
        Near(plan.Wide, clip.CameraAt(0.99));
        // Mid-approach: halfway in the eased parameter → centre halfway, size the geometric mean, 16:9.
        double mid = (plan.InStartS + plan.InEndS) / 2;
        var m = clip.CameraAt(mid);
        Valid(m);
        Assert.Equal((plan.Wide.CX + plan.Close.CX) / 2, m.CX, 6);
        Assert.Equal(Math.Sqrt(plan.Wide.H * plan.Close.H), m.H, 6);
        Assert.True(m.H < plan.Wide.H && m.H > plan.Close.H);
        // At and around contact: locked on the event box.
        Near(plan.Close, clip.CameraAt(plan.InEndS));
        Near(plan.Close, clip.CameraAt(2.0));
        Near(plan.Close, clip.CameraAtSim(ContactS));
        // Hold through the impact and the active debris.
        foreach (double v in new[] { 2.5, 3.0, 4.5, 5.99 }) Near(plan.Close, clip.CameraAt(v));
        // End: back to the whole ship.
        Near(plan.Wide, clip.CameraAt(7.2));
        Near(plan.Wide, clip.CameraAt(8.0));
        Near(plan.Wide, clip.CameraAtSim(EndS));
    }

    [Fact]
    public void Camera_moves_smoothly_with_constant_aspect_and_never_leaves_the_grid()
    {
        var clip = Clip();
        var plan = clip.Zoom();
        double fps = 30, prevH = double.NaN, prevCX = double.NaN;
        double maxStepLog = 0;
        for (int i = 0; i <= 8 * fps; i++)
        {
            double v = i / fps;
            var c = clip.CameraAt(v);
            Valid(c);
            if (!double.IsNaN(prevH))
            {
                double stepLog = Math.Abs(Math.Log(c.H / prevH));
                maxStepLog = Math.Max(maxStepLog, stepLog);
                Assert.True(Math.Abs(c.CX - prevCX) < 12, $"centre jumped at {v} s");
                // Zooming in only while zooming in, out only while zooming out.
                if (v <= plan.InEndS) Assert.True(c.H <= prevH + 1e-9);
                if (v >= plan.OutStartS) Assert.True(c.H >= prevH - 1e-9);
            }
            prevH = c.H; prevCX = c.CX;
        }
        // Peak zoom speed of smoothstep over 0.85 s at 30 fps: 1.5 × ln(5.6) / (0.85 × 30) ≈ 0.10 per frame. No snap.
        Assert.True(maxStepLog < 0.12, $"largest per-frame zoom step {maxStepLog}");
        // Bad inputs never give NaN.
        foreach (double v in new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity, -5, 1e9 }) Valid(clip.CameraAt(v));
    }

    [Fact]
    public void No_event_gives_a_static_whole_ship()
    {
        var frames = Recording().Select(f => new TimelineFrame { Snapshot = f.Snapshot, Events = Array.Empty<EventStatus>(), Kind = f.Kind, Bytes = f.Bytes }).ToList();
        var spec = Spec(); spec.TailS = 0;
        var clip = new AnimationClip(spec, frames, Array.Empty<ProjectileTrack>(), null);
        var plan = clip.Zoom();
        Assert.True(plan.Static);
        var wide = AnimationClip.ToCamera((6, 0, 389, 200), 1280.0 / 720, Grid);
        foreach (double v in new[] { 0.0, 2.0, 4.0, 8.0 }) Near(wide, clip.CameraAt(v));
    }

    [Fact]
    public void Event_with_no_projectile_track_still_zooms_before_it_starts()
    {
        // e.g. a blast: no track, the event starts at the first Running frame (2 ms), launch T0 = 1 ms.
        var clip = Clip(tracks: Array.Empty<ProjectileTrack>());
        var plan = clip.Zoom();
        Assert.False(plan.Static);
        Near(plan.Close, clip.CameraAt(2.0));
        Near(plan.Wide, clip.CameraAt(0));
    }

    [Fact]
    public void Very_short_approach_starts_the_zoom_early_instead_of_snapping()
    {
        // Contact 0.05 ms (0.05 s of video) after the launch.
        var main = Main with { Contact = LaunchS + 5e-5 };
        var frames = Recording(events: new[] { main });
        var clip = Clip(frames: frames, tracks: new[] { Track(contactAfter: 5e-5) });
        var plan = clip.Zoom();
        Assert.False(plan.Static);
        Assert.True(plan.InEndS - plan.InStartS >= AnimationClip.MinZoomInS - 1e-9, plan.ToString());
        Assert.True(plan.InEndS <= 1.05 + 1e-9);
        Near(plan.Close, clip.CameraAt(1.05));
        Near(plan.Wide, clip.CameraAt(0.3));
        double prev = clip.CameraAt(0).H;
        for (double v = 0; v <= 1.1; v += 1 / 30.0)
        {
            var c = clip.CameraAt(v);
            Valid(c);
            Assert.True(Math.Abs(Math.Log(c.H / prev)) < 0.2, $"snap at {v}");
            prev = c.H;
        }
    }

    [Fact]
    public void Clip_starting_after_launch_zooms_from_its_start_and_clip_starting_at_contact_starts_zoomed_in()
    {
        var after = Spec(); after.StartSimS = 1.5e-3;
        var clip = Clip(after);
        var plan = clip.Zoom();
        Assert.Equal(0, plan.InStartS, 9);
        Near(plan.Wide, clip.CameraAt(0));
        Near(plan.Close, clip.CameraAtSim(ContactS));

        var atContact = Spec(); atContact.StartSimS = ContactS - 2e-5;
        var c2 = Clip(atContact);
        var p2 = c2.Zoom();
        Assert.False(p2.Static);
        Near(p2.Close, c2.CameraAt(0));
        Near(p2.Close, c2.CameraAtSim(ContactS));
        Near(p2.Wide, c2.CameraAt(c2.Curve.DurationS)); // still zooms out at the end
    }

    [Fact]
    public void Clip_ending_before_settling_stays_on_the_event_and_a_tiny_clip_is_static()
    {
        var early = Spec(); early.EndSimS = 2.5e-3;
        var clip = Clip(early);
        var plan = clip.Zoom();
        Assert.False(plan.Static);
        Assert.True(double.IsPositiveInfinity(plan.OutStartS));
        Near(plan.Close, clip.CameraAt(clip.Curve.DurationS));
        Near(plan.Wide, clip.CameraAt(0));

        // Room for the hold but only a short zoom out: it still ends on the whole ship.
        var tight = Spec(); tight.EndSimS = 3.7e-3;
        var ct = Clip(tight);
        var pt = ct.Zoom();
        Assert.Equal(3.0, pt.OutStartS, 6);
        Assert.Equal(3.7, pt.OutEndS, 6);
        Near(pt.Wide, ct.CameraAt(3.7));

        var tiny = Spec(); tiny.StartSimS = 1.9e-3; tiny.EndSimS = 2.1e-3; // 0.2 s of video
        var c3 = Clip(tiny);
        var p3 = c3.Zoom();
        Assert.True(p3.Static);
        Near(p3.Close, c3.CameraAt(0));
        Near(p3.Close, c3.CameraAt(0.2));
    }

    [Fact]
    public void Event_box_about_as_large_as_the_ship_gives_a_static_camera()
    {
        // The event outline is the ship's outline and the event margin matches the ship margin: the two boxes are the
        // same size, zooming would just wobble, so the camera stays on the whole ship.
        var shipSized = Main with { Box = new DebugRect(20, 60, 361, 81, DebugRectKind.EventFrame, 1) };
        var spec = Spec(); spec.Render.CropMargin = spec.Render.ShipMargin;
        var clip = Clip(spec, Recording(events: new[] { shipSized }));
        var plan = clip.Zoom();
        Assert.True(plan.Static, plan.ToString());
        var wide = AnimationClip.ToCamera((6, 0, 389, 200), 1280.0 / 720, Grid);
        Assert.Equal(wide, plan.Wide);
        foreach (double v in new[] { 0.0, 1.5, 2.0, 5.0, 8.0 }) Near(wide, clip.CameraAt(v));
        Assert.Contains("whole ship", plan.Note);

        // With the default 35% event margin the event box is larger than the ship: static on the event box (the larger
        // one, so neither the ship nor the event is cut off).
        var big = Main with { Box = new DebugRect(10, 40, 380, 120, DebugRectKind.EventFrame, 1) };
        var c2 = Clip(frames: Recording(events: new[] { big }));
        var p2 = c2.Zoom();
        Assert.True(p2.Static, p2.ToString());
        Assert.True(p2.Wide.H >= wide.H);
        foreach (double v in new[] { 0.0, 2.0, 8.0 }) Near(p2.Wide, c2.CameraAt(v));
        Assert.Contains("around the event", p2.Note);
    }

    [Fact]
    public void A_far_secondary_event_does_not_widen_the_zoom_but_several_launched_events_are_unioned()
    {
        // Event 2: a secondary impact far away on the other end of the ship (not launched).
        var far = new EventDef(2, 5e-3, 5e-3, 7e-3, new DebugRect(340, 60, 30, 30, DebugRectKind.EventFrame, 2));
        var frames = Recording(events: new[] { Main, far });
        var eventCrop = Clip(Spec(CropMode.Event), frames).CropRect();
        Assert.True(eventCrop.W > 300); // "around the events" spans both

        var clip = Clip(frames: frames, launched: new[] { 1 });
        var plan = clip.Zoom();
        Assert.False(plan.Static);
        Assert.True(plan.Close.W < 100, plan.Close.ToString());
        Assert.True(plan.Close.CX < 100);
        Assert.Equal(6.0, plan.OutStartS, 6); // zooms out when event 1 settles

        // Both launched: the union of their boxes; in for the first contact, out after the last settle.
        var both = Clip(frames: frames, launched: new[] { 1, 2 });
        var pb = both.Zoom();
        Assert.True(pb.Static || pb.Close.W > 300, pb.ToString()); // union spans the ship: static whole ship here
    }

    [Fact]
    public void Rendering_follows_the_camera()
    {
        var spec = Spec();
        spec.Render.Width = 320; spec.Render.Height = 180;
        spec.Render.Interpolation = FrameInterpolation.Hold;
        var fx = spec.Render.Effects;
        fx.RateReadout = fx.Dial = fx.ScrubBar = fx.Trails = fx.SlowMoTint = fx.Title = fx.EventOutlines = fx.Bodies = fx.Projectiles = false;
        var clip = Clip(spec, Recording(marker: true));
        var r = new AnimationRenderer(clip, Materials);
        var canvas = new Canvas(320, 180);
        (byte R, byte G, byte B) Centre()
        {
            int o = (90 * 320 + 160) * 4;
            return (canvas.Pixels[o], canvas.Pixels[o + 1], canvas.Pixels[o + 2]);
        }
        // Wide: the canvas centre is mid-ship (steel). Close: the red marker block at the event box centre.
        r.Render(0, canvas);
        Assert.Equal(((byte)0x80, (byte)0x80, (byte)0x80), Centre());
        r.Render(3.0, canvas);
        Assert.Equal(((byte)0xFF, (byte)0, (byte)0), Centre());
        // Every frame renders (including the moves) without throwing.
        for (double v = 0; v <= clip.Curve.DurationS; v += 0.1) r.Render(v, canvas);
    }

    [Fact]
    public void Existing_modes_are_unchanged_and_static()
    {
        foreach (var mode in new[] { CropMode.Full, CropMode.Event, CropMode.Ship, CropMode.Manual, CropMode.View })
        {
            var spec = Spec(mode);
            spec.Render.CropX = 4; spec.Render.CropY = 5; spec.Render.CropW = 60; spec.Render.CropH = 40;
            var clip = Clip(spec);
            Assert.False(clip.MovingCamera);
            var (x, y, w, h) = clip.CropRect();
            foreach (double v in new[] { 0.0, 2.0, 8.0 }) Assert.Equal(new CameraRect(x, y, w, h), clip.CameraAt(v));
        }
        Assert.Equal((0, 0, 400, 200), Clip(Spec(CropMode.Full)).CropRect());
        var manual = Spec(CropMode.Manual);
        manual.Render.CropX = 4; manual.Render.CropY = 5; manual.Render.CropW = 60; manual.Render.CropH = 40;
        Assert.Equal((4, 5, 60, 40), Clip(manual).CropRect());
    }

    [Fact]
    public void Zoom_to_event_round_trips_through_spec_json_and_the_crop_option()
    {
        var spec = Spec();
        string json = spec.ToJson();
        Assert.Contains("\"zoomToEvent\"", json);
        var back = AnimationSpec.FromJson(json);
        Assert.Equal(CropMode.ZoomToEvent, back.Render.Crop);
        Assert.Equal(CropMode.ZoomToEvent, AnimationSpec.FromJson("{ \"render\": { \"crop\": \"zoomToEvent\" } }").Render.Crop);
        Assert.Equal(CropMode.ZoomToEvent, AnimationSpec.FromJson("{ \"render\": { \"crop\": 5 } }").Render.Crop);
        // Old specs load unchanged.
        Assert.Equal(CropMode.Ship, AnimationSpec.FromJson("{ \"render\": { \"crop\": \"ship\" } }").Render.Crop);
        Assert.Equal(CropMode.Event, AnimationSpec.FromJson("{ \"render\": { \"crop\": 99 } }").Render.Crop);

        var r = new AnimationRenderOptions();
        foreach (var text in new[] { "zoom", "zoom-to-event", "ZoomToEvent", "zoom-event" })
        {
            r.Crop = CropMode.Full;
            Assert.True(r.TryApplyCrop(text), text);
            Assert.Equal(CropMode.ZoomToEvent, r.Crop);
        }
    }

    [Fact]
    public void Crop_rect_of_zoom_to_event_bounds_everything_the_camera_shows()
    {
        var clip = Clip();
        var b = clip.CropRect();
        var shipInt = Clip(Spec(CropMode.Ship)).CropRect();
        var eventInt = Clip(Spec(CropMode.Event)).CropRect();
        Assert.True(b.X <= shipInt.X && b.Y <= shipInt.Y && b.X + b.W >= shipInt.X + shipInt.W && b.Y + b.H >= shipInt.Y + shipInt.H);
        Assert.True(b.X <= eventInt.X && b.Y <= eventInt.Y && b.X + b.W >= eventInt.X + eventInt.W && b.Y + b.H >= eventInt.Y + eventInt.H);
    }
}
