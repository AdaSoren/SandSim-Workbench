using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>Fine outer steps through a projectile's impact (10 Dec: Jon's plastic BB jumped from 72 us to 1.072 ms).</summary>
[Collection("models")]
public class ImpactSteppingTests
{
    // 100 m/s on 1 cm cells, 2 cells per frame: fine step 0.2 ms. Contact 3.4 ms after a launch at t = 1 s.
    private static ProjectileTrack Track(double contactAfterS = 0.0034) => new()
    {
        EventId = 1, Spec = new ProjectileSpec(), LaunchTimeS = 1.0, StartXM = 0, StartYM = 0, VxMs = 100, VyMs = 0,
        ContactAfterS = contactAfterS, ExitAfterS = 0.02, CellSizeM = 0.01,
    };

    /// <summary>Walk the outer steps the session would take: dt = min(event frame step, cap).</summary>
    private static List<double> Walk(ProjectileTrack t, ImpactStepping p, double untilS, double? observed = null)
    {
        var dts = new List<double>();
        double time = t.LaunchTimeS;
        while (time < untilS && dts.Count < 100000)
        {
            double dt = Math.Min(p.MaxStepS, t.StepCap(time, p, observed) ?? double.PositiveInfinity);
            dts.Add(dt);
            time += dt;
        }
        return dts;
    }

    [Fact]
    public void Fine_steps_continue_past_contact_for_the_span_then_ease_back_to_the_event_frame_step()
    {
        var t = Track();
        const double fine = 2e-4, span = 2e-3, frame = 1e-2;
        var p = new ImpactStepping(2, span, 1.5, frame);
        double contact = t.LaunchTimeS + t.ContactAfterS;
        Assert.Equal(fine, t.StepCap(t.LaunchTimeS, p)!.Value, 12);                  // in flight
        Assert.Equal(fine, t.StepCap(contact + 0.5 * span, p)!.Value, 12);           // during the impact span
        Assert.Equal(fine, t.StepCap(contact + span - 1e-9, p)!.Value, 9);
        Assert.True(t.StepCap(contact + span + 1e-3, p) > fine);                      // easing
        Assert.Null(t.StepCap(contact + span + 1.0, p));                              // eased back: no cap

        var dts = Walk(t, p, contact + span + 0.1);
        double timeAt = t.LaunchTimeS;
        var after = new List<double>();
        foreach (double dt in dts) { if (timeAt >= contact + span - 1e-12) after.Add(dt); timeAt += dt; }
        // Every step from launch to the end of the span is the fine step.
        int fineCount = dts.TakeWhile(d => Math.Abs(d - fine) < 1e-12).Count();
        Assert.InRange(fineCount * fine, t.ContactAfterS + span - fine, t.ContactAfterS + span + fine);
        // Then the steps grow by 1.5x each until they reach the event frame step.
        var easing = after.TakeWhile(d => d < frame - 1e-12).ToList();
        Assert.True(easing.Count >= 5, $"{easing.Count} easing steps");
        for (int i = 1; i < easing.Count; i++) Assert.Equal(1.5, easing[i] / easing[i - 1], 6);
        Assert.Equal(frame, after[^1], 12);
    }

    [Fact]
    public void Span_off_restores_the_original_cap()
    {
        var t = Track();
        var off = new ImpactStepping(2, 0, 1.5, 1e-2);
        for (double time = 0.999; time < 1.01; time += 3.7e-5)
            Assert.Equal(t.StepCap(time, 2), t.StepCap(time, off));
        // The original: fine until 8 fine steps past predicted contact, then nothing.
        double contact = t.LaunchTimeS + t.ContactAfterS;
        Assert.NotNull(t.StepCap(contact + 7.9 * 2e-4, off));
        Assert.Null(t.StepCap(contact + 8.1 * 2e-4, off));
    }

    [Fact]
    public void An_observed_impact_starts_the_span_when_contact_was_not_predicted()
    {
        var miss = Track(double.PositiveInfinity);
        var p = new ImpactStepping(2, 2e-3, 1.5, 1e-2);
        Assert.Null(miss.StepCap(1.0 + 0.03, p));                                    // past the predicted exit: no cap
        Assert.Equal(2e-4, miss.StepCap(1.0 + 0.03, p, observedImpactS: 1.029)!.Value, 12);
    }

