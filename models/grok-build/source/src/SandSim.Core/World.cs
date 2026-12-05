using System;
using System.Collections.Generic;

namespace SandSim.Core;

/// <summary>What lies beyond the authored scene's edge (a per-scene setting, FAQ Q2).</summary>
public enum SceneEdge : byte
{
    /// <summary>The scene edge is a wall: nothing crosses it.</summary>
    Closed = 0,
    /// <summary>Open to vacuum: gas that crosses the edge moves, with the energy it carries, into an audited
    /// off-scene store.</summary>
    OpenToVacuum = 1,
}

/// <summary>
/// Shared world state: a sparse grid of 64×64 chunks addressed by integer cell coordinates.
/// Coordinates are side-on view coordinates: +x right, +y down the view, origin top-left.
/// Unallocated chunk slots are vacuum; coordinates outside the world bounds are impassable.
/// </summary>
public sealed class World
{
    private readonly Chunk?[] _chunks;
    private readonly List<Chunk> _allocated = new();

    public MaterialTable Materials { get; }
    public ComponentRegistry Components { get; } = new();

    /// <summary>Gravity field sampled by the solvers. Defaults to planetary gravity down the view.</summary>
    public GravityField Gravity { get; set; } = GravityField.Down();

    /// <summary>Incremented whenever any fine cell changes material (authoring or CA moves), so derived
    /// geometry such as coarse open volumes can be cached.</summary>
    public long GeometryVersion { get; internal set; }

    /// <summary>Per-scene edge setting. Default closed.</summary>
    public SceneEdge Edge { get; set; } = SceneEdge.Closed;

    /// <summary>Number of CA steps taken.</summary>
    public uint Tick { get; internal set; }

    /// <summary>Number of chunks that currently have pending work.</summary>
    public int AwakeChunkCount
    {
        get
        {
            int n = 0;
            foreach (var c in _allocated) if (!c.IsSleeping) n++;
            return n;
        }
    }

    /// <summary>Scene base cell size in metres (rung 0).</summary>
    public double BaseCellSize { get; }

    public int WidthInChunks { get; }
    public int HeightInChunks { get; }
    public int WidthInCells => WidthInChunks * Chunk.Size;
    public int HeightInCells => HeightInChunks * Chunk.Size;

    /// <summary>Allocated chunks in allocation order.</summary>
    public IReadOnlyList<Chunk> Chunks => _allocated;

    public World(int widthInChunks, int heightInChunks, double baseCellSize, MaterialTable materials)
    {
        if (widthInChunks <= 0 || heightInChunks <= 0)
            throw new ArgumentOutOfRangeException(nameof(widthInChunks), "World must be at least one chunk.");
        if (!(baseCellSize > 0))
            throw new ArgumentOutOfRangeException(nameof(baseCellSize), "Base cell size must be positive (metres).");
        WidthInChunks = widthInChunks;
        HeightInChunks = heightInChunks;
        BaseCellSize = baseCellSize;
        Materials = materials;
        _chunks = new Chunk?[widthInChunks * heightInChunks];
        Gas = new CoarseField(this, SpeciesTable.CreateDefault(materials));
    }

    /// <summary>Rigid shards (Box2D), created lazily on first use.</summary>
    public RigidBodySystem Bodies => _bodies ??= new RigidBodySystem(this);
    private RigidBodySystem? _bodies;
    public bool HasBodies => _bodies != null && _bodies.Shards.Count > 0;

    /// <summary>The slow layer's coarse gas field (pressure, temperature, species mix).</summary>
    public CoarseField Gas { get; }

    public bool HasChunkSlot(int cx, int cy) => (uint)cx < (uint)WidthInChunks && (uint)cy < (uint)HeightInChunks;

    /// <summary>Phase 6: true for cells whose physical space is owned by another rung's layer of a
    /// <see cref="RungScene"/>; the CA never moves material into them. Null = this world owns everything.</summary>
    public Func<int, int, bool>? IsForeign { get; set; }

    /// <summary>Event frames raised so far (stub registry until Phase 4).</summary>
    public EventFrames Events { get; } = new();

    public bool InBounds(int x, int y) => (uint)x < (uint)WidthInCells && (uint)y < (uint)HeightInCells;

    public Chunk? GetChunk(int chunkX, int chunkY)
    {
        if ((uint)chunkX >= (uint)WidthInChunks || (uint)chunkY >= (uint)HeightInChunks)
            return null;
        return _chunks[chunkY * WidthInChunks + chunkX];
    }

