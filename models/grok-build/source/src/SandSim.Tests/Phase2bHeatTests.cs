using System;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>2b go / no-go: heat soaks through a hull; a hot surface in vacuum cools by radiation;
/// the audit still never sees mass change or energy gain.</summary>
public class Phase2bHeatTests
{
    [Fact]
    public void HeatSoaksThroughTheHull_FromAHotBlockOutside_IntoTheWallAndCabinAir()
    {
        // Same ship at 1 cm cells so the 4-cell (4 cm) steel hull soaks through in minutes.
        var world = Scenes.PressurisedShip(out var s, baseCellSize: 0.01);
        int y0 = 60, y1 = 120;
        for (int y = y0; y < y1; y++)
            for (int x = 8; x < s.X0; x++)
                world.SetCell(x, y, MaterialIds.Wall, 0, temperatureK: 900);
        var slow = new SlowLayer(world, dt: 0.5);
        var start = ConservationAudit.Measure(world);
        int ym = (y0 + y1) / 2;
        int innerX = s.X0 + s.Thickness - 1;
        int gasCx = (innerX + 1) / CoarseField.Factor, gasCy = ym / CoarseField.Factor;
        double gasT0 = world.Gas.TemperatureAt(gasCx, gasCy);
        double innerT0 = world.GetCell(innerX, ym).Temperature;
        double rightT0 = world.GetCell(s.X1 - 1, ym).Temperature;

        for (int i = 0; i < 300; i++) slow.Step(); // 150 s; audited every step

        var end = ConservationAudit.Measure(world);
        Assert.Equal(start.Mass, end.Mass, 9);
        Assert.True(end.Energy <= start.Energy);
        Assert.Equal(start.Energy - slow.RadiatedEnergy, end.Energy, 3);

        // Hot outside → cool inside gradient through the hull, and the inner face has warmed a lot.
        double tOut = world.GetCell(s.X0, ym).Temperature;
        double tIn = world.GetCell(innerX, ym).Temperature;
        for (int x = s.X0; x < innerX; x++)
            Assert.True(world.GetCell(x, ym).Temperature > world.GetCell(x + 1, ym).Temperature);
        Assert.True(tIn - innerT0 > 100, $"inner face {innerT0:F1} -> {tIn:F1} K");
        Assert.True(tOut > tIn);
        // The cabin air next to that wall picked up heat through the hull; the far wall did not.
        Assert.True(world.Gas.TemperatureAt(gasCx, gasCy) > gasT0 + 0.5,
            $"cabin air {gasT0:F2} -> {world.Gas.TemperatureAt(gasCx, gasCy):F2} K");
        Assert.True(Math.Abs(world.GetCell(s.X1 - 1, ym).Temperature - rightT0) < 5);
    }

