using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using SandSim.Core;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests;

/// <summary>7a go / no-go: a ship with a labelled fuel tank and engine is hit; the report lists per-component
/// mass and cells lost, bonds, temperatures, vacuum exposure and pressure change, with a high loss on the tank
/// and a low loss on the engine.</summary>
public class Phase7aDamageMetricsTests
{
    private readonly ITestOutputHelper _out;
    public Phase7aDamageMetricsTests(ITestOutputHelper o) => _out = o;

    /// <summary>
    /// 5.12 × 2.56 m scene at 2 cm cells, open to vacuum, no gravity. Steel hull (4 cm) with air at 1 atm; an
    /// aluminium fuel tank (0.8 m square, 4 cm walls, pressurant at 3 atm) standing on the hull floor at the
    /// left; a steel engine block hung from the ceiling at the right. A sheet of laser beams from outside the
    /// left hull, one per tank-interior row, cuts through the hull and both tank walls.
    /// </summary>
    internal static (World world, DamageBaseline baseline, EventSolver ev, ConservationAudit.Totals start) Attack()
    {
        var world = new World(4, 2, 0.02, MaterialTable.CreateDefault()) { Edge = SceneEdge.OpenToVacuum, Gravity = GravityField.None };
        SceneBuilder.FillRect(world, 0, 0, 256, 128, MaterialIds.Vacuum);
        var hull = world.Components.Add(1, "hull");
        var tank = world.Components.Add(1, "fuel tank");
        var engine = world.Components.Add(1, "engine");
        SceneBuilder.Shell(world, 40, 24, 216, 104, 2, MaterialIds.Wall, hull.Id);
        SceneBuilder.Shell(world, 56, 62, 96, 102, 2, MaterialIds.Aluminium, tank.Id);
        SceneBuilder.FillRect(world, 160, 26, 200, 46, MaterialIds.Wall, engine.Id);
        world.BuildBonds(0, 0, 256, 128);
        world.Gas.FillRegion((x, y) => x >= 42 && x < 214 && y >= 26 && y < 102 && !(x >= 56 && x < 96 && y >= 62), SpeciesTable.Air, Scenes.OneAtmosphere, Scenes.RoomTemperature);
        world.Gas.FillRegion((x, y) => x >= 58 && x < 94 && y >= 64 && y < 100, SpeciesTable.Air, 3 * Scenes.OneAtmosphere, Scenes.RoomTemperature);
        world.SnapshotComponentInitials();
        var baseline = DamageBaseline.Capture(world, new Dictionary<ushort, (int, int)> { [tank.Id] = (76, 82) });
        var start = ConservationAudit.Measure(world);

        var ev = EventSolver.Open(world, 0, 56, 82, (x, y) => !world.GetCell(x, y).IsEmpty
            && world.ChunkAt(x, y)!.ComponentIds[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)] == hull.Id, "laser sheet");
        ev.Settings.SettleSteps = 20; ev.Settings.SettleTime = 2e-3; ev.Settings.MaxDt = 1e-4;
        for (int y = 66; y < 98; y++)
            ev.Lasers.Add(new LaserSource { Origin = new Vector2(0.2f, (y + 0.5f) * 0.02f), Direction = new Vector2(1, 0), Power = 5e10, Duration = 3e-3 });
        baseline.Watch(ev, world);
        return (world, baseline, ev, start);
    }

    [Fact]
    public void ShipHit_ReportListsRawMetrics_TankHighLoss_EngineLowLoss()
    {
        var (world, baseline, ev, start) = Attack();
        Assert.True(DamageAssessment.Exposure(world)[1] > 0); // the hull's outer skin faces space from the start
        ev.RunUntilSettled();
        var report = DamageAssessment.Assess(world, baseline, ev.Frame.Id, ev.AbsoluteTime);
        foreach (var c in report.Components) _out.WriteLine(c.ToString());

        Assert.Equal(ev.Frame.Id, report.EventId);
        Assert.Equal(new[] { "hull", "fuel tank", "engine" }, report.Components.Select(c => c.Tag).ToArray());
        var tank = report["fuel tank"]; var engine = report["engine"]; var hull = report["hull"];

        // Fuel tank: high loss. Cut through both walls along the beam sheet (vaporised cells are lost; the cut-off
        // upper part is a detached shard and still counts as remaining), hot, and its volume no longer holds the
        // initial 3 atm.
        Assert.Equal(304, tank.CellsInitial);
        Assert.True(tank.FractionCellsLost > 0.3 && tank.FractionMassLost > 0.3, tank.ToString());
        Assert.Equal(tank.MassInitial - tank.MassRemaining, tank.FractionMassLost * tank.MassInitial, 6);
        Assert.True(tank.MassDetached > 0 && tank.MassDetached <= tank.MassRemaining);
        Assert.True(tank.FractionBondsBroken > 0.3 && tank.BondsBroken <= tank.BondsInitial);
        Assert.True(tank.TemperaturePeak >= 933, $"peak {tank.TemperaturePeak} K"); // reached melting
        Assert.True(tank.TemperatureCurrentMax <= tank.TemperaturePeak && tank.TemperatureCurrentMean <= tank.TemperatureCurrentMax * (1 + 1e-12));
        Assert.Equal(3 * Scenes.OneAtmosphere, tank.PressureInitial, 3);
        Assert.True(Math.Abs(tank.PressureCurrent - tank.PressureInitial) > 0.1 * tank.PressureInitial, $"p {tank.PressureCurrent} Pa");
        Assert.InRange(tank.FractionVacuumExposed, 0, 1);

        // Engine: low loss. Untouched by the beams.
        Assert.Equal(0, engine.FractionCellsLost);
        Assert.Equal(0, engine.FractionMassLost);
        Assert.True(engine.FractionBondsBroken < 0.01);
        Assert.True(engine.TemperaturePeak < 400);
        Assert.True(double.IsNaN(engine.PressureInitial)); // encloses no volume

        // Hull: breached where the beams came in. At handoff the space round it is still full of vapour and
        // vented air (the sim does not condense metal vapour), so nothing faces vacuum yet.
        Assert.True(hull.FractionCellsLost > 0 && hull.FractionBondsBroken > 0, hull.ToString());
        Assert.Equal(0, hull.FractionVacuumExposed);

        // On demand after a soak (§9): 4 s of slow layer clears the gas outside through the open scene edge, and
        // the hull's outer skin faces vacuum again. Peaks persist; nothing is lost or created in the soak.
        var slow = new SlowLayer(world, 0.5);
        for (int i = 0; i < 8; i++) slow.Step();
        var later = DamageAssessment.Assess(world, baseline, ev.Frame.Id, ev.AbsoluteTime + slow.Time);
        _out.WriteLine(later["hull"].ToString());
        Assert.True(later["hull"].FractionVacuumExposed > 0.2);
        Assert.Equal(tank.TemperaturePeak, later["fuel tank"].TemperaturePeak);
        Assert.Equal(tank.MassRemaining, later["fuel tank"].MassRemaining, 9);

        // The assessment changes nothing, and vaporised mass is still on the books (as vapour in the field).
        var end = ConservationAudit.Measure(world);
        Assert.True(Math.Abs(end.Mass - start.Mass) <= 1e-9 * start.Mass);
    }
}
