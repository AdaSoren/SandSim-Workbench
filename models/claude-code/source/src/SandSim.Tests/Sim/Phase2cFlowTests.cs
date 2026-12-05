using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>
/// 2c go / no-go: a holed habitat equalises and then cools by radiation;
/// convection occurs on a planet and not in zero-G; a small leak can be
/// represented as a steady vent source.
/// </summary>
public class Phase2cFlowTests
{
    private readonly ITestOutputHelper _out;
    public Phase2cFlowTests(ITestOutputHelper output) => _out = output;

    private static readonly MaterialTable M = Phase1aSceneTests.Materials;
    private static Simulation Create(string id) => Phase2aGasFieldTests.Library.CreateSimulation(id);

    private static double MeanTemperature(World w, int material)
    {
        double s = 0; int n = 0;
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = 0; x < w.WidthCells; x++)
                if (w.MaterialAt(x, y) == material) { s += w.CellAt(x, y).TemperatureK; n++; }
        return s / n;
    }

    [Fact]
    public void HoledHabitat_Equalises_ThenCoolsByRadiation()
    {
        var sim = Create("habitat-holed");
        var sealedSim = Create("habitat");
        double gas0 = sim.Gas.TotalMass();
        int cabin = Phase2aGasFieldTests.NodeAtM(sim, 8.0, 5.0);
        Assert.InRange(sim.Gas.NodePressure(cabin), 101000, 101700);

        // Blow-down: the cabin vents through the hole until it matches the vacuum outside.
        for (int i = 0; i < 1200; i++) { sim.Step(0.1); sealedSim.Step(0.1); }
        cabin = Phase2aGasFieldTests.NodeAtM(sim, 8.0, 5.0);
        double pAfter = sim.Gas.NodePressure(cabin);
        _out.WriteLine($"cabin pressure after 120 s: {pAfter:G4} Pa, off-scene {sim.World.OffSceneMassKg:G4} of {gas0:G4} kg");
        Assert.True(pAfter < 0.01 * 101325, $"cabin still at {pAfter} Pa");
        Assert.True(sim.World.OffSceneMassKg > 0.99 * gas0);
        Assert.Equal(gas0, sim.Gas.TotalMass() + sim.World.OffSceneMassKg, 6); // nothing lost, it left through the edge
        Assert.Equal(0, sim.Audit.Violations);

        // Then the hull cools by radiation, now from its inner faces too (FAQ Q3): faster than the sealed one.
        int steel = M.RequireId("steel");
        double lostHoled0 = sim.World.EnergyLostJ, lostSealed0 = sealedSim.World.EnergyLostJ;
        double prev = MeanTemperature(sim.World, steel);
        double t0Holed = prev, t0Sealed = MeanTemperature(sealedSim.World, steel);
        sim.SlowDt = 1.0; sealedSim.SlowDt = 1.0;
        for (int k = 0; k < 6; k++)
        {
            for (int i = 0; i < 100; i++) { sim.Step(1.0); sealedSim.Step(1.0); }
            double now = MeanTemperature(sim.World, steel);
            Assert.True(now < prev, $"hull did not cool between samples ({prev} -> {now})");
            prev = now;
        }
        double radHoled = sim.World.EnergyLostJ - lostHoled0, radSealed = sealedSim.World.EnergyLostJ - lostSealed0;
        _out.WriteLine($"hull cooled {t0Holed - prev:G4} K in 600 s; radiated holed {radHoled:G4} J vs sealed {radSealed:G4} J");
        Assert.True(radHoled > 1.5 * radSealed);
        Assert.True(t0Holed - prev > t0Sealed - MeanTemperature(sealedSim.World, steel));
        Assert.Equal(0, sim.Audit.Violations);
        Assert.Equal(0, sealedSim.Audit.Violations);
    }

    private static (double TopRiseK, double MaxSpeed) RunHeatedBox(string scene, double seconds)
    {
        var sim = Create(scene);
        double maxSpeed = 0;
        int n = (int)Math.Round(seconds / 0.1);
        for (int i = 0; i < n; i++)
        {
            sim.Step(0.1);
            for (int k = 0; k < sim.Gas.NodeCount; k++) maxSpeed = Math.Max(maxSpeed, sim.Gas.NodeFlowSpeed(k));
        }
        Assert.Equal(0, sim.Audit.Violations);
        // Mass-weighted gas temperature in the top metre of the box, minus the start temperature.
        double m = 0, mt = 0;
        for (int k = 0; k < sim.Gas.NodeCount; k++)
        {
            var (_, cy) = sim.Gas.NodeCentroid(k);
            if (cy < 3.3 || sim.Gas.NodeMass(k) <= 0) continue;
            m += sim.Gas.NodeMass(k);
            mt += sim.Gas.NodeMass(k) * sim.Gas.NodeTemperature(k);
        }
        return (mt / m - 293.15, maxSpeed);
    }

    [Fact]
    public void Convection_OnAPlanet_NotInZeroG()
    {
        var planet = RunHeatedBox("convection-box", 60);
        var zeroG = RunHeatedBox("convection-box-zero-g", 60);
        _out.WriteLine($"planet: top rise {planet.TopRiseK:G4} K, max flow {planet.MaxSpeed:G4} m/s; zero-G: {zeroG.TopRiseK:G4} K, {zeroG.MaxSpeed:G4} m/s");
        // On a planet the heater drives a circulating flow that carries heat to the top of the box.
        Assert.True(planet.MaxSpeed > 0.05, $"planet flow speed {planet.MaxSpeed}");
        Assert.True(planet.TopRiseK > 1.0, $"planet top only warmed {planet.TopRiseK} K");
        // In zero-G nothing rises: the only flow is the slight expansion of gas next to the heater.
        Assert.True(zeroG.MaxSpeed < 0.1 * planet.MaxSpeed, $"zero-G flow speed {zeroG.MaxSpeed}");
        Assert.True(zeroG.TopRiseK < 0.1 * planet.TopRiseK, $"zero-G top warmed {zeroG.TopRiseK} K");
    }

    [Fact]
    public void SmallLeak_IsASteadyVentSource_WithTheExpectedDecay()
    {
        var sim = Create("habitat-leak");
        var vent = Assert.Single(sim.Gas.Vents);
        Assert.True(vent.AreaM2 < sim.World.BaseCellSizeM * sim.World.SlabDepthM, "the leak is smaller than one cell face");
        double gas0 = sim.Gas.TotalMass();
        int cabin = Phase2aGasFieldTests.NodeAtM(sim, 8.0, 5.0);
        double p0 = sim.Gas.NodePressure(cabin);
        // Total cabin gas volume and sound speed set the time constant of a choked leak: tau = V / (Cd A c).
        double volume = 0;
        for (int k = 0; k < sim.Gas.NodeCount; k++) if (sim.Gas.NodeMass(k) > 0) volume += sim.Gas.NodeVolume(k);
        double c = Math.Sqrt(GasField.Gamma * GasSpecies.R / 0.02897 * 293.15);
        double tau = volume / (vent.DischargeCoefficient * vent.AreaM2 * c);

        sim.SlowDt = 1.0;
        var samples = new List<(double T, double P)>();
        for (int i = 1; i <= 300; i++)
        {
            sim.Step(1.0);
            if (i % 100 == 0) samples.Add((sim.SimTime, sim.Gas.NodePressure(cabin)));
        }
        foreach (var (t, p) in samples)
        {
            double expected = p0 * Math.Exp(-t / tau);
            _out.WriteLine($"t={t} p={p:G5} expected {expected:G5}");
            Assert.InRange(p, 0.97 * expected, 1.03 * expected);
        }
        // Everything that left went through the vent into the audited off-scene store.
        Assert.Equal(vent.MassVentedKg, sim.World.OffSceneMassKg, 9);
        Assert.Equal(gas0, sim.Gas.TotalMass() + sim.World.OffSceneMassKg, 6);
        Assert.Equal(0, sim.Audit.Violations);
        // The rest of the hull is intact: the only opening is the vent.
        Assert.Equal(0, Phase1bCaTests.CellsOf(sim.World, M.RequireId("steel")).Count - Phase1bCaTests.CellsOf(Create("habitat").World, M.RequireId("steel")).Count);
    }

    [Fact]
    public void SlowLayer_CatchesUpInABurst()
    {
        var a = Create("habitat-leak");
        var b = Create("habitat-leak");
        a.Step(5.0);                                   // one long outer step: 50 slow steps in a burst
        for (int i = 0; i < 50; i++) b.Step(0.1);
        Assert.Equal(50, a.SlowSteps);
        Assert.Equal(50, b.SlowSteps);
        Assert.Equal(b.Gas.TotalMass(), a.Gas.TotalMass(), 6);
        Assert.Equal(0, a.Audit.Violations);
    }
}
