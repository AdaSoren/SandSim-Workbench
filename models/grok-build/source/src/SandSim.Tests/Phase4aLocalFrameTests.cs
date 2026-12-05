using System;
using System.Linq;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>4a go / no-go: an internal blast grows the frame through a ship without taking the whole object
/// at t0; when it settles, a residual leak can be handed off as a vent source.</summary>
public class Phase4aLocalFrameTests
{
    private static EventSolver Blast(World world, double energy)
    {
        // Blast centred on coarse cell (5, 11), fine (40..47, 88..95): 1.2 m inside the left wall's window.
        var ev = EventSolver.Open(world, 0, 44, 92, (x, y) => world.GetMaterial(x, y) == MaterialIds.Wall, "internal blast");
        ev.Sources.Add(new ExplosionSource { Cx = 5, Cy = 11, Radius = 1, Energy = energy, Duration = 1e-3 });
        return ev;
    }

    private static double CabinGas(World w)
    {
        double m = 0;
        for (int cy = 2; cy <= 21; cy++)
            for (int cx = 2; cx <= 61; cx++) m += w.Gas.MassAt(cx, cy);
        return m;
    }

    [Fact]
    public void InternalBlast_GrowsFrameThroughShip_BreaksWindow_HandsResidualLeakToSlowLayer()
    {
        var world = Scenes.LongShip(out var layout);
        int shipChunks = layout.ChunkCount(world);
        var start = ConservationAudit.Measure(world);
        var ev = Blast(world, 5e6);

        // t0: the pre-roll window only (blast chunk plus halo), not the whole ship.
        Assert.Equal(6, ev.Frame.InitialChunkCount);
        Assert.True(ev.Frame.InitialChunkCount < shipChunks);
        Assert.DoesNotContain(ev.Frame.Chunks, c => c.cx >= 2);
        Assert.Equal(EventFrameState.Running, ev.Frame.State);

        Assert.True(ev.RunUntilSettled(), $"did not settle in {ev.Steps} steps");

        // The frame grew through the ship as the blast spread: farther chunks were claimed later.
        Assert.True(ev.ChunkHistory.Last() > ev.Frame.InitialChunkCount);
        for (int i = 1; i < ev.ChunkHistory.Count; i++) Assert.True(ev.ChunkHistory[i] >= ev.ChunkHistory[i - 1]);
        Assert.True(ev.ClaimTime[(3, 1)] < ev.ClaimTime[(5, 1)] && ev.ClaimTime[(5, 1)] < ev.ClaimTime[(7, 1)]);
        Assert.True(ev.ClaimTime[(7, 1)] > 0.02, $"far end claimed at {ev.ClaimTime[(7, 1)]} s: faster than sound?");
        Assert.True(ev.MinDt < ev.MaxDtUsed, "adaptive CFL dt should vary");

        // The weakened window failed: its cells left as Box2D shards, leaving a 20 cm hole.
        Assert.True(ev.BrokenBonds > 0);
        Assert.Contains(ev.Shards, s => s.ComponentIds.Contains(layout.WindowId));
        for (int y = layout.WindowY0; y < layout.WindowY1; y++) Assert.True(world.GetCell(layout.WindowX, y).IsEmpty);

        // Settled with the cabin still leaking: the leak is handed off as one steady vent source.
        Assert.Equal(EventFrameState.Closed, ev.Frame.State);
        Assert.Equal(ev.Time, ev.Frame.TEnd, 9);
        var vent = Assert.Single(ev.HandedOffVents);
        Assert.Same(vent, Assert.Single(world.Gas.Vents));
        Assert.Equal((2, 11, 1, 11), (vent.FromX, vent.FromY, vent.ToX, vent.ToY));
        Assert.Equal(0.2, vent.OrificeWidth, 9);
        Assert.Contains((1, 11, 2, 11), world.Gas.SealedFaces);
        Assert.Equal(0, world.Gas.FlowKineticEnergy);

        // Event audit: mass exact (gas, off-scene, cells, shards); energy never above start + injected.
        var end = ConservationAudit.Measure(world);
        Assert.Equal(start.Mass, end.Mass, 6);
        Assert.True(end.Energy <= start.Energy + ev.Injected + 1e-9 * start.Energy);
        Assert.Equal(5e6, ev.Injected, 3);

        // The slow layer carries on: the cabin loses gas only through the vent, at the orifice rate.
        var slow = new SlowLayer(world, 0.5);
        double cabin0 = CabinGas(world), vented0 = world.Gas.VentedMass;
        double lastCabin = cabin0;
        for (int i = 0; i < 20; i++)
        {
            slow.Step();
            double cabin = CabinGas(world);
            Assert.True(cabin < lastCabin);
            lastCabin = cabin;
        }
        Assert.Equal(cabin0 - lastCabin, world.Gas.VentedMass - vented0, 6);
        Assert.True(world.Gas.OffSceneMass > 0);
    }

    [Fact]
    public void SmallBlast_FrameStaysLocal_WindowHolds_NoVent()
    {
        var world = Scenes.LongShip(out _);
        var ev = Blast(world, 1e6);
        Assert.True(ev.RunUntilSettled());
        Assert.True(ev.Frame.Chunks.Count > ev.Frame.InitialChunkCount);
        Assert.DoesNotContain(ev.Frame.Chunks, c => c.cx >= 6); // never reached: stayed in the slow layer
        Assert.Equal(0, ev.BrokenBonds);
        Assert.Empty(ev.HandedOffVents);
        Assert.Empty(world.Gas.Vents);
    }
}
