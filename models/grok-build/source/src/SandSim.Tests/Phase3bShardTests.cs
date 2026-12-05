using System;
using System.Linq;
using System.Numerics;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>3b go / no-go: the snapped shard becomes a Box2D body and continues as a rigid piece;
/// powder in the same scene still uses CA.</summary>
public class Phase3bShardTests
{
    [Fact]
    public void SnappedShard_BecomesBox2DBody_FallsAsRigidPiece_WhileSandStillUsesCA()
    {
        // 2.56 m × 0.64 m at 1 cm cells: the 3a plastic plate, a steel floor, and a block of sand.
        var world = new World(4, 1, 0.01, MaterialTable.CreateDefault());
        var plate = world.Components.Add(1, "plate");
        SceneBuilder.FillRect(world, 20, 30, 100, 32, MaterialIds.Plastic, plate.Id);
        SceneBuilder.FillRect(world, 0, 58, 256, 64, MaterialIds.Wall);
        SceneBuilder.FillRect(world, 150, 5, 180, 25, MaterialIds.Sand);
        world.BuildBonds(20, 30, 100, 32);
        Func<int, int, bool> supports = (x, y) => x < 24 || x >= 96;
        var before = ConservationAudit.Measure(world);
        int sand = world.CountMaterial(MaterialIds.Sand);

        var solver = new FractureSolver(world, 20, 30, 100, 32, supports);
        solver.ApplyImpulse(58, 30, 62, 32, 0, Phase3aFractureTests.Impulse);
        Assert.True(solver.Run(0.003).BrokenBonds > 0);

        var shards = world.Bodies.DetachUnanchored(solver, 20, 30, 100, 32, supports);
        Assert.NotEmpty(shards);
        var plug = shards.OrderByDescending(s => s.Cells.Length).First();
        Assert.True(plug.Cells.Length >= 4, $"largest shard has {plug.Cells.Length} cells");
        Assert.All(plug.Cells, c => Assert.Equal(plug.Id, c.BodyId));
        Assert.All(plug.ComponentIds, id => Assert.Equal(plate.Id, id));
        // Lifted out of the grid: the punched-out cells are empty now; supports stay in the grid.
        for (int x = 58; x < 62; x++) Assert.Equal(MaterialIds.Vacuum, world.GetMaterial(x, 30));
        Assert.Equal(MaterialIds.Plastic, world.GetMaterial(20, 30));
        // Box2D body mass matches the cells' mass; the body leaves with the lattice momentum (downward).
        Assert.Equal(1.0, plug.BodyMass / plug.Mass, 4);
        Assert.True(plug.Velocity.Y > 1, $"shard velocity {plug.Velocity}");
        // Marching-squares outline: closed loops enclosing roughly the cells' area.
        Assert.NotEmpty(plug.Outline);
        double cellArea = plug.Cells.Length * 1e-4;
        double outlineArea = plug.Outline.Sum(l => Shapes.Area(l));
        Assert.InRange(outlineArea, 0.4 * cellArea, 1.0 * cellArea);
        // Mass is conserved across the hand-over (cells in shards still count).
        Assert.Equal(before.Mass, ConservationAudit.Measure(world).Mass, 9);

        world.Bodies.RebuildStaticColliders();
        Vector2 start = plug.Position;
        var pairA = plug.LocalCentres[0];
        var pairB = plug.LocalCentres[^1];
        float localDist = Vector2.Distance(pairA, pairB);
        bool sandMoved = false;
        for (int i = 0; i < 600; i++) // 1 s
        {
            world.Bodies.Step(1.0 / 600);
            var st = CellularAutomaton.Step(world);
            sandMoved |= st.Moves > 0;
            // Rigid: cell spacing inside the body never changes.
            Assert.Equal(localDist, Vector2.Distance(plug.ToWorld(pairA), plug.ToWorld(pairB)), 4);
        }
        // It fell onto the floor and came to rest there (no tunnelling).
        Vector2 end = plug.Position;
        Assert.True(end.Y - start.Y > 0.15, $"shard moved from {start} to {end}");
        Assert.InRange(end.Y, 0.40, 0.58);
        Assert.True(plug.Velocity.Length() < 0.1, $"shard still moving at {plug.Velocity}");
        // Powder in the same scene used the CA: it fell and piled on the floor, grain count unchanged.
        Assert.True(sandMoved);
        Assert.Equal(sand, world.CountMaterial(MaterialIds.Sand));
        Assert.Equal(MaterialIds.Sand, world.GetMaterial(165, 57));
        for (int y = 0; y < 57; y++)
            for (int x = 100; x < 256; x++)
                if (world.GetMaterial(x, y) == MaterialIds.Sand)
                    Assert.NotEqual(MaterialIds.Vacuum, world.GetMaterial(x, y + 1));
        Assert.Equal(before.Mass, ConservationAudit.Measure(world).Mass, 9);
    }

    [Fact]
    public void Shapes_RectangleCoverIsExact_AndMarchingSquaresClosesLoops()
    {
        // L-shape: 3×1 bar plus a 1×2 leg.
        int w = 3, h = 3;
        var mask = new bool[w * h];
        foreach (var (x, y) in new[] { (0, 0), (1, 0), (2, 0), (0, 1), (0, 2) }) mask[y * w + x] = true;
        var rects = Shapes.RectangleCover(mask, w, h);
        Assert.Equal(5, rects.Sum(r => (r.x1 - r.x0) * (r.y1 - r.y0)));
        var loops = Shapes.MarchingSquares(mask, w, h);
        Assert.Single(loops);
        Assert.True(loops[0].Count >= 6);
        Assert.InRange(Shapes.Area(loops[0]), 2.5, 5.0);
    }
}
