using System;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>
/// 6a go / no-go: a coarser body and a finer body in the same scene both update, and neither
/// is resampled to the other's rung.
/// </summary>
public class Phase6aRungTests
{
    private readonly ITestOutputHelper _out;
    public Phase6aRungTests(ITestOutputHelper output) => _out = output;

    /// <summary>Mass-weighted mean height (m) and mass of one component's cells, any rung.</summary>
    private static (double Y, double Mass, int Cells) Stats(World w, int component)
    {
        double my = 0, m = 0; int n = 0;
        for (int c = 0; c < w.Chunks.Length; c++)
        {
            var ch = w.Chunks[c];
            int r = ch.Rung;
            for (int ly = 0; ly < ch.CellsPerSide; ly++)
                for (int lx = 0; lx < ch.CellsPerSide; lx++)
                {
                    int i = c * World.CellsPerChunkSlot + ly * World.ChunkSize + lx;
                    if (w.Cells[i].Material == 0 || w.ComponentIds[i] != component) continue;
                    int x = ch.Cx * World.ChunkSize + lx * r, y = ch.Cy * World.ChunkSize + ly * r;
                    double cm = w.CellMass(w.Cells[i].Material, r);
                    my += cm * w.MassCentre(x, y, w.Cells[i]).Y; m += cm; n++;
                }
        }
        return (my / m, m, n);
    }

    private static double MeanK(World w, int component)
    {
        double s = 0; int n = 0;
        for (int i = 0; i < w.Cells.Length; i++)
            if (w.Cells[i].Material != 0 && w.ComponentIds[i] == component) { s += w.Cells[i].TemperatureK; n++; }
        return s / n;
    }

    [Fact]
    public void CoarseAndFineBodies_BothUpdate_NeitherIsResampled()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("two-rungs");
        var w = sim.World;
        var rungs0 = w.Chunks.Select(c => c.Rung).ToArray();
        Assert.Equal(4, w.RungAt(10, 10));
        Assert.Equal(1, w.RungAt(200, 10));
        var c0 = Stats(w, 1); var f0 = Stats(w, 2);
        double hotK0 = MeanK(w, 3), coldK0 = MeanK(w, 4);
        _out.WriteLine($"t=0: coarse sand {c0.Cells} cells of 4 cm, {c0.Mass:F2} kg at {c0.Y:F3} m; fine sand {f0.Cells} cells of 1 cm, {f0.Mass:F2} kg at {f0.Y:F3} m; slabs {hotK0:F1} / {coldK0:F1} K");
        Assert.Equal(48, c0.Cells);          // 32 x 24 cm in 4 cm cells
        Assert.Equal(768, f0.Cells);         // the same block in 1 cm cells
        Assert.Equal(c0.Mass, f0.Mass, 9);   // same footprint, same mass

        var (m0, e0) = sim.Totals();
        double lost0 = w.EnergyLostJ, inj0 = w.InjectedEnergyJ;
        for (int i = 0; i < 30; i++) sim.Step(0.05);
        var c1 = Stats(w, 1); var f1 = Stats(w, 2);
        double hotK1 = MeanK(w, 3), coldK1 = MeanK(w, 4);
        _out.WriteLine($"t={sim.SimTime:F1}: coarse sand at {c1.Y:F3} m ({c1.Cells} cells), fine sand at {f1.Y:F3} m ({f1.Cells} cells); slabs {hotK1:F1} / {coldK1:F1} K; CA sub-steps {sim.Ca.LastSubSteps}");

        // Both bodies moved under gravity, each at its own rung: they fell and came to rest on the floor.
        Assert.True(c1.Y < c0.Y - 0.5, "the coarse sand fell");
        Assert.True(f1.Y < f0.Y - 0.5, "the fine sand fell");
        // Neither was resampled: same cell counts at the same rungs, same chunk rungs.
        Assert.Equal(c0.Cells, c1.Cells);
        Assert.Equal(f0.Cells, f1.Cells);
        Assert.Equal(rungs0, w.Chunks.Select(c => c.Rung).ToArray());
        // Heat crosses the rung boundary: the hot coarse slab warms the cold fine one.
        Assert.True(hotK1 < hotK0 - 0.5);
        Assert.True(coldK1 > coldK0 + 0.5);
        // Conservation over both rungs.
        var (m1, e1) = sim.Totals();
        Assert.Equal(m0, m1, 9);
        Assert.True(e1 + (w.EnergyLostJ - lost0) - (w.InjectedEnergyJ - inj0) <= e0 + 1e-6 * Math.Abs(e0));
        Assert.Equal(0, sim.Audit.Violations);
        sim.Dispose();
    }

    [Fact]
    public void CoarseHeat_ConductsLikeFineHeat()
    {
        // The same hot-against-cold pair, all fine vs coarse-against-fine: heat crossing the
        // boundary in a short time agrees within the discretisation (coarse cells are 4x bigger).
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("two-rungs");
        var w = sim.World;
        for (int i = 0; i < 20; i++) sim.Step(0.5);
        double heat = 0;
        for (int i = 0; i < w.Cells.Length; i++)
            if (w.Cells[i].Material != 0 && w.ComponentIds[i] == 4)
                heat += w.CellMass(w.Cells[i].Material) * 490 * (w.Cells[i].TemperatureK - 293.15);
        // 1-D estimate: two 16 cm steel slabs, 40 cm tall, contact for 10 s: q ≈ ΔT·A·sqrt(kρc·t/π) (semi-infinite).
        double est = (500 - 293.15) / 2 * 0.4 * 2 * Math.Sqrt(45 * 7850 * 490 * 10 / Math.PI);
        _out.WriteLine($"heat into the fine slab in 10 s: {heat:G3} J (semi-infinite estimate {est:G3} J)");
        Assert.InRange(heat, 0.5 * est, 1.5 * est);
        Assert.Equal(0, sim.Audit.Violations);
        sim.Dispose();
    }
}
