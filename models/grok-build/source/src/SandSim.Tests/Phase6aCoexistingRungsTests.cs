using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>6a go / no-go: a coarser body and a finer body in the same scene both update without one being
/// resampled away.</summary>
public class Phase6aCoexistingRungsTests
{
    private static int Count(World w, ushort mat)
    {
        int n = 0;
        foreach (var c in w.Chunks) foreach (var cell in c.Cells) if (cell.MaterialId == mat) n++;
        return n;
    }

    [Fact]
    public void FineAndCoarseLayers_BothStep_NothingResampled_NoCrossOwnershipLeak()
    {
        // 5.12 × 2.56 m scene, 1 cm base cells. Left half owned by rung 0 (1 cm), right half by rung 2 (4 cm).
        var scene = new RungScene(8, 4, 0.01, 2, MaterialTable.CreateDefault());
        scene.Assign(2, 4, 0, 8, 4);
        var fine = scene.Layers[0];
        var coarse = scene.Layers[2];
        Assert.Equal(0.04, coarse.BaseCellSize, 12);

        // Fine: steel floor (top at 2.40 m), a sand block, a sand block against the ownership boundary, a bar.
        SceneBuilder.FillRect(fine, 0, 240, 256, 256, MaterialIds.Wall);
        SceneBuilder.FillRect(fine, 60, 60, 100, 100, MaterialIds.Sand);
        SceneBuilder.FillRect(fine, 226, 200, 256, 240, MaterialIds.Sand);
        SceneBuilder.FillRect(fine, 150, 150, 180, 153, MaterialIds.Plastic);
        fine.BuildBonds(150, 150, 180, 153);
        // Coarse: the same in 4 cm cells (floor top also at 2.40 m), sand block of equal mass, a bar.
        SceneBuilder.FillRect(coarse, 64, 60, 128, 64, MaterialIds.Wall);
        SceneBuilder.FillRect(coarse, 80, 15, 90, 25, MaterialIds.Sand);
        SceneBuilder.FillRect(coarse, 100, 40, 108, 41, MaterialIds.Plastic);
        coarse.BuildBonds(100, 40, 108, 41);
        Assert.Equal(coarse.CellMass(MaterialIds.Sand, 0) * 100, fine.CellMass(MaterialIds.Sand, 0) * 1600, 9);

        var fineBar = fine.Bodies.Detach(Enumerable.Range(150, 30).SelectMany(x => Enumerable.Range(150, 3).Select(y => (x, y))).ToList(), Vector2.Zero, 0);
        var coarseBar = coarse.Bodies.Detach(Enumerable.Range(100, 8).Select(x => (x, 40)).ToList(), Vector2.Zero, 0);
        fine.Bodies.RebuildStaticColliders();
        coarse.Bodies.RebuildStaticColliders();
        var start = scene.Measure();
        int fineSand = Count(fine, MaterialIds.Sand), coarseSand = Count(coarse, MaterialIds.Sand);
        float fineY0 = fineBar.Position.Y, coarseY0 = coarseBar.Position.Y;

        int fineMoves = 0, coarseMoves = 0;
        for (int i = 0; i < 600; i++)
        {
            fineMoves += CellularAutomaton.Step(fine).Moves;
            coarseMoves += CellularAutomaton.Step(coarse).Moves;
            scene.StepBodies(1.0 / 600);
        }

        // Both layers updated at their own resolution; neither was resampled (cell counts unchanged).
        Assert.True(fineMoves > 1000 && coarseMoves > 50, $"fine {fineMoves}, coarse {coarseMoves} moves");
        Assert.Equal(fineSand, Count(fine, MaterialIds.Sand));
        Assert.Equal(coarseSand, Count(coarse, MaterialIds.Sand));
        Assert.Equal(1600 + 1200, fineSand);
        Assert.Equal(100, coarseSand);
        // Both piles came down onto their floors.
        Assert.Equal(MaterialIds.Sand, fine.GetMaterial(80, 239));
        Assert.Equal(MaterialIds.Sand, coarse.GetMaterial(85, 59));
        Assert.Equal(0, fine.AwakeChunkCount);
        Assert.Equal(0, coarse.AwakeChunkCount);
        // Both rigid bodies fell and rest on their floors (top at 2.40 m), each in its own layer.
        Assert.InRange(fineBar.Position.Y, 2.30f, 2.40f);
        Assert.InRange(coarseBar.Position.Y, 2.30f, 2.40f);
        Assert.True(fineBar.Position.Y - fineY0 > 0.5f && coarseBar.Position.Y - coarseY0 > 0.5f);
        // Ownership: fine sand stopped at the boundary; nothing occupies space the other rung owns.
        for (int y = 0; y < 256; y++) for (int x = 256; x < 512; x++) Assert.True(fine.GetCell(x, y).IsEmpty);
        for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) Assert.True(coarse.GetCell(x, y).IsEmpty);
        Assert.Equal(MaterialIds.Sand, fine.GetMaterial(255, 239));
        Assert.True(Math.Abs(start.Mass - scene.Measure().Mass) <= 1e-12 * start.Mass);
    }

    [Fact]
    public void RefineThenCoarsen_UniformSlot_IsExact()
    {
        var scene = new RungScene(2, 2, 0.01, 2, MaterialTable.CreateDefault(), defaultOwner: 2);
        var coarse = scene.Layers[2];
        SceneBuilder.FillRect(coarse, 0, 0, 16, 8, MaterialIds.Aluminium, 0);
        coarse.BuildBonds(0, 0, 32, 32);
        int bonds0 = coarse.CountBonds();
        var before = scene.Measure();
        static void Same(double a, double b) => Assert.True(Math.Abs(a - b) <= 1e-12 * Math.Abs(a), $"{a:R} vs {b:R}");
        scene.Refine(0, 0);
        Assert.Equal(0, scene.Owner(0, 0));
        Assert.Equal(16 * 8 * 16, Count(scene.Layers[0], MaterialIds.Aluminium));
        Same(before.Mass, scene.Measure().Mass);
        Same(before.Energy, scene.Measure().Energy);
        Assert.True(scene.Coarsen(0, 0, 2));
        Assert.Equal(128, Count(coarse, MaterialIds.Aluminium));
        var after = scene.Measure();
        Same(before.Mass, after.Mass);
        Assert.True(after.Energy <= before.Energy * (1 + 1e-12));
        Assert.Equal(bonds0, coarse.CountBonds()); // bonds rebuilt as they were
    }
}
