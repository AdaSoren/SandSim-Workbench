using System;
using System.Collections.Generic;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>2c go / no-go: a holed habitat equalises and then cools by radiation; convection occurs on
/// a planet and not in zero-G; a small leak can be represented as a steady vent source.</summary>
public class Phase2cGasTests
{
    private static double MeanCabinPressure(World world, Scenes.ShipLayout s)
    {
        var g = world.Gas;
        double sum = 0; int n = 0;
        for (int cy = (s.Y0 + s.Thickness) / CoarseField.Factor; cy < (s.Y1 - s.Thickness) / CoarseField.Factor; cy++)
        for (int cx = (s.X0 + s.Thickness) / CoarseField.Factor; cx < (s.X1 - s.Thickness) / CoarseField.Factor; cx++)
            if (g.VolumeAt(cx, cy) > 0) { sum += g.PressureAt(cx, cy); n++; }
        return sum / n;
    }

    private static double MeanHullTemperature(World world, Scenes.ShipLayout s)
    {
        double t = 0; int n = 0;
        for (int y = s.Y0; y < s.Y1; y++)
            for (int x = s.X0; x < s.X1; x++)
                if (s.IsShell(x, y) && world.GetMaterial(x, y) == MaterialIds.Wall) { t += world.GetCell(x, y).Temperature; n++; }
        return t / n;
    }

    [Fact]
    public void HoledHabitat_EqualisesWithVacuum_ThenCoolsByRadiation()
    {
        var world = Scenes.PressurisedShip(out var s);
        world.Edge = SceneEdge.OpenToVacuum; // space around the scene
        for (int y = 88; y < 112; y++)
            for (int x = s.X1 - s.Thickness; x < s.X1; x++)
                world.SetCell(x, y, MaterialIds.Vacuum);
        var slow = new SlowLayer(world, dt: 0.5);
        var start = ConservationAudit.Measure(world);
        double gas0 = world.Gas.TotalMass();

        double prev = MeanCabinPressure(world, s);
        int steps = 0;
        while (MeanCabinPressure(world, s) > 1.0 && steps < 1000)
        {
            slow.Step(); // audited: mass (field + off-scene) never changes, energy never rises
            steps++;
            if (steps % 10 == 0)
            {
                double p = MeanCabinPressure(world, s);
                Assert.True(p < prev, "cabin pressure must keep falling while venting");
                prev = p;
            }
        }
        Assert.True(MeanCabinPressure(world, s) <= 1.0, $"cabin did not equalise with vacuum in {steps} steps");
        Assert.True(world.Gas.TotalMass() < 1e-3 * gas0);
        Assert.Equal(gas0, world.Gas.TotalMass() + world.Gas.OffSceneMass, 6);

        // Then the habitat keeps cooling by radiation.
        double radiatedAtEqualise = slow.RadiatedEnergy;
        double t0 = MeanHullTemperature(world, s);
        for (int k = 0; k < 4; k++)
        {
            for (int i = 0; i < 50; i++) slow.Step();
            double t = MeanHullTemperature(world, s);
            Assert.True(t < t0, "hull must keep cooling");
            t0 = t;
        }
        Assert.True(slow.RadiatedEnergy > radiatedAtEqualise);
        var end = ConservationAudit.Measure(world);
        Assert.Equal(start.Mass, end.Mass, 6);
        Assert.Equal(start.Energy - slow.RadiatedEnergy, end.Energy, 2);
    }

    private static (double topBefore, double topAfter) RunHotFloor(GravityField gravity)
    {
        var world = Scenes.SealedShip(out var s);
        SceneBuilder.FillRect(world, s.SandX0, s.SandY0, s.SandX1, s.SandY1, MaterialIds.Vacuum); // empty cabin
        world.Gravity = gravity;
        int hotFrom = 144; // coarse rows 18–20 (fine y 144–171) are hot, same pressure
        world.Gas.FillRegion((x, y) => s.IsInterior(x, y) && y < hotFrom, SpeciesTable.Air, Scenes.OneAtmosphere, 293.15);
        world.Gas.FillRegion((x, y) => s.IsInterior(x, y) && y >= hotFrom, SpeciesTable.Air, Scenes.OneAtmosphere, 600);
        var slow = new SlowLayer(world, dt: 0.5);
        slow.Thermal.GasFilmCoefficient = 0; // isolate gas transport from the hull
        double Top()
        {
            double t = 0; int n = 0;
            for (int cy = 3; cy < 6; cy++)
                for (int cx = 3; cx < 29; cx++) { t += world.Gas.TemperatureAt(cx, cy); n++; }
            return t / n;
        }
        double before = Top();
        for (int i = 0; i < 120; i++) slow.Step();
        return (before, Top());
    }

