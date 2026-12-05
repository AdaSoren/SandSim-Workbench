using System;
using System.Linq;
using System.Numerics;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>Round 2: refine a uniform world below its cell size around a sub-cell projectile's path.</summary>
public class Round2RefinedWindowTests
{
    /// <summary>The tools' hull-section scene (1 cm cells): 2 cm aluminium cabin with air at 1 atm, vacuum outside.</summary>
    private static World Hull()
    {
        var world = new World(4, 2, 0.01, MaterialTable.CreateDefault()) { Edge = SceneEdge.OpenToVacuum, Gravity = GravityField.None };
        SceneBuilder.FillRect(world, 0, 0, 256, 128, MaterialIds.Vacuum);
        var hull = world.Components.Add(1, "hull");
        SceneBuilder.Shell(world, 120, 16, 248, 112, 2, MaterialIds.Aluminium, hull.Id);
        world.BuildBonds(0, 0, 256, 128);
        world.Gas.FillRegion((x, y) => x >= 122 && x < 246 && y >= 18 && y < 110, SpeciesTable.Air, Scenes.OneAtmosphere, Scenes.RoomTemperature);
        return world;
    }

    private static double Total(params World[] ws) => ws.Sum(w => ConservationAudit.Measure(w).Mass);
    private static double Energy(params World[] ws) => ws.Sum(w => ConservationAudit.Measure(w).Energy);

    [Fact]
    public void Refine_IsExact_KeepsCracks_AndCoarsenRestoresTheWorld()
    {
        var w = Hull();
        // A crack in the left wall at row 60: break the coarse bonds between rows 59 and 60.
        for (int x = 120; x < 122; x++) for (int b = 0; b < BondDirs.Count; b++)
            if (BondDirs.Dy[b] == 1) w.ClearBondForTest(x, 59, b);
        for (int x = 119; x < 123; x++) if (w.HasBond(x, 59, 3)) w.ClearBondForTest(x, 59, 3);
        int coarseBonds = w.CountBonds();
        double m0 = Total(w), e0 = Energy(w);
        var hash0 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(WorldSnapshot.Full(w)));

        var win = RefinedWindow.Refine(w, 4, 100, 40, 140, 80);
        Assert.Equal((96, 32, 144, 80), (win.X0, win.Y0, win.X1, win.Y1)); // aligned to 16 coarse cells (64 / K)
        Assert.Equal(0.0025, win.Fine.BaseCellSize, 12);
        Assert.Equal(2 * 48 * 16, win.Fine.CountMaterial(MaterialIds.Aluminium)); // 2 × 48 coarse wall cells × 16
        Assert.True(w.IsForeign!(120, 50));
        Assert.True(Math.Abs(Total(w, win.Fine) - m0) <= 1e-12 * m0);
        Assert.True(Math.Abs(Energy(w, win.Fine) - e0) <= 1e-12 * e0);
        // The crack stays a crack at the fine level: no bond crosses fine rows (59·4+3) → (60·4).
        int fy = (59 - 32) * 4 + 3;
        for (int fx = 0; fx < win.Fine.WidthInCells; fx++)
            for (int b = 0; b < BondDirs.Count; b++)
                if (BondDirs.Dy[b] == 1) Assert.False(win.Fine.HasBond(fx, fy, b), $"bond across the crack at fine ({fx},{fy})");
        // Air pressure is the same in the fine cabin cells.
        Assert.Equal(Scenes.OneAtmosphere, win.Fine.Gas.PressureAt((130 - 96) * 4 / 8, (60 - 32) * 4 / 8), 3);

