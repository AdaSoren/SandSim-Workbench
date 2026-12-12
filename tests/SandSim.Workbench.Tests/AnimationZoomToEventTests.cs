using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>
/// The "zoom to event" tracking camera (AT-43), on synthetic data: a long thin ship on a 400x200 grid (so, like the Tynan,
/// "whole ship" at 16:9 is limited by the grid height), a rod launched at 1 ms that hits at 2 ms, and an event that
/// settles at 6 ms. At a constant x0.001 one ms of sim is one second of video, so video and sim times read the same.
/// </summary>
public class AnimationZoomToEventTests
{
    private static readonly GridInfo Grid = new(400, 200, 0.05);
    private const double LaunchS = 1e-3, ContactS = 2e-3, SettleS = 6e-3, EndS = 8e-3;
    private const double Aspect = 1280.0 / 720;
    private static readonly MaterialInfo[] Materials = { new(0, "vacuum", 0), new(1, "steel", 0x808080FF), new(2, "marker", 0xFF0000FF) };

    private static float[] ShipMaterial(bool damaged = false, bool marker = false)
    {
        var m = new float[Grid.CellCount];
        for (int y = 60; y <= 140; y++)
            for (int x = 20; x <= 380; x++)
                m[y * Grid.Width + x] = 1;
        if (marker) // a red block at the contact point (cells 36..44 x 96..104)
            for (int y = 96; y <= 104; y++)
                for (int x = 36; x <= 44; x++)
                    m[y * Grid.Width + x] = 2;
        if (damaged)
            for (int y = 95; y < 105; y++)
                for (int x = 50; x < 58; x++)
                    m[y * Grid.Width + x] = 0;
        return m;
    }

    private static (double X, double Y) World(double cx, double cy) => (cx * Grid.CellSizeM, (Grid.Height - cy) * Grid.CellSizeM);

    /// <summary>A rod from cell (<paramref name="sx"/>, <paramref name="sy"/>) reaching cell (40, 100) after <paramref name="contactAfter"/>.</summary>
    private static ProjectileTrack Track(int eventId = 1, double launch = LaunchS, double contactAfter = ContactS - LaunchS, double sx = 20, double sy = 100)
    {
        var (x0, y0) = World(sx, sy);
        var (x1, y1) = World(40, 100);
        return new ProjectileTrack
        {
            EventId = eventId,
            Spec = new ProjectileSpec { Name = "rod", RadiusM = 0.05 },
            LaunchTimeS = launch,
            StartXM = x0,
            StartYM = y0,
            VxMs = (x1 - x0) / contactAfter,
            VyMs = (y1 - y0) / contactAfter,
            ContactAfterS = contactAfter,
            ExitAfterS = 1,
            CellSizeM = 0.05,
        };
    }

    private static BodyState Body(int id, double cx, double cy, double speedMs, double massKg = 1, BodyKind kind = BodyKind.Fragment, int cells = 4)
    {
        var (x, y) = World(cx, cy);
        return new BodyState { Id = id, Kind = kind, EventId = 1, XM = x, YM = y, VxMs = speedMs, MassKg = massKg, CellCount = cells };
    }

    private sealed record EventDef(int Id, double Launch, double Contact, double Settle, DebugRect Box);

    private static readonly EventDef Main = new(1, LaunchS, ContactS, SettleS, new DebugRect(40, 90, 20, 20, DebugRectKind.EventFrame, 1));

    /// <summary>
    /// Frames every 0.1 ms over 0..<paramref name="end"/>; each event is Pending until contact, Running until it settles.
    /// <paramref name="bodies"/>: the bodies recorded at a sim time.
    /// </summary>
    private static List<TimelineFrame> Recording(double end = EndS, bool marker = false, EventDef[]? events = null, Func<double, IEnumerable<BodyState>>? bodies = null)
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
            if (bodies != null) snap.Bodies.AddRange(bodies(t));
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

