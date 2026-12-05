using System;

namespace SandSim.Core;

/// <summary>
/// A 64×64 block of cells: the unit of storage, dirty tracking and sleep.
/// Cells and component ids are flat parallel arrays with the same row-major indexing.
/// </summary>
public sealed class Chunk
{
    public const int Size = 64;
    public const int Shift = 6;
    public const int Mask = Size - 1;
    public const int CellCount = Size * Size;

    /// <summary>Chunk slot coordinates in the world's chunk grid.</summary>
    public int ChunkX { get; }
    public int ChunkY { get; }

    /// <summary>Power-of-two rung: cell size = scene base cell size × 2^Rung.</summary>
    public byte Rung { get; }

    /// <summary>World-space origin of cell (0,0)'s top-left corner, metres.</summary>
    public double OriginX { get; }
    public double OriginY { get; }

    public Cell[] Cells { get; } = new Cell[CellCount];

    /// <summary>Parallel component-id layer. 0 = unassigned.</summary>
    public ushort[] ComponentIds { get; } = new ushort[CellCount];

    /// <summary>
    /// Parallel bond layer for structural cells: bit flags for bonds to the +x, +y, (+x,+y) and (−x,+y)
    /// neighbours (<see cref="BondDirs"/>). Each bond is stored once, on its owning cell.
    /// </summary>
    public byte[] Bonds { get; } = new byte[CellCount];

    /// <summary>Per-cell tick stamp used by the CA so a cell moves at most once per tick (scratch, not state).</summary>
    internal uint[] UpdateStamp { get; } = new uint[CellCount];

    // Dirty rect (inclusive local coordinates) for the current step, and the one being built for the next step.
    internal int DirtyMinX = int.MaxValue, DirtyMinY = int.MaxValue, DirtyMaxX = -1, DirtyMaxY = -1;
    internal int NextMinX = int.MaxValue, NextMinY = int.MaxValue, NextMaxX = -1, NextMaxY = -1;

    public Chunk(int chunkX, int chunkY, byte rung, double originX, double originY)
    {
        ChunkX = chunkX;
        ChunkY = chunkY;
        Rung = rung;
        OriginX = originX;
        OriginY = originY;
    }

    public static int Index(int localX, int localY) => (localY << Shift) | localX;

    /// <summary>True when the chunk has no pending work and costs nothing to step.</summary>
    public bool IsSleeping => NextMaxX < 0 && DirtyMaxX < 0;

    /// <summary>Marks a local cell (and its 8 neighbours inside this chunk) for work next step.</summary>
    internal void MarkDirty(int localX, int localY)
    {
        int x0 = Math.Max(localX - 1, 0), y0 = Math.Max(localY - 1, 0);
        int x1 = Math.Min(localX + 1, Mask), y1 = Math.Min(localY + 1, Mask);
        if (x0 < NextMinX) NextMinX = x0;
        if (y0 < NextMinY) NextMinY = y0;
        if (x1 > NextMaxX) NextMaxX = x1;
        if (y1 > NextMaxY) NextMaxY = y1;
    }

    /// <summary>Promotes the next-step rect to the current rect. Returns false if the chunk sleeps.</summary>
    internal bool BeginStep()
    {
        DirtyMinX = NextMinX; DirtyMinY = NextMinY; DirtyMaxX = NextMaxX; DirtyMaxY = NextMaxY;
        NextMinX = NextMinY = int.MaxValue;
        NextMaxX = NextMaxY = -1;
        return DirtyMaxX >= 0;
    }

    internal void EndStep()
    {
        DirtyMinX = DirtyMinY = int.MaxValue;
        DirtyMaxX = DirtyMaxY = -1;
    }
}
