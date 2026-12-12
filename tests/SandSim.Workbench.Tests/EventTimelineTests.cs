using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

[Collection("models")]
public class EventTimelineTests
{
    private static LaserSpec StubPulse(double durationS) => new()
    {
        Name = "pulse",
        OriginXM = 0.2,
        OriginYM = 0.64,
        DirectionDeg = 0,
        PowerW = 1e4,
        BeamWidthM = 0.01,
        PulseDurationS = durationS,
    };

    private static SimSession StubSession()
    {
        var session = new SimSession(ModelCatalog.InProcess(("stub", () => new StubHarness())), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim, what: "load");
        session.EventFrameStep = 0.001;
        return session;
    }

    [Fact]
    public void Records_a_frame_after_each_event_step_and_includes_harness_ends()
    {
        using var session = StubSession();
        Assert.Empty(session.Timeline.Published);
        Assert.True(session.Launch(StubPulse(0.05)).Result.Ok);
        Assert.True(session.PlayToEndOfEvent(1).Result.Outcome == "settled");

        var frames = session.Timeline.Published;
        Assert.True(frames.Length >= 10, $"only {frames.Length} frames for a 50 ms pulse at 1 ms steps");
        // About 50 step frames plus launch and harness ends; allow a little slack.
        Assert.InRange(frames.Count(f => f.Kind == TimelineFrameKind.Step), 40, 80);
        Assert.Contains(frames, f => f.Kind == TimelineFrameKind.HarnessFirst);
        Assert.Contains(frames, f => f.Kind == TimelineFrameKind.HarnessLast);
        Assert.True(frames[0].SimTime <= frames[^1].SimTime);
        Assert.Contains(OverlayKind.Material, frames[1].Snapshot.Overlays.Keys);
        Assert.True(frames.Sum(f => f.Bytes) > 0);
        // Unchanged overlays are shared between frames and counted once.
        Assert.Equal(session.Timeline.BytesUsed, TimelineFrame.DistinctBytes(frames));
        Assert.True(session.Timeline.BytesUsed <= frames.Sum(f => f.Bytes));
        Assert.False(session.Timeline.Recording);
        // Event states were stored on the frames themselves.
        Assert.Contains(frames, f => f.Events.Any(e => e.State is EventState.Pending or EventState.Running));
        Assert.Equal(EventState.Settled, frames[^1].Events.Single().State);
    }

    [Fact]
    public void Frame_budget_decimates_but_keeps_the_ends()
    {
        using var session = StubSession();
        session.Timeline.FrameBudget = 20;
        Assert.True(session.Launch(StubPulse(0.08)).Result.Ok);
        Assert.Equal("settled", session.PlayToEndOfEvent(1).Result.Outcome);

        var frames = session.Timeline.Published;
        Assert.True(frames.Length <= 20, $"budget 20, got {frames.Length}");
        Assert.True(frames.Length >= 4, "should still keep several frames after decimation");
        Assert.True(session.Timeline.Decimations > 0);
        Assert.Equal(frames[0].SimTime, frames.Min(f => f.SimTime));
        Assert.Equal(frames[^1].SimTime, frames.Max(f => f.SimTime));
        // Ends and harness tags are protected.
        Assert.True(frames[0].Kind is TimelineFrameKind.Step or TimelineFrameKind.HarnessFirst);
        Assert.Contains(frames, f => f.Kind == TimelineFrameKind.HarnessLast || f.Kind == TimelineFrameKind.Step && f == frames[^1]);
    }

    [Fact]
    public void Reading_a_recorded_frame_does_not_change_the_live_sim()
    {
        using var session = StubSession();
        Assert.True(session.Launch(StubPulse(0.03)).Result.Ok);
        Assert.Equal("settled", session.PlayToEndOfEvent(1).Result.Outcome);

        var live = session.Snapshot;
        double t = live.SimTime;
        string scene = live.CurrentSceneId ?? "";
        var frames = session.Timeline.Published;
        Assert.True(frames.Length > 3);
        var mid = frames[frames.Length / 2];
        Assert.True(mid.SimTime < t - 1e-12);
        var ci = mid.Inspect(mid.Grid.Width / 2, mid.Grid.Height / 2);
        Assert.Equal(mid.Grid.Width / 2, ci.X);
        // Recorded frames keep overlays only: no contents list, so Inspect draws no Contents table.
        Assert.Null(ci.Composition);
        Assert.Empty(CompositionText.Rows(ci.Composition));
        // Peek at the live harness without stepping.
        double still = session.Invoke("peek", sim => sim!.SimTime).Result;
        Assert.Equal(t, still, 9);
        Assert.Equal(scene, session.Invoke("scene", sim => sim!.CurrentSceneId).Result);
        Assert.Equal(t, session.Snapshot.SimTime, 9);
        // Overlays on a mid frame are their own arrays, not the live snapshot's.
        Assert.NotSame(live.MaterialField, mid.Snapshot.Overlays[OverlayKind.Material]);
    }

    [Fact]
    public void Grok_build_small_laser_records_more_than_ten_frames()
    {
        var cat = Paths.Catalog;
        var entry = cat.Find("grok-build") ?? throw new InvalidOperationException("grok-build missing");
        using var session = new SimSession(cat, Paths.Neutral);
        // laser-plate uses Quick settle (SettleTime 1 ms, MaxDt 0.1 ms). The 1 ms default
        // event-frame step only yields a handful of frames; 0.1 ms matches MaxDt.
        session.EventFrameStep = 1e-4;
        Assert.True(session.SwitchModel(entry, keepScene: false).Wait(60000));
        Paths.WaitUntil(() => session.Snapshot.Model?.Name == "grok-build");
        Assert.True(session.LoadScene("laser-plate").Wait(60000));
        Paths.WaitUntil(() => session.Snapshot.CurrentSceneId == "laser-plate");

        var spec = new LaserSpec
        {
            Name = "pulse",
            OriginXM = 0.2,
            OriginYM = 0.655,
            DirectionDeg = 0,
            PowerW = 1e7,
            BeamWidthM = 0.01,
            PulseDurationS = 2e-3,
        };
        var launched = session.Launch(spec);
        Assert.True(launched.Wait(60000) && launched.Result.Ok, launched.Result.Error);
        var done = session.PlayToEndOfEvent(1.0);
        Assert.True(done.Wait(TimeSpan.FromMinutes(2)));
        Assert.Equal("settled", done.Result.Outcome);

        var frames = session.Timeline.Published;
        int steps = frames.Count(f => f.Kind == TimelineFrameKind.Step);
        // Diagnostics for the report even if this asserts.
        string note = $"grok-build laser-plate: {frames.Length} frames ({steps} steps, " +
                      $"{frames.Count(f => f.Kind == TimelineFrameKind.HarnessFirst)} first, " +
                      $"{frames.Count(f => f.Kind == TimelineFrameKind.HarnessLast)} last), " +
                      $"t {frames[0].SimTime:G4} .. {frames[^1].SimTime:G4} s, " +
                      $"event elapsed {done.Result.SimElapsedS:G4} s, last step wall {session.Snapshot.LastStepWallS * 1000:F0} ms, " +
                      $"substeps {session.Snapshot.LastStep.SubSteps}, min dt {session.Snapshot.LastStep.MinDtS:G4}";
        Assert.True(frames.Length > 10, note);
        // One outer step should not have consumed the whole event: many recorded steps, and last-step AdvancedS is the event-frame dt.
        Assert.True(steps > 10, note);
    }
}
