using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using SandSim.Core;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests;

/// <summary>5a: first and last frames are stored and the world continues from the last (the hole keeps venting,
/// the hull keeps cooling). 5b: detailed motion can be replayed by re-sim from the first frame (state_hash
/// match is best effort).</summary>
public class Phase5aRecordingTests
{
    private readonly ITestOutputHelper _out;
    public Phase5aRecordingTests(ITestOutputHelper output) => _out = output;

    private static (World world, EventSolver ev) RecordedBlast()
    {
        var world = Scenes.LongShip(out _);
        foreach (var chunk in world.Chunks)
            for (int i = 0; i < Chunk.CellCount; i++)
                if (chunk.Cells[i].MaterialId == MaterialIds.Wall) chunk.Cells[i].Temperature = 360; // warm hull
        var ev = EventSolver.Open(world, 0, 44, 92, AnchorSpec.ByMaterial(MaterialIds.Wall), "internal blast", record: true);
        ev.Sources.Add(new ExplosionSource { Cx = 5, Cy = 11, Radius = 1, Energy = 5e6, Duration = 1e-3 });
        return (world, ev);
    }

    private static double CabinGas(World w)
    {
        double m = 0;
        for (int cy = 2; cy <= 21; cy++) for (int cx = 2; cx <= 61; cx++) m += w.Gas.MassAt(cx, cy);
        return m;
    }

    private static double HullMeanT(World w)
    {
        double t = 0; int n = 0;
        foreach (var chunk in w.Chunks)
            foreach (var c in chunk.Cells)
                if (c.MaterialId == MaterialIds.Wall) { t += c.Temperature; n++; }
        return t / n;
    }

    [Fact]
    public void FirstAndLastFramesStored_WorldContinuesFromLast()
    {
        var (world, ev) = RecordedBlast();
        var cabinAtT0 = CabinGas(world);
        Assert.True(ev.RunUntilSettled());
        var rec = ev.Recording!;

        // First frame: setup at t0 (world before the blast, plus the source as data).
        Assert.Equal(0, rec.FirstFrame.T0);
        Assert.Equal(3, rec.FirstFrame.MaterialTableVersion);
        var e = Assert.Single(rec.FirstFrame.Explosions);
        Assert.Equal(5e6, e.Energy);
        var atT0 = WorldSnapshot.Read(rec.FirstFrame.World);
        Assert.Equal(MaterialIds.Plastic, atT0.GetMaterial(16, 90)); // window intact at t0
        Assert.Empty(atT0.Gas.Vents);
        Assert.Equal(cabinAtT0, CabinGas(atT0), 9);

        // Last frame: handoff state with a vent, a hash; it is the authority — t0 world + stamp == live world.
        var last = rec.LastFrame!;
        Assert.Equal("VentHandoff", last.EndReason);
        Assert.Equal(ev.Frame.TEnd, last.TEnd);
        Assert.Equal(64, last.StateHash.Length);
        var continued = WorldSnapshot.Read(rec.FirstFrame.World);
        WorldSnapshot.Apply(continued, last.Stamp);
        Assert.Equal(WorldSnapshot.Hash(WorldSnapshot.Full(world)), WorldSnapshot.Hash(WorldSnapshot.Full(continued)));
        Assert.True(continued.GetCell(16, 90).IsEmpty);
        Assert.Single(continued.Gas.Vents);

        // The world continues from the last frame: the hole keeps venting and the hull keeps cooling.
        var slow = new SlowLayer(continued, 0.5);
        double cabin = CabinGas(continued), hull = HullMeanT(continued), vented = continued.Gas.VentedMass;
        for (int i = 0; i < 20; i++)
        {
            slow.Step();
            double c2 = CabinGas(continued), h2 = HullMeanT(continued);
            Assert.True(c2 < cabin, $"step {i}: cabin gas {c2} !< {cabin}");
            Assert.True(h2 < hull, $"step {i}: hull {h2} K !< {hull} K");
            cabin = c2; hull = h2;
        }
        Assert.True(continued.Gas.VentedMass > vented);
    }
}
