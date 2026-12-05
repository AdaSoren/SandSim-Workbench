using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SandSim.Core.Sim;

/// <summary>Cell flag bits.</summary>
[Flags]
public enum CellFlags : byte
{
    None = 0,
    /// <summary>Cell belongs to the structural bond lattice (copied from the material at authoring).</summary>
    Structural = 1,
    /// <summary>Held fixed by the scene (e.g. bolted to ground). The fracture solver does not move it.</summary>
    Anchored = 2,
    /// <summary>Pulverised structural material (a shard too small to be a rigid body): the CA moves it as powder.</summary>
    Debris = 4,
}

/// <summary>
/// One fine cell. Blittable, stored in a flat array (see <see cref="World.Cells"/>).
/// Velocity and sub-cell offset are in the world frame (+y up).
/// The component id lives in a parallel layer (<see cref="World.ComponentIds"/>).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct Cell
{
    /// <summary>Kelvin. 0 for empty cells (vacuum has no temperature).</summary>
    public double TemperatureK;
    /// <summary>Velocity, m/s, world frame (+y up). Only CA-movable cells use it.</summary>
    public float VxMs;
    public float VyMs;
    /// <summary>Sub-cell position offset of the cell's centre of mass, in cells (-0.5..0.5), world frame.</summary>
    public float OffX;
    public float OffY;
    /// <summary>Rigid body id, 0 if none.</summary>
    public int BodyId;
    /// <summary>Bond / integrity damage 0..1 (structural cells only).</summary>
    public float Damage;
    /// <summary>Index into the material table. 0 = empty / vacuum.</summary>
    public ushort Material;
    public CellFlags Flags;
    /// <summary>Solver scratch: sub-step stamp so a moved cell is not updated twice.</summary>
    public byte Stamp;
}

/// <summary>
/// One 64x64 chunk header. Blittable. Cells of chunk c live at
/// <c>World.Cells[c * CellsPerChunkSlot ...]</c>, row stride <see cref="World.ChunkSize"/>.
/// A chunk at rung r stores (64/r)^2 cells, each r base cells on a side, so
/// every chunk covers the same 64x64 base-cell footprint.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct Chunk
{
    /// <summary>Chunk coordinates (column, row); row 0 is the top of the scene.</summary>
    public int Cx;
    public int Cy;
    /// <summary>Power-of-two rung relative to the scene base cell size (1, 2, 4, ...).</summary>
    public int Rung;
    /// <summary>1 if the chunk has work to do this sub-step.</summary>
    public int Awake;
    /// <summary>Dirty rectangle for the current sub-step, in base cells relative to the chunk origin (inclusive).</summary>
    public int MinX, MinY, MaxX, MaxY;
    /// <summary>Dirty rectangle being accumulated for the next sub-step.</summary>
    public int NextMinX, NextMinY, NextMaxX, NextMaxY;

    public readonly int CellsPerSide => World.ChunkSize / Rung;
    public readonly bool HasNext => NextMaxX >= NextMinX;
}

/// <summary>Plain report of one cell for tools and tests.</summary>
public readonly record struct CellReport(int X, int Y, int MaterialId, string MaterialName, int ComponentId, int Rung,
    double TemperatureK, double MassKg, CellFlags Flags, int BodyId);

/// <summary>What happens at the scene edge (FAQ Q2).</summary>
public enum EdgeMode
{
    /// <summary>The scene edge is a wall; nothing leaves.</summary>
    Closed = 0,
    /// <summary>The edge is open to vacuum; mass that leaves goes to an audited off-scene store.</summary>
    Open = 1,
}

/// <summary>A labelled scene sub-component (§2.6). Opaque to physics.</summary>
public sealed class ComponentInfo
{
    public int Id;
    public int ObjectId;
    public string Tag = "";
    public int InitialCellCount;
    public double InitialMassKg;
    public int InitialBondCount;
}

/// <summary>
/// The shared world state: a grid of 64x64 chunks over flat, blittable cell
/// arrays, a material table, a gravity field and a component layer. Grid
/// coordinates are base cells with (0, 0) at the top-left (y down the screen);
/// world coordinates are SI metres with +y up and the origin at the bottom-left.
/// </summary>
public sealed class World
{
    public const int ChunkSize = 64;
    public const int ChunkShift = 6;
    public const int CellsPerChunkSlot = ChunkSize * ChunkSize;

