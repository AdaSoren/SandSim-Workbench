using System.Linq;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>1b go / no-go: sand piles under planetary gravity (down the view) and does not leak
/// through the ship shell.</summary>
public class Phase1bGravityDownTests
{
    internal static int RunUntilAsleep(World world, int maxSteps, double? expectedMass = null)
    {
        for (int i = 0; i < maxSteps; i++)
        {
            CellularAutomaton.Step(world);
            if (expectedMass.HasValue)
                Assert.Equal(expectedMass.Value, world.TotalMass(), 6);
            if (world.AwakeChunkCount == 0)
                return i + 1;
        }
        return -1;
    }

    [Fact]
    public void SandPilesOnShipFloor_ConservesMass_StaysInsideShell_AndSleeps()
    {
        var world = Scenes.SealedShip(out var s);
        Assert.Equal(GravityKind.Uniform, world.Gravity.Kind);
        double mass = world.TotalMass();
        int sand = world.CountMaterial(MaterialIds.Sand);
        int floorY = s.Y1 - s.Thickness - 1;

        int steps = RunUntilAsleep(world, 3000, mass);
        Assert.True(steps > 0, "Scene never settled (chunks never slept).");

        Assert.Equal(sand, world.CountMaterial(MaterialIds.Sand));
        int maxH = 0;
        for (int y = 0; y < world.HeightInCells; y++)
        for (int x = 0; x < world.WidthInCells; x++)
        {
            ushort m = world.GetMaterial(x, y);
            if (s.IsShell(x, y))
            {
                Assert.Equal(MaterialIds.Wall, m);
                Assert.Equal(s.HullId, world.GetComponentId(x, y));
            }
            if (m != MaterialIds.Sand) continue;
            Assert.True(s.IsInterior(x, y), $"Sand leaked to ({x},{y}).");
            Assert.Equal(s.CargoId, world.GetComponentId(x, y)); // component id travels with the grain
            // Resting: nothing empty below or diagonally below.
            Assert.NotEqual(MaterialIds.Vacuum, world.GetMaterial(x, y + 1));
            Assert.NotEqual(MaterialIds.Vacuum, world.GetMaterial(x - 1, y + 1));
            Assert.NotEqual(MaterialIds.Vacuum, world.GetMaterial(x + 1, y + 1));
            maxH = System.Math.Max(maxH, floorY - y + 1);
        }
        // It is a pile on the floor: sand reaches the floor and spreads wider than the 90-cell block,
        // column heights rise to a single peak then fall (a heap, not a block or a layer), and the
        // centre of mass moved down.
        var heights = new int[world.WidthInCells];
        long sumY = 0;
        for (int x = 0; x < world.WidthInCells; x++)
        for (int y = 0; y < world.HeightInCells; y++)
            if (world.GetMaterial(x, y) == MaterialIds.Sand) { heights[x]++; sumY += y; }
        int floorSand = 0;
        for (int x = 0; x < world.WidthInCells; x++)
            if (world.GetMaterial(x, floorY) == MaterialIds.Sand) floorSand++;
        Assert.True(floorSand > 90, $"floor sand {floorSand}");
        int peak = System.Array.IndexOf(heights, heights.Max());
        for (int x = 1; x <= peak; x++) Assert.True(heights[x] >= heights[x - 1], $"not a heap at x={x}");
        for (int x = peak + 1; x < heights.Length; x++) Assert.True(heights[x] <= heights[x - 1], $"not a heap at x={x}");
        Assert.True(maxH > 1 && maxH < s.Y1 - s.Y0, $"pile height {maxH}");
        double meanYBefore = (s.SandY0 + s.SandY1 - 1) / 2.0;
        Assert.True((double)sumY / sand > meanYBefore + 20, "Centre of mass should fall well below the start.");
    }

    [Fact]
    public void ThinOneCellShell_FullOfSand_DoesNotLeak()
    {
        var world = new World(2, 2, 0.05, MaterialTable.CreateDefault());
        var hull = world.Components.Add(1, "hull");
        var cargo = world.Components.Add(1, "cargo");
        // One-cell shell with an inner diagonal stair of wall cells (corner-cutting hazard).
        SceneBuilder.Shell(world, 10, 10, 110, 110, 1, MaterialIds.Wall, hull.Id);
        for (int i = 0; i < 30; i++)
            world.SetCell(40 + i, 80 - i, MaterialIds.Wall, hull.Id);
        SceneBuilder.FillRect(world, 11, 11, 109, 60, MaterialIds.Sand, cargo.Id);
        for (int i = 0; i < 30; i++)
            world.SetCell(40 + i, 80 - i, MaterialIds.Wall, hull.Id);
        double mass = world.TotalMass();
        int sand = world.CountMaterial(MaterialIds.Sand);

        Assert.True(RunUntilAsleep(world, 3000, mass) > 0);
        Assert.Equal(sand, world.CountMaterial(MaterialIds.Sand));
        for (int y = 0; y < world.HeightInCells; y++)
        for (int x = 0; x < world.WidthInCells; x++)
            if (world.GetMaterial(x, y) == MaterialIds.Sand)
                Assert.True(x > 10 && x < 109 && y > 10 && y < 109, $"Sand leaked to ({x},{y}).");
    }

    [Fact]
    public void DirtyRects_SettledChunksSleep_AndStepsOnlyVisitDirtyCells()
    {
        var world = Scenes.SealedShip(out _);
        // The first step after authoring visits the authored (dirty) cells; once motion is under way
        // only the dirty rects around moving sand are visited.
        for (int i = 0; i < 20; i++) CellularAutomaton.Step(world);
        var mid = CellularAutomaton.Step(world);
        Assert.True(mid.Moves > 0);
        Assert.True(mid.CellsVisited < world.WidthInCells * world.HeightInCells / 2,
            $"A step should not scan the whole grid (visited {mid.CellsVisited}).");
        Assert.True(RunUntilAsleep(world, 3000) > 0);
        var idle = CellularAutomaton.Step(world);
        Assert.Equal(0, idle.ActiveChunks);
        Assert.Equal(0, idle.CellsVisited);
    }

    [Fact]
    public void Liquid_FlowsFlat_AndDenserSandSinksThroughIt()
    {
        var world = new World(2, 1, 0.05, MaterialTable.CreateDefault());
        SceneBuilder.Shell(world, 0, 0, 128, 64, 2, MaterialIds.Wall, 0);
        SceneBuilder.FillRect(world, 10, 20, 40, 50, MaterialIds.Water);
        SceneBuilder.FillRect(world, 60, 5, 70, 15, MaterialIds.Sand);
        double mass = world.TotalMass();
        int water = world.CountMaterial(MaterialIds.Water);
        Assert.True(RunUntilAsleep(world, 5000, mass) > 0);
        Assert.Equal(water, world.CountMaterial(MaterialIds.Water));
        // Water spread across the floor: depth is shallow everywhere (900 cells over 124 columns => ~7-8 rows).
        int topWater = int.MaxValue;
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 128; x++)
                if (world.GetMaterial(x, y) == MaterialIds.Water) topWater = System.Math.Min(topWater, y);
        Assert.True(topWater >= 61 - 12, $"Water did not level out (top row {topWater}).");
        // No sand cell sits above a water cell.
        for (int y = 0; y < 63; y++)
            for (int x = 0; x < 128; x++)
                if (world.GetMaterial(x, y) == MaterialIds.Sand)
                    Assert.NotEqual(MaterialIds.Water, world.GetMaterial(x, y + 1));
    }
}
