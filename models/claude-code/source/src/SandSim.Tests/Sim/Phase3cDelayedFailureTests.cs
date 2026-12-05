using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>
/// 3c go / no-go: a weakened beam that does not fail immediately later fails under
/// lingering load in the slow layer, and that failure is raised as a new event frame.
/// </summary>
public class Phase3cDelayedFailureTests
{
    private readonly ITestOutputHelper _out;
    public Phase3cDelayedFailureTests(ITestOutputHelper output) => _out = output;

    private static readonly MaterialTable M = Phase1aSceneTests.Materials;

    [Fact]
    public void WeakenedBeam_HoldsAtFirst_ThenFailsUnderLingeringLoad_AsANewEventFrame()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("beam");
        var w = sim.World;
        sim.SlowDt = 1.0;
        var raised = new List<(EventFrame Frame, double T)>();
        sim.FrameRaised += f => raised.Add((f, sim.SimTime));
        int bonds0 = w.CountBonds();
        var (m0, _) = sim.Totals();

        // Loaded but not failing: the notch ligament sits between the creep threshold and failure.
        sim.Step(1.0);
        double r0 = sim.Structure.MaxRatio;
        var notch = sim.Structure.MaxRatioBond;
        _out.WriteLine($"initial peak stress ratio {r0:F3} at cell ({notch.X},{notch.Y}); CG {sim.Structure.LastSolveIterations} its, residual {sim.Structure.LastSolveResidual:G2}");
        Assert.InRange(r0, M[M.RequireId("plastic")].CreepThreshold, 0.95);
        Assert.InRange(notch.X, w.WorldToCell(0.22, 0).X, w.WorldToCell(0.29, 0).X); // at the notch
        for (int i = 0; i < 60; i++) sim.Step(1.0);
        Assert.Empty(sim.Frames);
        Assert.Equal(bonds0, w.CountBonds());
        Assert.True(sim.Structure.MaxCreepDamage > 0, "the overloaded ligament should be creeping");
        Assert.True(sim.Structure.MaxRatio > r0, "creep damage raises the effective stress ratio");

        // Lingering load: creep damage grows until the ligament fails in the slow layer.
        for (int i = 0; i < 1200 && sim.Frames.Count == 0; i++) sim.Step(1.0);
        var frame = Assert.Single(sim.Frames);
        _out.WriteLine(frame.ToString());
        Assert.Single(raised);
        Assert.Same(frame, raised[0].Frame);
        Assert.Equal("delayed-failure", frame.Cause);
        Assert.True(frame.RaisedAtS > 100, $"failed too early, at {frame.RaisedAtS} s");
        Assert.Equal(EventFrameStatus.Settled, frame.Status);
        // A small frame around the notch, not the whole beam.
        Assert.True(frame.X1 - frame.X0 < 20 && frame.Y1 - frame.Y0 < 20, "the frame should be local to the notch");
        Assert.InRange(notch.X, frame.X0, frame.X1);
        Assert.InRange(notch.Y, frame.Y0, frame.Y1);
        Assert.True(frame.BondsBroken >= 2 && frame.BondsBroken < 40);

        // The broken-off arm and its weight are now a rigid body; the root stays bolted on.
        Assert.Equal(1, frame.BodiesCreated);
        var arm = Assert.Single(sim.Bodies.Bodies);
        Assert.Equal(frame.Id, arm.CreatedFromEvent);
        // Every bond is accounted for: still in the grid, carried by the body, or broken in the frame.
        Assert.Equal(bonds0 - frame.BondsBroken, w.CountBonds() + arm.InternalBondCount());
        int steel = M.RequireId("steel"), plastic = M.RequireId("plastic");
        Assert.Equal(30 * 35, arm.Cells.Count(c => c.Material == steel));
        Assert.True(arm.Cells.Count(c => c.Material == plastic) > 70 * 5);
        Assert.Equal("plastic", w.Report(w.WorldToCell(0.15, 0.62).X, w.WorldToCell(0.15, 0.62).Y).MaterialName);
        var (_, y0) = sim.Bodies.CentreOfMass(arm);
        for (int i = 0; i < 120; i++) sim.Step(1.0 / 60);
        var (_, y1) = sim.Bodies.CentreOfMass(arm);
        _out.WriteLine($"arm: {arm.Cells.Length} cells, {arm.MassKg:F1} kg; centre of mass {y0:F3} -> {y1:F3} m");
        Assert.True(y1 < y0 - 0.1, "the arm should fall onto the floor");
        Assert.Equal(m0, sim.Totals().MassKg, 6);
        Assert.Equal(0, sim.Audit.Violations);
    }

    [Fact]
    public void IntactBeam_UnderTheSameLoad_NeverFails()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("beam-intact");
        sim.SlowDt = 5.0;
        for (int i = 0; i < 300; i++) sim.Step(5.0); // 25 minutes
        _out.WriteLine($"intact beam peak ratio {sim.Structure.MaxRatio:F3}, creep {sim.Structure.MaxCreepDamage:G3}");
        Assert.True(sim.Structure.MaxRatio < M[M.RequireId("plastic")].CreepThreshold);
        Assert.Equal(0, sim.Structure.MaxCreepDamage);
        Assert.Empty(sim.Frames);
        Assert.Empty(sim.Bodies.Bodies);
        Assert.Equal(0, sim.Audit.Violations);
    }

    [Fact]
    public void HeatWeakensBonds_SoAHotBeamFailsSooner()
    {
        var cold = Phase2aGasFieldTests.Library.CreateSimulation("beam");
        var hot = Phase2aGasFieldTests.Library.CreateSimulation("beam");
        cold.SlowDt = hot.SlowDt = 1.0;
        // Warm the plastic to 320 K (booked as an input); strength falls linearly to zero at 500 K, so it is
        // 87% as strong: still holding at first, but creeping much faster.
        var w = hot.World;
        int plastic = M.RequireId("plastic");
        double cap = w.CellMass(plastic) * M[plastic].SpecificHeatJKgK;
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = 0; x < w.WidthCells; x++)
                if (w.MaterialAt(x, y) == plastic) { w.CellAt(x, y).TemperatureK += 26.85; w.InjectedEnergyJ += cap * 26.85; }
        hot.Thermal.RadiationEnabled = cold.Thermal.RadiationEnabled = false;
        double tCold = double.NaN, tHot = double.NaN;
        for (int i = 0; i < 1200 && (double.IsNaN(tCold) || double.IsNaN(tHot)); i++)
        {
            if (double.IsNaN(tCold)) { cold.Step(1.0); if (cold.Frames.Count > 0) tCold = cold.Frames[0].RaisedAtS; }
            if (double.IsNaN(tHot)) { hot.Step(1.0); if (hot.Frames.Count > 0) tHot = hot.Frames[0].RaisedAtS; }
        }
        _out.WriteLine($"failure at {tCold} s (293 K) vs {tHot} s (320 K)");
        Assert.True(tHot > 10, "the warm beam should still hold at first");
        Assert.True(tHot < 0.5 * tCold);
        Assert.Equal(0, hot.Audit.Violations);
    }
}