    public World(MaterialTable materials, int widthCells, int heightCells, double baseCellSizeM, double slabDepthM = 1.0, double ambientK = 293.15)
    {
        if (widthCells <= 0 || heightCells <= 0) throw new ArgumentOutOfRangeException(nameof(widthCells));
        if (!(baseCellSizeM > 0)) throw new ArgumentOutOfRangeException(nameof(baseCellSizeM));
        Materials = materials;
        WidthCells = widthCells;
        HeightCells = heightCells;
        BaseCellSizeM = baseCellSizeM;
        SlabDepthM = slabDepthM;
        AmbientK = ambientK;
        ChunksX = (widthCells + ChunkSize - 1) / ChunkSize;
        ChunksY = (heightCells + ChunkSize - 1) / ChunkSize;
        Chunks = new Chunk[ChunksX * ChunksY];
        for (int cy = 0; cy < ChunksY; cy++)
        {
            for (int cx = 0; cx < ChunksX; cx++)
            {
                Chunks[cy * ChunksX + cx] = new Chunk { Cx = cx, Cy = cy, Rung = 1 };
            }
        }
        Cells = new Cell[Chunks.Length * CellsPerChunkSlot];
        ComponentIds = new int[Cells.Length];
        Bonds = new byte[Cells.Length];
        for (int c = 0; c < Chunks.Length; c++)
            ClearDirty(ref Chunks[c]);
    }

    public MaterialTable Materials { get; }
    public int WidthCells { get; }
    public int HeightCells { get; }
    /// <summary>Scene base cell size, metres (rung 1).</summary>
    public double BaseCellSizeM { get; }
    /// <summary>Out-of-plane thickness of the 2D slab, metres. Cell mass = density x area x depth.</summary>
    public double SlabDepthM { get; }
    public double AmbientK { get; }
    public int ChunksX { get; }
    public int ChunksY { get; }

    /// <summary>Chunk headers, row-major (ChunksX x ChunksY).</summary>
    public Chunk[] Chunks { get; }
    /// <summary>All cells, CellsPerChunkSlot per chunk.</summary>
    public Cell[] Cells { get; }
    /// <summary>component_id per cell, same indexing as <see cref="Cells"/>. 0 = unassigned.</summary>
    public int[] ComponentIds { get; }
    /// <summary>
    /// Bond lattice, same indexing as <see cref="Cells"/>. Each cell owns the bonds to its
    /// right (bit 0), down (bit 1), down-right (bit 2) and down-left (bit 3) neighbours
    /// (grid directions, y down). A set bit is an intact bond.
    /// </summary>
    public byte[] Bonds { get; }
    /// <summary>Bumped whenever a bond breaks or the lattice is rebuilt.</summary>
    public long BondVersion { get; set; }

    public GravityField Gravity { get; set; } = GravityField.None;
    public EdgeMode Edge { get; set; } = EdgeMode.Closed;
    public List<ComponentInfo> Components { get; } = new();
    public double SimTime { get; set; }

    /// <summary>Bumped whenever a cell changes between empty and non-empty (the gas field rebuilds its nodes).</summary>
    public long LayoutVersion { get; set; }
    /// <summary>Bumped whenever the set of static solid cells changes (rigid-body colliders are rebuilt from it).</summary>
    public long SolidVersion { get; set; }
    /// <summary>Mass and energy held outside the grid by rigid bodies (shadow cells with a body id are skipped).</summary>
    public Func<(double MassKg, double EnergyJ)>? BodyTotals { get; set; }

    /// <summary>Audit: mass that left through an open edge (FAQ Q2), kg.</summary>
    public double OffSceneMassKg { get; set; }
    /// <summary>Audit: energy that left with it (thermal + kinetic + potential at exit), J.</summary>
    public double OffSceneEnergyJ { get; set; }
    /// <summary>Cumulative external input (brush edits, sources), kg / J.</summary>
    public double InjectedMassKg { get; set; }
    public double InjectedEnergyJ { get; set; }
    /// <summary>Cumulative energy knowingly removed (radiation to space), J.</summary>
    public double EnergyLostJ { get; set; }

    public double WidthM => WidthCells * BaseCellSizeM;
    public double HeightM => HeightCells * BaseCellSizeM;

    // ------------------------------------------------------------ indexing

    public bool InBounds(int x, int y) => (uint)x < (uint)WidthCells && (uint)y < (uint)HeightCells;

    public int ChunkIndexOf(int x, int y) => (y >> ChunkShift) * ChunksX + (x >> ChunkShift);

