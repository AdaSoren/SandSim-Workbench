using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>
/// 5b go / no-go: an event's detailed motion is replayed by re-sim from its first frame.
/// A same-machine state-hash match is reported (best effort, not a gate); the re-sim must
/// reproduce the event's outcome and give the in-between motion.
/// </summary>
public class Phase5bReplayTests
{
    private readonly ITestOutputHelper _out;
    public Phase5bReplayTests(ITestOutputHelper output) => _out = output;

    private static Func<Simulation> Scene(string id) => () => Phase2aGasFieldTests.Library.CreateSimulation(id);

    [Fact]
    public void Blast_ReplaysFromItsFirstFrame_WithTheInBetweenMotion()
    {
        var (sim, f) = Phase5aFrameStoreTests.Blast();
        var rec = f.Recording!;
        var last = rec.LastFrame!;
        var w = sim.World;
        int cabinX = w.WorldToCell(6.25, 5.0).X, cabinY = w.WorldToCell(6.25, 5.0).Y;

        // Re-sim, sampling the pressure under the blast every outer step (the in-between motion).
        var trace = new List<double>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = Simulation.Resim(rec, Scene("long-ship"), keyframeEvery: 10, onStep: (s, k) =>
            trace.Add(s.Gas.NodePressure(s.Gas.NodeAt(cabinX, cabinY))));
        _out.WriteLine($"re-sim {rec.StepDts.Count} steps in {sw.ElapsedMilliseconds} ms; hash {r.FinalHash:X16} vs last frame {last.StateHash:X16}: {(r.HashMatches ? "match" : "differs")}");
        _out.WriteLine($"pressure at the blast per step (kPa): {string.Join(" ", trace.Select(p => (p / 1000).ToString("F0")))}");

        Assert.Equal(last.SimTime, r.TEnd, 9);
        Assert.Equal(rec.StepDts.Count, trace.Count);
        Assert.Equal(rec.StepDts.Count / 10, r.Keyframes.Count);
        // In between: the overpressure decaying after the blast, which neither stored frame shows
        // (the first is before it, the last after it settled).
        Assert.True(trace[0] > 2 * 101325, "the re-sim shows the blast in between");
        Assert.True(trace[0] > 1.5 * trace[^1]);
        // Outcome: the same crack and the same vent.
        var rf = r.Sim.Frames.Single(x => x.Cause == "explosion");
        Assert.Equal(EventFrameStatus.Settled, rf.Status);
        Assert.Equal(f.BondsBroken, rf.BondsBroken);
        Assert.Equal(f.PeakPressurePa, rf.PeakPressurePa, 6);
        Assert.Equal(f.EventSteps, rf.EventSteps);
        var vent = Assert.Single(r.Sim.Gas.Vents);
        Assert.Equal((last.Vents[0].X, last.Vents[0].Y), (vent.X, vent.Y));
        Assert.True(r.Sim.World.Bonds.SequenceEqual(last.Bonds), "the same bonds broke");
        Assert.Equal(0, r.Sim.Audit.Violations);
        // Same machine, same steps: expected to match (best effort; reported above either way).
        Assert.True(r.HashMatches, "same-machine re-sim drifted (best effort; see output)");
        sim.Dispose(); r.Sim.Dispose();
    }

    [Fact]
    public void MergedBlasts_ReplayFromTheSurvivorsFirstFrame_FollowingTheMergeLog()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("long-ship");
        var a = sim.Events.Explode(6.0, 4.5, 0.8, 2e6, 0.005);
        sim.Step(0.02);
        var b = sim.Events.Explode(28.0, 4.5, 0.8, 2e6, 0.005);
        for (int i = 0; i < 500 && a.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        Assert.Equal(EventFrameStatus.Merged, b.Status);
        Assert.Equal(EventFrameStatus.Settled, a.Status);
        var rec = a.Recording!;
        var rb = b.Recording!;
        Assert.Equal(a.Id, rb.MergedIntoId);
        Assert.Equal("MergedInto", rb.EndReason);
        Assert.Equal(2, rec.Launches.Count);
        Assert.Equal(new[] { b.Id }, rec.MergedFrom);
        var log = Assert.Single(rec.MergeLog);
        Assert.Equal((b.Id, a.Id), (log.AbsorbedId, log.SurvivorId));

        var r = Simulation.Resim(rec, Scene("long-ship"));
        _out.WriteLine($"launches at steps {string.Join(", ", rec.Launches.Select(l => l.StepIndex))}; merge at {log.T:F3} s; hash {(r.HashMatches ? "match" : "differs")}");
        // The re-sim launched both and merged them the same way.
        var frames = r.Sim.Frames.Where(x => x.Cause == "explosion").ToList();
        Assert.Equal(2, frames.Count);
        Assert.Equal(EventFrameStatus.Settled, frames[0].Status);
        Assert.Equal(EventFrameStatus.Merged, frames[1].Status);
        Assert.Equal(log.T, frames[0].Merges.Single().T, 9);
        Assert.Equal(rec.LastFrame!.SimTime, r.TEnd, 9);
        Assert.Equal(0, r.Sim.Audit.Violations);
        _out.WriteLine($"same-machine hash: {r.FinalHash:X16} vs {rec.LastFrame.StateHash:X16}");
        sim.Dispose(); r.Sim.Dispose();
    }

    [Fact]
    public void LaserRecoil_ReplaysTheBodyMotion()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("laser-target");
        var f = sim.Events.FireLaser(0.1, 0.32, 0, 1e6, 0.02, 1.5);
        for (int i = 0; i < 400 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        Assert.Equal(EventFrameStatus.Settled, f.Status);
        var last = f.Recording!.LastFrame!;
        var lb = Assert.Single(last.Bodies);
        Assert.Equal(0, Assert.Single(f.Recording.FirstFrame.Bodies).Vx);

        var xs = new List<double>();
        var r = Simulation.Resim(f.Recording, Scene("laser-target"), onStep: (s, k) =>
            xs.Add(s.Bodies.CentreOfMass(s.Bodies.Bodies[0]).X));
        var rb = Assert.Single(r.Sim.Bodies.Bodies);
        var (vx, _) = r.Sim.Bodies.Velocity(rb);
        _out.WriteLine($"body vx {vx:G4} vs last frame {lb.Vx:G4}; x {xs[0]:F4} .. {xs[^1]:F4} over {xs.Count} steps; hash {(r.HashMatches ? "match" : "differs")}");
        // The re-sim reproduces the push (Box2D may drift slightly: compare with a tolerance).
        Assert.Equal(lb.Vx, vx, 1);
        Assert.Equal(lb.X, r.Sim.Bodies.CentreOfMass(rb).X, 2);
        // In between: the body speeds up while the beam is on.
        Assert.True(xs[^1] > xs[0]);
        Assert.Equal(0, r.Sim.Audit.Violations);
        sim.Dispose(); r.Sim.Dispose();
    }

    [Fact]
    public void StubFrames_AreNotReplayable_AndSayWhy()
    {
        var rec = new EventRecording { EventId = 7, Replayable = false, LastFrame = new SimState() };
        var ex = Assert.Throws<InvalidOperationException>(() => Simulation.Resim(rec, Scene("plates")));
        Assert.Contains("stub", ex.Message);
    }
}
