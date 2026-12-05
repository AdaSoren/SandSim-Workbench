using System.Runtime.InteropServices;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>1a go / no-go: a sealed ship can be authored as a solid wall shell with sand and vacuum
/// cells, and each cell can report its material and component_id.</summary>
public class Phase1aSceneTests
{
    [Fact]
    public void SealedShip_EveryCellReportsExpectedMaterialAndComponent()
    {
        var world = Scenes.SealedShip(out var s);
        int shell = 0, sand = 0, vacuum = 0;
        for (int y = 0; y < world.HeightInCells; y++)
        {
            for (int x = 0; x < world.WidthInCells; x++)
            {
                ushort mat = world.GetMaterial(x, y);
                ushort comp = world.GetComponentId(x, y);
                if (s.IsShell(x, y))
                {
                    Assert.Equal(MaterialIds.Wall, mat);
                    Assert.Equal(s.HullId, comp);
                    shell++;
                }
                else if (x >= s.SandX0 && x < s.SandX1 && y >= s.SandY0 && y < s.SandY1)
                {
                    Assert.Equal(MaterialIds.Sand, mat);
                    Assert.Equal(s.CargoId, comp);
                    sand++;
                }
                else
                {
                    Assert.Equal(MaterialIds.Vacuum, mat);
                    Assert.Equal((ushort)0, comp); // 0 = unassigned
                    vacuum++;
                }
            }
        }
        Assert.True(shell > 0 && sand > 0 && vacuum > 0);
        Assert.Equal(world.WidthInCells * world.HeightInCells, shell + sand + vacuum);
    }

    [Fact]
    public void SealedShip_ShellIsClosed_NoInteriorCellReachesOutsideWithoutCrossingWall()
    {
        var world = Scenes.SealedShip(out var s);
        // Flood fill non-wall cells from the world corner; it must never enter the interior.
        var seen = new bool[world.WidthInCells, world.HeightInCells];
        var stack = new System.Collections.Generic.Stack<(int, int)>();
        stack.Push((0, 0));
        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            if (!world.InBounds(x, y) || seen[x, y] || world.GetMaterial(x, y) == MaterialIds.Wall) continue;
            seen[x, y] = true;
            Assert.False(s.IsInterior(x, y), $"Outside reached interior at ({x},{y}); shell is not sealed.");
            stack.Push((x + 1, y)); stack.Push((x - 1, y)); stack.Push((x, y + 1)); stack.Push((x, y - 1));
        }
    }

    [Fact]
    public void DataModel_ChunksAre64_CarryRungOriginAndComponentLayer_SIUnits()
    {
        var world = Scenes.SealedShip(out _);
        Assert.Equal(0.05, world.BaseCellSize, 12); // sub-metre cells, metres
        Assert.Equal(4 * 3, world.Chunks.Count);
        foreach (var c in world.Chunks)
        {
            Assert.Equal(64 * 64, c.Cells.Length);
            Assert.Equal(c.Cells.Length, c.ComponentIds.Length); // parallel layer, same indexing
            Assert.Equal(0, c.Rung);
            Assert.Equal(c.ChunkX * 64 * 0.05, c.OriginX, 9);
            Assert.Equal(c.ChunkY * 64 * 0.05, c.OriginY, 9);
        }
        Assert.Equal(0.1, world.CellSize(1), 12); // power-of-two rungs
        Assert.Equal("hull", world.Components[1].Tag);
        Assert.Equal("cargo_sand", world.Components[2].Tag);
        Assert.Equal(90 * 50, world.Components[2].InitialCellCount);
        Assert.Equal(90 * 50 * 1600 * 0.05 * 0.05, world.Components[2].InitialMass, 6);
    }

    [Fact]
    public void MaterialTable_HasPhase1MaterialsAndBlittableLayouts()
    {
        var t = MaterialTable.CreateDefault();
        Assert.Equal(MaterialPhase.Empty, t[MaterialIds.Vacuum].Phase);
        Assert.Equal(MaterialPhase.Solid, t[MaterialIds.Wall].Phase);
        Assert.True(t[MaterialIds.Wall].IsStructural);
        Assert.Equal(MaterialPhase.Powder, t[MaterialIds.Sand].Phase);
        Assert.Equal(MaterialPhase.Liquid, t[MaterialIds.Water].Phase);
        Assert.Equal(16, Marshal.SizeOf<Cell>());
        Assert.Equal(40, Marshal.SizeOf<Material>());
        Assert.Equal(16, System.Runtime.CompilerServices.Unsafe.SizeOf<Cell>());
    }

    [Fact]
    public void UnallocatedAndOutOfBoundsCells_ReadAsVacuumUnassigned()
    {
        var world = new World(2, 2, 0.1, MaterialTable.CreateDefault());
        Assert.Equal(MaterialIds.Vacuum, world.GetMaterial(10, 10));
        Assert.Equal((ushort)0, world.GetComponentId(-1, 500));
        Assert.Empty(world.Chunks);
    }
}
