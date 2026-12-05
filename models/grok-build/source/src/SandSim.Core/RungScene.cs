using System;
using System.Collections.Generic;
using System.Linq;

namespace SandSim.Core;

/// <summary>
/// Phase 6 mixed rungs (§2.4). One scene, several layers: layer r is a sparse chunk world whose cells are
/// base × 2^r, all sharing one origin and physical extent. Ownership is tracked per base chunk slot (64 × 64
/// base cells = 64/2^r × 64/2^r cells of layer r): each slot is owned by exactly one rung, and a layer's CA
/// never moves material into space another layer owns. Every layer steps at its own resolution; nothing is
/// resampled unless <see cref="Refine"/> / <see cref="Coarsen"/> is called, which split / merge cells exactly
/// (mass conserved; the merged temperature is the heat-capacity-weighted mean, so energy is conserved to
/// rounding and never gained). Component ids are preserved: a block with mixed ids, materials, damage or
/// broken bonds is not coarsened.
/// </summary>
public sealed class RungScene
{
    private readonly byte[] _owner; // per base slot
    public World[] Layers { get; }
    public double BaseCellSize { get; }
    public int WidthInSlots { get; }
    public int HeightInSlots { get; }

    public RungScene(int widthInSlots, int heightInSlots, double baseCellSize, int maxRung, MaterialTable materials, byte defaultOwner = 0)
    {
        WidthInSlots = widthInSlots; HeightInSlots = heightInSlots; BaseCellSize = baseCellSize;
        _owner = Enumerable.Repeat(defaultOwner, widthInSlots * heightInSlots).ToArray();
        Layers = new World[maxRung + 1];
        for (int r = 0; r <= maxRung; r++)
        {
            int k = 1 << r;
            var w = new World(Math.Max(1, (widthInSlots + k - 1) / k), Math.Max(1, (heightInSlots + k - 1) / k), baseCellSize * k, materials);
            int rr = r;
            w.IsForeign = (x, y) => OwnerAtLayerCell(rr, x, y) != rr;
            Layers[r] = w;
        }
    }

    public int Scale(int rung) => 1 << rung;

    /// <summary>Rung owning base slot (sx, sy) (255 outside the scene).</summary>
    public byte Owner(int sx, int sy) => (uint)sx < (uint)WidthInSlots && (uint)sy < (uint)HeightInSlots ? _owner[sy * WidthInSlots + sx] : (byte)255;

    public byte OwnerAtLayerCell(int rung, int x, int y) => Owner((x << rung) >> Chunk.Shift, (y << rung) >> Chunk.Shift);

    /// <summary>Base slots owned by a rung.</summary>
    public IEnumerable<(int sx, int sy)> SlotsOwnedBy(int rung)
    {
        for (int sy = 0; sy < HeightInSlots; sy++)
            for (int sx = 0; sx < WidthInSlots; sx++)
                if (_owner[sy * WidthInSlots + sx] == rung) yield return (sx, sy);
    }

    /// <summary>Layer-r cell rectangle (exclusive end) covering base slot (sx, sy).</summary>
    public (int x0, int y0, int x1, int y1) SlotRect(int rung, int sx, int sy)
    {
        int n = Chunk.Size >> rung;
        return (sx * n, sy * n, (sx + 1) * n, (sy + 1) * n);
    }

    /// <summary>Authoring helper: sets the owner of a block of base slots (no cells move).</summary>
    public void Assign(int rung, int sx0, int sy0, int sx1, int sy1)
    {
        for (int sy = sy0; sy < sy1; sy++) for (int sx = sx0; sx < sx1; sx++) _owner[sy * WidthInSlots + sx] = (byte)rung;
    }

    /// <summary>Steps every layer's CA once (each at its own resolution).</summary>
    public void StepCA()
    {
        foreach (var w in Layers) CellularAutomaton.Step(w);
    }

    public void StepBodies(double dt)
    {
        foreach (var w in Layers) if (w.HasBodies) w.Bodies.Step(dt);
    }

    /// <summary>Audit over all layers (cells, shards, gas).</summary>
    public ConservationAudit.Totals Measure()
    {
        double m = 0, e = 0;
        foreach (var w in Layers) { var t = ConservationAudit.Measure(w); m += t.Mass; e += t.Energy; }
        return new ConservationAudit.Totals(m, e);
    }

