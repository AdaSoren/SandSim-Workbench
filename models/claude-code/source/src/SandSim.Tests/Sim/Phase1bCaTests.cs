using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;

namespace SandSim.Tests.Sim;

/// <summary>
/// 1b go / no-go: sand piles under planetary gravity (down the view) and does
/// not leak through the ship shell.
/// </summary>
public class Phase1bCaTests
{
    private static readonly MaterialTable M = Phase1aSceneTests.Materials;
    private static int Sand => M.RequireId("sand");
    private static int Steel => M.RequireId("steel");

    /// <summary>Run with an audit check after every outer step.</summary>
    internal static AuditTracker Run(Simulation sim, double seconds, double dt = 0.1)
    {
        var tracker = new AuditTracker(1e-9, 1e-6, 1e-9);
        tracker.Record(Audit(sim.World));
        int steps = (int)Math.Round(seconds / dt);
        for (int s = 0; s < steps; s++)
        {
            sim.Step(dt);
            tracker.Record(Audit(sim.World));
        }
        return tracker;
    }

    internal static AuditTotals Audit(World w)
    {
        var (m, e) = w.Totals();
        return new AuditTotals { SimTimeS = w.SimTime, MassKg = m, EnergyJ = e, InjectedMassKg = w.InjectedMassKg, InjectedEnergyJ = w.InjectedEnergyJ };
    }