    private static AnimationSpec Spec(CropMode crop = CropMode.ZoomToEvent, double? closeness = null)
    {
        var s = new AnimationSpec { Preset = "constant", TailS = EndS - SettleS, Render = { Crop = crop, Width = 1280, Height = 720 } };
        if (closeness is double k) s.Render.ZoomCloseness = k;
        s.Keys.Add(new RateKey(0, 0.001));
        return s;
    }

    private static AnimationClip Clip(AnimationSpec? spec = null, List<TimelineFrame>? frames = null, IEnumerable<ProjectileTrack>? tracks = null, IEnumerable<int>? launched = null) =>
        new(spec ?? Spec(), frames ?? Recording(), tracks ?? new[] { Track() }, launched ?? new[] { 1 });

    private static readonly CameraRect Wide = AnimationClip.ToCamera((6, 0, 389, 200), Aspect, Grid);

    private static void Near(CameraRect expected, CameraRect actual, double tol = 1e-6)
    {
        Assert.True(Math.Abs(expected.X - actual.X) <= tol && Math.Abs(expected.Y - actual.Y) <= tol
                    && Math.Abs(expected.W - actual.W) <= tol && Math.Abs(expected.H - actual.H) <= tol,
            $"expected {expected}, got {actual}");
    }

    private static void Valid(CameraRect c, double aspect = Aspect)
    {
        Assert.True(c.IsValid, $"invalid camera {c}");
        Assert.Equal(aspect, c.W / c.H, 9);
        if (c.W <= Grid.Width) Assert.True(c.X >= -1e-9 && c.X + c.W <= Grid.Width + 1e-9, $"camera {c} leaves the grid in x");
        if (c.H <= Grid.Height) Assert.True(c.Y >= -1e-9 && c.Y + c.H <= Grid.Height + 1e-9, $"camera {c} leaves the grid in y");
    }

    private static bool Contains(CameraRect c, (double X, double Y) p, double inset = 0) =>
        p.X >= c.X + inset && p.X <= c.X + c.W - inset && p.Y >= c.Y + inset && p.Y <= c.Y + c.H - inset;

    private static (double X, double Y) Cell(ProjectileTrack t, double sim)
    {
        var (x, y, _) = t.PoseAt(sim);
        return Grid.WorldToCell(x, y);
    }

    [Fact]
    public void Camera_starts_wide_dives_onto_the_incoming_shot_holds_close_and_zooms_back_out()
    {
        var clip = Clip();
        Assert.Equal(8.0, clip.Curve.DurationS, 6);
        Assert.True(clip.MovingCamera);
        var plan = clip.Zoom();
        Assert.False(plan.Static, plan.ToString());
        Assert.NotNull(plan.Track);
        Near(Wide, plan.Wide);
        Assert.Equal((6, 0, 389, 200), Clip(Spec(CropMode.Ship)).CropRect()); // like the Tynan: the 16:9 height is limited by the grid

        // Default closeness: the close-up is 6x closer than the whole ship, same aspect.
        Assert.Equal(AnimationRenderOptions.DefaultZoomCloseness, plan.Factor, 9);
        Assert.Equal(Wide.H / 6, plan.Close.H, 9);
        Assert.Equal(Aspect, plan.Close.W / plan.Close.H, 9);

        // Timing as before: zoom in from the launch (1 s) to 0.15 of the approach before contact (1.85 s); hold; out from the settle (6 s) over 1.2 s.
        Assert.Equal(1.0, plan.InStartS, 6);
        Assert.Equal(1.85, plan.InEndS, 6);
        Assert.Equal(6.0, plan.OutStartS, 6);
        Assert.Equal(6.0 + AnimationClip.ZoomOutS, plan.OutEndS, 6);

        // Start and end: the whole ship.
        Near(Wide, clip.CameraAt(0));
        Near(Wide, clip.CameraAt(0.99));
        Near(Wide, clip.CameraAt(7.2));
        Near(Wide, clip.CameraAtSim(EndS));
        // Zoomed in from the lock-on through the hold: the close-up size.
        foreach (double v in new[] { 1.85, 2.0, 3.0, 4.5, 5.99 })
        {
            var c = clip.CameraAt(v);
            Valid(c);
            Assert.Equal(plan.Close.H, c.H, 6);
        }
        // Mid-zoom: size the geometric mean (log-space zoom).
        double mid = (plan.InStartS + plan.InEndS) / 2;
        Assert.Equal(Math.Sqrt(Wide.H * plan.Close.H), clip.CameraAt(mid).H, 6);
    }

