using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>
/// 6b go / no-go: a small projectile against a large coarse structure is fine only near the
/// hit; coarsening on handoff conserves mass and does not gain energy; a projectile smaller
/// than the current cell size is launched by refining around its path, not refused.
/// </summary>
public class Phase6bRefineTests
{
    private readonly ITestOutputHelper _out;
    public Phase6bRefineTests(ITestOutputHelper output) => _out = output;

    private static List<(double X, double Y)> Circle(double cx, double cy, double r)
        => Enumerable.Range(0, 24).Select(i => (cx + r * Math.Cos(i * Math.PI / 12), cy + r * Math.Sin(i * Math.PI / 12))).ToList();

    private static int FineChunks(World w) => w.Chunks.Count(c => c.Rung == 1);

    [Fact]
    public void SmallProjectile_RefinesOnlyNearItsPath_AndCoarsensBackOnHandoff()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("coarse-wall");
        var w = sim.World;
        Assert.All(w.Chunks, c => Assert.Equal(4, c.Rung));
        var (m0, e0) = sim.Totals();
        double inj0 = w.InjectedEnergyJ, lost0 = w.EnergyLostJ;

        // A 2 cm steel slug: smaller than the scene's current 4 cm cells.
        var f = sim.Events.LaunchProjectile(Circle(5.0, 2.88, 0.01), 5.0, 2.88, 500, 0, "steel", out string? err);
        Assert.Null(err);
        Assert.NotNull(f);
        var p = f!.Projectiles[0];
        int fineAtLaunch = FineChunks(w);
        _out.WriteLine($"launch: {p.Offsets.Count} cells of 1 cm, {p.MassKg:G3} kg; refined chunks {string.Join(",", f.Refined.Keys.Select(c => $"({w.Chunks[c].Cx},{w.Chunks[c].Cy})"))}: {fineAtLaunch} of {w.Chunks.Length} fine");
        Assert.True(fineAtLaunch >= 2 && fineAtLaunch <= 6, "fine only along the path and around the hit");
        Assert.Equal(1, w.RungAt(w.WorldToCell(6.05, 2.88).X, w.WorldToCell(6.05, 2.88).Y));   // the wall at the hit is fine
        Assert.Equal(4, w.RungAt(w.WorldToCell(6.05, 0.5).X, w.WorldToCell(6.05, 0.5).Y));    // the rest of the wall stays coarse
        Assert.Equal(4, w.RungAt(w.WorldToCell(2.0, 2.88).X, w.WorldToCell(2.0, 2.88).Y));    // behind the start: coarse
        // Refining conserved mass and did not gain energy.
        var (m1, e1) = sim.Totals();
        Assert.Equal(m0 + p.MassKg, m1, 6);

