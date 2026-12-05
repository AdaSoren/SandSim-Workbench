using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;

namespace SandSim.Tests.Sim;

/// <summary>
/// 1c go / no-go: with gravity off, the same sand floats or drifts instead of
/// piling; a toward-a-point field pulls sand inward.
/// </summary>
public class Phase1cGravityTests
{
    private static readonly MaterialTable M = Phase1aSceneTests.Materials;
    private static int Sand => M.RequireId("sand");

    [Fact]
    public void GravityField_IsAVector_WithMatchingPotential()
    {
        var fields = new[]
        {
            GravityField.Down(9.81), GravityField.Uniform(3, -4), GravityField.None,
            GravityField.Point(1, 2, 9.81, 2.0, 0.3),
        };
        foreach (var g in fields)
        {
            // a = -grad(phi), checked by central differences.
            foreach (var (x, y) in new[] { (0.3, 0.7), (4.0, -1.0), (1.2, 2.5) })
            {
                const double h = 1e-5;
                var (ax, ay) = g.Acceleration(x, y);
                double gx = -(g.Potential(x + h, y) - g.Potential(x - h, y)) / (2 * h);
                double gy = -(g.Potential(x, y + h) - g.Potential(x, y - h)) / (2 * h);
                Assert.Equal(ax, gx, 4);
                Assert.Equal(ay, gy, 4);
            }
        }
        var (pax, pay) = GravityField.Point(0, 0, 9.81, 2.0, 0.01).Acceleration(2, 0);
        Assert.Equal(-9.81, pax, 2);
        Assert.Equal(0, pay, 9);
        Assert.Equal((0.0, -9.81), GravityField.Down().Acceleration(5, 5));
    }

    [Fact]
    public void ZeroG_SameSandFloats_InsteadOfPiling()
    {
        var down = Phase1aSceneTests.Ship("sealed-ship");
        var zeroG = Phase1aSceneTests.Ship("sealed-ship-zero-g");
        var start = Phase1bCaTests.CellsOf(zeroG, Sand);
        Assert.Equal(Phase1bCaTests.CellsOf(down, Sand), start); // the same sand

        var audit = Phase1bCaTests.Run(new Simulation(zeroG), 8.0);
        Phase1bCaTests.Run(new Simulation(down), 8.0);

        Assert.Equal(0, audit.EnergyGainCount);
        Assert.Equal(0, audit.MassDriftCount);
        // Floats: nothing moved, nothing reached the floor.
        Assert.Equal(start, Phase1bCaTests.CellsOf(zeroG, Sand));
        int floorRow = Phase1bCaTests.CellsOf(down, Sand).Max(c => c.Y);
        Assert.True(Phase1bCaTests.CellsOf(zeroG, Sand).Max(c => c.Y) < floorRow - 20, "zero-G sand should not reach the floor");
        // While the planetary copy piled on the floor.
        Assert.True(Phase1bCaTests.CellsOf(down, Sand).Average(c => c.Y) > start.Average(c => c.Y) + 20);
    }

    [Fact]
    public void ZeroG_PushedSandDrifts_AsABlock_AndStopsAtTheWall()
    {
        var w = Phase1aSceneTests.Ship("sealed-ship-zero-g");
        var start = Phase1bCaTests.CellsOf(w, Sand);
        foreach (var (x, y) in start)
            w.CellAt(x, y).VxMs = 0.5f; // a gentle push to the right
        w.MarkAllDirty();
        var sim = new Simulation(w);
        var audit = Phase1bCaTests.Run(sim, 2.0);
        var mid = Phase1bCaTests.CellsOf(w, Sand);
        double moved = (mid.Average(c => c.X) - start.Average(c => c.X)) * w.BaseCellSizeM;
        Assert.InRange(moved, 0.85, 1.05); // ~0.5 m/s for 2 s
        // Still a block: same rows, nothing fell.
        Assert.Equal(start.Min(c => c.Y), mid.Min(c => c.Y));
        Assert.Equal(start.Max(c => c.Y), mid.Max(c => c.Y));
        Assert.True(mid.Max(c => c.X) - mid.Min(c => c.X) <= start.Max(c => c.X) - start.Min(c => c.X) + 2);

        // Keeps drifting until it meets the right-hand wall, then stops (inelastic) without gaining energy.
        Phase1bCaTests.Run(sim, 20.0);
        var end = Phase1bCaTests.CellsOf(w, Sand);
        int wallX = (int)(13.8 / w.BaseCellSizeM);
        Assert.Equal(wallX - 1, end.Max(c => c.X));
        Assert.All(end, c => Assert.Equal(0f, w.CellAt(c.X, c.Y).VxMs));
        Assert.Equal(0, audit.EnergyGainCount);
        Assert.Equal(start.Count, end.Count);
    }

