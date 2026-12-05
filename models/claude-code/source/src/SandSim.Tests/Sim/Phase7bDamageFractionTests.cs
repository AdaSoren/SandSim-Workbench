using System;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>7b go / no-go: the tank's damage_fraction is high, the engine's low; the sim marks neither destroyed.</summary>
public class Phase7bDamageFractionTests
{
    private readonly ITestOutputHelper _out;
    public Phase7bDamageFractionTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Phase7b_DamageFraction_HighOnTank_LowOnEngine_NothingMarkedDestroyed()
    {
        var (sim, f, rep) = Phase7aDamageReportTests.Hit();
        var tank = rep.ByTag("fuel_tank")!;
        var engine = rep.ByTag("engine")!;
        _out.WriteLine($"damage_fraction: tank {tank.DamageFraction:F2}, engine {engine.DamageFraction:F2}, hull {rep.ByTag("hull")!.DamageFraction:F2}");
        Assert.True(tank.DamageFraction >= 0.6, "tank badly damaged");
        Assert.True(engine.DamageFraction <= 0.1, "engine barely touched");
        // The sim does not decide functionality: the engine's cells are all still there and
        // still a normal structure; the tank's remaining wall is still in the world.
        Assert.Equal(engine.CellsInitial, engine.CellsRemaining);
        Assert.True(tank.CellsRemaining > 0);
        Assert.DoesNotContain(typeof(ComponentDamage).GetFields().Select(x => x.Name), n => n.Contains("Destroyed", StringComparison.OrdinalIgnoreCase));

        // The weights are data: weighting only mass loss changes the fraction, not the world.
        var only = new DamageWeights { MassLost = 1, BondsBroken = 0, OverTemperature = 0, VacuumExposure = 0, PressureLoss = 0 };
        var hash = sim.CaptureState().StateHash;
        var rep2 = DamageAssessment.Report(sim, f.Id, f.Recording!.FirstScan, f.Recording.PeakK, only);
        Assert.Equal(rep2.ByTag("fuel_tank")!.FractionMassLost, rep2.ByTag("fuel_tank")!.DamageFraction, 9);
        Assert.Equal(hash, sim.CaptureState().StateHash);

        // On demand after a soak: the cabin keeps venting through the holes; the report can be rerun.
        for (int i = 0; i < 20; i++) sim.Step(0.5);
        var later = sim.AssessDamage(f.Id)!;
        _out.WriteLine($"after a 10 s soak: tank {later.ByTag("fuel_tank")!.DamageFraction:F2}, engine {later.ByTag("engine")!.DamageFraction:F2}; hull {later.ByTag("hull")}");
        Assert.True(later.ByTag("engine")!.DamageFraction <= 0.3);
        Assert.Equal(0, sim.Audit.Violations);
        sim.Dispose();
    }

}
