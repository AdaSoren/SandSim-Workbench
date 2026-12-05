using System;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>
/// 7a / 7b go / no-go: a ship with a labelled fuel tank and engine is hit. The report lists
/// per-component metrics with a high loss on the tank and a low loss on the engine (7a); the
/// tank's damage_fraction is high and the engine's low, and the sim marks neither destroyed (7b).
/// </summary>
public class Phase7aDamageReportTests
{
    private readonly ITestOutputHelper _out;
    public Phase7aDamageReportTests(ITestOutputHelper output) => _out = output;

    internal static (Simulation Sim, EventFrame F, DamageReport Report) Hit(ITestOutputHelper? log = null)
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("tank-ship");
        sim.Step(0.1);
        // A 10 MW, 10 cm beam from outside, through the bow hull and the fuel tank.
        var f = sim.Events.FireLaser(0.05, 0.95, 0, 1e7, 0.1, 3.0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 4000 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        log?.WriteLine($"{f}; laser: {f.Lasers[0].CellsVaporised} cells vaporised, {f.Lasers[0].CellsMelted} melted; wall {sw.ElapsedMilliseconds} ms");
        Assert.Equal(EventFrameStatus.Settled, f.Status);
        var rep = Assert.IsType<DamageReport>(f.Recording!.Damage);
        return (sim, f, rep);
    }

    [Fact]
    public void Phase7a_ReportListsPerComponentMetrics_TankLosesMuch_EngineLittle()
    {
        var (sim, f, rep) = Hit(_out);
        foreach (var c in rep.Components) _out.WriteLine(c.ToString());
        Assert.Equal(f.Id, rep.EventId);
        Assert.Equal(3, rep.Components.Count); // one row per component present at the first frame
        var tank = rep.ByTag("fuel_tank")!;
        var engine = rep.ByTag("engine")!;
        var hull = rep.ByTag("hull")!;

        // Mass and cells lost (vaporised cells count as lost).
        Assert.True(tank.FractionMassLost > 0.1, "the tank lost a good part of its wall");
        Assert.Equal(0, engine.FractionMassLost);
        Assert.Equal(tank.CellsInitial - tank.CellsRemaining, (int)Math.Round(tank.FractionCellsLost * tank.CellsInitial));
        Assert.True(hull.FractionMassLost > 0 && hull.FractionMassLost < tank.FractionMassLost);
        // Bonds.
        Assert.True(tank.FractionBondsBroken > 0.1);
        Assert.Equal(0, engine.BondsBroken);
        // Temperatures: the tank went past melting; the engine stayed cool.
        Assert.True(tank.TemperaturePeakK > 500);
        Assert.True(engine.TemperaturePeakK < 300);
        Assert.True(tank.TemperatureCurrentMeanK > engine.TemperatureCurrentMeanK);
        // Pressure: the tank enclosed +6 atm and has lost most of it; the engine enclosed nothing.
        Assert.InRange(tank.PressureInitialPa, 6e5, 8e5);
        Assert.True(tank.PressureCurrentPa < 0.5 * tank.PressureInitialPa);
        Assert.True(double.IsNaN(engine.PressureInitialPa), "a block standing in the cabin encloses no volume");
        Assert.InRange(hull.PressureInitialPa, 9e4, 1.2e5); // the pressure hull encloses the cabin
        // Vacuum exposure is reported for every component.
        Assert.InRange(tank.FractionVacuumExposed, 0, 1);
        Assert.InRange(engine.FractionVacuumExposed, 0, 1);
        Assert.Equal(0, sim.Audit.Violations);
        sim.Dispose();
    }

    [Fact]
    public void DamageWeights_LoadFromData()
    {
        var w = DamageWeights.LoadDefault();
        Assert.Equal(1, w.Version);
        Assert.Equal(1.0, w.MassLost);
        Assert.True(w.PressureLoss > 0 && w.BondsBroken > 0);
    }
}