    [Fact]
    public void HotPlateInVacuum_CoolsByRadiation_AtTheStefanBoltzmannRate()
    {
        var world = new World(1, 1, 0.05, MaterialTable.CreateDefault());
        const int w = 20, hgt = 4;
        for (int y = 30; y < 30 + hgt; y++)
            for (int x = 20; x < 20 + w; x++)
                world.SetCell(x, y, MaterialIds.Wall, 0, temperatureK: 1000);
        var slow = new SlowLayer(world, dt: 0.5);
        var e0 = ConservationAudit.Measure(world);

        slow.Step();
        ref readonly var steel = ref world.Materials[MaterialIds.Wall];
        double ts = slow.Thermal.SpaceTemperatureK;
        double perimeter = 2 * (w + hgt) * 0.05; // m (unit depth)
        double expected = steel.Emissivity * HeatTransfer.StefanBoltzmann * (Math.Pow(1000, 4) - Math.Pow(ts, 4)) * perimeter * 0.5;
        Assert.Equal(1.0, slow.RadiatedEnergy / expected, 2);
        Assert.Equal(e0.Energy - slow.RadiatedEnergy, ConservationAudit.Measure(world).Energy, 3);

        double prevMean = double.MaxValue;
        for (int k = 0; k < 10; k++)
        {
            for (int i = 0; i < 200; i++) slow.Step();
            double mean = 0;
            for (int y = 30; y < 30 + hgt; y++)
                for (int x = 20; x < 20 + w; x++)
                    mean += world.GetCell(x, y).Temperature / (w * hgt);
            Assert.True(mean < prevMean, "plate must keep cooling");
            Assert.True(mean > ts);
            prevMean = mean;
        }
        // Lumped (small-Biot) analytic cooling: 1/T³ = 1/T0³ + 3εσA·t / C, at t = 1000.5 s.
        double heatCap = w * hgt * 0.05 * 0.05 * steel.Density * steel.HeatCapacity;
        double tAnalytic = Math.Pow(1 / Math.Pow(1000, 3) + 3 * steel.Emissivity * HeatTransfer.StefanBoltzmann * perimeter * 1000.5 / heatCap, -1.0 / 3);
        // Surface cells run slightly cooler than the mean, so the mean lags the lumped curve a little.
        Assert.InRange(prevMean, tAnalytic - 0.5, tAnalytic + 3);
        Assert.True(prevMean < 1000 - 30, $"mean T after 1000 s: {prevMean:F1} K");
        Assert.Equal(e0.Mass, ConservationAudit.Measure(world).Mass, 9);
    }

    [Fact]
    public void Conduction_IsConservative_AndEquilibratesToTheHeatCapacityWeightedMean()
    {
        // Fully filled world: no vacuum faces, so no radiation; energy must be exactly conserved.
        var world = new World(1, 1, 0.05, MaterialTable.CreateDefault());
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
                world.SetCell(x, y, x < 32 ? MaterialIds.Wall : MaterialIds.Sand, 0, x < 32 ? 500 : 300);
        var slow = new SlowLayer(world, dt: 1.0);
        var e0 = ConservationAudit.Measure(world);
        for (int i = 0; i < 2000; i++) slow.Step();
        Assert.Equal(0.0, slow.RadiatedEnergy);
        var e1 = ConservationAudit.Measure(world);
        Assert.Equal(1.0, e1.Energy / e0.Energy, 9);
        // Converging toward the weighted mean, and never outside the initial range.
        ref readonly var st = ref world.Materials[MaterialIds.Wall];
        ref readonly var sa = ref world.Materials[MaterialIds.Sand];
        double cSt = st.Density * st.HeatCapacity, cSa = sa.Density * sa.HeatCapacity;
        double tEq = (cSt * 500 + cSa * 300) / (cSt + cSa);
        double steelMean = 0, sandMean = 0;
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
            {
                double t = world.GetCell(x, y).Temperature;
                Assert.InRange(t, 300 - 1e-9, 500 + 1e-9);
                if (x < 32) steelMean += t / (32 * 64); else sandMean += t / (32 * 64);
            }
        Assert.True(steelMean < 500 && steelMean > tEq);
        Assert.True(sandMean > 300 && sandMean < tEq);
    }

    [Fact]
    public void VacuumGap_DoesNotConduct()
    {
        var world = new World(1, 1, 0.05, MaterialTable.CreateDefault());
        SceneBuilder.FillRect(world, 10, 10, 30, 30, MaterialIds.Wall);
        for (int y = 10; y < 30; y++) for (int x = 10; x < 30; x++) world.SetCell(x, y, MaterialIds.Wall, 0, 900);
        SceneBuilder.FillRect(world, 31, 10, 50, 30, MaterialIds.Wall); // one empty column between
        var slow = new SlowLayer(world, dt: 0.5);
        for (int i = 0; i < 500; i++) slow.Step();
        for (int y = 10; y < 30; y++)
            for (int x = 31; x < 50; x++)
                Assert.True(world.GetCell(x, y).Temperature <= 293.15 + 1e-9, "heat crossed vacuum");
    }
}
