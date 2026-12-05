using System;
using System.Linq;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>7b go / no-go: the tank's damage_fraction is high and the engine's is low; the sim itself does not
/// mark either as destroyed.</summary>
public class Phase7bDamageFractionTests
{
    [Fact]
    public void TankHigh_EngineLow_WeightsAreData_NoVerdict()
    {
        var (world, baseline, ev, _) = Phase7aDamageMetricsTests.Attack();
        ev.RunUntilSettled();
        var report = DamageAssessment.Assess(world, baseline, ev.Frame.Id, ev.AbsoluteTime);
        var tank = report["fuel tank"]; var engine = report["engine"];
        Assert.True(tank.DamageFraction > 0.4, $"tank {tank.DamageFraction}");
        Assert.True(engine.DamageFraction < 0.05, $"engine {engine.DamageFraction}");
        Assert.All(report.Components, c => Assert.InRange(c.DamageFraction, 0, 1));

        // Configurable: weights are data (JSON round trip), and different weights give a different fraction.
        var w = DamageWeights.FromJson(DamageWeights.Default.ToJson());
        Assert.Equal(DamageWeights.Default, w);
        var onlyBonds = DamageWeights.FromJson("{\"cellsLost\":0,\"massLost\":0,\"bondsBroken\":1,\"heat\":0,\"vacuumExposure\":0,\"pressureChange\":0}");
        var byBonds = DamageAssessment.Assess(world, baseline, ev.Frame.Id, ev.AbsoluteTime, weights: onlyBonds);
        Assert.Equal(byBonds["fuel tank"].FractionBondsBroken, byBonds["fuel tank"].DamageFraction, 12);
        Assert.NotEqual(tank.DamageFraction, byBonds["fuel tank"].DamageFraction);
        // Raw metrics are unchanged by the weights.
        Assert.Equal(tank with { DamageFraction = 0 }, byBonds["fuel tank"] with { DamageFraction = 0 });

        // No verdict: neither the report nor its rows carry any functional / destroyed state, only numbers.
        string[] verdictWords = { "destroy", "functional", "status", "state", "alive", "dead", "disabled", "verdict", "capacity" };
        foreach (var t in new[] { typeof(ComponentDamage), typeof(DamageReport) })
            foreach (var p in t.GetProperties())
                Assert.DoesNotContain(verdictWords, v => p.Name.Contains(v, StringComparison.OrdinalIgnoreCase));
        Assert.All(typeof(ComponentDamage).GetProperties().Where(p => p.Name != "Tag"),
            p => Assert.True(p.PropertyType.IsPrimitive || p.PropertyType == typeof(double), p.Name));

        // A component with no remaining cells scores 1.
        var gone = tank with { CellsRemaining = 0, FractionCellsLost = 1 };
        Assert.Equal(1, DamageWeights.Default.Aggregate(gone, 0));
    }
}