    [Fact]
    public void Convection_OccursOnAPlanet_AndNotInZeroG()
    {
        var (pb, pa) = RunHotFloor(GravityField.Down());
        var (zb, za) = RunHotFloor(GravityField.None);
        Assert.Equal(293.15, pb, 6);
        Assert.Equal(293.15, zb, 6);
        Assert.True(pa - pb > 5, $"planet: top of cabin {pb:F1} -> {pa:F1} K");
        Assert.True(Math.Abs(za - zb) < 0.5, $"zero-G: top of cabin {zb:F2} -> {za:F2} K");
    }

    [Fact]
    public void SmallLeak_IsASteadyVentSource_AtTheOrificeRate()
    {
        var world = Scenes.PressurisedShip(out var s);
        world.Edge = SceneEdge.OpenToVacuum;
        // From the cabin cell against the right wall to the open cell just outside it; a 0.2 mm crack.
        var vent = new VentSource(fromX: 28, fromY: 12, toX: 30, toY: 12, orificeWidth: 0.0002);
        world.Gas.Vents.Add(vent);
        Assert.Equal(0.0, world.Gas.MassAt(30, 12));
        var slow = new SlowLayer(world, dt: 0.5);

        double expected = vent.MassFlowRate(Scenes.OneAtmosphere, Scenes.RoomTemperature, 1.4, 0.02897);
        Assert.InRange(expected, 0.028, 0.032); // choked air through 0.2 mm × 1 m at 1 atm ≈ 0.0297 kg/s

        var perStep = new List<double>();
        double last = 0;
        for (int i = 0; i < 20; i++)
        {
            slow.Step();
            perStep.Add(world.Gas.VentedMass - last);
            last = world.Gas.VentedMass;
        }
        // Steady: each step vents the orifice rate × dt, within a few percent over 10 s.
        foreach (double dm in perStep)
            Assert.InRange(dm / (expected * 0.5), 0.95, 1.01);
        Assert.InRange(perStep[^1] / perStep[0], 0.97, 1.0);
        // The vented gas reached the outside (and is leaving the scene), mass is all accounted for.
        Assert.True(world.Gas.OffSceneMass > 0 || world.Gas.MassAt(30, 12) > 0);
    }

    [Fact]
    public void BurstCatchUp_MatchesSteppingOneAtATime()
    {
        World Make() { var w = Scenes.PressurisedShip(out var s); w.Edge = SceneEdge.OpenToVacuum; w.Gas.Vents.Add(new VentSource(28, 12, 30, 12, 0.001)); return w; }
        var a = Make();
        var b = Make();
        var sa = new SlowLayer(a, 0.5);
        var sb = new SlowLayer(b, 0.5);
        for (int i = 0; i < 40; i++) sa.Step();
        Assert.Equal(40, sb.CatchUp(20.0));
        Assert.Equal(sa.Time, sb.Time, 12);
        Assert.Equal(a.Gas.TotalMass(), b.Gas.TotalMass(), 12);
        Assert.Equal(a.Gas.TotalEnergy(), b.Gas.TotalEnergy(), 6);
    }
}

public class SceneEdgeTests
{
    [Fact]
    public void ClosedEdge_KeepsGasInScene_OpenEdge_MovesMassAndItsEnergyOffScene()
    {
        foreach (var edge in new[] { SceneEdge.Closed, SceneEdge.OpenToVacuum })
        {
            var world = Scenes.PressurisedShip(out var s);
            world.Edge = edge;
            Assert.Equal(SceneEdge.Closed, new World(1, 1, 0.1, MaterialTable.CreateDefault()).Edge); // default
            for (int y = 88; y < 112; y++)
                for (int x = s.X1 - s.Thickness; x < s.X1; x++)
                    world.SetCell(x, y, MaterialIds.Vacuum);
            var slow = new SlowLayer(world, 0.5);
            slow.Thermal.SpaceTemperatureK = Scenes.RoomTemperature; // isolate gas bookkeeping from radiation
            slow.Thermal.GasFilmCoefficient = 0;
            var start = ConservationAudit.Measure(world);
            double gas0 = world.Gas.TotalMass(), e0 = world.Gas.TotalEnergy();
            for (int i = 0; i < 100; i++) slow.Step();
            if (edge == SceneEdge.Closed)
            {
                Assert.Equal(0.0, world.Gas.OffSceneMass);
                Assert.Equal(0.0, world.Gas.OffSceneEnergy);
                Assert.Equal(gas0, world.Gas.TotalMass(), 9);
            }
            else
            {
                Assert.True(world.Gas.OffSceneMass > 0.5 * gas0);
                Assert.True(world.Gas.OffSceneEnergy > 0);
                Assert.Equal(gas0, world.Gas.TotalMass() + world.Gas.OffSceneMass, 9);
                // The energy that left went with the mass: the field plus store hold no more than at start.
                Assert.True(world.Gas.TotalEnergy() + world.Gas.OffSceneEnergy <= e0 * (1 + 1e-9));
            }
            var end = ConservationAudit.Measure(world);
            Assert.Equal(start.Mass, end.Mass, 6);
            Assert.True(end.Energy <= start.Energy * (1 + 1e-9));
        }
    }
}