    /// <summary>
    /// Splits base slot (sx, sy) from its owner rung r down to rung 0: every layer-r cell becomes 2^r × 2^r
    /// base cells with the same material, temperature, component id and damage, bonded to each other and to
    /// already-fine neighbours. Mass and energy are moved exactly.
    /// </summary>
    public void Refine(int sx, int sy)
    {
        int r = Owner(sx, sy);
        if (r == 0 || r == 255) return;
        var coarse = Layers[r]; var fine = Layers[0];
        int k = 1 << r;
        var (x0, y0, x1, y1) = SlotRect(r, sx, sy);
        _owner[sy * WidthInSlots + sx] = 0;
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            var c = coarse.GetCell(x, y);
            if (c.IsEmpty) continue;
            ushort comp = coarse.ChunkAt(x, y)!.ComponentIds[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)];
            for (int dy = 0; dy < k; dy++)
            for (int dx = 0; dx < k; dx++)
            {
                int fx = x * k + dx, fy = y * k + dy;
                fine.SetCell(fx, fy, c.MaterialId, comp, c.Temperature);
                fine.ChunkAt(fx, fy)!.Cells[Chunk.Index(fx & Chunk.Mask, fy & Chunk.Mask)].Damage = c.Damage;
            }
            coarse.SetCell(x, y, MaterialIds.Vacuum);
        }
        var (f0x, f0y, f1x, f1y) = SlotRect(0, sx, sy);
        fine.BuildBonds(Math.Max(0, f0x - 1), Math.Max(0, f0y - 1), Math.Min(fine.WidthInCells, f1x + 1), Math.Min(fine.HeightInCells, f1y + 1));
    }

    /// <summary>
    /// Merges fine base slot (sx, sy) back to rung <paramref name="rung"/> if every 2^r × 2^r block in it is
    /// uniform (one material and component id, no damage, all bonds inside the block intact) — "uniform and
    /// quiet". Returns false (and changes nothing) otherwise. The merged temperature is the heat-capacity-
    /// weighted mean, so energy is conserved to rounding; mass is exact.
    /// </summary>
    public bool Coarsen(int sx, int sy, int rung)
    {
        if (Owner(sx, sy) != 0 || rung == 0) return false;
        var coarse = Layers[rung]; var fine = Layers[0];
        int k = 1 << rung;
        var (x0, y0, x1, y1) = SlotRect(rung, sx, sy);
        var merged = new List<(int x, int y, ushort mat, ushort comp, double t)>();
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            var first = fine.GetCell(x * k, y * k);
            ushort comp0 = Comp(fine, x * k, y * k);
            double heat = 0, cap = 0;
            for (int dy = 0; dy < k; dy++)
            for (int dx = 0; dx < k; dx++)
            {
                int fx = x * k + dx, fy = y * k + dy;
                var c = fine.GetCell(fx, fy);
                if (c.MaterialId != first.MaterialId || Comp(fine, fx, fy) != comp0 || c.Damage != 0) return false;
                if (fine.Materials[c.MaterialId].IsStructural)
                    for (int bit = 0; bit < BondDirs.Count; bit++)
                    {
                        int nx = fx + BondDirs.Dx[bit], ny = fy + BondDirs.Dy[bit];
                        bool inside = nx >= x * k && nx < (x + 1) * k && ny >= y * k && ny < (y + 1) * k;
                        if (inside && !fine.HasBond(fx, fy, bit)) return false; // cracked inside the block
                    }
                double m = fine.CellMass(c.MaterialId, 0) * fine.Materials[c.MaterialId].HeatCapacity;
                heat += m * c.Temperature; cap += m;
            }
            if (!first.IsEmpty) merged.Add((x, y, first.MaterialId, comp0, cap > 0 ? heat / cap : first.Temperature));
        }
        // Uniform throughout: merge.
        var (f0x, f0y, f1x, f1y) = SlotRect(0, sx, sy);
        for (int fy = f0y; fy < f1y; fy++)
            for (int fx = f0x; fx < f1x; fx++)
                if (!fine.GetCell(fx, fy).IsEmpty) fine.SetCell(fx, fy, MaterialIds.Vacuum);
        _owner[sy * WidthInSlots + sx] = (byte)rung;
        foreach (var (x, y, mat, comp, t) in merged) coarse.SetCell(x, y, mat, comp, t);
        coarse.BuildBonds(Math.Max(0, x0 - 1), Math.Max(0, y0 - 1), Math.Min(coarse.WidthInCells, x1 + 1), Math.Min(coarse.HeightInCells, y1 + 1));
        return true;

        static ushort Comp(World w, int x, int y) => w.ChunkAt(x, y)?.ComponentIds[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)] ?? 0;
    }

    /// <summary>Slots refined by <see cref="RefineAround"/>, with the rung each came from (6b).</summary>
    public Dictionary<(int sx, int sy), int> Refined { get; } = new();

    /// <summary>6b: refine every coarser slot within <paramref name="radius"/> slots of base cell (bx, by) down to
    /// rung 0 before an event opens there. Returns the slots refined.</summary>
    public List<(int sx, int sy)> RefineAround(int bx, int by, int radius = 1)
    {
        var done = new List<(int, int)>();
        int csx = bx >> Chunk.Shift, csy = by >> Chunk.Shift;
        for (int sy = csy - radius; sy <= csy + radius; sy++)
        for (int sx = csx - radius; sx <= csx + radius; sx++)
        {
            int r = Owner(sx, sy);
            if (r == 0 || r == 255) continue;
            Refine(sx, sy);
            Refined[(sx, sy)] = r;
            done.Add((sx, sy));
        }
        return done;
    }

    /// <summary>6b: on handoff, coarsen every refined slot back to the rung it came from where it is uniform and
    /// quiet; slots carrying damage, cracks or partial blocks stay fine. Returns (coarsened, kept fine).</summary>
    public (List<(int sx, int sy)> coarsened, List<(int sx, int sy)> keptFine) CoarsenOnHandoff()
    {
        var back = new List<(int, int)>(); var kept = new List<(int, int)>();
        foreach (var ((sx, sy), r) in Refined.ToList())
        {
            if (Coarsen(sx, sy, r)) { back.Add((sx, sy)); Refined.Remove((sx, sy)); }
            else kept.Add((sx, sy));
        }
        return (back, kept);
    }
}