    [Fact]
    public void Before_contact_the_camera_tracks_the_predicted_flight_and_keeps_the_shot_in_frame()
    {
        // A long diagonal approach from the top left (as on the Tynan): from cell (10, 10) to the contact at (40, 100).
        var track = Track(sx: 10, sy: 10);
        var clip = Clip(tracks: new[] { track });
        var plan = clip.Zoom();
        var tr = plan.Track!;
        for (int i = 0; i < tr.Count; i++)
        {
            double v = i * tr.StepS, sim = clip.Curve.SimTimeAt(v);
            if (sim < LaunchS || sim >= ContactS) continue;
            // The raw target is exactly the predicted flight position (ProjectileTrack.PoseAt).
            var p = Cell(track, sim);
            Assert.Equal(ZoomTargetSource.Projectile, tr.Source[i]);
            Assert.Equal(p.X, tr.RawX[i], 6);
            Assert.Equal(p.Y, tr.RawY[i], 6);
            // ... and the shot is on screen all the way in.
            var c = clip.CameraAt(v);
            Valid(c);
            Assert.True(Contains(c, p), $"shot {p} outside camera {c} at {v} s");
        }
        // Mid-flight the shot is well inside the frame (not at an edge); just before contact the camera is near the shot
        // (the zero-lag smoothing rounds the stop at contact a little).
        var at = clip.CameraAt(1.6);
        var shot = Cell(track, 1.6e-3);
        Assert.True(Contains(at, shot, inset: 0.2 * at.H), $"camera {at} vs shot {shot}");
        at = clip.CameraAt(1.9);
        shot = Cell(track, 1.9e-3);
        Assert.True(Math.Abs(at.CX - shot.X) < 0.25 * at.W && Math.Abs(at.CY - shot.Y) < 0.25 * at.H, $"camera {at} vs shot {shot}");
        // Before the launch the target is the start point.
        Assert.Equal(10, tr.RawX[0], 6);
        Assert.Equal(10, tr.RawY[0], 6);
    }

    [Fact]
    public void After_contact_the_camera_follows_the_most_energetic_moving_body()
    {
        // After contact: a slow heavy chunk near the impact (KE 0.5 * 50 * 10^2 = 2.5 kJ), a fast light fragment flying right
        // (0.5 * 1 * 300^2 = 45 kJ), and a stationary, very heavy hull piece far away (ignored: not moving).
        IEnumerable<BodyState> Bodies(double t)
        {
            if (t < ContactS) yield break;
            double dt = (t - ContactS) / 1e-3; // 0 .. 6 over the rest of the clip
            yield return Body(10, 45, 100, 10, massKg: 50);
            yield return Body(11, 45 + 15 * Math.Min(dt, 4), 90, 300, massKg: 1);
            yield return Body(12, 300, 100, 0, massKg: 1e6, kind: BodyKind.Loose);
        }
        var clip = Clip(frames: Recording(bodies: Bodies));
        var plan = clip.Zoom();
        var tr = plan.Track!;
        for (int i = 0; i < tr.Count; i++)
        {
            double v = i * tr.StepS;
            if (v < 2.2 || v > 6) continue;
            Assert.Equal(ZoomTargetSource.Bodies, tr.Source[i]);
            // The fast fragment alone is over half the top energy: the raw target is the fragment.
            double fx = 45 + 15 * Math.Min((clip.Curve.SimTimeAt(v) - ContactS) / 1e-3, 4);
            Assert.Equal(fx, tr.RawX[i], 3);
            Assert.Equal(90, tr.RawY[i], 3);
        }
        // The camera has followed it well to the right of the impact by 4 s, and keeps it in frame through the hold.
        var c4 = clip.CameraAt(4.0); // fragment at x 75, impact at 40
        Assert.True(Math.Abs(c4.CX - 75) < 2 && Math.Abs(c4.CY - 90) < 2, c4.ToString());
        foreach (double v in new[] { 2.5, 3.0, 4.0, 5.0, 5.9 })
        {
            double fx = 45 + 15 * Math.Min(v - 2, 4);
            Assert.True(Contains(clip.CameraAt(v), (fx, 90)), $"fragment outside the camera at {v} s");
        }
    }

