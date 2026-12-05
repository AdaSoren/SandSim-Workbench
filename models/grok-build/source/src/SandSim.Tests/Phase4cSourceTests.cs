using System;
using System.Linq;
using System.Numerics;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>4c go / no-go: a bullet vs a plate breaks or pits as expected; a laser heats, cuts or vaporises the
/// first surface and the coarse field gains that vapour; in vacuum the departing mass imparts recoil.</summary>
public class Phase4cSourceTests
{
    private static void Quick(EventSolver ev)
    {
        // No gas to settle in these scenes: a short quiet window is enough.
        ev.Settings.SettleSteps = 20; ev.Settings.SettleTime = 1e-3; ev.Settings.MaxDt = 1e-4;
    }

    /// <summary>Aluminium plate (x 120.., y 40..88, 1 cm cells, held at its top and bottom 4 rows) in vacuum,
    /// struck at 300 m/s by a 3×3 cm steel slug aimed at its middle.</summary>
    private static (World w, EventSolver ev, ushort bullet, ConservationAudit.Totals start) Shoot(int thickness)
    {
        var world = new World(4, 2, 0.01, MaterialTable.CreateDefault());
        SceneBuilder.FillRect(world, 0, 0, 256, 128, MaterialIds.Vacuum);
        var plate = world.Components.Add(1, "plate");
        var bullet = world.Components.Add(2, "bullet");
        SceneBuilder.FillRect(world, 120, 40, 120 + thickness, 88, MaterialIds.Aluminium, plate.Id);
        world.BuildBonds(0, 0, 256, 128);
        var start = ConservationAudit.Measure(world);
        var ev = EventSolver.Open(world, 0, 120, 64,
            (x, y) => world.GetMaterial(x, y) == MaterialIds.Aluminium && (y < 44 || y >= 84), "bullet strike");
        Quick(ev);
        ev.AddProjectile(MaterialIds.Wall, 110, 62, 3, 3, new Vector2(300, 0), bullet.Id);
        return (world, ev, bullet.Id, start);
    }

    private static int OpenRows(World w, int x0, int x1)
        => Enumerable.Range(40, 48).Count(y => Enumerable.Range(x0, x1 - x0).All(x => w.GetCell(x, y).IsEmpty));

    [Fact]
    public void Bullet_ThinPlate_IsPerforated_BulletPassesThrough()
    {
        var (world, ev, bulletId, start) = Shoot(2);
        Assert.True(ev.RunUntilSettled());
        Assert.True(ev.BrokenBonds > 0);
        int open = OpenRows(world, 120, 122);
        Assert.InRange(open, 1, 12); // a bullet-sized hole, not a shattered plate
        var b = ev.Shards.Single(s => s.ComponentIds.Contains(bulletId));
        Assert.True(b.Position.X > 1.22f, $"bullet at {b.Position}");
        Assert.InRange(b.Velocity.X, 10f, 299f); // slowed by the plate
        // Body participant's mass joined the books; nothing else changed mass.
        Assert.Equal(start.Mass + 9 * world.CellMass(MaterialIds.Wall, 0), ConservationAudit.Measure(world).Mass, 6);
    }

    [Fact]
    public void Bullet_ThickPlate_IsPitted_NotPerforated()
    {
        var (world, ev, bulletId, _) = Shoot(8);
        Assert.True(ev.RunUntilSettled());
        Assert.Equal(0, OpenRows(world, 120, 128));
        for (int y = 40; y < 88; y++) Assert.False(world.GetCell(127, y).IsEmpty); // back face intact
        // A permanent dent in the struck face (plastic flow, stamped as residual displacement and damage),
        // much deeper than any bulge of the back face.
        double pit = ev.ResidualDisplacement.Where(k => k.Key.x == 120).Max(k => k.Value.X);
        double bulge = ev.ResidualDisplacement.Where(k => k.Key.x == 127).Select(k => k.Value.X).DefaultIfEmpty(0).Max();
        Assert.InRange(pit, 0.005, 0.04);
        Assert.True(bulge < 0.5 * pit, $"pit {pit} m, back bulge {bulge} m");
        Assert.Contains(Enumerable.Range(58, 10), y => world.GetCell(120, y).Damage > 0);
        var b = ev.Shards.Single(s => s.ComponentIds.Contains(bulletId));
        Assert.True(b.Position.X < 1.20f && b.Velocity.X <= 0, $"bullet at {b.Position} moving {b.Velocity}");
    }

