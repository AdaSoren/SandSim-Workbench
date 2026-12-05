using System;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;

namespace SandSim.Tests.Sim;

/// <summary>
/// 2b go / no-go: heat soaks through a hull; a hot surface in vacuum cools by
/// radiation; the audit still never sees mass change or energy gain.
/// </summary>
public class Phase2bThermalTests
{
    private static readonly MaterialTable M = Phase1aSceneTests.Materials;
    private static int Steel => M.RequireId("steel");
    private static int Copper => M.RequireId("copper");

    private static Simulation Run(World w, double seconds, double slowDt, Action<Simulation>? setup = null)
    {
        var sim = new Simulation(w) { SlowDt = slowDt };
        setup?.Invoke(sim);
        int n = (int)Math.Round(seconds / slowDt);
        for (int i = 0; i < n; i++) sim.Step(slowDt); // the audit throws on any violation
        return sim;
    }

    [Fact]
    public void HotPlateInVacuum_CoolsByRadiation_AsStefanBoltzmann()
    {
        var w = new World(M, 64, 16, 0.05);
        for (int x = 10; x < 50; x++) w.SetCell(x, 8, Steel, 1, 1000.0);
        double e0 = w.Totals().EnergyJ;
        var sim = Run(w, 600, 1.0);

        // A 1-cell plate radiates from its top and bottom faces: dT/dt = -2 eps sigma T^4 / (rho c dx).
        var steel = M[Steel];
        double k = 2 * steel.Emissivity * ThermalSolver.StefanBoltzmann / (steel.DensityKgM3 * steel.SpecificHeatJKgK * w.BaseCellSizeM);
        double expected = Math.Pow(Math.Pow(1000.0, -3) + 3 * k * 600, -1.0 / 3.0);
        double mid = w.CellAt(30, 8).TemperatureK;
        Assert.InRange(mid, expected * 0.99, expected * 1.01);
        Assert.True(mid < 900, $"plate should have cooled visibly, T = {mid:F1}");
        // The energy that left is exactly what was booked as radiated.
        double e1 = w.Totals().EnergyJ;
        Assert.Equal(e0 - e1, w.EnergyLostJ, 6);
        Assert.Equal(0, sim.Audit.Violations);
        Assert.True(sim.Audit.MaxEnergyBalanceJ <= 1e-3);
    }

    [Fact]
    public void Conduction_MatchesTheFourierSolution_ForAnInsulatedRod()
    {
        // Copper rod, 10 cells (0.5 m), left half 400 K, right half 300 K. No radiation: insulated.
        var w = new World(M, 64, 8, 0.05);
        const int x0 = 20, n = 10;
        for (int i = 0; i < n; i++) w.SetCell(x0 + i, 4, Copper, 1, i < n / 2 ? 400.0 : 300.0);
        var cu = M[Copper];
        double alpha = cu.ConductivityWmK / (cu.DensityKgM3 * cu.SpecificHeatJKgK);
        double L = n * w.BaseCellSizeM;
        double tau = L * L / (Math.PI * Math.PI * alpha);
        double t = 1.0 * tau;
        var sim = Run(w, Math.Round(t), 0.5, s => s.Thermal.RadiationEnabled = false);
        double left = Enumerable.Range(0, n / 2).Average(i => w.CellAt(x0 + i, 4).TemperatureK);
        double right = Enumerable.Range(n / 2, n / 2).Average(i => w.CellAt(x0 + i, 4).TemperatureK);
        // Mean difference between halves: 100 K * sum over odd m of 8/(m^2 pi^2) * exp(-m^2 t / tau).
        double tt = Math.Round(t);
        double expected = 0;
        for (int m = 1; m < 200; m += 2)
            expected += 100.0 * 8 / (m * m * Math.PI * Math.PI) * Math.Exp(-m * m * tt / tau);
        Assert.InRange(left - right, expected * 0.95, expected * 1.05);
        // Insulated: energy conserved, mean temperature unchanged.
        Assert.Equal(350.0, (left + right) / 2, 6);
        Assert.Equal(0, sim.Audit.Violations);
    }

    [Fact]
    public void Heat_SoaksThroughTheHull()
    {
        // A 20 cm (4-cell) steel hull wall: air at 1 atm inside (right), vacuum outside (left).
        var w = new World(M, 64, 64, 0.05);
        for (int y = 0; y < 64; y++)
            for (int x = 20; x < 24; x++)
                w.SetCell(x, y, Steel, 1);
        var sim = new Simulation(w) { SlowDt = 1.0 };
        sim.Gas.Fill(M.SpeciesIndex("air"), 24 * 0.05, 0, 40 * 0.05, 64 * 0.05, 101325, 293.15);
        // A fire / heater against the inner face: +700 K in the inner layer, booked as an input.
        double cap = w.CellMass(Steel) * M[Steel].SpecificHeatJKgK;
        for (int y = 24; y < 40; y++)
        {
            w.CellAt(23, y).TemperatureK += 700;
            w.InjectedEnergyJ += cap * 700;
        }
        double outerBefore = w.CellAt(20, 32).TemperatureK;
        for (int i = 0; i < 1500; i++) sim.Step(1.0);

        double inner = w.CellAt(23, 32).TemperatureK, outer = w.CellAt(20, 32).TemperatureK;
        Assert.True(outer > outerBefore + 100, $"outer face only reached {outer:F1} K");
        // A monotone profile from the hot inner face to the radiating outer face.
        for (int x = 20; x < 23; x++)
            Assert.True(w.CellAt(x, 32).TemperatureK <= w.CellAt(x + 1, 32).TemperatureK + 1e-9);
        Assert.True(inner > outer);
        // The heat also spread along the wall, warmed the cabin air, and some left by radiation.
        Assert.True(w.CellAt(22, 22).TemperatureK > 293.15 + 10); // two cells beside the heated patch
        int node = sim.Gas.NodeAt(25, 32);
        Assert.True(sim.Gas.NodeTemperature(node) > 293.15);
        Assert.True(w.EnergyLostJ > 0);
        Assert.Equal(0, sim.Audit.Violations);
        Assert.True(sim.Audit.MaxEnergyBalanceJ <= 1e-3, $"energy balance {sim.Audit.MaxEnergyBalanceJ}");
        Assert.True(sim.Audit.MaxAbsMassDriftKg < 1e-9);
    }

    [Fact]
    public void NoConductionAcrossVacuum_AndRadiationNeverWarms()
    {
        var w = new World(M, 64, 16, 0.05);
        for (int y = 4; y < 12; y++)
        {
            for (int x = 10; x < 20; x++) w.SetCell(x, y, Steel, 1, 900.0);
            for (int x = 21; x < 31; x++) w.SetCell(x, y, Steel, 2, 250.0); // one-cell vacuum gap
        }
        var sim = Run(w, 120, 1.0);
        for (int y = 4; y < 12; y++)
            for (int x = 21; x < 31; x++)
                Assert.True(w.CellAt(x, y).TemperatureK <= 250.0, "the cold block must not gain heat across vacuum");
        Assert.True(w.CellAt(15, 8).TemperatureK < 900);
        Assert.Equal(0, sim.Audit.Violations);
    }

    [Fact]
    public void QuietHabitat_LongSoak_AuditClean()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("habitat");
        sim.SlowDt = 1.0;
        for (int i = 0; i < 120; i++) sim.Step(1.0);
        Assert.Equal(0, sim.Audit.Violations);
        Assert.True(sim.World.EnergyLostJ > 0, "the hull radiates to space");
        Assert.True(sim.Audit.MaxEnergyBalanceJ <= 1e-9 * sim.Totals().EnergyJ);
    }
}
