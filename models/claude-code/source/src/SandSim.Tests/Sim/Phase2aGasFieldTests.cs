using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;

namespace SandSim.Tests.Sim;

/// <summary>
/// 2a go / no-go: the coarse field can be initialised and stepped; the audit
/// never sees mass change or energy gain on a quiet scene.
/// </summary>
public class Phase2aGasFieldTests
{
    internal static readonly SceneLibrary Library = SceneLibrary.LoadDefault(Phase1aSceneTests.Materials);
    private static readonly MaterialTable M = Phase1aSceneTests.Materials;

    internal static int NodeAtM(Simulation sim, double xm, double ym)
    {
        var w = sim.World;
        return sim.Gas.NodeAt((int)(xm / w.BaseCellSizeM), (int)(w.HeightCells - ym / w.BaseCellSizeM));
    }

    [Fact]
    public void Field_Initialises_WithPressureTemperatureAndSpecies()
    {
        var sim = Library.CreateSimulation("habitat");
        var gas = sim.Gas;
        int air = M.SpeciesIndex("air");
        Assert.True(air >= 0);
        Assert.Contains(gas.Species, s => s.Name == "sand-vapour"); // a vapour species per material
        int cabin = NodeAtM(sim, 8.0, 5.0);
        Assert.True(cabin >= 0);
        Assert.Equal(101325, gas.NodePressure(cabin), 0);
        Assert.Equal(293.15, gas.NodeTemperature(cabin), 6);
        Assert.Equal(gas.NodeMass(cabin), gas.NodeMass(cabin, air));
        // 1.2 kg/m^3 of air in roughly 11.6 x 6.3 x 1 m.
        Assert.InRange(gas.TotalMass(), 1.18 * 11.6 * 6.3 * 0.95, 1.21 * 11.6 * 6.6);
        // Outside the hull: open cells but no gas (vacuum), and no node inside the wall.
        Assert.True(gas.IsVacuum(NodeAtM(sim, 0.5, 0.5)));
        Assert.Equal(-1, NodeAtM(sim, 2.1, 4.0));
        // Sparse: fewer nodes than blocks (walls / sand) and many blocks have one node.
        Assert.True(gas.NodeCount > 0 && gas.NodeCount < 2 * gas.BlocksX * gas.BlocksY);
    }

