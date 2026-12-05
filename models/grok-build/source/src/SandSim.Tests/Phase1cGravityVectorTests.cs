using System;
using System.Numerics;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>1c go / no-go: with gravity off, the same sand floats or drifts instead of piling;
/// a toward-a-point field pulls sand inward.</summary>
public class Phase1cGravityVectorTests
{
    private static double MeanDistanceToPoint(World world, double px, double py)
    {
        double sum = 0; int n = 0;
        for (int y = 0; y < world.HeightInCells; y++)
        for (int x = 0; x < world.WidthInCells; x++)
            if (world.GetMaterial(x, y) == MaterialIds.Sand)
            {
                sum += Math.Sqrt((x + 0.5 - px) * (x + 0.5 - px) + (y + 0.5 - py) * (y + 0.5 - py));
                n++;
            }
        return sum / n;
    }

    [Fact]
    public void GravityOff_SameSandFloats_DoesNotPile()
    {
        var world = Scenes.SealedShip(out var s);
        world.Gravity = GravityField.None;
        double mass = world.TotalMass();
        for (int i = 0; i < 500; i++)
        {
            CellularAutomaton.Step(world);
            Assert.Equal(mass, world.TotalMass(), 6);
        }
        int floorY = s.Y1 - s.Thickness - 1;
        for (int y = 0; y < world.HeightInCells; y++)
        for (int x = 0; x < world.WidthInCells; x++)
        {
            bool inBlock = x >= s.SandX0 && x < s.SandX1 && y >= s.SandY0 && y < s.SandY1;
            Assert.Equal(inBlock, world.GetMaterial(x, y) == MaterialIds.Sand);
            if (y == floorY) Assert.NotEqual(MaterialIds.Sand, world.GetMaterial(x, y));
        }
        Assert.Equal(0, world.AwakeChunkCount); // nothing to do, everything sleeps
    }

    [Fact]
    public void SwitchingGravityOn_AfterFloating_WakesAndPiles()
    {
        var world = Scenes.SealedShip(out var s);
        world.Gravity = GravityField.None;
        Phase1bGravityDownTests.RunUntilAsleep(world, 100);
        world.Gravity = GravityField.Down();
        world.MarkDirtyRect(0, 0, world.WidthInCells - 1, world.HeightInCells - 1);
        Assert.True(Phase1bGravityDownTests.RunUntilAsleep(world, 3000) > 0);
        Assert.Equal(MaterialIds.Sand, world.GetMaterial((s.SandX0 + s.SandX1) / 2, s.Y1 - s.Thickness - 1));
    }

    private static void AssertNoSandOnFloorCeilingOrOutside(World world, Scenes.ShipLayout s)
    {
        for (int x = 0; x < world.WidthInCells; x++)
        {
            Assert.NotEqual(MaterialIds.Sand, world.GetMaterial(x, s.Y1 - s.Thickness - 1));
            Assert.NotEqual(MaterialIds.Sand, world.GetMaterial(x, s.Y0 + s.Thickness));
        }
        for (int y = 0; y < world.HeightInCells; y++)
        for (int x = 0; x < world.WidthInCells; x++)
            if (world.GetMaterial(x, y) == MaterialIds.Sand)
                Assert.True(s.IsInterior(x, y), $"Sand leaked to ({x},{y}).");
    }

    private static GravityField PointAtInteriorCentre(World world, Scenes.ShipLayout s, out double pxCells, out double pyCells)
    {
        pxCells = (s.X0 + s.X1) / 2.0;
        pyCells = (s.Y0 + s.Y1) / 2.0;
        double cs = world.BaseCellSize;
        return GravityField.TowardPoint(new Vector2((float)(pxCells * cs), (float)(pyCells * cs)), mu: 50f);
    }

    [Fact]
    public void PointGravity_SameShipSand_IsPulledInwardToTheAttractor()
    {
        var world = Scenes.SealedShip(out var s);
        world.Gravity = PointAtInteriorCentre(world, s, out double px, out double py);
        Assert.Equal(GravityKind.Point, world.Gravity.Kind);
        double mass = world.TotalMass();
        int sand = world.CountMaterial(MaterialIds.Sand);
        double before = MeanDistanceToPoint(world, px, py);

        Assert.True(Phase1bGravityDownTests.RunUntilAsleep(world, 3000, mass) > 0);

        double after = MeanDistanceToPoint(world, px, py);
        Assert.Equal(sand, world.CountMaterial(MaterialIds.Sand));
        Assert.True(after < before * 0.85, $"mean distance {before:F1} -> {after:F1}");
        // The heap reaches the attractor (the block started 38+ cells away from it).
        Assert.Equal(MaterialIds.Sand, world.GetMaterial((int)px, (int)py));
        // Inward, not down: nothing piled on the floor (or ceiling).
        AssertNoSandOnFloorCeilingOrOutside(world, s);
    }

    [Fact]
    public void PointGravity_SandAroundTheAttractor_GathersIntoAClump()
    {
        var world = Scenes.SealedShip(out var s);
        // Replace the cargo block with four blocks spread around the interior.
        SceneBuilder.FillRect(world, s.SandX0, s.SandY0, s.SandX1, s.SandY1, MaterialIds.Vacuum);
        foreach (var (bx, by) in new[] { (30, 30), (196, 30), (30, 136), (196, 136) })
            SceneBuilder.FillRect(world, bx, by, bx + 30, by + 30, MaterialIds.Sand, s.CargoId);
        world.Gravity = PointAtInteriorCentre(world, s, out double px, out double py);
        double mass = world.TotalMass();
        double before = MeanDistanceToPoint(world, px, py);

        Assert.True(Phase1bGravityDownTests.RunUntilAsleep(world, 3000, mass) > 0);

        double after = MeanDistanceToPoint(world, px, py);
        // 3600 grains as a compact clump have mean radius ~ (2/3)·sqrt(3600/π) ≈ 23 cells.
        Assert.True(after < 35, $"mean distance {before:F1} -> {after:F1}");
        Assert.Equal(MaterialIds.Sand, world.GetMaterial((int)px, (int)py));
        // Every grain is connected to the clump: flood-fill sand from the attractor reaches all of it.
        var seen = new bool[world.WidthInCells, world.HeightInCells];
        var stack = new System.Collections.Generic.Stack<(int, int)>();
        stack.Push(((int)px, (int)py));
        int reached = 0;
        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            if (!world.InBounds(x, y) || seen[x, y] || world.GetMaterial(x, y) != MaterialIds.Sand) continue;
            seen[x, y] = true;
            reached++;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    stack.Push((x + dx, y + dy));
        }
        Assert.Equal(world.CountMaterial(MaterialIds.Sand), reached);
        AssertNoSandOnFloorCeilingOrOutside(world, s);
    }

    [Fact]
    public void GravityField_SamplesAndQuantises()
    {
        Assert.Equal(Vector2.Zero, GravityField.None.Sample(1, 2));
        Assert.Equal(2, GridDirections.Quantize(GravityField.Down().Sample(0, 0))); // +y, down the view
        var p = GravityField.TowardPoint(new Vector2(10, 10), 100f);
        Vector2 a = p.Sample(0, 10); // 10 m to the left of the point
        Assert.Equal(1f, a.X, 4); // 100 / 10²
        Assert.Equal(0f, a.Y, 4);
        Assert.Equal(0, GridDirections.Quantize(a));
        Assert.Equal(-1, GridDirections.Quantize(p.Sample(10, 10)));
        Assert.Equal(5, GridDirections.Quantize(p.Sample(20, 20))); // up-left toward the point
    }
}
