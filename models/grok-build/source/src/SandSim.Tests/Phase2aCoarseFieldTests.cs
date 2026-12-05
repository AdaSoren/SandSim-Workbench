using System;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>2a go / no-go: the coarse field can be initialised and stepped; the audit never sees mass
/// change or energy gain on a quiet scene.</summary>
public class Phase2aCoarseFieldTests
{
    [Fact]
    public void PressurisedShip_InitialisesAirInsideOnly_AtOneAtmosphere()
    {
        var world = Scenes.PressurisedShip(out var s);
        var gas = world.Gas;
        Assert.Empty(gas.FindSplitCells());
        Assert.True(gas.TotalMass() > 0);
        int f = CoarseField.Factor;
        for (int cy = 0; cy < gas.HeightInCells; cy++)
        for (int cx = 0; cx < gas.WidthInCells; cx++)
        {
            bool interiorOpen = false, outsideOpen = false;
            for (int y = cy * f; y < (cy + 1) * f; y++)
            for (int x = cx * f; x < (cx + 1) * f; x++)
            {
                if (!world.GetCell(x, y).IsEmpty) continue;
                if (s.IsInterior(x, y)) interiorOpen = true; else outsideOpen = true;
            }
            if (outsideOpen)
                Assert.Equal(0.0, gas.MassAt(cx, cy)); // vacuum stays empty: no background air
            else if (interiorOpen)
            {
                Assert.Equal(Scenes.OneAtmosphere, gas.PressureAt(cx, cy), 6);
                Assert.Equal(Scenes.RoomTemperature, gas.TemperatureAt(cx, cy), 9);
            }
        }
        // Sanity: interior open area × ρ_air(1 atm, 293 K) ≈ 1.204 kg/m³ (unit depth).
        double rho = Scenes.OneAtmosphere * 0.02897 / (SpeciesTable.GasConstant * Scenes.RoomTemperature);
        int openInterior = 0;
        for (int y = 0; y < world.HeightInCells; y++)
            for (int x = 0; x < world.WidthInCells; x++)
                if (s.IsInterior(x, y) && world.GetCell(x, y).IsEmpty) openInterior++;
        Assert.Equal(1.0, gas.TotalMass() / (rho * openInterior * 0.05 * 0.05), 6);
    }

    [Fact]
    public void QuietScene_ThousandSlowSteps_AuditNeverSeesMassChangeOrEnergyGain()
    {
        var world = Scenes.PressurisedShip(out _);
        var slow = new SlowLayer(world, dt: 0.5);
        // Quiet: everything at room temperature and the surroundings too, so no net radiation (2b+).
        slow.Thermal.SpaceTemperatureK = Scenes.RoomTemperature;
        var start = ConservationAudit.Measure(world);
        double p0 = Scenes.OneAtmosphere;
        for (int i = 0; i < 1000; i++)
            slow.Step(); // throws ConservationViolationException on mass change or energy gain
        var end = ConservationAudit.Measure(world);
        Assert.Equal(500.0, slow.Time, 9);
        Assert.Equal(start.Mass, end.Mass, 9);
        Assert.True(end.Energy <= start.Energy * (1 + ConservationAudit.RelativeTolerance));
        // Still quiet: nothing leaked, and pressure only differs by the hydrostatic head under planetary
        // gravity (since 2c the field is gravity-aware): ρ g H ≈ 1.2 · 9.81 · 7.6 m ≈ 90 Pa.
        var gas = world.Gas;
        for (int cy = 0; cy < gas.HeightInCells; cy++)
            for (int cx = 0; cx < gas.WidthInCells; cx++)
                if (gas.MassAt(cx, cy) > 0)
                    Assert.True(Math.Abs(gas.PressureAt(cx, cy) - p0) < 150, $"P = {gas.PressureAt(cx, cy):F1}");
    }

    [Fact]
    public void SealedPressureDifference_Equalises_WithoutMassChangeOrEnergyGain()
    {
        var world = Scenes.SealedShip(out var s);
        int mid = (s.X0 + s.X1) / 2;
        world.Gas.FillRegion((x, y) => s.IsInterior(x, y) && x < mid, SpeciesTable.Air, 2 * Scenes.OneAtmosphere, 293.15);
        world.Gas.FillRegion((x, y) => s.IsInterior(x, y) && x >= mid, SpeciesTable.Air, 0.5 * Scenes.OneAtmosphere, 293.15);
        var slow = new SlowLayer(world, dt: 1.0);
        double gasMass = world.Gas.TotalMass();
        for (int i = 0; i < 100; i++) slow.Step();
        Assert.Equal(gasMass, world.Gas.TotalMass(), 9);
        double pMin = double.MaxValue, pMax = 0;
        var gas = world.Gas;
        for (int cy = 0; cy < gas.HeightInCells; cy++)
            for (int cx = 0; cx < gas.WidthInCells; cx++)
                if (gas.MassAt(cx, cy) > 0) { pMin = Math.Min(pMin, gas.PressureAt(cx, cy)); pMax = Math.Max(pMax, gas.PressureAt(cx, cy)); }
        // From a 4:1 ratio to within 2% (hull film exchange keeps nudging wall-side cells).
        Assert.True((pMax - pMin) / pMax < 0.02, $"pressure {pMin:F0}..{pMax:F0}");
    }

    [Fact]
    public void Audit_FailsOnMassChangeAndEnergyGain_ButAllowsEnergyLoss()
    {
        var a = new ConservationAudit.Totals(100, 1000);
        Assert.Throws<ConservationViolationException>(() => ConservationAudit.Check(a, a with { Mass = 100.001 }, "t"));
        Assert.Throws<ConservationViolationException>(() => ConservationAudit.Check(a, a with { Mass = 99.999 }, "t"));
        Assert.Throws<ConservationViolationException>(() => ConservationAudit.Check(a, a with { Energy = 1000.01 }, "t"));
        ConservationAudit.Check(a, a with { Energy = 999 }, "t"); // loss is allowed

        // And it is wired into the slow step: injecting gas mid-run is caught on the next audited step.
        var world = Scenes.PressurisedShip(out _);
        var before = ConservationAudit.Measure(world);
        world.Gas.AddGas(20, 10, SpeciesTable.Air, 0.01, 293.15);
        Assert.Throws<ConservationViolationException>(
            () => ConservationAudit.Check(before, ConservationAudit.Measure(world), "tamper"));
    }

    [Fact]
    public void SlowLayer_UsesLargeFixedDt()
    {
        var world = Scenes.PressurisedShip(out _);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SlowLayer(world, 0.01));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SlowLayer(world, 5));
        var slow = new SlowLayer(world, 0.25);
        slow.Step(); slow.Step();
        Assert.Equal(0.5, slow.Time, 12);
    }
}
