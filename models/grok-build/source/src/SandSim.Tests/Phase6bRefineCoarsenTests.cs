using System;
using System.Linq;
using System.Numerics;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>6b go / no-go: a small projectile vs a large structure is fine only near the hit; coarsening on
/// handoff conserves mass and does not gain energy.</summary>
public class Phase6bRefineCoarsenTests
{
    private static double Ke(World w) => w.Bodies.Shards.Sum(s => 0.5 * s.Mass * s.Velocity.LengthSquared());

    [Fact]
    public void Bullet_vs_LargePlate_FineOnlyNearHit_CoarsenOnHandoff_ConservesMass_NoEnergyGain()
    {
        // 5.12 × 2.56 m scene. An 8 cm aluminium wall, 2.56 m tall, authored at rung 2 (4 cm cells), held at its
        // top and bottom; everything else in the scene is rung 2 too.
        var scene = new RungScene(8, 4, 0.01, 2, MaterialTable.CreateDefault(), defaultOwner: 2);
        var coarse = scene.Layers[2]; var fine = scene.Layers[0];
        var wall = coarse.Components.Add(1, "wall");
        fine.Components.Add(1, "wall");
        var bullet = fine.Components.Add(2, "bullet");
        SceneBuilder.FillRect(coarse, 64, 0, 66, 64, MaterialIds.Aluminium, wall.Id);
        coarse.BuildBonds(0, 0, 128, 64);
        var start = scene.Measure();
        int coarseWallCells = coarse.CountMaterial(MaterialIds.Aluminium);

        // The bullet is aimed at base cell (256, 160): refine that slot and its neighbours, nothing else.
        var refined = scene.RefineAround(256, 160, 1);
        Assert.Equal(9, refined.Count);
        Assert.Equal(9, Enumerable.Range(0, 8).SelectMany(sx => Enumerable.Range(0, 4).Select(sy => (sx, sy))).Count(s => scene.Owner(s.sx, s.sy) == 0));
        Assert.Equal(2, scene.Owner(4, 0)); // the far part of the wall is never refined
        Assert.Equal(8 * 192, fine.CountMaterial(MaterialIds.Aluminium)); // 3 slots of wall at 1 cm, 8 cm thick
        Assert.Equal(32, coarse.CountMaterial(MaterialIds.Aluminium)); // only slot (4,0) left coarse
        Assert.True(Math.Abs(scene.Measure().Mass - start.Mass) <= 1e-12 * start.Mass);
        Assert.True(scene.Measure().Energy <= start.Energy * (1 + 1e-12));

        // Event in the fine layer. The wall is held where it meets the coarse rest of the structure (top of the
        // refined region) and at the scene floor.
        var ev = EventSolver.Open(fine, 0, 256, 160,
            (x, y) => fine.GetMaterial(x, y) == MaterialIds.Aluminium && (y < 68 || y >= 252), "bullet vs wall");
        ev.Settings.SettleSteps = 20; ev.Settings.SettleTime = 1e-3; ev.Settings.MaxDt = 1e-4;
        ev.AddProjectile(MaterialIds.Wall, 246, 159, 2, 2, new Vector2(200, 0), bullet.Id);
        double bulletMass = 4 * fine.CellMass(MaterialIds.Wall, 0);
        var armed = scene.Measure(); // + the bullet's own mass and heat (the audit's energy is thermal)
        double bulletKe = 0.5 * bulletMass * 200 * 200;
        Assert.True(ev.RunUntilSettled());
        Assert.True(ev.Steps > 0);

        // Damage only near the hit.
        var damaged = Enumerable.Range(0, 256).SelectMany(y => Enumerable.Range(256, 8).Select(x => (x, y)))
            .Where(p => fine.GetCell(p.x, p.y).Damage > 0 || (fine.GetCell(p.x, p.y).IsEmpty && scene.Owner(p.x >> 6, p.y >> 6) == 0)).ToList();
        Assert.NotEmpty(damaged);
        Assert.All(damaged, p => Assert.InRange(p.y, 128, 191));

        var preCoarsen = scene.Measure();
        var (back, kept) = scene.CoarsenOnHandoff();
        var end = scene.Measure();

        // Only the hit slot stays fine; the other eight go back to rung 2.
        Assert.Equal(new[] { (4, 2) }, kept.ToArray());
        Assert.Equal(8, back.Count);
        Assert.Equal(1, Enumerable.Range(0, 8).SelectMany(sx => Enumerable.Range(0, 4).Select(sy => (sx, sy))).Count(s => scene.Owner(s.sx, s.sy) == 0));
        Assert.Equal(32 * 3, coarse.CountMaterial(MaterialIds.Aluminium)); // slots (4,0), (4,1), (4,3)
        Assert.True(coarse.CountBonds() > 0);

        // Mass: exact through refine, event and coarsen (the bullet joined the books as a participant).
        Assert.True(Math.Abs(end.Mass - preCoarsen.Mass) <= 1e-12 * end.Mass, $"{preCoarsen.Mass:R} -> {end.Mass:R}");
        Assert.True(Math.Abs(end.Mass - (start.Mass + bulletMass)) <= 1e-12 * end.Mass);
        // Energy: coarsening never gains, and the whole run never exceeds start + the bullet's kinetic energy.
        Assert.True(end.Energy <= preCoarsen.Energy * (1 + 1e-12), $"{preCoarsen.Energy:R} -> {end.Energy:R}");
        // (Thermal books plus the kinetic energy still in flight; no more than went in.)
        Assert.True(end.Energy + Ke(fine) <= armed.Energy + bulletKe + 1e-9 * armed.Energy, $"{end.Energy + Ke(fine) - armed.Energy:R} J gained vs {bulletKe:R} J in");
    }
}
