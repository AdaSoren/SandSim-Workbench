using System;
using System.Linq;
using System.Threading;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

[Collection("models")]
public class PlayToEndTests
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

    [Fact]
    public void Stub_laser_is_stepped_until_settled_and_reports_sim_time()
    {
        using var session = new SimSession(ModelCatalog.InProcess(("stub", () => new SandSim.Core.Harness.Stub.StubHarness())), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim, what: "load");
        Assert.False(session.Snapshot.AnyEventActive);

        var none = session.PlayToEndOfEvent(1);
        Assert.True(none.Wait(10000));
        Assert.Equal("none", none.Result.Outcome);
        Assert.Contains("no event is active", session.Snapshot.Status, StringComparison.OrdinalIgnoreCase);

        Assert.True(session.Launch(StubPulse(0.05)).Result.Ok);
        Paths.WaitUntil(() => session.Snapshot.AnyEventActive, what: "launch");
        Assert.Equal(EventState.Pending, session.Snapshot.Events[0].State);

        var done = session.PlayToEndOfEvent(1);
        Assert.True(done.Wait(10000));
        var r = done.Result;
        Assert.Equal("settled", r.Outcome);
        Assert.False(r.EventsStillActive);
        Assert.InRange(r.SimElapsedS, 0.05 - 1e-9, 0.05 + session.StepDt + 1e-9);
        Assert.False(session.Snapshot.AnyEventActive);
        Assert.Equal(EventState.Settled, session.Snapshot.Events.Single().State);
        Assert.Contains("events settled after", session.Snapshot.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("s sim time", session.Snapshot.Status, StringComparison.OrdinalIgnoreCase);
        Assert.False(session.Playing);
        Assert.False(session.PlayToEndActive);
    }

    [Fact]
    public void Stub_hits_the_sim_time_cap_when_an_event_is_still_active()
    {
        using var session = new SimSession(ModelCatalog.InProcess(("stub", () => new SandSim.Core.Harness.Stub.StubHarness())), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim);
        var continuous = StubPulse(1e6);
        continuous.Continuous = true;
        Assert.True(session.Launch(continuous).Result.Ok);

        var done = session.PlayToEndOfEvent(0.03);
        Assert.True(done.Wait(10000));
        var r = done.Result;
        Assert.Equal("cap", r.Outcome);
        Assert.True(r.EventsStillActive);
        Assert.InRange(r.SimElapsedS, 0.03 - 1e-9, 0.03 + 1e-9);
        Assert.Contains("sim-time cap", session.Snapshot.Status, StringComparison.OrdinalIgnoreCase);
        Assert.True(session.Snapshot.AnyEventActive);
        Assert.False(session.PlayToEndActive);
        Assert.False(session.Playing);
    }

    [Fact]
    public void Pause_cancels_play_to_end_at_the_next_step_boundary()
    {
        var sim = new GatedHarness();
        using var session = new SimSession(ModelCatalog.InProcess(("gated", () => sim)), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim);
        var longPulse = StubPulse(10);
        Assert.True(session.Launch(longPulse).Result.Ok);

        sim.Gate.Reset();
        var done = session.PlayToEndOfEvent(30);
        Paths.WaitUntil(() => session.PlayToEndActive && session.Busy != null, what: "busy in play-to-end");
        Assert.False(done.IsCompleted);

        session.Playing = false; // Pause
        Assert.False(session.PlayToEndActive);
        sim.Gate.Set();
        Assert.True(done.Wait(10000));
        Assert.Equal("pause", done.Result.Outcome);
        Assert.True(done.Result.EventsStillActive);
        Assert.Contains("paused after", session.Snapshot.Status, StringComparison.OrdinalIgnoreCase);
        Assert.True(session.Snapshot.SimTime < 10);
        Assert.False(session.Playing);
    }

    [Fact]
    public void Grok_build_small_laser_settles()
    {
        var cat = Paths.Catalog;
        var entry = cat.Find("grok-build") ?? throw new InvalidOperationException("grok-build missing");
        using var session = new SimSession(cat, Paths.Neutral);
        Assert.True(session.SwitchModel(entry, keepScene: false).Wait(60000));
        Paths.WaitUntil(() => session.Snapshot.Model?.Name == "grok-build", what: "model");
        Assert.True(session.LoadScene("laser-plate").Wait(60000));
        Paths.WaitUntil(() => session.Snapshot.CurrentSceneId == "laser-plate", what: "scene");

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
        Assert.True(launched.Wait(60000));
        Assert.True(launched.Result.Ok, launched.Result.Error);
        Paths.WaitUntil(() => session.Snapshot.AnyEventActive, what: "event active");

        var done = session.PlayToEndOfEvent(1.0);
        Assert.True(done.Wait(TimeSpan.FromMinutes(2)));
        var r = done.Result;
        Assert.Equal("settled", r.Outcome);
        Assert.False(r.EventsStillActive);
        Assert.True(r.SimElapsedS > 0);
        Assert.True(r.SimElapsedS <= 1.0 + 1e-9);
        Assert.DoesNotContain(session.Snapshot.Events, e => SimSession.IsEventActive(e.State));
        Assert.Contains("events settled after", session.Snapshot.Status, StringComparison.OrdinalIgnoreCase);
        Assert.False(session.Playing);
    }
}