    [Fact]
    public void Nodes_NeverStraddleAWall()
    {
        var sim = Library.CreateSimulation("habitat");
        var w = sim.World;
        // Every node's cells are either all inside the hull or all outside.
        var outside = Phase1aSceneTests.FloodFromEdge(w, diagonal: false);
        var side = new int[sim.Gas.NodeCount];
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = 0; x < w.WidthCells; x++)
            {
                int n = sim.Gas.NodeAt(x, y);
                if (n < 0) continue;
                int s = outside[y * w.WidthCells + x] ? 1 : 2;
                Assert.True(side[n] == 0 || side[n] == s, $"node {n} straddles the hull at ({x},{y})");
                side[n] = s;
            }
    }

    [Theory]
    [InlineData("habitat", 0.1)]
    [InlineData("habitat", 1.0)]
    [InlineData("habitat-zero-g", 0.5)]
    public void QuietScene_StepsWithoutMassChangeOrEnergyGain(string scene, double slowDt)
    {
        var sim = Library.CreateSimulation(scene);
        sim.SlowDt = slowDt;
        double m0 = sim.Totals().MassKg, e0 = sim.Totals().EnergyJ;
        double gas0 = sim.Gas.TotalMass();
        double prevE = e0;
        for (int i = 0; i < 60; i++)
        {
            sim.Step(slowDt); // throws ConservationViolationException on any violation
            var (m, e) = sim.Totals();
            Assert.Equal(m0, m, 9);
            Assert.True(e <= prevE + 1e-9 * Math.Abs(e0), $"energy rose at step {i}");
            prevE = e;
        }
        Assert.Equal(60, sim.SlowSteps);
        Assert.Equal(0, sim.Audit.Violations);
        Assert.True(sim.Audit.Checks > 120);
        Assert.Equal(gas0, sim.Gas.TotalMass(), 9);
        Assert.Equal(0, sim.World.OffSceneMassKg);
        // Still pressurised, still vacuum outside.
        int cabin = NodeAtM(sim, 8.0, 5.0);
        Assert.InRange(sim.Gas.NodePressure(cabin), 101000, 101700);
        Assert.True(sim.Gas.IsVacuum(NodeAtM(sim, 0.5, 0.5)));
        Assert.InRange(sim.Gas.NodeTemperature(cabin), 292.9, 293.4);
    }

    [Fact]
    public void Gravity_StratifiesTheGas_Hydrostatically()
    {
        var sim = Library.CreateSimulation("habitat");
        for (int i = 0; i < 100; i++) sim.Step(0.1);
        double pLow = sim.Gas.NodePressure(NodeAtM(sim, 8.0, 2.3));
        double pHigh = sim.Gas.NodePressure(NodeAtM(sim, 8.0, 8.1));
        double expected = 1.2 * 9.81 * (8.1 - 2.3); // rho g h ~ 68 Pa
        Assert.InRange(pLow - pHigh, 0.7 * expected, 1.3 * expected);
    }

    [Fact]
    public void Audit_FailsTheRun_OnUnbookedEnergyOrMass()
    {
        var sim = Library.CreateSimulation("habitat");
        sim.Step(0.1);
        int cabin = NodeAtM(sim, 8.0, 5.0);
        sim.Gas.AddHeat(cabin, 1e5); // energy from nowhere
        var ex = Assert.Throws<ConservationViolationException>(() => sim.Step(0.1));
        Assert.Contains("energy gained", ex.Message);

        var sim2 = Library.CreateSimulation("habitat");
        sim2.Step(0.1);
        sim2.Gas.AddToNode(NodeAtM(sim2, 8.0, 5.0), 0, 0.5, 0); // mass from nowhere (and no energy)
        Assert.Throws<ConservationViolationException>(() => sim2.Step(0.1));

        // Booked input is fine.
        var sim3 = Library.CreateSimulation("habitat");
        sim3.Step(0.1);
        sim3.Gas.AddHeat(NodeAtM(sim3, 8.0, 5.0), 1e5);
        sim3.World.InjectedEnergyJ += 1e5;
        sim3.Step(0.1);
        Assert.Equal(0, sim3.Audit.Violations);
    }

    [Fact]
    public void FallingSand_InAirFilledCabin_KeepsGasMassAndAudit()
    {
        var sim = Library.CreateSimulation("habitat");
        var w = sim.World;
        int sand = M.RequireId("sand");
        for (int x = 120; x < 180; x++) for (int y = 40; y < 70; y++) w.SetCell(x, y, sand, 2);
        // Authoring changed the layout: re-baseline (scene setup, not a sim input).
        sim.Gas.EnsureTopology();
        sim.Audit.Reset();
        double gas0 = sim.Gas.TotalMass();
        for (int i = 0; i < 40; i++) sim.Step(0.1);
        Assert.Equal(gas0, sim.Gas.TotalMass(), 9);
        Assert.Equal(0, sim.Audit.Violations);
        Assert.True(Phase1bCaTests.CellsOf(w, sand).Count(c => c.Y < 70) < 100, "sand should have fallen");
    }

    [Fact]
    public void Harness_ShowsPressure()
    {
        using var h = new SandSimHarness();
        h.LoadScene("habitat");
        Assert.Contains(OverlayKind.Pressure, h.SupportedOverlays);
        var buf = new float[h.Grid.CellCount];
        Assert.True(h.ReadOverlay(OverlayKind.Pressure, buf));
        int x = 160, y = 96;
        Assert.InRange(buf[y * h.Grid.Width + x], 101000, 101700);
        Assert.True(float.IsNaN(buf[5 * h.Grid.Width + 5]));
        var info = h.InspectCell(x, y);
        Assert.InRange(info.PressurePa, 101000, 101700);
        var t = new AuditTracker();
        t.Record(h.ReadAudit());
        for (int i = 0; i < 10; i++) { Assert.Equal(StepStatus.Ok, h.Step(0.1).Status); t.Record(h.ReadAudit()); }
        Assert.Equal(0, t.EnergyGainCount);
        Assert.Equal(0, t.MassDriftCount);
    }
}