    /// <summary>Index into <see cref="Cells"/> of the cell covering base cell (x, y), honouring the chunk's rung.</summary>
    public int Index(int x, int y)
    {
        int c = (y >> ChunkShift) * ChunksX + (x >> ChunkShift);
        int r = Chunks[c].Rung;
        int lx = x & (ChunkSize - 1), ly = y & (ChunkSize - 1);
        if (r == 1)
            return c * CellsPerChunkSlot + (ly << ChunkShift) + lx;
        return c * CellsPerChunkSlot + (ly / r) * ChunkSize + lx / r;
    }

    public ref Cell CellAt(int x, int y) => ref Cells[Index(x, y)];

    public int MaterialAt(int x, int y) => Cells[Index(x, y)].Material;

    public int ComponentAt(int x, int y) => ComponentIds[Index(x, y)];

    public int RungAt(int x, int y) => Chunks[ChunkIndexOf(x, y)].Rung;

    /// <summary>Edge length of the cell covering (x, y), metres.</summary>
    public double CellSizeAt(int x, int y) => BaseCellSizeM * RungAt(x, y);

    /// <summary>Mass of one cell of a material at a rung, kg.</summary>
    public double CellMass(int materialId, int rung = 1)
    {
        double s = BaseCellSizeM * rung;
        return Materials[materialId].DensityKgM3 * s * s * SlabDepthM;
    }

    /// <summary>World position (metres, +y up) of the centre of base cell (x, y).</summary>
    public (double X, double Y) CellCentre(int x, int y) =>
        ((x + 0.5) * BaseCellSizeM, (HeightCells - y - 0.5) * BaseCellSizeM);

    /// <summary>Base cell containing a world point (may be out of bounds).</summary>
    public (int X, int Y) WorldToCell(double xm, double ym) =>
        ((int)Math.Floor(xm / BaseCellSizeM), (int)Math.Floor(HeightCells - ym / BaseCellSizeM));

    /// <summary>World position of a cell's centre of mass, including its sub-cell offset.</summary>
    public (double X, double Y) MassCentre(int x, int y, in Cell c)
    {
        int r = RungAt(x, y);
        if (r == 1)
        {
            double s = BaseCellSizeM;
            return ((x + 0.5 + c.OffX) * s, (HeightCells - y - 0.5 + c.OffY) * s);
        }
        // A coarse cell: its anchor (top-left base cell) and its size r; the offset is in its own cells.
        var (ax, ay) = Anchor(x, y);
        double b = BaseCellSizeM;
        return ((ax + r * (0.5 + c.OffX)) * b, (HeightCells - ay - r * (0.5 - c.OffY)) * b);
    }

    /// <summary>Top-left base cell of the (possibly coarse) cell covering (x, y).</summary>
    public (int X, int Y) Anchor(int x, int y)
    {
        int r = RungAt(x, y);
        return (x & ~(r - 1), y & ~(r - 1));
    }

    /// <summary>World centre of the (possibly coarse) cell covering base cell (x, y).</summary>
    public (double X, double Y) CoarseCentre(int x, int y)
    {
        int r = RungAt(x, y);
        var (ax, ay) = Anchor(x, y);
        return ((ax + 0.5 * r) * BaseCellSizeM, (HeightCells - ay - 0.5 * r) * BaseCellSizeM);
    }