    [Fact]
    public void PointGravity_PullsSandInward()
    {
        var w = Phase1aSceneTests.Ship("sealed-ship-point");
        Assert.Equal(GravityMode.Point, w.Gravity.Mode);
        double px = w.Gravity.Px, py = w.Gravity.Py;
        double MeanDist() => Phase1bCaTests.CellsOf(w, Sand).Average(c =>
        {
            var (x, y) = w.CellCentre(c.X, c.Y);
            return Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
        });
        double MaxDist() => Phase1bCaTests.CellsOf(w, Sand).Max(c =>
        {
            var (x, y) = w.CellCentre(c.X, c.Y);
            return Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
        });
        int n = Phase1bCaTests.CellsOf(w, Sand).Count;
        double CentroidDist()
        {
            var cells = Phase1bCaTests.CellsOf(w, Sand);
            double mx = cells.Average(c => w.CellCentre(c.X, c.Y).X), my = cells.Average(c => w.CellCentre(c.X, c.Y).Y);
            return Math.Sqrt((mx - px) * (mx - px) + (my - py) * (my - py));
        }
        double d0 = MeanDist(), max0 = MaxDist(), c0 = CentroidDist();
        var audit = Phase1bCaTests.Run(new Simulation(w), 8.0);
        Assert.Equal(0, audit.EnergyGainCount);
        Assert.Equal(0, audit.MassDriftCount);
        Assert.Equal(n, Phase1bCaTests.CellsOf(w, Sand).Count);
        double d1 = MeanDist(), max1 = MaxDist(), c1 = CentroidDist();
        Assert.True(d1 < 0.6 * d0, $"mean distance {d0:F2} m -> {d1:F2} m");
        // The farthest grain came well inward, and the pile's centroid sits close to the point.
        // (A frictional pile at a 45 degree repose angle need not be a perfect disc.)
        Assert.True(max1 < 0.7 * max0, $"max distance {max0:F2} m -> {max1:F2} m");
        Assert.True(c1 < 0.5 * c0, $"centroid distance {c0:F2} m -> {c1:F2} m");
        // The point itself is covered and nothing piled on the floor.
        var (cx, cy) = ((int)(px / w.BaseCellSizeM), (int)(w.HeightCells - py / w.BaseCellSizeM));
        Assert.Equal(Sand, w.MaterialAt(cx, cy));
    }

    [Fact]
    public void ChangingGravity_IsBookedAsInjectedEnergy()
    {
        var w = Phase1aSceneTests.Ship("sealed-ship-zero-g");
        var sim = new Simulation(w);
        var tracker = new AuditTracker(1e-9, 1e-6, 1e-9);
        tracker.Record(Phase1bCaTests.Audit(w));
        sim.Step(0.5);
        sim.SetGravity(GravityField.Down());
        for (int i = 0; i < 30; i++) { sim.Step(0.1); tracker.Record(Phase1bCaTests.Audit(w)); }
        Assert.Equal(0, tracker.EnergyGainCount);
        Assert.True(Phase1bCaTests.CellsOf(w, Sand).Average(c => c.Y) > 140);
    }

    [Theory]
    [InlineData("sealed-ship")]
    [InlineData("sealed-ship-zero-g")]
    [InlineData("sealed-ship-point")]
    public void Harness_LoadsEachGravityScene(string id)
    {
        using var h = new SandSimHarness();
        h.LoadScene(id);
        var tracker = new AuditTracker();
        tracker.Record(h.ReadAudit());
        for (int i = 0; i < 10; i++) { h.Step(h.SuggestedDt); tracker.Record(h.ReadAudit()); }
        Assert.Equal(0, tracker.EnergyGainCount);
        Assert.Equal(0, tracker.MassDriftCount);
        var buf = new float[h.Grid.CellCount];
        Assert.True(h.ReadOverlay(OverlayKind.ComponentId, buf));
        Assert.True(h.ReadOverlay(OverlayKind.Speed, buf));
    }
}