        int maxFine = fineAtLaunch;
        for (int i = 0; i < 400 && f.Status == EventFrameStatus.Running; i++)
        {
            sim.Step(0.005);
            maxFine = Math.Max(maxFine, FineChunks(w));
        }
        _out.WriteLine($"{p.Outcome}; {f}");
        foreach (var (c, why) in f.KeptFine) _out.WriteLine($"  kept fine ({w.Chunks[c].Cx},{w.Chunks[c].Cy}): {why}");
        Assert.Equal(EventFrameStatus.Settled, f.Status);
        Assert.Equal(fineAtLaunch, maxFine);
        Assert.StartsWith("pitted", p.Outcome);
        // Handoff: the chunks the slug only flew through went back to 4 cm; the pitted part stays fine.
        Assert.True(f.ChunksCoarsened >= 1, "the clean chunks coarsen back");
        int hitChunk = w.ChunkIndexOf(w.WorldToCell(6.0, 2.88).X, w.WorldToCell(6.0, 2.88).Y);
        Assert.True(f.KeptFine.ContainsKey(hitChunk), "the damaged chunk keeps its detail");
        Assert.Equal(FineChunks(w), f.KeptFine.Count);
        // Conservation through refine, event and coarsen.
        var (m2, e2) = sim.Totals();
        Assert.Equal(m0 + p.MassKg, m2, 6);
        double gain = e2 + (w.EnergyLostJ - lost0) - (w.InjectedEnergyJ - inj0) - e0;
        _out.WriteLine($"mass {m0:G9} -> {m2:G9} kg (+{p.MassKg:G3} slug); energy balance {gain:G3} J; resample heat {f.ResampleHeatJ:G3} J");
        Assert.True(gain <= 1e-9 * Math.Abs(e0));
        Assert.Equal(0, sim.Audit.Violations);
        sim.Dispose();
    }

    [Fact]
    public void RefineThenCoarsen_IsMassExact_AndNeverGainsEnergy_UnderGravity()
    {
        // A coarse chunk with sand and a warm steel block, refined and coarsened back under
        // point gravity (a non-linear potential): mass exact, energy never up.
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("two-rungs");
        var w = sim.World;
        w.Gravity = GravityField.Point(1.28, -20, 9.81, 20, 0.5);
        int c = w.ChunkIndexOf(40, 100);
        Assert.Equal(4, w.Chunks[c].Rung);
        var (m0, e0) = w.Totals();
        var r1 = Resampling.Refine(w, c, 1);
        Assert.True(r1.Done);
        var (m1, e1) = w.Totals();
        var r2 = Resampling.Coarsen(w, c, 4);
        Assert.True(r2.Done, r2.Reason);
        var (m2, e2) = w.Totals();
        _out.WriteLine($"mass {m0:R} / {m1:R} / {m2:R}; energy {e0:R} / {e1:R} / {e2:R}; heat {r1.HeatJ:G3}, {r2.HeatJ:G3} J");
        Assert.Equal(m0, m1, 9);
        Assert.Equal(m0, m2, 9);
        Assert.True(e1 <= e0 * (1 + 1e-12));
        Assert.True(e2 <= e1 * (1 + 1e-12));
        Assert.Equal(4, w.Chunks[c].Rung);
        sim.Dispose();
    }

    [Fact]
    public void Harness_LaunchesASubCurrentCellProjectile_ByRefining()
    {
        using var h = new SandSimHarness();
        h.LoadScene("coarse-wall");
        var tracker = new AuditTracker();
        tracker.Record(h.ReadAudit());
        var slug = new ProjectileSpec { Name = "slug", RadiusM = 0.01, Material = "steel", SpeedMs = 500, DirectionDeg = 0,
            Start = StartMode.DistanceBeforeTarget, TargetXM = 6.0, TargetYM = 2.88, StartDistanceM = 0.5 };
        Assert.True(h.TryLaunchEvent(slug, out int id, out string? err), err);
        for (int i = 0; i < 40 && h.Events[0].State == EventState.Running; i++) { h.Step(0.05); tracker.Record(h.ReadAudit()); }
        Assert.Equal(EventState.Settled, h.Events[0].State);
        Assert.Equal(0, tracker.EnergyGainCount);
        Assert.Equal(0, tracker.MassDriftCount);
    }

    [Fact]
    public void SubBaseCellProjectile_PitsTheWall_OnASubCellLattice()
    {
        // A 1 mm-radius steel pellet (a fifth of the 1 cm base cell, a twentieth of the current
        // 4 cm cell) at 1 km/s: refined to the base along its path, then a sub-cell lattice.
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("coarse-wall");
        var w = sim.World;
        var f = sim.Events.LaunchProjectile(Circle(5.5, 2.88, 0.001), 5.5, 2.88, 1000, 0, "steel", out string? err);
        Assert.Null(err);
        var p = f!.Projectiles[0];
        Assert.True(p.SubCellRadiusM > 0);
        Assert.InRange(p.MassKg, 0.97 * Math.PI * 1e-6 * 7850, Math.PI * 1e-6 * 7850); // the 24-gon outline's area
        for (int i = 0; i < 400 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.005);
        _out.WriteLine($"{p.Outcome}; sub-division {p.SubDivision} (node {w.BaseCellSizeM / p.SubDivision * 1000:F2} mm); {f}");
        Assert.Equal(EventFrameStatus.Settled, f.Status);
        Assert.True(p.SubDivision >= 8, "nodes at least 3 across the 2 mm pellet");
        Assert.Matches("pitted|embedded", p.Outcome);
        // The wall keeps its cells; the hit cell is damaged; the pellet is accounted for.
        var (hx, hy) = w.WorldToCell(6.005, 2.88);
        Assert.Equal(w.Materials.RequireId("steel"), w.MaterialAt(hx, hy));
        double dmg = 0;
        for (int y = hy - 1; y <= hy + 1; y++) for (int x = hx - 1; x <= hx + 2; x++) dmg = Math.Max(dmg, w.CellAt(x, y).Damage);
        _out.WriteLine($"max damage near the hit {dmg:F3}; loose particles {sim.Events.LooseParticles.Count}; off-scene {w.OffSceneMassKg:G3} kg");
        Assert.True(dmg > 0, "the pit shows as damage of the hit cell");
        Assert.True(sim.Events.LooseParticles.Count == 1 || w.OffSceneMassKg > 0);
        Assert.Equal(0, sim.Audit.Violations);
        sim.Dispose();
    }

    [Fact]
    public void SubCellPellet_PerforatesAThinHull_AndTheHoleVents()
    {
        // A 2.5 mm-radius steel pellet (half a 1 cm cell across) at 3 km/s into the 2 cm plastic hull of the tank ship, from outside.
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("tank-ship");
        var w = sim.World;
        sim.Step(0.1);
        var f = sim.Events.LaunchProjectile(Circle(1.8, 0.05, 0.0025), 1.8, 0.05, 0, 3000, "steel", out string? err);
        Assert.Null(err);
        var p = f!.Projectiles[0];
        for (int i = 0; i < 400 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.005);
        _out.WriteLine($"{p.Outcome}; {f}");
        Assert.True(p.Perforated, p.Outcome);
        // The pellet's own hole (below the grid's resolution) is a vent of its width through the slab;
        // whole-cell cracks it opened around it hand off as crack vents too.
        var vent = f.HandedOffVents.First(v => v.Name.StartsWith("hole-")); // (it may go on through the far hull too)
        Assert.Equal(2 * p.SubCellRadiusM * w.SlabDepthM, vent.AreaM2, 9);
        _out.WriteLine($"vents: {string.Join(", ", f.HandedOffVents.Select(v => $"{v.Name} {v.AreaM2 * 1e4:G3} cm2"))}");
        int cabin = sim.Gas.NodeAt(w.WorldToCell(1.8, 0.9).X, w.WorldToCell(1.8, 0.9).Y);
        double p0 = sim.Gas.NodePressure(cabin);
        sim.SlowDt = 1.0;
        for (int i = 0; i < 30; i++) sim.Step(1.0);
        double p1 = sim.Gas.NodePressure(cabin);
        _out.WriteLine($"cabin {p0:F0} -> {p1:F0} Pa in 30 s through the {vent.AreaM2 * 1e4:F0} cm2 hole; vented {vent.MassVentedKg:G3} kg");
        Assert.True(vent.MassVentedKg > 0);
        Assert.True(p1 < p0);
        Assert.Equal(0, sim.Audit.Violations);
        sim.Dispose();
    }

    private static int CountComponent(World w, int comp)
    {
        int n = 0;
        for (int y = 0; y < w.HeightCells; y++) for (int x = 0; x < w.WidthCells; x++) if (w.MaterialAt(x, y) != 0 && w.ComponentAt(x, y) == comp) n++;
        return n;
    }
}