    /// <summary>Change the rung of a chunk. Only allowed while the chunk is empty (authoring); resampling is Phase 6.</summary>
    public void SetChunkRung(int cx, int cy, int rung)
    {
        if (rung < 1 || rung > ChunkSize || (rung & (rung - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(rung), "Rung must be a power of two between 1 and 64.");
        int c = cy * ChunksX + cx;
        for (int i = c * CellsPerChunkSlot; i < (c + 1) * CellsPerChunkSlot; i++)
        {
            if (Cells[i].Material != 0)
                throw new InvalidOperationException("Set a chunk's rung before filling it.");
        }
        Chunks[c].Rung = rung;
    }

    /// <summary>What one base cell is: material and component id, plus the cell state (§1a go / no-go).</summary>
    public CellReport Report(int x, int y)
    {
        if (!InBounds(x, y)) throw new ArgumentOutOfRangeException(nameof(x), $"Cell ({x}, {y}) is outside the scene.");
        int i = Index(x, y);
        ref Cell c = ref Cells[i];
        int r = RungAt(x, y);
        return new CellReport(x, y, c.Material, Materials.Name(c.Material), ComponentIds[i], r, c.TemperatureK,
            c.Material == 0 ? 0 : CellMass(c.Material, r), c.Flags, c.BodyId);
    }

    // ------------------------------------------------------------ authoring

    /// <summary>
    /// Author a cell (scene setup, not a sim input). Sets material at the given
    /// temperature (default ambient), clears motion, and labels the component.
    /// </summary>
    public void SetCell(int x, int y, int materialId, int componentId = 0, double? temperatureK = null)
    {
        int i = Index(x, y);
        ref Cell c = ref Cells[i];
        ref readonly Material m = ref Materials[materialId];
        if ((c.Material == 0) != (materialId == 0)) LayoutVersion++;
        SolidVersion++;
        ClearBondsOf(x, y);
        c = default;
        c.Material = (ushort)materialId;
        c.TemperatureK = m.IsEmpty ? 0 : temperatureK ?? AmbientK;
        c.Flags = m.Structural != 0 ? CellFlags.Structural : CellFlags.None;
        ComponentIds[i] = m.IsEmpty ? 0 : componentId;
        MarkDirty(x, y);
    }

    // ------------------------------------------------------------ bonds

    /// <summary>Owner-relative direction table: (dx, dy, bit) for the four owned bonds.</summary>
    public static readonly (int Dx, int Dy, byte Bit)[] OwnedBonds = { (1, 0, 1), (0, 1, 2), (1, 1, 4), (-1, 1, 8) };

    /// <summary>Owner cell and bit for the bond between (x, y) and (x+dx, y+dy), or false if not a lattice direction.</summary>
    public static bool BondSlot(int x, int y, int dx, int dy, out int ox, out int oy, out byte bit)
    {
        // Normalise so the owner is the cell the bond points right / down from.
        if (dy < 0 || (dy == 0 && dx < 0)) { x += dx; y += dy; dx = -dx; dy = -dy; }
        ox = x; oy = y;
        bit = (dx, dy) switch { (1, 0) => 1, (0, 1) => 2, (1, 1) => 4, (-1, 1) => 8, _ => 0 };
        return bit != 0;
    }

    public bool Bonded(int x, int y, int dx, int dy)
    {
        if (!BondSlot(x, y, dx, dy, out int ox, out int oy, out byte bit) || !InBounds(ox, oy) || !InBounds(x + dx, y + dy)) return false;
        return (Bonds[Index(ox, oy)] & bit) != 0;
    }

    /// <summary>Break one bond; both cells take 1/8 damage. Returns false if it was not intact.</summary>
    public bool BreakBond(int x, int y, int dx, int dy)
    {
        if (!BondSlot(x, y, dx, dy, out int ox, out int oy, out byte bit) || !InBounds(ox, oy)) return false;
        int i = Index(ox, oy);
        if ((Bonds[i] & bit) == 0) return false;
        Bonds[i] &= (byte)~bit;
        ref Cell a = ref Cells[Index(x, y)];
        ref Cell b = ref Cells[Index(x + dx, y + dy)];
        a.Damage = Math.Min(1f, a.Damage + 0.125f);
        b.Damage = Math.Min(1f, b.Damage + 0.125f);
        BondVersion++;
        return true;
    }

    /// <summary>True if the CA moves this cell: powder, liquid, or pulverised debris.</summary>
    public bool IsMovable(in Cell c) => Materials[c.Material].IsMovable || (c.Flags & CellFlags.Debris) != 0;

    /// <summary>Cut a bond without damage (the cell is leaving the lattice, e.g. becoming a rigid body).</summary>
    public void BreakBondSilently(int x, int y, int dx, int dy)
    {
        if (!BondSlot(x, y, dx, dy, out int ox, out int oy, out byte bit) || !InBounds(ox, oy)) return;
        int i = Index(ox, oy);
        if ((Bonds[i] & bit) != 0) { Bonds[i] &= (byte)~bit; BondVersion++; }
    }

    /// <summary>Number of intact bonds of cell (x, y).</summary>
    public int CountBondsAt(int x, int y)
    {
        int n = 0;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if ((dx != 0 || dy != 0) && Bonded(x, y, dx, dy)) n++;
        return n;
    }

    /// <summary>Break every bond of a cell without damage bookkeeping (e.g. it melted).</summary>
    public void ClearBondsAt(int x, int y) => ClearBondsOf(x, y);

    private void ClearBondsOf(int x, int y)
    {
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if ((dx == 0 && dy == 0) || !InBounds(x + dx, y + dy)) continue;
                if (BondSlot(x, y, dx, dy, out int ox, out int oy, out byte bit) && InBounds(ox, oy))
                {
                    int i = Index(ox, oy);
                    if ((Bonds[i] & bit) != 0) { Bonds[i] &= (byte)~bit; BondVersion++; }
                }
            }
    }

    /// <summary>Object id of a cell's component (0 if unassigned).</summary>
    public int ObjectOf(int componentId)
    {
        if (componentId == 0) return 0;
        foreach (var c in Components) if (c.Id == componentId) return c.ObjectId;
        return 0;
    }

    /// <summary>
    /// Bond every pair of neighbouring structural cells (8-neighbourhood) that belong to the
    /// same scene object. Different objects that merely touch are not bonded.
    /// </summary>
    public void InitBonds()
    {
        Array.Clear(Bonds);
        for (int y = 0; y < HeightCells; y++)
        {
            for (int x = 0; x < WidthCells; x++)
            {
                int i = Index(x, y);
                if ((Cells[i].Flags & CellFlags.Structural) == 0) continue;
                if (RungAt(x, y) != 1) continue; // bond lattices live on rung-1 cells (coarse structure is unbonded)
                int obj = ObjectOf(ComponentIds[i]);
                foreach (var (dx, dy, bit) in OwnedBonds)
                {
                    int nx = x + dx, ny = y + dy;
                    if (!InBounds(nx, ny) || RungAt(nx, ny) != 1) continue;
                    int j = Index(nx, ny);
                    if ((Cells[j].Flags & CellFlags.Structural) == 0) continue;
                    if (ObjectOf(ComponentIds[j]) != obj) continue;
                    Bonds[i] |= bit;
                }
            }
        }
        BondVersion++;
    }

    /// <summary>
    /// Bond rung-1 structural cells of one object to each other, for owners inside the base-cell
    /// rectangle (used after refining a chunk). Existing bonds are kept.
    /// </summary>
    public void BondRegion(int x0, int y0, int x1, int y1)
    {
        for (int y = Math.Max(0, y0); y <= Math.Min(HeightCells - 1, y1); y++)
            for (int x = Math.Max(0, x0); x <= Math.Min(WidthCells - 1, x1); x++)
            {
                if (RungAt(x, y) != 1) continue;
                int i = Index(x, y);
                if ((Cells[i].Flags & CellFlags.Structural) == 0 || Cells[i].BodyId != 0) continue;
                int obj = ObjectOf(ComponentIds[i]);
                foreach (var (dx, dy, bit) in OwnedBonds)
                {
                    int nx = x + dx, ny = y + dy;
                    if (!InBounds(nx, ny) || RungAt(nx, ny) != 1) continue;
                    int j = Index(nx, ny);
                    if ((Cells[j].Flags & CellFlags.Structural) == 0 || Cells[j].BodyId != 0) continue;
                    if (ObjectOf(ComponentIds[j]) != obj) continue;
                    Bonds[i] |= bit;
                }
            }
        BondVersion++;
    }

    /// <summary>Number of intact bonds (optionally only those owned by cells of one component).</summary>
    public int CountBonds(int componentId = -1)
    {
        int n = 0;
        for (int y = 0; y < HeightCells; y++)
            for (int x = 0; x < WidthCells; x++)
            {
                int i = Index(x, y);
                if (componentId >= 0 && ComponentIds[i] != componentId) continue;
                n += System.Numerics.BitOperations.PopCount(Bonds[i]);
            }
        return n;
    }

    // ------------------------------------------------------------ dirty rects

    public static void ClearDirty(ref Chunk ch)
    {
        ch.NextMinX = ch.NextMinY = int.MaxValue;
        ch.NextMaxX = ch.NextMaxY = int.MinValue;
    }

    /// <summary>Mark base cell (x, y) as needing work on the next sub-step.</summary>
    public void MarkDirty(int x, int y)
    {
        if (!InBounds(x, y)) return;
        ref Chunk ch = ref Chunks[ChunkIndexOf(x, y)];
        int lx = x & (ChunkSize - 1), ly = y & (ChunkSize - 1);
        if (lx < ch.NextMinX) ch.NextMinX = lx;
        if (ly < ch.NextMinY) ch.NextMinY = ly;
        if (lx > ch.NextMaxX) ch.NextMaxX = lx;
        if (ly > ch.NextMaxY) ch.NextMaxY = ly;
    }

    /// <summary>Mark the 3x3 neighbourhood of (x, y) dirty.</summary>
    public void MarkDirtyAround(int x, int y)
    {
        if (!InBounds(x, y)) return;
        int r = RungAt(x, y);
        if (r == 1)
        {
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    MarkDirty(x + dx, y + dy);
            return;
        }
        // A coarse cell: its 3x3 neighbourhood of same-size cells, plus the ring of base cells
        // just outside it (a finer neighbour chunk).
        var (ax, ay) = Anchor(x, y);
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                MarkDirty(ax + dx * r, ay + dy * r);
                MarkDirty(ax + dx * r + r - 1, ay + dy * r + r - 1);
            }
        MarkDirty(ax - 1, ay - 1); MarkDirty(ax + r, ay - 1); MarkDirty(ax - 1, ay + r); MarkDirty(ax + r, ay + r);
    }

