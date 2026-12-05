using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;

namespace SandSim.Tests.Sim;

/// <summary>
/// 1a go / no-go: a sealed ship can be authored as a solid wall shell with sand
/// and vacuum cells, and each cell can report its material and component_id.
/// </summary>
public class Phase1aSceneTests
{
    internal static readonly MaterialTable Materials = MaterialTable.LoadDefault();

    internal static World Ship(string id = "sealed-ship") => SceneLibrary.LoadDefault(Materials).Build(id);

    [Fact]
    public void MaterialTable_IsLoadedFromJson_WithWallSandLiquidAndVacuum()
    {
        Assert.True(Materials.Count >= 4);
        Assert.Equal(MaterialPhase.Empty, Materials[0].Phase);
        Assert.Equal("vacuum", Materials.Name(0));
        var steel = Materials[Materials.RequireId("steel")];
        Assert.Equal(MaterialPhase.Solid, steel.Phase);
        Assert.Equal(1, steel.Structural);
        Assert.Equal(MaterialPhase.Powder, Materials[Materials.RequireId("sand")].Phase);
        Assert.Contains(Enumerable.Range(0, Materials.Count), i => Materials[i].Phase == MaterialPhase.Liquid);
        Assert.Equal(7850, steel.DensityKgM3);
    }

    [Fact]
    public void MaterialTable_RejectsBadData()
    {
        Assert.ThrowsAny<Exception>(() => MaterialTable.Parse("""{ "materials": [ { "name": "rock", "phase": "solid", "densityKgM3": 1, "specificHeatJKgK": 1 } ] }"""));
        Assert.ThrowsAny<Exception>(() => MaterialTable.Parse("""{ "materials": [ { "name": "vacuum", "phase": "empty" }, { "name": "goo", "phase": "plasma", "densityKgM3": 1, "specificHeatJKgK": 1 } ] }"""));
    }

    [Fact]
    public void SealedShip_HasChunksRungsAndSubMetreCells()
    {
        var w = Ship();
        Assert.True(w.BaseCellSizeM < 1.0);
        Assert.Equal(64, World.ChunkSize);
        Assert.Equal((w.WidthCells + 63) / 64 * ((w.HeightCells + 63) / 64), w.Chunks.Length);
        Assert.All(w.Chunks, c => Assert.Equal(1, c.Rung));
        Assert.Equal(w.Cells.Length, w.ComponentIds.Length);
        Assert.True(w.ChunksX * w.ChunksY > 1, "scene should span several chunks");
    }

    [Fact]
    public void SealedShip_EachCellReportsMaterialAndComponent()
    {
        var w = Ship();
        int steel = Materials.RequireId("steel"), sand = Materials.RequireId("sand");
        var counts = new Dictionary<int, int>();
        for (int y = 0; y < w.HeightCells; y++)
        {
            for (int x = 0; x < w.WidthCells; x++)
            {
                var r = w.Report(x, y);
                Assert.Equal(Materials.Name(r.MaterialId), r.MaterialName);
                counts[r.MaterialId] = counts.GetValueOrDefault(r.MaterialId) + 1;
                if (r.MaterialId == 0)
                    Assert.Equal(0, r.ComponentId); // vacuum is unassigned
                else
                    Assert.Contains(w.Components, c => c.Id == r.ComponentId);
            }
        }
        Assert.True(counts[0] > 0 && counts[steel] > 0 && counts[sand] > 0);

        // Spot checks in world metres: hull wall, sand cargo, cabin vacuum, outside vacuum.
        AssertCell(w, 2.05, 4.0, "steel", "hull");
        AssertCell(w, 6.0, 5.5, "sand", "cargo_sand");
        AssertCell(w, 10.0, 3.0, "vacuum", null);
        AssertCell(w, 0.5, 0.5, "vacuum", null);
        Assert.Equal(2, w.Components.Count);
        Assert.All(w.Components, c => Assert.True(c.InitialCellCount > 0 && c.InitialMassKg > 0));
    }

    private static void AssertCell(World w, double xm, double ym, string material, string? tag)
    {
        int x = (int)(xm / w.BaseCellSizeM), y = (int)(w.HeightCells - ym / w.BaseCellSizeM);
        var r = w.Report(x, y);
        Assert.Equal(material, r.MaterialName);
        if (tag == null) Assert.Equal(0, r.ComponentId);
        else Assert.Equal(tag, w.Components.Single(c => c.Id == r.ComponentId).Tag);
    }

    [Fact]
    public void SealedShip_ShellIsSealed_EvenAgainstDiagonalSteps()
    {
        var w = Ship();
        var outside = FloodFromEdge(w, diagonal: true);
        int sand = Materials.RequireId("sand");
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = 0; x < w.WidthCells; x++)
                if (w.MaterialAt(x, y) == sand)
                    Assert.False(outside[y * w.WidthCells + x], $"sand at ({x},{y}) is reachable from outside");
        // The cabin interior exists and is vacuum.
        Assert.Contains(Enumerable.Range(0, w.WidthCells * w.HeightCells),
            i => !outside[i] && w.MaterialAt(i % w.WidthCells, i / w.WidthCells) == 0);
    }

    /// <summary>Cells reachable from the scene edge through non-solid cells (8-connected if diagonal).</summary>
    internal static bool[] FloodFromEdge(World w, bool diagonal)
    {
        int W = w.WidthCells, H = w.HeightCells;
        var seen = new bool[W * H];
        var q = new Queue<(int, int)>();
        bool Open(int x, int y) => w.Materials[w.MaterialAt(x, y)].Phase != MaterialPhase.Solid;
        for (int x = 0; x < W; x++) { q.Enqueue((x, 0)); q.Enqueue((x, H - 1)); }
        for (int y = 0; y < H; y++) { q.Enqueue((0, y)); q.Enqueue((W - 1, y)); }
        while (q.Count > 0)
        {
            var (x, y) = q.Dequeue();
            if (!w.InBounds(x, y) || seen[y * W + x] || !Open(x, y)) continue;
            seen[y * W + x] = true;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if ((dx != 0 || dy != 0) && (diagonal || dx == 0 || dy == 0))
                        q.Enqueue((x + dx, y + dy));
        }
        return seen;
    }

    [Fact]
    public void Audit_MassIsSumOfCellMasses()
    {
        var w = Ship();
        int steel = Materials.RequireId("steel"), sand = Materials.RequireId("sand");
        double expected = w.CountMaterial(steel) * w.CellMass(steel) + w.CountMaterial(sand) * w.CellMass(sand);
        var (mass, energy) = w.Totals();
        Assert.Equal(expected, mass, 6);
        Assert.True(energy > 0 && double.IsFinite(energy));
    }
}