    [Fact]
    public void A_projectile_smaller_than_a_cell_still_predicts_contact()
    {
        // Jon's case: a 1 cm BB on 4 cm cells. It covers no cell centre, which used to read as "left the scene after 2 us".
        var g = new GridInfo(200, 50, 0.04);
        Func<int, int, bool> wall = (x, y) => x is 120 or 121;                       // wall face at x = 4.8 m
        var p = new ProjectileSpec { Shape = ProjectileShape.Circle, RadiusM = 0.01, SpeedMs = 10000, DirectionDeg = 0, Start = StartMode.Position, StartXM = 1.0, StartYM = 1.0 };
        var t = ProjectileTrack.Create(1, p, 0, g, wall);
        Assert.True(t.HitsSomething);
        Assert.InRange(t.ContactAfterS, (4.8 - 1.0 - 0.05) / 10000, (4.8 - 1.0 + 0.02) / 10000);
        Assert.False(t.ExitAfterS < 1e-4);
    }

    private static SimSession StubPlate()
    {
        // The stub settles a projectile at contact; this one stays Running for 3 ms more, like an impact would.
        var sim = new GatedHarness { LingerS = 3e-3 };
        var session = new SimSession(ModelCatalog.InProcess(("gated", () => sim)), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Assert.True(session.LoadScene("stub-plate").Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim && session.Snapshot.CurrentSceneId == "stub-plate", what: "scene");
        return session;
    }

    private static (SimSession.StepLogEntry[] Steps, ProjectileTrack Track) Shoot(SimSession session, double spanS)
    {
        session.ImpactFineSpanS = spanS;
        session.EventFrameStep = 1e-3;
        var p = new ProjectileSpec { Name = "bb" };
        var snap = session.Snapshot;
        LauncherDefaults.Apply(p, new LaserSpec(), new BlastSpec(), snap.Grid, snap.IsSolid);
        p.SpeedMs = 2000;
        Assert.True(session.Launch(p).Result.Ok);
        session.PlayToEndOfEvent(0.05).Wait();
        return (session.StepLog, session.Tracks.Single());
    }

    [Fact]
    public void Session_keeps_fine_steps_through_the_impact_and_off_gives_the_old_sequence()
    {
        using var on = StubPlate();
        var (stepsOn, track) = Shoot(on, 0.5e-3);
        Assert.True(track.HitsSomething);
        double fine = track.FineStep(2)!.Value, contact = track.LaunchTimeS + track.ContactAfterS;
        // Fine steps up to contact + span (allow one step either side), then a step larger than fine.
        var afterContact = stepsOn.Where(s => s.SimTimeS >= contact - 1e-12).ToList();
        int fineAfter = afterContact.TakeWhile(s => Math.Abs(s.DtS - fine) < 1e-12).Count();
        string dump = string.Join("; ", stepsOn.Select(s => $"{s.SimTimeS:G5}+{s.DtS:G3} {s.Events}"));
        Assert.True(Math.Abs(fineAfter * fine - 0.5e-3) <= 2 * fine, $"{fineAfter} fine steps after contact {contact}: {dump}");
        // Then easing: each step 1.5x the last until the event frame step.
        var easing = afterContact.Skip(fineAfter).Select(s => s.DtS).TakeWhile(d => d < 1e-3 - 1e-12).ToList();
        Assert.True(easing.Count >= 3, dump);
        for (int i = 1; i < easing.Count; i++) Assert.Equal(1.5, easing[i] / easing[i - 1], 6);
        Assert.Equal(0.5e-3, on.ImpactSpanUsed(track.EventId)!.Value, 12);

        using var off = StubPlate();
        var (stepsOff, trackOff) = Shoot(off, 0);
        double contactOff = trackOff.LaunchTimeS + trackOff.ContactAfterS;
        var afterOff = stepsOff.Where(s => s.SimTimeS >= contactOff - 1e-12).ToList();
        int fineOff = afterOff.TakeWhile(s => Math.Abs(s.DtS - fine) < 1e-12).Count();
        Assert.True(fineOff is >= 7 and <= 9, $"fine {fine}, contact {contactOff}: " + string.Join("; ", stepsOff.Select(s => $"{s.SimTimeS:G5}+{s.DtS:G3} {s.Events}"))); // the original 8-step margin
        if (afterOff.Count > fineOff) Assert.Equal(1e-3, afterOff[fineOff].DtS, 9);  // then straight to the event frame step
        Assert.Null(off.ImpactSpanUsed(trackOff.EventId));
    }

    [Fact]
    public void A_span_too_big_for_the_timeline_budget_is_shortened_and_said_so()
    {
        using var session = StubPlate();
        session.Timeline.FrameBudget = 40;
        var (steps, track) = Shoot(session, 0.05);                                   // 50 ms of fine steps: far more than 40 frames
        double used = session.ImpactSpanUsed(track.EventId)!.Value;
        double fine = track.FineStep(2)!.Value;
        Assert.True(used < 0.05, $"span used {used}");
        Assert.True(used >= 8 * fine - 1e-12);
        Assert.NotNull(session.ImpactNote);
        Assert.Contains("budget", session.ImpactNote);
        Assert.True(session.Timeline.Published.Length <= 40);
    }
}