    /// <summary>Mark every cell dirty (after a load or a gravity change).</summary>
    public void MarkAllDirty()
    {
        for (int c = 0; c < Chunks.Length; c++)
        {
            ref Chunk ch = ref Chunks[c];
            ch.NextMinX = 0; ch.NextMinY = 0; ch.NextMaxX = ChunkSize - 1; ch.NextMaxY = ChunkSize - 1;
        }
    }

    /// <summary>Promote the accumulated next-step dirty rects to current and clear the accumulators.</summary>
    public int BeginSubStep()
    {
        int awake = 0;
        for (int c = 0; c < Chunks.Length; c++)
        {
            ref Chunk ch = ref Chunks[c];
            if (ch.HasNext)
            {
                ch.Awake = 1;
                ch.MinX = ch.NextMinX; ch.MinY = ch.NextMinY; ch.MaxX = ch.NextMaxX; ch.MaxY = ch.NextMaxY;
                awake++;
            }
            else
            {
                ch.Awake = 0;
                ch.MinX = ch.MinY = 0; ch.MaxX = ch.MaxY = -1;
            }
            ClearDirty(ref ch);
        }
        return awake;
    }

    public int AwakeChunkCount()
    {
        int n = 0;
        foreach (var ch in Chunks)
            if (ch.Awake != 0 || ch.HasNext) n++;
        return n;
    }

