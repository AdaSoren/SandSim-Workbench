using System;
using System.Linq;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>3c go / no-go: a weakened beam that does not fail immediately later fails under lingering load in
/// the slow layer, and that failure is raised as a new event frame (stub).</summary>
public class Phase3cDelayedFailureTests
{
    // 1.6 m plastic beam, 2 cm deep, built into supports at both ends, carrying 0.4 m of sand.
    private static (World world, SlowLayer slow) LoadedBeam()
    {
        var world = new World(4, 2, 0.01, MaterialTable.CreateDefault()) { Gravity = GravityField.Down() };
        SceneBuilder.FillRect(world, 40, 80, 200, 82, MaterialIds.Plastic, 1);
        SceneBuilder.FillRect(world, 50, 40, 190, 80, MaterialIds.Sand);
        world.BuildBonds(40, 80, 200, 82);
        var slow = new SlowLayer(world, 0.5);
        slow.Thermal.SpaceTemperatureK = 293.15; // keep the soak isothermal: this test is about load
        slow.Structures.Add(new StructuralRegion(40, 80, 200, 82, (x, y) => x < 44 || x >= 196, "beam"));
        return (world, slow);
    }


    private static void Weaken(World world, int x0, int x1, ushort damage)
    {
        for (int y = 80; y < 82; y++)
            for (int x = x0; x < x1; x++)
                world.ChunkAt(x, y)!.Cells[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)].Damage = damage;
    }

    [Fact]
    public void WeakenedBeam_HoldsAtFirst_ThenFailsUnderLingeringLoad_RaisedAsEventFrame()
    {
        var (world, slow) = LoadedBeam();
        Weaken(world, 40, 50, 45000); // ~69% strength lost near the left support (an earlier hit)
        int bonds = world.CountBonds();
        var mass0 = ConservationAudit.Measure(world).Mass;

        // First check: it holds (does not fail immediately) but is above the creep threshold.
        slow.CatchUp(slow.DelayedFailure.CheckInterval);
        var first = slow.LastChecks.Single();
        Assert.Null(first.Frame);
        Assert.InRange(first.MaxRatio, slow.DelayedFailure.CreepThreshold, 1.0);
        Assert.Empty(world.Events.All);

        // Lingering load: creep damage accumulates over slow steps until a bond would snap.
        double failedAt = double.NaN;
        while (slow.Time < 3600)
        {
            slow.Step();
            if (world.Events.All.Count > 0) { failedAt = slow.Time; break; }
        }
        Assert.False(double.IsNaN(failedAt), "beam never failed within an hour");
        Assert.True(failedAt >= 60, $"failed at {failedAt} s: too soon to be 'later'");

        var frame = world.Events.All.Single();
        Assert.Equal(EventFrameState.Triggered, frame.State);
        Assert.Equal(failedAt, frame.T0, 6);
        Assert.True(frame.StressRatio >= 1);
        Assert.All(frame.Seeds, s => Assert.InRange(s.x, 38, 52)); // at the weakened support
        // A small, local frame: seed chunk plus a one-chunk halo, not the whole world.
        Assert.Contains((0, 1), frame.Chunks);
        Assert.InRange(frame.Chunks.Count, 1, 6);
        Assert.DoesNotContain((3, 0), frame.Chunks);
        // The slow layer does not run the fracture itself, and nothing changed mass.
        Assert.Equal(bonds, world.CountBonds());
        Assert.Equal(mass0, ConservationAudit.Measure(world).Mass, 9);

        // The event owns that region now: further slow steps raise no duplicate frames.
        for (int i = 0; i < 40; i++) slow.Step();
        Assert.Single(world.Events.All);
    }

    [Fact]
    public void IntactBeam_SameLoad_NeverFails()
    {
        var (world, slow) = LoadedBeam();
        slow.CatchUp(1800);
        Assert.Empty(world.Events.All);
        Assert.All(slow.LastChecks, c => Assert.True(c.MaxRatio < slow.DelayedFailure.CreepThreshold, $"ratio {c.MaxRatio}"));
        Assert.Equal(0, world.GetCell(43, 80).Damage); // below the creep threshold: no damage accumulates
    }

    [Fact]
    public void ThermalSoftening_HotBeamUnderSameLoad_RaisesFrame()
    {
        var (world, slow) = LoadedBeam();
        for (int y = 80; y < 82; y++)
            for (int x = 40; x < 200; x++)
                world.ChunkAt(x, y)!.Cells[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)].Temperature = 410; // near melting (430 K)
        slow.CatchUp(slow.DelayedFailure.CheckInterval);
        Assert.Single(world.Events.All);
        Assert.Contains("beam", world.Events.All[0].Reason);
    }

    [Fact]
    public void StrengthFactor_FallsWithTemperatureAndDamage()
    {
        var plastic = MaterialTable.CreateDefault()[MaterialIds.Plastic];
        Assert.Equal(1.0, BondLimits.StrengthFactor(plastic, new Cell { Temperature = 293.15 }), 9);
        Assert.Equal(0.0, BondLimits.StrengthFactor(plastic, new Cell { Temperature = 430 }), 9);
        Assert.Equal(0.5, BondLimits.StrengthFactor(plastic, new Cell { Temperature = 250, Damage = 32768 }), 3);
    }
}