    /// <summary>Returns the chunk containing cell (x, y), allocating it (as vacuum) if needed.</summary>
    public Chunk GetOrCreateChunkAt(int x, int y, byte rung = 0)
    {
        if (!InBounds(x, y))
            throw new ArgumentOutOfRangeException(nameof(x), $"Cell ({x}, {y}) is outside the world.");
        int cx = x >> Chunk.Shift, cy = y >> Chunk.Shift;
        int slot = cy * WidthInChunks + cx;
        var chunk = _chunks[slot];
        if (chunk == null)
        {
            double size = CellSize(rung) * Chunk.Size;
            chunk = new Chunk(cx, cy, rung, cx * size, cy * size);
            _chunks[slot] = chunk;
            _allocated.Add(chunk);
        }
        return chunk;
    }

    /// <summary>Edge length of a cell at the given rung, metres.</summary>
    public double CellSize(byte rung) => BaseCellSize * (1 << rung);

    public Chunk? ChunkAt(int x, int y) => InBounds(x, y) ? GetChunk(x >> Chunk.Shift, y >> Chunk.Shift) : null;

    /// <summary>Cell at (x, y). Unallocated or out-of-bounds cells read as vacuum.</summary>
    public Cell GetCell(int x, int y)
    {
        var chunk = ChunkAt(x, y);
        return chunk == null ? default : chunk.Cells[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)];
    }

    public ushort GetMaterial(int x, int y) => GetCell(x, y).MaterialId;

    public ushort GetComponentId(int x, int y)
    {
        var chunk = ChunkAt(x, y);
        return chunk == null ? (ushort)0 : chunk.ComponentIds[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)];
    }

    /// <summary>Authoring write: sets material, temperature and component id, and wakes the cell.</summary>
    public void SetCell(int x, int y, ushort materialId, ushort componentId = 0, double temperatureK = 293.15)
    {
        if (materialId >= Materials.Count)
            throw new ArgumentOutOfRangeException(nameof(materialId));
        var chunk = GetOrCreateChunkAt(x, y);
        int i = Chunk.Index(x & Chunk.Mask, y & Chunk.Mask);
        ref Cell c = ref chunk.Cells[i];
        c.MaterialId = materialId;
        c.Temperature = temperatureK;
        c.Flags = Materials[materialId].IsStructural ? CellFlags.Structural : CellFlags.None;
        c.BodyId = 0;
        c.Damage = 0;
        chunk.ComponentIds[i] = componentId;
        // Authoring a cell drops its own bonds and any neighbour bonds pointing at it; call BuildBonds after.
        chunk.Bonds[i] = 0;
        for (int b = 0; b < BondDirs.Count; b++)
        {
            int ox = x - BondDirs.Dx[b], oy = y - BondDirs.Dy[b];
            var oc = ChunkAt(ox, oy);
            if (oc != null) oc.Bonds[Chunk.Index(ox & Chunk.Mask, oy & Chunk.Mask)] &= (byte)~(1 << b);
        }
        GeometryVersion++;
        MarkDirty(x, y);
    }

    /// <summary>Marks cell (x, y) and its neighbours (across chunk edges) for work next step.</summary>
    public void MarkDirty(int x, int y)
    {
        for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
        {
            int nx = x + dx, ny = y + dy;
            var chunk = ChunkAt(nx, ny);
            chunk?.MarkDirty(nx & Chunk.Mask, ny & Chunk.Mask);
        }
    }

    /// <summary>Marks every cell in the inclusive rectangle (clipped to the world) for work next step.</summary>
    public void MarkDirtyRect(int x0, int y0, int x1, int y1)
    {
        x0 = Math.Max(x0, 0); y0 = Math.Max(y0, 0);
        x1 = Math.Min(x1, WidthInCells - 1); y1 = Math.Min(y1, HeightInCells - 1);
        if (x0 > x1 || y0 > y1) return;
        for (int cy = y0 >> Chunk.Shift; cy <= y1 >> Chunk.Shift; cy++)
        for (int cx = x0 >> Chunk.Shift; cx <= x1 >> Chunk.Shift; cx++)
        {
            var chunk = GetChunk(cx, cy);
            if (chunk == null) continue;
            int bx = cx << Chunk.Shift, by = cy << Chunk.Shift;
            int lx0 = Math.Max(x0 - bx, 0), ly0 = Math.Max(y0 - by, 0);
            int lx1 = Math.Min(x1 - bx, Chunk.Mask), ly1 = Math.Min(y1 - by, Chunk.Mask);
            chunk.MarkDirty(lx0, ly0);
            chunk.MarkDirty(lx1, ly1);
        }
    }

    /// <summary>Mass of one cell, kg (2D cross-section with unit depth: density × cell area × 1 m).</summary>
    public double CellMass(ushort materialId, byte rung)
    {
        double s = CellSize(rung);
        return Materials[materialId].Density * s * s;
    }

    /// <summary>Total mass of all fine cells, kg.</summary>
    public double TotalMass()
    {
        double total = 0;
        foreach (var chunk in _allocated)
        {
            double s = CellSize(chunk.Rung);
            double area = s * s;
            var cells = chunk.Cells;
            for (int i = 0; i < cells.Length; i++)
                total += Materials[cells[i].MaterialId].Density * area;
        }
        return total;
    }

    /// <summary>Number of cells of a given material.</summary>
    public int CountMaterial(ushort materialId)
    {
        int n = 0;
        foreach (var chunk in _allocated)
            foreach (ref readonly var c in chunk.Cells.AsSpan())
                if (c.MaterialId == materialId) n++;
        return n;
    }

    public byte GetBonds(int x, int y)
    {
        var chunk = ChunkAt(x, y);
        return chunk == null ? (byte)0 : chunk.Bonds[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)];
    }

    internal void ClearBond(int x, int y, int bit)
    {
        var chunk = ChunkAt(x, y)!;
        chunk.Bonds[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)] &= (byte)~(1 << bit);
    }

    /// <summary>Test / authoring helper: breaks one bond.</summary>
    public void ClearBondForTest(int x, int y, int bit) => ClearBond(x, y, bit);

    /// <summary>Whether the bond from (x, y) in owned direction bit is intact.</summary>
    public bool HasBond(int x, int y, int bit) => (GetBonds(x, y) & (1 << bit)) != 0;

    /// <summary>
    /// Creates bonds between every pair of neighbouring structural cells (4 owned directions per cell,
    /// so each cell is bonded to all 8 neighbours) inside the inclusive-exclusive rectangle.
    /// Returns the number of bonds created.
    /// </summary>
    public int BuildBonds(int x0, int y0, int x1, int y1)
    {
        int n = 0;
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            var chunk = ChunkAt(x, y);
            if (chunk == null) continue;
            int i = Chunk.Index(x & Chunk.Mask, y & Chunk.Mask);
            if (!Materials[chunk.Cells[i].MaterialId].IsStructural) continue;
            byte bits = 0;
            for (int b = 0; b < BondDirs.Count; b++)
            {
                int nx = x + BondDirs.Dx[b], ny = y + BondDirs.Dy[b];
                if (InBounds(nx, ny) && Materials[GetMaterial(nx, ny)].IsStructural) { bits |= (byte)(1 << b); n++; }
            }
            chunk.Bonds[i] = bits;
        }
        return n;
    }

    /// <summary>Total intact bonds in the world.</summary>
    public int CountBonds()
    {
        int n = 0;
        foreach (var chunk in _allocated)
            foreach (byte b in chunk.Bonds)
                n += System.Numerics.BitOperations.PopCount(b);
        return n;
    }

    /// <summary>Recomputes each component's initial cell count and mass from the current cells.</summary>
    public void SnapshotComponentInitials()
    {
        var counts = new int[Components.All.Count];
        var masses = new double[Components.All.Count];
        var bonds = new int[Components.All.Count];
        foreach (var chunk in _allocated)
        {
            for (int i = 0; i < Chunk.CellCount; i++)
            {
                ushort id = chunk.ComponentIds[i];
                if (id == 0 || chunk.Cells[i].IsEmpty) continue;
                counts[id]++;
                masses[id] += CellMass(chunk.Cells[i].MaterialId, chunk.Rung);
                bonds[id] += System.Numerics.BitOperations.PopCount(chunk.Bonds[i]);
            }
        }
        for (int id = 1; id < counts.Length; id++)
        {
            Components[(ushort)id].InitialCellCount = counts[id];
            Components[(ushort)id].InitialMass = masses[id];
            Components[(ushort)id].InitialBondCount = bonds[id];
        }
    }
}