    // ------------------------------------------------------------ audit

    /// <summary>Energy of one occupied cell: sensible heat + kinetic + gravitational potential, J.</summary>
    public double CellEnergy(int x, int y, in Cell c, double mass)
    {
        if (c.Material == 0) return 0;
        ref readonly Material m = ref Materials[c.Material];
        double thermal = mass * m.SpecificHeatJKgK * c.TemperatureK;
        double ke = 0.5 * mass * ((double)c.VxMs * c.VxMs + (double)c.VyMs * c.VyMs);
        var (px, py) = MassCentre(x, y, c);
        return thermal + ke + mass * Gravity.Potential(px, py);
    }

    /// <summary>Totals over the scene plus the off-scene store.</summary>
    public (double MassKg, double EnergyJ) Totals()
    {
        double mass = OffSceneMassKg, energy = OffSceneEnergyJ;
        for (int c = 0; c < Chunks.Length; c++)
        {
            ref Chunk ch = ref Chunks[c];
            int r = ch.Rung, n = ch.CellsPerSide;
            int bx = ch.Cx * ChunkSize, by = ch.Cy * ChunkSize;
            int baseIdx = c * CellsPerChunkSlot;
            for (int ly = 0; ly < n; ly++)
            {
                for (int lx = 0; lx < n; lx++)
                {
                    ref Cell cell = ref Cells[baseIdx + ly * ChunkSize + lx];
                    if (cell.Material == 0 || cell.BodyId != 0) continue;
                    int x = bx + lx * r, y = by + ly * r;
                    if (!InBounds(x, y)) continue;
                    double m = CellMass(cell.Material, r);
                    mass += m;
                    energy += CellEnergy(x, y, cell, m);
                }
            }
        }
        if (BodyTotals != null)
        {
            var (bm, be) = BodyTotals();
            mass += bm;
            energy += be;
        }
        return (mass, energy);
    }

    /// <summary>Count cells of a material (in base-cell footprints of their rung).</summary>
    public int CountMaterial(int materialId)
    {
        int count = 0;
        for (int y = 0; y < HeightCells; y++)
            for (int x = 0; x < WidthCells; x++)
                if (MaterialAt(x, y) == materialId) count++;
        return count;
    }
}