    [Fact]
    public void Energetic_centre_picks_the_top_body_weights_near_ties_and_ignores_stationary_off_grid_and_hull_bodies()
    {
        // Top body wins outright when the others are under half its energy.
        var a = Body(1, 100, 50, 100, massKg: 1);   // 5 kJ
        var b = Body(2, 200, 50, 50, massKg: 1);    // 1.25 kJ
        Assert.Equal((100.0, 50.0), Round(AnimationClip.EnergeticCentre(new[] { a, b }, Grid)));
        // Near tie (6 kJ vs 5 kJ): weights 6 - 3 = 3 and 5 - 3 = 2 → 3/5 of the way to the top one.
        var c = Body(3, 200, 50, Math.Sqrt(12000), massKg: 1);
        var cen = AnimationClip.EnergeticCentre(new[] { a, c }, Grid)!.Value;
        Assert.Equal(160, cen.X, 6);
        // Stationary (below 1 m/s), off-grid and hull-sized bodies are ignored; mass 0 falls back to the cell count.
        var still = Body(4, 10, 10, 0.5, massKg: 1e9);
        var off = Body(5, -50, 50, 5000, massKg: 10);
        var hull = Body(6, 300, 100, 20, massKg: 1e6, cells: 10_000);
        Assert.Equal((100.0, 50.0), Round(AnimationClip.EnergeticCentre(new[] { a, still, off, hull }, Grid, shipCells: 20_000)));
        var massless = Body(7, 300, 120, 100, massKg: 0, cells: 50); // 0.5 * 50 * 100^2 = 250 kJ
        Assert.Equal((300.0, 120.0), Round(AnimationClip.EnergeticCentre(new[] { a, massless }, Grid)));
        // Nothing moving: null.
        Assert.Null(AnimationClip.EnergeticCentre(new[] { still }, Grid));
        Assert.Null(AnimationClip.EnergeticCentre(Array.Empty<BodyState>(), Grid));

        static (double, double)? Round((double X, double Y)? p) => p is { } q ? (Math.Round(q.X, 6), Math.Round(q.Y, 6)) : null;
    }

    [Fact]
    public void Camera_pans_smoothly_when_the_top_energy_switches_between_fragments()
    {
        // Two fragments 60 cells apart trade the top energy every 0.5 ms (each frame jumps the raw top body across).
        IEnumerable<BodyState> Bodies(double t)
        {
            if (t < ContactS) yield break;
            bool left = ((int)Math.Floor((t - ContactS) / 5e-4) & 1) == 0;
            yield return Body(1, 60, 100, left ? 400 : 200);
            yield return Body(2, 120, 100, left ? 200 : 400);
        }
        var spec = Spec();
        spec.Render.Interpolation = FrameInterpolation.Hold;
        var clip = Clip(spec, Recording(bodies: Bodies));
        var plan = clip.Zoom();
        var tr = plan.Track!;
        // The raw target really jumps (by ~60 cells) ...
        double maxRawStep = 0;
        for (int i = 1; i < tr.Count; i++) maxRawStep = Math.Max(maxRawStep, Math.Abs(tr.RawX[i] - tr.RawX[i - 1]));
        Assert.True(maxRawStep > 50, $"raw step {maxRawStep}");
        // ... but at 30 fps the camera never moves more than 12% of its width per frame, and stays valid.
        double fps = 30;
        var prev = clip.CameraAt(0);
        for (int i = 1; i <= 8 * fps; i++)
        {
            double v = i / fps;
            var cam = clip.CameraAt(v);
            Valid(cam);
            double step = Math.Max(Math.Abs(cam.CX - prev.CX), Math.Abs(cam.CY - prev.CY));
            Assert.True(step < 0.12 * cam.W, $"camera jumped {step:0.0} cells at {v} s");
            prev = cam;
        }
    }