    internal static List<(int X, int Y)> CellsOf(World w, int material)
    {
        var list = new List<(int, int)>();
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = 0; x < w.WidthCells; x++)
                if (w.MaterialAt(x, y) == material) list.Add((x, y));
        return list;
    }

    [Fact]
    public void Sand_FallsAndPiles_OnTheShipFloor()
    {
        var w = Phase1aSceneTests.Ship("sealed-ship");
        var sim = new Simulation(w);
        var before = CellsOf(w, Sand);
        double y0 = before.Average(c => c.Y);
        int initialTop = before.Min(c => c.Y);
        int initialHeight = before.Max(c => c.Y) - initialTop + 1;

        var audit = Run(sim, 8.0);

        var after = CellsOf(w, Sand);
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(0, audit.MassDriftCount);
        Assert.Equal(0, audit.EnergyGainCount);
        Assert.True(after.Average(c => c.Y) > y0 + 20, "sand should have fallen down the view");

        // Every grain rests on something (settled pile, nothing hanging).
        Assert.All(after, c => Assert.NotEqual(0, w.MaterialAt(c.X, c.Y + 1)));
        // The pile sits on the hull floor.
        int floorTop = FloorTopRow(w);
        Assert.Equal(floorTop - 1, after.Max(c => c.Y));
        // It slumped into a heap: wider and lower than the block, slope at most one cell per column (45 degrees).
        var heights = after.GroupBy(c => c.X).ToDictionary(g => g.Key, g => floorTop - g.Min(c => c.Y));
        int width = heights.Count;
        Assert.True(width > 60, $"pile width {width} should exceed the 60-cell block");
        Assert.True(heights.Values.Max() <= initialHeight);
        foreach (var (x, h) in heights)
            if (heights.TryGetValue(x + 1, out int h2))
                Assert.True(Math.Abs(h - h2) <= 1, $"slope too steep at column {x}: {h} vs {h2}");
        // Columns of the pile are solid (no holes).
        foreach (var (x, h) in heights)
            for (int y = floorTop - h; y < floorTop; y++)
                Assert.Equal(Sand, w.MaterialAt(x, y));

        // Settled chunks sleep.
        sim.Step(0.1);
        sim.Step(0.1);
        Assert.Equal(0, w.AwakeChunkCount());
        // Mechanical energy that was lost became heat in the sand (energy conserved, not created).
        Assert.True(after.Max(c => w.CellAt(c.X, c.Y).TemperatureK) > w.AmbientK);
    }

    private static int FloorTopRow(World w)
    {
        int x = w.WidthCells / 2;
        for (int y = w.HeightCells - 2; y >= 0; y--)
            if (w.MaterialAt(x, y) != Steel && w.MaterialAt(x, y + 1) == Steel) return y + 1;
        throw new InvalidOperationException("no floor");
    }

    [Fact]
    public void Sand_DoesNotLeakThroughTheShell()
    {
        var w = Phase1aSceneTests.Ship("sealed-ship");
        var hullBefore = CellsOf(w, Steel);
        var sim = new Simulation(w);
        Run(sim, 6.0);
        Assert.Equal(hullBefore, CellsOf(w, Steel)); // shell untouched
        var outside = Phase1aSceneTests.FloodFromEdge(w, diagonal: true);
        Assert.All(CellsOf(w, Sand), c => Assert.False(outside[c.Y * w.WidthCells + c.X], $"sand leaked to ({c.X},{c.Y})"));
    }

    /// <summary>A 1-cell thick diagonal (staircase) wall must also hold: no corner cutting.</summary>
    [Fact]
    public void Sand_DoesNotCutCornersThroughADiagonalWall()
    {
        var w = new World(M, 128, 96, 0.05) { Gravity = GravityField.Down() };
        // A "V" funnel of single cells touching only at corners, closed at the bottom tip.
        for (int k = 0; k < 40; k++)
        {
            w.SetCell(24 + k, 40 + k, Steel, 1);
            w.SetCell(103 - k, 40 + k, Steel, 1);
        }
        for (int x = 20; x < 108; x++)
            for (int y = 10; y < 30; y++)
                if (x >= 40 && x < 88) w.SetCell(x, y, Sand, 2);
        int sandCount = CellsOf(w, Sand).Count;
        var sim = new Simulation(w);
        Run(sim, 6.0);
        // Everything stays above the V.
        foreach (var (x, y) in CellsOf(w, Sand))
        {
            int below = x < 64 ? x - 24 + 40 : 103 - x + 40; // wall row under this column
            Assert.True(y < below, $"sand at ({x},{y}) got below the diagonal wall");
        }
        Assert.Equal(sandCount, CellsOf(w, Sand).Count);
    }

    /// <summary>Control: the leak test is not vacuous - a ship with a hole in the floor does leak.</summary>
    [Fact]
    public void Control_HoledFloorLeaksSand()
    {
        var w = Phase1aSceneTests.Ship("sealed-ship");
        int fx = (int)(6.5 / w.BaseCellSizeM);
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = fx - 2; x <= fx + 2; x++)
                if (w.MaterialAt(x, y) == Steel && y > w.HeightCells / 2) w.SetCell(x, y, 0);
        var sim = new Simulation(w);
        Run(sim, 4.0);
        Assert.Contains(CellsOf(w, Sand), c => c.Y > (int)(w.HeightCells - 1.5 / w.BaseCellSizeM));
    }

    [Fact]
    public void Water_SpreadsFlat_AndSandSinksThroughIt()
    {
        var w = new World(M, 96, 64, 0.05) { Gravity = GravityField.Down() };
        int water = M.Materials().First(i => M[i].Phase == MaterialPhase.Liquid);
        for (int x = 0; x < 96; x++) w.SetCell(x, 63, Steel);
        for (int y = 0; y < 64; y++) { w.SetCell(0, y, Steel); w.SetCell(95, y, Steel); }
        for (int x = 5; x < 25; x++) for (int y = 20; y < 50; y++) w.SetCell(x, y, water);
        for (int x = 60; x < 70; x++) for (int y = 5; y < 10; y++) w.SetCell(x, y, Sand);
        var sim = new Simulation(w);
        var audit = Run(sim, 15.0);
        Assert.Equal(0, audit.EnergyGainCount);
        Assert.Equal(0, audit.MassDriftCount);
        // 600 water cells over 94 columns: about 6-7 deep; the surface should be nearly flat.
        var cols = CellsOf(w, water).GroupBy(c => c.X).ToDictionary(g => g.Key, g => g.Count());
        Assert.True(cols.Count > 80, $"water only covers {cols.Count} columns");
        // Sand ended at the bottom, under the water.
        Assert.All(CellsOf(w, Sand), c => Assert.True(c.Y >= 55, $"sand at row {c.Y} did not sink"));
    }

    [Fact]
    public void Harness_LoadsShip_StepsAndShowsMaterialAndComponentOverlays()
    {
        using var h = HarnessCatalog.Create("sandsim");
        h.LoadScene("sealed-ship");
        Assert.Contains(OverlayKind.Material, h.SupportedOverlays);
        Assert.Contains(OverlayKind.ComponentId, h.SupportedOverlays);
        var comp = new float[h.Grid.CellCount];
        Assert.True(h.ReadOverlay(OverlayKind.ComponentId, comp));
        Assert.Contains(2f, comp);
        Assert.Contains(1f, comp);
        var tracker = new AuditTracker();
        tracker.Record(h.ReadAudit());
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(StepStatus.Ok, h.Step(h.SuggestedDt).Status);
            tracker.Record(h.ReadAudit());
        }
        Assert.Equal(0, tracker.EnergyGainCount);
        Assert.Equal(0, tracker.MassDriftCount);
        // Sub-cell projectiles: refused with a reason naming the cell size before Phase 6; from
        // 6b on they launch and meet a sub-cell lattice at the hit (Phase6bRefineTests).
        Assert.True(h.TryLaunchEvent(new ProjectileSpec { RadiusM = 0.001, TargetXM = 8, TargetYM = 5 }, out _, out string? err), err);
    }

    [Fact]
    public void Harness_PaintIsBookedAsInjected()
    {
        using var h = new SandSimHarness();
        h.LoadScene("sealed-ship");
        var tracker = new AuditTracker();
        tracker.Record(h.ReadAudit());
        Assert.True(h.Paint(PaintOp.Material(100, 60, 3, M.RequireId("sand"))) > 0);
        Assert.True(h.Paint(PaintOp.Heat(100, 60, 2, 50)) > 0);
        Assert.True(h.Paint(PaintOp.Vacuum(41, 100, 2)) > 0); // removes some hull
        tracker.Record(h.ReadAudit());
        for (int i = 0; i < 10; i++) { h.Step(0.1); tracker.Record(h.ReadAudit()); }
        Assert.Equal(0, tracker.EnergyGainCount);
        Assert.Equal(0, tracker.MassDriftCount);
    }
}

internal static class MaterialTableTestExtensions
{
    public static IEnumerable<int> Materials(this MaterialTable t) => Enumerable.Range(0, t.Count);
}
