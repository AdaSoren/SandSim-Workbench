using System;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>
/// 4a go / no-go: an internal blast grows the frame through a ship without taking the whole
/// object at t0; when it settles, a residual leak can be handed off as a vent source.
/// </summary>
public class Phase4aFrameTests
{
    private readonly ITestOutputHelper _out;
    public Phase4aFrameTests(ITestOutputHelper output) => _out = output;

    internal const double BlastJ = 4.5e6;

    [Fact]
    public void InternalBlast_GrowsTheFrame_ThenHandsOffAResidualLeak()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("long-ship");
        var w = sim.World;
        for (int i = 0; i < 5; i++) sim.Step(0.1);
        int aftNode = sim.Gas.NodeAt(w.WorldToCell(42.0, 4.5).X, w.WorldToCell(42.0, 4.5).Y);
        double aftP0 = sim.Gas.NodePressure(aftNode);
        double injected0 = w.InjectedEnergyJ;
        var (m0, _) = sim.Totals();

        // 1.1 kg TNT-equivalent of heat in 5 ms, 1 m under the forward ceiling.
        var f = sim.Events.Explode(6.25, 6.3, 0.8, BlastJ, 0.005);
        Assert.Equal(EventFrameStatus.Running, f.Status);
        int atT0 = f.Chunks.Count;
        _out.WriteLine($"t0 {f.RaisedAtS:F2} s: frame {atT0} of {w.Chunks.Length} chunks (the ship spans all {w.ChunksX} x {w.ChunksY})");
        Assert.True(atT0 <= w.Chunks.Length / 3, "the pre-roll window must be local, not the whole ship");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 500 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        _out.WriteLine(f.ToString());
        _out.WriteLine($"growth: {string.Join(", ", f.Growth.Select(g => $"{g.T:F2}s:{g.Chunks}"))}; wall {sw.ElapsedMilliseconds} ms");

        // It grew through the ship as the blast spread: through the doorway at x = 18 m ...
        Assert.Equal(EventFrameStatus.Settled, f.Status);
        Assert.True(f.Growth.Count >= 3);
        for (int k = 1; k < f.Growth.Count; k++) Assert.True(f.Growth[k].Chunks > f.Growth[k - 1].Chunks);
        int doorCol = w.WorldToCell(18.1, 4.0).X / World.ChunkSize;
        Assert.Contains(f.Chunks, c => w.Chunks[c].Cx > doorCol);
        // ... but never into the far end of the sealed aft compartment, which stayed in the slow layer.
        int aftCol = w.WorldToCell(38.5, 4.0).X / World.ChunkSize;
        Assert.DoesNotContain(f.Chunks, c => w.Chunks[c].Cx >= aftCol);
        Assert.Equal(aftP0, sim.Gas.NodePressure(aftNode), 3);
        // Adaptive CFL: event steps far below the slow step, varying with the state.
        Assert.True(f.EventSteps > 100);
        Assert.True(f.MaxDtS < 0.01 && f.MinDtS < f.MaxDtS);
        Assert.True(f.PeakPressurePa > 3 * 101325);

        // The blast cracked the old patch in the ceiling through: handed off as a steady vent.
        Assert.True(f.BondsBroken >= 1);
        Assert.Equal(0, f.BodiesCreated);
        var vent = Assert.Single(f.HandedOffVents);
        Assert.Contains(vent, sim.Gas.Vents);
        Assert.True(vent.ToOffScene);
        Assert.True(vent.AreaM2 < w.BaseCellSizeM * w.SlabDepthM, "a crack, smaller than a cell face");
        var (vx, vy) = w.CellCentre(vent.X, vent.Y);
        Assert.InRange(vx, 5.9, 6.6);
        Assert.InRange(vy, 7.0, 7.5);
        Assert.False(sim.Events.AnyRunning);
        Assert.Equal(BlastJ, w.InjectedEnergyJ - injected0, 3);
        Assert.Equal(0, sim.Audit.Violations);

        // The slow layer takes over: the cabin keeps leaking through the crack.
        int cabin = sim.Gas.NodeAt(w.WorldToCell(10.0, 4.5).X, w.WorldToCell(10.0, 4.5).Y);
        sim.SlowDt = 1.0;
        sim.Step(1.0);
        double p1 = sim.Gas.NodePressure(cabin), off1 = w.OffSceneMassKg;
        for (int i = 0; i < 30; i++) sim.Step(1.0);
        double p2 = sim.Gas.NodePressure(cabin);
        _out.WriteLine($"after handoff: cabin {p1:F0} -> {p2:F0} Pa in 30 s, vented {vent.MassVentedKg:G4} kg at {vent.LastRateKgS:G3} kg/s");
        Assert.True(p2 < p1 - 100, "the cabin should keep losing pressure through the crack");
        Assert.True(vent.MassVentedKg > 1.0);
        Assert.True(w.OffSceneMassKg > off1);
        Assert.Equal(m0, sim.Totals().MassKg, 6);
        Assert.Equal(0, sim.Audit.Violations);
    }

    [Fact]
    public void SmallerBlast_GrowsLess_AndLeavesNoLeak()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("long-ship");
        var f = sim.Events.Explode(6.25, 6.3, 0.8, 1.5e6, 0.005);
        for (int i = 0; i < 500 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        _out.WriteLine(f.ToString());
        Assert.Equal(EventFrameStatus.Settled, f.Status);
        Assert.True(f.Chunks.Count <= 18, "a smaller blast reaches less of the ship");
        Assert.Equal(0, f.BondsBroken);
        Assert.Empty(f.HandedOffVents);
        Assert.Empty(sim.Gas.Vents);
        Assert.Equal(0, sim.Audit.Violations);
    }
}