    /// <summary>Plastic target in vacuum (closed scene edge, so vapour stays on the books in the field);
    /// laser from x = 0.2 m along +x at y = 0.625 m (row 62).</summary>
    private static (World w, EventSolver ev, ConservationAudit.Totals start) Laser(bool freeBlock, double power, double duration)
    {
        var world = new World(2, 2, 0.01, MaterialTable.CreateDefault());
        SceneBuilder.FillRect(world, 0, 0, 128, 128, MaterialIds.Vacuum);
        var t = world.Components.Add(1, "target");
        if (freeBlock) SceneBuilder.FillRect(world, 60, 60, 64, 64, MaterialIds.Plastic, t.Id);
        else SceneBuilder.FillRect(world, 60, 30, 64, 100, MaterialIds.Plastic, t.Id);
        world.BuildBonds(0, 0, 128, 128);
        var start = ConservationAudit.Measure(world);
        var ev = EventSolver.Open(world, 0, 60, 62, (x, y) => !freeBlock && (y < 34 || y >= 96), "laser");
        Quick(ev);
        ev.Lasers.Add(new LaserSource { Origin = new Vector2(0.2f, 0.625f), Direction = new Vector2(1, 0), Power = power, Duration = duration });
        return (world, ev, start);
    }

    [Fact]
    public void Laser_ShortPulse_HeatsOnlyTheFirstSurface()
    {
        var (world, ev, start) = Laser(false, 1e7, 2e-3);
        Assert.True(ev.RunUntilSettled());
        var plastic = world.Materials[MaterialIds.Plastic];
        double absorbed = 1e7 * 2e-3 * plastic.Emissivity;
        Assert.Equal(absorbed, ev.Injected, 6);
        Assert.Equal(293.15 + absorbed / (world.CellMass(MaterialIds.Plastic, 0) * plastic.HeatCapacity), world.GetCell(60, 62).Temperature, 6);
        Assert.Equal(293.15, world.GetCell(61, 62).Temperature, 9);
        Assert.Equal(293.15, world.GetCell(60, 61).Temperature, 9);
        Assert.Equal(0, ev.Vaporised);
        var end = ConservationAudit.Measure(world);
        Assert.Equal(start.Mass, end.Mass, 9);
        Assert.Equal(start.Energy + absorbed, end.Energy, 3);
    }

    [Fact]
    public void Laser_LongPulse_VaporisesThrough_AndTheCoarseFieldGainsThatVapour()
    {
        var (world, ev, start) = Laser(false, 1e8, 5e-3);
        Assert.True(ev.RunUntilSettled());
        Assert.Equal(4, ev.Vaporised); // cut through the 4 cm plate along the beam
        for (int x = 60; x < 64; x++) Assert.True(world.GetCell(x, 62).IsEmpty);
        Assert.False(world.GetCell(60, 61).IsEmpty); // only the beam row
        Assert.False(world.GetCell(60, 63).IsEmpty);
        double cellMass = world.CellMass(MaterialIds.Plastic, 0);
        Assert.Equal(4 * cellMass, ev.VapourMass, 9);
        Assert.Equal(4 * cellMass, world.Gas.TotalSpeciesMass(SpeciesTable.VapourOf(MaterialIds.Plastic)), 9);
        var end = ConservationAudit.Measure(world);
        Assert.Equal(start.Mass, end.Mass, 9);
        Assert.True(end.Energy <= start.Energy + ev.Injected + 1e-9 * start.Energy); // vapour KE leaves the books
    }

    [Fact]
    public void Laser_FreeBlockInVacuum_DepartingVapourImpartsRecoilAlongTheBeam()
    {
        var (world, ev, _) = Laser(true, 1e8, 1.7e-3);
        Assert.True(ev.RunUntilSettled());
        Assert.True(ev.Vaporised >= 1);
        Assert.True(ev.RecoilImpulse.X > 0 && Math.Abs(ev.RecoilImpulse.Y) < 1e-9);
        // The remaining block left the event as shard(s) moving along the beam with (at least) that momentum.
        double px = ev.Shards.Sum(s => s.BodyMass * s.Velocity.X);
        double py = ev.Shards.Sum(s => s.BodyMass * s.Velocity.Y);
        Assert.InRange(px, 0.9 * ev.RecoilImpulse.X, 1.5 * ev.RecoilImpulse.X); // vapour pressure adds a little
        Assert.True(Math.Abs(py) < 0.2 * px);
        Assert.Equal(16 - ev.Vaporised, ev.Shards.Sum(s => s.Cells.Length));
    }
}
