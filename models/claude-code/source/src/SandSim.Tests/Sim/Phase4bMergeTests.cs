using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>4b go / no-go: two distant hits stay two frames until they touch, then merge.</summary>
public class Phase4bMergeTests
{
    private readonly ITestOutputHelper _out;
    public Phase4bMergeTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void TwoDistantBlasts_StayTwoFrames_UntilTheyTouch_ThenMerge()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("long-ship");
        var ev = sim.Events;
        var a = ev.Explode(6.0, 4.5, 0.8, 2e6, 0.005);     // forward compartment
        sim.Step(0.02);
        var b = ev.Explode(28.0, 4.5, 0.8, 2e6, 0.005);    // mid compartment, 22 m aft, a little later
        _out.WriteLine($"t0: A {a.Chunks.Count} chunks, B {b.Chunks.Count} chunks, touching {ev.Touch(a.Chunks, b.Chunks)}");
        Assert.False(ev.Touch(a.Chunks, b.Chunks));
        Assert.Equal(2, ev.Running.Count());

        int separateSteps = 0;
        double mergeT = double.NaN;
        var aBefore = new HashSet<int>(); var bBefore = new HashSet<int>();
        for (int i = 0; i < 300 && double.IsNaN(mergeT); i++)
        {
            aBefore = new HashSet<int>(a.Chunks); bBefore = new HashSet<int>(b.Chunks);
            sim.Step(0.01);
            if (b.Status == EventFrameStatus.Merged || a.Status == EventFrameStatus.Merged) mergeT = sim.SimTime;
            else
            {
                // Two frames while apart, each growing on its own.
                Assert.Equal(EventFrameStatus.Running, a.Status);
                Assert.Equal(EventFrameStatus.Running, b.Status);
                Assert.False(ev.Touch(a.Chunks, b.Chunks), "running frames must never be left touching");
                separateSteps++;
            }
        }
        _out.WriteLine($"separate for {separateSteps} steps; A grew {string.Join(",", a.Growth.Select(g => g.Chunks))}; B grew {string.Join(",", b.Growth.Select(g => g.Chunks))}");
        Assert.False(double.IsNaN(mergeT), "the frames should have met");
        Assert.True(separateSteps >= 3);
        Assert.True(a.Growth.Count > 1 && b.Growth.Count > 1, "both grew before meeting");

        // The earlier frame (A) survives, B is recorded as merged into it.
        Assert.Equal(EventFrameStatus.Merged, b.Status);
        Assert.Equal(a.Id, b.MergedIntoId);
        var rec = Assert.Single(a.Merges);
        _out.WriteLine($"merge at {rec.T:F3} s: {rec.SurvivorId} <- {rec.OtherId}, {rec.Chunks} chunks; {a}");
        Assert.Equal((a.Id, b.Id), (rec.SurvivorId, rec.OtherId));
        Assert.Contains(b.Id, a.MergedIds);
        // At the merge the two windows touched, and the survivor now covers both.
        Assert.True(ev.Touch(aBefore, bBefore) || a.Chunks.Count >= rec.Chunks);
        Assert.Superset(new HashSet<int>(bBefore), a.Chunks);
        Assert.Equal(2, a.Sources.Count);
        Assert.Single(ev.Running);

        // One solver from here: it settles as one frame.
        for (int i = 0; i < 500 && a.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        Assert.Equal(EventFrameStatus.Settled, a.Status);
        Assert.Equal(4e6, sim.World.InjectedEnergyJ, 3);
        Assert.Equal(0, sim.Audit.Violations);
    }

    [Fact]
    public void BlastsInSealedCompartments_NeverTouch_AndSettleAsTwoFrames()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("long-ship");
        var a = sim.Events.Explode(6.0, 4.5, 0.8, 1e6, 0.005);
        var b = sim.Events.Explode(42.0, 4.5, 0.8, 1e6, 0.005);   // behind the sealed bulkhead
        for (int i = 0; i < 500 && sim.Events.AnyRunning; i++)
        {
            sim.Step(0.01);
            Assert.NotEqual(EventFrameStatus.Merged, a.Status);
            Assert.NotEqual(EventFrameStatus.Merged, b.Status);
        }
        _out.WriteLine(a.ToString());
        _out.WriteLine(b.ToString());
        Assert.Equal(EventFrameStatus.Settled, a.Status);
        Assert.Equal(EventFrameStatus.Settled, b.Status);
        Assert.Empty(a.Merges);
        Assert.Empty(b.Merges);
        Assert.Empty(a.Chunks.Intersect(b.Chunks));
        Assert.Equal(0, sim.Audit.Violations);
    }
}