        Assert.True(win.TryCoarsen());
        Assert.Equal(coarseBonds, w.CountBonds());
        Assert.True(Math.Abs(Total(w) - m0) <= 1e-12 * m0);
        Assert.True(Energy(w) <= e0 * (1 + 1e-12));
        var reference = Hull();
        for (int y = 0; y < 128; y++) for (int x = 0; x < 256; x++)
            Assert.Equal(reference.GetCell(x, y).MaterialId, w.GetCell(x, y).MaterialId);
        Assert.Equal(0, win.Fine.CountMaterial(MaterialIds.Aluminium));
        _ = hash0;
    }

    [Fact]
    public void GasCouplesAcrossTheWindowEdge_Exactly()
    {
        var w = Hull();
        var win = RefinedWindow.Refine(w, 4, 160, 48, 176, 64); // a box inside the cabin
        // Pressurise only the fine side: double its air, then couple with the slow layers.
        foreach (var b in win.Fine.Gas.Blocks)
            for (int i = 0; i < CoarseBlock.CellCount; i++)
            {
                for (int s = 0; s < win.Fine.Gas.Species.Count; s++) b.SpeciesMass[i * win.Fine.Gas.Species.Count + s] *= 2;
                b.Energy[i] *= 2; win.Fine.Gas.UpdateDerived(b, i);
            }
        double m0 = Total(w, win.Fine), e0 = Energy(w, win.Fine);
        var slowC = new SlowLayer(w, 0.1); var slowF = new SlowLayer(win.Fine, 0.1);
        for (int i = 0; i < 100; i++) { slowC.Step(); slowF.Step(); win.CoupleGas(); }
        double pIn = win.Fine.Gas.PressureAt(4, 4), pOut = w.Gas.PressureAt(200 / 8, 90 / 8);
        Assert.True(Math.Abs(pIn - pOut) < 0.01 * pOut, $"inside {pIn} Pa, outside {pOut} Pa");
        Assert.True(win.CoupledMass < 0); // fine → coarse
        Assert.True(Math.Abs(Total(w, win.Fine) - m0) <= 1e-12 * m0);
        Assert.True(Energy(w, win.Fine) <= e0 * (1 + 1e-12));
    }

    [Fact]
    public void SubCellBullet_InTheFineWindow_PitsTheHullLocally()
    {
        var w = Hull();
        // A 5 mm steel slug at 600 m/s from x = 1.00 m toward the left wall (x 1.20–1.22 m) at y = 0.30 m.
        var win = RefinedWindow.Refine(w, 4, 96, 16, 144, 48);
        var f = win.Fine;
        int fx0 = (100 - win.X0) * 4, fy0 = (30 - win.Y0) * 4;
        var ev = EventSolver.Open(f, 0, fx0, fy0, AnchorSpec.ByMaterial() with { BorderWidth = 2 }, "sub-cell bullet");
        ev.Settings.SettleSteps = 20; ev.Settings.SettleTime = 1e-3; ev.Settings.MaxDt = 1e-4;
        var bullet = f.Components.Add(2, "bullet");
        ev.AddProjectile(MaterialIds.Wall, fx0, fy0, 2, 2, new Vector2(600, 0), bullet.Id);
        ev.RunUntilSettled();
        // A 5 mm slug at 600 m/s pits 2 cm of aluminium (penetration ~ L·√(ρp/ρt) ≈ 8 mm), it does not
        // perforate it: bonds break and cells take damage only near the impact, resolved at 2.5 mm.
        Assert.True(ev.BrokenBonds > 0);
        int wx0 = (120 - win.X0) * 4, impactY = fy0 + 1;
        var damaged = Enumerable.Range(0, f.HeightInCells).SelectMany(y => Enumerable.Range(wx0, 8).Select(x => (x, y)))
            .Where(p => !f.GetCell(p.x, p.y).IsEmpty && f.GetCell(p.x, p.y).Damage > 6553).ToList(); // > 10 %
        Assert.NotEmpty(damaged);
        Assert.All(damaged, p => Assert.InRange(p.y, impactY - 12, impactY + 12)); // within 3 cm of the hit
        // (Bending also leaves slight plastic damage, < 10 %, along the span to the window border, where the fine
        // lattice is clamped; see NOTES, round 2.)
        Assert.True(Enumerable.Range(0, f.HeightInCells).All(y => !f.GetCell(wx0 + 7, y).IsEmpty)); // back face intact
    }
}