    [Fact]
    public void Camera_moves_smoothly_with_constant_aspect_never_leaves_the_grid_and_is_deterministic()
    {
        var clip = Clip(tracks: new[] { Track(sx: 10, sy: 10) });
        var plan = clip.Zoom();
        double fps = 30, prevH = double.NaN, prevCX = double.NaN;
        double maxStepLog = 0;
        var forward = new List<CameraRect>();
        for (int i = 0; i <= 8 * fps; i++)
        {
            double v = i / fps;
            var c = clip.CameraAt(v);
            forward.Add(c);
            Valid(c);
            if (!double.IsNaN(prevH))
            {
                maxStepLog = Math.Max(maxStepLog, Math.Abs(Math.Log(c.H / prevH)));
                Assert.True(Math.Abs(c.CX - prevCX) < 12, $"centre jumped at {v} s");
                if (v <= plan.InEndS) Assert.True(c.H <= prevH + 1e-9);
                if (v >= plan.OutStartS) Assert.True(c.H >= prevH - 1e-9);
            }
            prevH = c.H; prevCX = c.CX;
        }
        // Peak zoom speed of smoothstep over 0.85 s at 30 fps: 1.5 × ln(6) / (0.85 × 30) ≈ 0.105 per frame. No snap.
        Assert.True(maxStepLog < 0.12, $"largest per-frame zoom step {maxStepLog}");
        foreach (double v in new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity, -5, 1e9 }) Valid(clip.CameraAt(v));

        // Scrubbing backwards and a fresh clip (another render) give exactly the same camera.
        var again = Clip(tracks: new[] { Track(sx: 10, sy: 10) });
        for (int i = (int)(8 * fps); i >= 0; i--)
        {
            Assert.Equal(forward[i], clip.CameraAt(i / fps));
            Assert.Equal(forward[i], again.CameraAt(i / fps));
        }
    }

    [Fact]
    public void Default_zoom_is_much_tighter_than_the_old_full_path_event_box()
    {
        // The Tynan case: the shot starts far off the hull, so the old close box (event outline + whole projectile path +
        // margin) was only ~x2 closer than the whole ship.
        var track = Track(sx: 10, sy: 10);
        var clip = Clip(tracks: new[] { track });
        var oldBox = AnimationClip.ToCamera(Clip(Spec(CropMode.Event), tracks: new[] { track }).CropRect(), Aspect, Grid);
        double oldFactor = Wide.H / oldBox.H;
        var plan = clip.Zoom();
        Assert.True(oldFactor < 3, $"old factor {oldFactor}");
        Assert.True(plan.Factor >= 5 && plan.Factor <= 8, $"new factor {plan.Factor}");
        Assert.True(plan.Factor > 2 * oldFactor);
        Assert.True(clip.CameraAt(3.0).H < oldBox.H / 2);
    }

    [Fact]
    public void Closeness_sets_the_close_up_size_and_is_clamped()
    {
        foreach (double k in new[] { 1.5, 3.0, 6.0, 10.0 })
        {
            var clip = Clip(Spec(closeness: k));
            var plan = clip.Zoom();
            Assert.Equal(k, plan.Factor, 9);
            Assert.Equal(Wide.H / k, clip.CameraAt(3.0).H, 6);
            Valid(clip.CameraAt(3.0));
        }
        // Wider closeness = larger close-up.
        Assert.True(Clip(Spec(closeness: 3)).CameraAt(3.0).H > Clip(Spec(closeness: 10)).CameraAt(3.0).H);
        // Very close: never under MinCloseCells high (here 218.8 / 20 = 10.9 cells → 16).
        var tight = Clip(Spec(closeness: 20)).Zoom();
        Assert.Equal(AnimationClip.MinCloseCells, tight.Close.H, 9);
        Assert.Equal(Wide.H / AnimationClip.MinCloseCells, tight.Factor, 9);
        // Out-of-range values clamp; garbage gives the default.
        Assert.Equal(20, AnimationRenderOptions.ClampCloseness(1000));
        Assert.Equal(1.5, AnimationRenderOptions.ClampCloseness(1.1));
        foreach (double bad in new[] { 0, -3, double.NaN, double.PositiveInfinity })
            Assert.Equal(AnimationRenderOptions.DefaultZoomCloseness, AnimationRenderOptions.ClampCloseness(bad));
    }

    [Fact]
    public void Closeness_round_trips_through_json_and_old_specs_load_with_the_default()
    {
        var spec = Spec(closeness: 9.5);
        string json = spec.ToJson();
        Assert.Contains("\"zoomCloseness\": 9.5", json);
        Assert.Equal(9.5, AnimationSpec.FromJson(json).Render.ZoomCloseness);
        // A ca13af8 zoom-to-event spec (no zoomCloseness) and an older spec load with the default.
        var old = AnimationSpec.FromJson("{ \"version\": 1, \"render\": { \"crop\": \"zoomToEvent\", \"cropMargin\": 0.35, \"shipMargin\": 0.04 } }");
        Assert.Equal(CropMode.ZoomToEvent, old.Render.Crop);
        Assert.Equal(AnimationRenderOptions.DefaultZoomCloseness, old.Render.ZoomCloseness);
        Assert.Equal(AnimationRenderOptions.DefaultZoomCloseness, AnimationSpec.FromJson("{ \"render\": { \"crop\": \"ship\" } }").Render.ZoomCloseness);
        Assert.Equal(AnimationRenderOptions.DefaultZoomCloseness, AnimationSpec.FromJson("{}").Render.ZoomCloseness);
        // Hand-edited values are normalised.
        Assert.Equal(20, AnimationSpec.FromJson("{ \"render\": { \"zoomCloseness\": 500 } }").Render.ZoomCloseness);
        Assert.Equal(AnimationRenderOptions.DefaultZoomCloseness, AnimationSpec.FromJson("{ \"render\": { \"zoomCloseness\": 0 } }").Render.ZoomCloseness);
        Assert.Equal(AnimationRenderOptions.DefaultZoomCloseness, AnimationSpec.FromJson("{ \"render\": { \"zoomCloseness\": \"NaN\" } }").Render.ZoomCloseness);

        // The runner's --zoom-closeness.
        var s = new AnimationSpec();
        SandSim.Runner.AnimCommand.ApplyCrop(s, "zoom", 4);
        Assert.Equal(CropMode.ZoomToEvent, s.Render.Crop);
        Assert.Equal(4, s.Render.ZoomCloseness);
        SandSim.Runner.AnimCommand.ApplyCrop(s, null, null);
        Assert.Equal(4, s.Render.ZoomCloseness);
        Assert.Throws<ArgumentException>(() => SandSim.Runner.AnimCommand.ApplyCrop(s, "zoom", -1));
    }

    [Fact]
    public void No_event_gives_a_static_whole_ship()
    {
        var frames = Recording().Select(f => new TimelineFrame { Snapshot = f.Snapshot, Events = Array.Empty<EventStatus>(), Kind = f.Kind, Bytes = f.Bytes }).ToList();
        var spec = Spec(); spec.TailS = 0;
        var clip = new AnimationClip(spec, frames, Array.Empty<ProjectileTrack>(), null);
        var plan = clip.Zoom();
        Assert.True(plan.Static);
        Assert.Null(plan.Track);
        foreach (double v in new[] { 0.0, 2.0, 4.0, 8.0 }) Near(Wide, clip.CameraAt(v));
    }

    [Fact]
    public void With_no_moving_bodies_the_camera_holds_on_the_impact_point()
    {
        var clip = Clip(); // no bodies recorded at all
        var plan = clip.Zoom();
        Assert.False(plan.Static);
        // Once the smoothing has settled (3 sigma after contact) it is exactly on the contact point.
        foreach (double v in new[] { 2.8, 3.0, 4.0, 5.9 })
        {
            var c = clip.CameraAt(v);
            Assert.Equal(40, c.CX, 6);
            Assert.Equal(100, c.CY, 6);
        }
        Assert.True(Math.Abs(clip.CameraAt(2.3).CX - 40) < 1);
        // An event with no projectile track (e.g. a blast) zooms onto the centre of its outline.
        var blast = Clip(tracks: Array.Empty<ProjectileTrack>());
        var bp = blast.Zoom();
        Assert.False(bp.Static);
        Near(Wide, blast.CameraAt(0));
        var cb = blast.CameraAt(3.0);
        Assert.Equal(50, cb.CX, 6);
        Assert.Equal(100, cb.CY, 6);
        Assert.Equal(bp.Close.H, cb.H, 6);
    }

    [Fact]
    public void Target_near_a_grid_edge_shifts_the_close_up_inside_without_shrinking_it()
    {
        // A fragment racing into the bottom-right corner.
        IEnumerable<BodyState> Bodies(double t)
        {
            if (t < ContactS) yield break;
            double f = Math.Min(1, (t - ContactS) / 2e-3);
            yield return Body(1, 40 + f * 359, 100 + f * 99.5, 2000);
        }
        var clip = Clip(frames: Recording(bodies: Bodies));
        var plan = clip.Zoom();
        for (double v = 0; v <= 8; v += 1 / 30.0)
        {
            var c = clip.CameraAt(v);
            Valid(c);
            if (v >= plan.InEndS && v <= plan.OutStartS) Assert.Equal(plan.Close.H, c.H, 6);
        }
        var corner = clip.CameraAt(5.5);
        Assert.Equal(Grid.Width, corner.X + corner.W, 6);
        Assert.Equal(Grid.Height, corner.Y + corner.H, 6);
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
        Assert.Equal(plan.Close.H, clip.CameraAt(1.05).H, 6);
        Near(Wide, clip.CameraAt(0.3));
        var prev = clip.CameraAt(0);
        for (double v = 0; v <= 1.1; v += 1 / 30.0)
        {
            var c = clip.CameraAt(v);
            Valid(c);
            Assert.True(Math.Abs(Math.Log(c.H / prev.H)) < 0.2, $"snap at {v}");
            Assert.True(Math.Abs(c.CX - prev.CX) < 0.1 * c.W, $"pan snap at {v}"); // under 10% of the frame per frame (zoom included)
            prev = c;
        }
    }

    [Fact]
    public void Clip_starting_after_launch_zooms_from_its_start_and_clip_starting_at_contact_starts_close()
    {
        var after = Spec(); after.StartSimS = 1.5e-3;
        var clip = Clip(after);
        var plan = clip.Zoom();
        Assert.Equal(0, plan.InStartS, 9);
        Near(Wide, clip.CameraAt(0));
        Assert.Equal(plan.Close.H, clip.CameraAtSim(ContactS).H, 6);

        var atContact = Spec(); atContact.StartSimS = ContactS - 2e-5;
        var c2 = Clip(atContact);
        var p2 = c2.Zoom();
        Assert.False(p2.Static);
        Assert.Equal(p2.Close.H, c2.CameraAt(0).H, 6);
        Near(Wide, c2.CameraAt(c2.Curve.DurationS)); // still zooms out at the end
    }

    [Fact]
    public void Clip_ending_before_settling_stays_close_and_a_tiny_clip_is_a_static_close_up()
    {
        var early = Spec(); early.EndSimS = 2.5e-3;
        var clip = Clip(early);
        var plan = clip.Zoom();
        Assert.False(plan.Static);
        Assert.True(double.IsPositiveInfinity(plan.OutStartS));
        Assert.Equal(plan.Close.H, clip.CameraAt(clip.Curve.DurationS).H, 6);
        Near(Wide, clip.CameraAt(0));

        var tight = Spec(); tight.EndSimS = 3.7e-3;
        var ct = Clip(tight);
        var pt = ct.Zoom();
        Assert.Equal(3.0, pt.OutStartS, 6);
        Assert.Equal(3.7, pt.OutEndS, 6);
        Near(Wide, ct.CameraAt(3.7));

        var tiny = Spec(); tiny.StartSimS = 1.9e-3; tiny.EndSimS = 2.1e-3; // 0.2 s of video
        var c3 = Clip(tiny);
        var p3 = c3.Zoom();
        Assert.True(p3.Static);
        Assert.Equal(Wide.H / 6, p3.Wide.H, 6);  // the close-up, at the impact point
        Assert.Equal(40, p3.Wide.CX, 6);
        Near(p3.Wide, c3.CameraAt(0));
        Near(p3.Wide, c3.CameraAt(0.2));
    }

    [Fact]
    public void A_far_secondary_event_does_not_steal_the_camera()
    {
        // Event 2: a secondary impact on the other end of the ship (not launched), with its own track.
        var far = new EventDef(2, 5e-3, 5e-3, 7e-3, new DebugRect(340, 60, 30, 30, DebugRectKind.EventFrame, 2));
        var frames = Recording(events: new[] { Main, far });
        var farTrack = Track(eventId: 2, launch: 4.5e-3, contactAfter: 5e-4, sx: 300, sy: 70);
        var clip = Clip(frames: frames, tracks: new[] { Track(), farTrack }, launched: new[] { 1 });
        var plan = clip.Zoom();
        Assert.False(plan.Static);
        Assert.Equal(6.0, plan.OutStartS, 6); // zooms out when event 1 settles
        foreach (double v in new[] { 2.5, 4.6, 4.9, 5.5 }) Assert.True(clip.CameraAt(v).CX < 100, $"camera went to the far event at {v} s");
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
        // Wide: the canvas centre is mid-ship (steel). Close: the red marker block at the contact point.
        r.Render(0, canvas);
        Assert.Equal(((byte)0x80, (byte)0x80, (byte)0x80), Centre());
        r.Render(3.0, canvas);
        Assert.Equal(((byte)0xFF, (byte)0, (byte)0), Centre());
        for (double v = 0; v <= clip.Curve.DurationS; v += 0.1) r.Render(v, canvas);
    }

    [Fact]
    public void Existing_modes_are_unchanged_and_static()
    {
        foreach (var mode in new[] { CropMode.Full, CropMode.Event, CropMode.Ship, CropMode.Manual, CropMode.View })
        {
            var spec = Spec(mode, closeness: 12); // the closeness only affects zoom to event
            spec.Render.CropX = 4; spec.Render.CropY = 5; spec.Render.CropW = 60; spec.Render.CropH = 40;
            var clip = Clip(spec);
            Assert.False(clip.MovingCamera);
            var (x, y, w, h) = clip.CropRect();
            foreach (double v in new[] { 0.0, 2.0, 8.0 }) Assert.Equal(new CameraRect(x, y, w, h), clip.CameraAt(v));
        }
        Assert.Equal((0, 0, 400, 200), Clip(Spec(CropMode.Full)).CropRect());
        Assert.Equal((6, 0, 389, 200), Clip(Spec(CropMode.Ship)).CropRect());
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
        Assert.Equal(CropMode.ZoomToEvent, AnimationSpec.FromJson(json).Render.Crop);
        Assert.Equal(CropMode.ZoomToEvent, AnimationSpec.FromJson("{ \"render\": { \"crop\": 5 } }").Render.Crop);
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
        var clip = Clip(tracks: new[] { Track(sx: 10, sy: 10) });
        var b = clip.CropRect();
        var shipInt = Clip(Spec(CropMode.Ship)).CropRect();
        Assert.True(b.X <= shipInt.X && b.Y <= shipInt.Y && b.X + b.W >= shipInt.X + shipInt.W && b.Y + b.H >= shipInt.Y + shipInt.H);
        for (double v = 0; v <= 8; v += 0.05)
        {
            var c = clip.CameraAt(v);
            double x0 = Math.Max(0, c.X), y0 = Math.Max(0, c.Y), x1 = Math.Min(Grid.Width, c.X + c.W), y1 = Math.Min(Grid.Height, c.Y + c.H);
            Assert.True(x0 >= b.X - 1e-9 && y0 >= b.Y - 1e-9 && x1 <= b.X + b.W + 1e-9 && y1 <= b.Y + b.H + 1e-9, $"camera {c} outside bounds {b} at {v}");
        }
    }
}
