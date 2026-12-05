using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SandSim.Core;

/// <summary>
/// Round 2: local refinement of a uniform <see cref="World"/> below its own cell size (the Phase 6 rule that a
/// sub-cell projectile is launched by refining around its path). A rectangle of the coarse world is moved,
/// exactly, into its own finer <see cref="Fine"/> world (cell = coarse / K, K a power of two): each coarse cell
/// becomes K × K fine cells (material, component, temperature, damage), bonds are rebuilt inside each block and
/// between blocks only where the coarse pair was bonded, and each coarse gas cell's species mass and energy are
/// split over its K × K fine gas cells by open volume. The coarse world keeps the rectangle empty, marks it
/// foreign (its CA and conduction never enter it) and seals its gas faces into it. Across the window edge the
/// two gas fields are coupled by <see cref="CoupleGas"/> (mass and internal energy move together, so mass is
/// exact and no energy is created). <see cref="TryCoarsen"/> merges the window back when it is uniform and
/// quiet (6b rules), else it stays fine. Structure is not coupled across the edge: the fine lattice is held at
/// the window border during events (as in 6b).
/// </summary>
public sealed class RefinedWindow
{
    public World Coarse { get; }
    public World Fine { get; }
    public int K { get; }
    /// <summary>Window in coarse cells, [X0, X1) × [Y0, Y1).</summary>
    public int X0 { get; }
    public int Y0 { get; }
    public int X1 { get; }
    public int Y1 { get; }
    /// <summary>Gas moved coarse → fine by <see cref="CoupleGas"/> so far (negative: fine → coarse), kg.</summary>
    public double CoupledMass { get; private set; }

    /// <summary>Per component: bonds (in coarse-bond units) that refining itself removed, i.e. those across the
    /// window edge plus the K²-scaling remainder, so a damage tally over both worlds reads 0 broken right after
    /// refinement.</summary>
    public Dictionary<ushort, double> BondOffsets { get; } = new();

    private readonly Dictionary<(int x, int y), byte> _coarseBonds = new(); // original bond bits of window cells
    private int _fineBondsAtRefine;

    private RefinedWindow(World coarse, World fine, int k, int x0, int y0, int x1, int y1)
    {
        Coarse = coarse; Fine = fine; K = k; X0 = x0; Y0 = y0; X1 = x1; Y1 = y1;
    }

    public bool Contains(int x, int y) => x >= X0 && x < X1 && y >= Y0 && y < Y1;
    public bool Intersects(int x0, int y0, int x1, int y1) => x0 < X1 && x1 > X0 && y0 < Y1 && y1 > Y0;

    /// <summary>Fine-world position (metres) of a coarse-world position (metres).</summary>
    public Vector2 ToFine(Vector2 coarseMetres) => coarseMetres - Offset;
    public Vector2 Offset => new((float)(X0 * Coarse.BaseCellSize), (float)(Y0 * Coarse.BaseCellSize));

    /// <summary>Alignment of window edges, in coarse cells: whole coarse gas cells, and whole fine chunks.</summary>
    public static int Alignment(int k) => Math.Max(CoarseField.Factor, Chunk.Size / k);

    /// <summary>The rectangle <see cref="Refine"/> would actually use (aligned outward, clipped to the world).</summary>
    public static (int x0, int y0, int x1, int y1) Align(World coarse, int k, int x0, int y0, int x1, int y1)
    {
        int a = Alignment(k);
        x0 = Math.Max(0, x0 / a * a); y0 = Math.Max(0, y0 / a * a);
        x1 = Math.Min(coarse.WidthInCells, (x1 + a - 1) / a * a); y1 = Math.Min(coarse.HeightInCells, (y1 + a - 1) / a * a);
        return (x0, y0, x1, y1);
    }

    public static RefinedWindow Refine(World coarse, int k, int x0, int y0, int x1, int y1)
    {
        if (k < 2 || (k & (k - 1)) != 0) throw new ArgumentException("K must be a power of two ≥ 2");
        (x0, y0, x1, y1) = Align(coarse, k, x0, y0, x1, y1);
        if (x1 <= x0 || y1 <= y0) throw new ArgumentException("empty window");
        var g = coarse.Gravity;
        var off = new Vector2((float)(x0 * coarse.BaseCellSize), (float)(y0 * coarse.BaseCellSize));
        var fine = new World((x1 - x0) * k / Chunk.Size, (y1 - y0) * k / Chunk.Size, coarse.BaseCellSize / k, coarse.Materials)
        {
            Edge = SceneEdge.Closed,
            Gravity = g.Kind == GravityKind.Point ? GravityField.TowardPoint(g.Point - off, g.Mu) : g,
        };
        foreach (var c in coarse.Components.All)
            if (c.Id != 0) fine.Components.Add(c.ObjectId, c.Tag);
        var w = new RefinedWindow(coarse, fine, k, x0, y0, x1, y1);
        var before = RingBonds(coarse, x0, y0, x1, y1);

        // Cells.
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            var c = coarse.GetCell(x, y);
            if (c.IsEmpty) continue;
            ushort comp = Comp(coarse, x, y);
            w._coarseBonds[(x, y)] = coarse.GetBonds(x, y);
            for (int dy = 0; dy < k; dy++)
            for (int dx = 0; dx < k; dx++)
            {
                int fx = (x - x0) * k + dx, fy = (y - y0) * k + dy;
                fine.SetCell(fx, fy, c.MaterialId, comp, c.Temperature);
                fine.ChunkAt(fx, fy)!.Cells[Chunk.Index(fx & Chunk.Mask, fy & Chunk.Mask)].Damage = c.Damage;
            }
        }
        // Outside cells bonded into the window keep their bits recorded too (SetCell drops them).
        for (int y = y0 - 1; y <= y1; y++)
        for (int x = x0 - 1; x <= x1; x++)
            if (!w.Contains(x, y) && coarse.InBounds(x, y) && coarse.GetBonds(x, y) != 0) w._coarseBonds[(x, y)] = coarse.GetBonds(x, y);
        // Bonds: full inside each block; across blocks only where the coarse pair was bonded.
        fine.BuildBonds(0, 0, fine.WidthInCells, fine.HeightInCells);
        for (int fy = 0; fy < fine.HeightInCells; fy++)
        for (int fx = 0; fx < fine.WidthInCells; fx++)
        {
            byte bits = fine.GetBonds(fx, fy);
            if (bits == 0) continue;
            int cx = x0 + fx / k, cy = y0 + fy / k;
            for (int b = 0; b < BondDirs.Count; b++)
            {
                if ((bits & (1 << b)) == 0) continue;
                int nfx = fx + BondDirs.Dx[b], nfy = fy + BondDirs.Dy[b];
                int ncx = x0 + nfx / k, ncy = y0 + nfy / k;
                if (ncx == cx && ncy == cy) continue;
                if (!CoarseBonded(coarse, w._coarseBonds, cx, cy, ncx, ncy)) fine.ClearBond(fx, fy, b);
            }
        }
        // Gas: split each coarse gas cell over its K × K fine gas cells by open volume.
        var cg = coarse.Gas; var fg = fine.Gas;
        int f = CoarseField.Factor, ns = cg.Species.Count;
        for (int gy = y0 / f; gy < y1 / f; gy++)
        for (int gx = x0 / f; gx < x1 / f; gx++)
        {
            var blk = cg.BlockAt(gx, gy);
            if (blk == null) continue;
            int i = CoarseField.LocalIndex(gx, gy);
            double total = 0;
            for (int s = 0; s < ns; s++) total += blk.SpeciesMass[i * ns + s];
            double energy = blk.Energy[i];
            if (total <= 0 && energy == 0) continue;
            var vols = new double[k * k];
            double vsum = 0;
            for (int j = 0; j < k * k; j++)
            {
                int fgx = (gx * f - x0) * k / f + j % k, fgy = (gy * f - y0) * k / f + j / k;
                vols[j] = fg.OpenVolume(fgx, fgy); vsum += vols[j];
            }
            if (vsum <= 0) { for (int j = 0; j < k * k; j++) vols[j] = 1; vsum = k * k; } // gas in a filled cell: spread evenly
            for (int j = 0; j < k * k; j++)
            {
                if (vols[j] <= 0) continue;
                int fgx = (gx * f - x0) * k / f + j % k, fgy = (gy * f - y0) * k / f + j / k;
                double share = vols[j] / vsum;
                for (int s = 0; s < ns; s++)
                {
                    double m = blk.SpeciesMass[i * ns + s];
                    if (m <= 0) continue;
                    fg.AddGasWithEnergy(fgx, fgy, s, m * share, energy * share * (total > 0 ? m / total : 0));
                }
            }
            for (int s = 0; s < ns; s++) blk.SpeciesMass[i * ns + s] = 0;
            blk.Energy[i] = 0;
            cg.UpdateDerived(blk, i);
        }
        // Coarse side: the window is empty, foreign, and sealed for gas.
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
                if (!coarse.GetCell(x, y).IsEmpty) coarse.SetCell(x, y, MaterialIds.Vacuum);
        var prev = coarse.IsForeign;
        coarse.IsForeign = prev == null ? w.Contains : (x, y) => w.Contains(x, y) || prev(x, y);
        w.SealEdges(seal: true);
        w._fineBondsAtRefine = fine.CountBonds();
        var after = RingBonds(coarse, x0, y0, x1, y1);
        foreach (var (id, b) in DamageAssessment.GridTally(fine)) after[id] = after.GetValueOrDefault(id) + b.Bonds / (double)(k * k);
        foreach (var id in before.Keys.Union(after.Keys)) w.BondOffsets[id] = before.GetValueOrDefault(id) - after.GetValueOrDefault(id);
        return w;
    }

    private static Dictionary<ushort, double> RingBonds(World coarse, int x0, int y0, int x1, int y1)
    {
        var d = new Dictionary<ushort, double>();
        for (int y = Math.Max(0, y0 - 1); y < Math.Min(coarse.HeightInCells, y1 + 1); y++)
            for (int x = Math.Max(0, x0 - 1); x < Math.Min(coarse.WidthInCells, x1 + 1); x++)
            {
                ushort id = Comp(coarse, x, y);
                if (id == 0 || coarse.GetCell(x, y).IsEmpty) continue;
                d[id] = d.GetValueOrDefault(id) + System.Numerics.BitOperations.PopCount(coarse.GetBonds(x, y));
            }
        return d;
    }

    private static bool CoarseBonded(World coarse, Dictionary<(int, int), byte> bonds, int ax, int ay, int bx, int by)
    {
        for (int b = 0; b < BondDirs.Count; b++)
        {
            if (ax + BondDirs.Dx[b] == bx && ay + BondDirs.Dy[b] == by) return bonds.TryGetValue((ax, ay), out var bits) && (bits & (1 << b)) != 0;
            if (bx + BondDirs.Dx[b] == ax && by + BondDirs.Dy[b] == ay) return bonds.TryGetValue((bx, by), out var bits) && (bits & (1 << b)) != 0;
        }
        return false;
    }

    private static ushort Comp(World w, int x, int y) => w.ChunkAt(x, y)?.ComponentIds[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)] ?? 0;

    private void SealEdges(bool seal)
    {
        int f = CoarseField.Factor;
        int gx0 = X0 / f, gy0 = Y0 / f, gx1 = X1 / f, gy1 = Y1 / f;
        void Do(int ax, int ay, int bx, int by)
        {
            if (!Coarse.Gas.InBounds(ax, ay) || !Coarse.Gas.InBounds(bx, by)) return;
            if (seal) Coarse.Gas.SealFace(ax, ay, bx, by);
            else Coarse.Gas.UnsealFace(ax, ay, bx, by);
        }
        for (int gy = gy0; gy < gy1; gy++) { Do(gx0 - 1, gy, gx0, gy); Do(gx1 - 1, gy, gx1, gy); }
        for (int gx = gx0; gx < gx1; gx++) { Do(gx, gy0 - 1, gx, gy0); Do(gx, gy1 - 1, gx, gy1); }
    }

    /// <summary>
    /// One coupling pass across the window edge (call once per slow step, and per harness step while events run).
    /// For each outside coarse gas cell and each fine gas cell along the inside of the shared edge, moves
    /// <paramref name="alpha"/> of the mass that would equalise their pressures (at the donor's temperature),
    /// scaled by the open fraction of the shared face; the moved gas carries the donor's composition and
    /// specific internal energy. Mass is exact; total energy is unchanged (to rounding), never created.
    /// </summary>
    public void CoupleGas(double alpha = 0.5)
    {
        int f = CoarseField.Factor;
        int gx0 = X0 / f, gy0 = Y0 / f, gx1 = X1 / f, gy1 = Y1 / f;
        // (outside coarse gas cell, inside coarse gas cell, side): left, right, top, bottom.
        for (int gy = gy0; gy < gy1; gy++) { Edge(gx0 - 1, gy, 0, gy, true, alpha); Edge(gx1, gy, (gx1 - gx0) * K - 1, gy, true, alpha); }
        for (int gx = gx0; gx < gx1; gx++) { Edge(gx, gy0 - 1, gx, 0, false, alpha); Edge(gx, gy1, gx, (gy1 - gy0) * K - 1, false, alpha); }
    }

    // vertical edge (left/right): outside (ox, oy), fine gas column fcol, coarse gas row gy; horizontal likewise.
    private void Edge(int ox, int oy, int a, int b, bool vertical, double alpha)
    {
        var cg = Coarse.Gas; var fg = Fine.Gas;
        if (!cg.InBounds(ox, oy)) return;
        int f = CoarseField.Factor;
        for (int j = 0; j < K; j++)
        {
            int fgx, fgy;
            if (vertical) { fgx = a; fgy = (b - Y0 / f) * K + j; } else { fgx = (a - X0 / f) * K + j; fgy = b; }
            // Open fraction of the shared sub-face: f fine cells along the edge.
            int open = 0;
            for (int t = 0; t < f; t++)
            {
                int fx, fy, cx, cy;
                if (vertical)
                {
                    fy = fgy * f + t; fx = fgx == 0 ? 0 : Fine.WidthInCells - 1;
                    cy = Y0 + fy / K; cx = fgx == 0 ? X0 - 1 : X1;
                }
                else
                {
                    fx = fgx * f + t; fy = fgy == 0 ? 0 : Fine.HeightInCells - 1;
                    cx = X0 + fx / K; cy = fgy == 0 ? Y0 - 1 : Y1;
                }
                if (Fine.GetCell(fx, fy).IsEmpty && Coarse.GetCell(cx, cy).IsEmpty) open++;
            }
            if (open == 0) continue;
            Exchange(cg, ox, oy, fg, fgx, fgy, alpha * open / f / K);
        }
    }

    private void Exchange(CoarseField ca, int ax, int ay, CoarseField cb, int bx, int by, double alpha)
    {
        double va = ca.OpenVolume(ax, ay), vb = cb.OpenVolume(bx, by);
        if (va <= 0 || vb <= 0) return;
        double pa = ca.PressureAt(ax, ay), pb = cb.PressureAt(bx, by);
        if (pa == pb) return;
        bool aDonor = pa > pb;
        var (dF, dx, dy, dv, dp, rF, rx, ry, rv, rp) = aDonor ? (ca, ax, ay, va, pa, cb, bx, by, vb, pb) : (cb, bx, by, vb, pb, ca, ax, ay, va, pa);
        var db = dF.BlockAt(dx, dy);
        if (db == null) return;
        int di = CoarseField.LocalIndex(dx, dy), ns = dF.Species.Count;
        double md = 0;
        for (int s = 0; s < ns; s++) md += db.SpeciesMass[di * ns + s];
        if (md <= 1e-30) return;
        double x = (dp - rp) / (dp / md * (1 + dv / rv));
        double dm = Math.Min(alpha * x, 0.5 * md);
        if (!(dm > 0)) return;
        double frac = dm / md;
        double de = db.Energy[di] * frac;
        for (int s = 0; s < ns; s++)
        {
            double m = db.SpeciesMass[di * ns + s] * frac;
            if (m <= 0) continue;
            db.SpeciesMass[di * ns + s] -= m;
            rF.AddGasWithEnergy(rx, ry, s, m, de * (m / dm));
        }
        db.Energy[di] -= de;
        dF.UpdateDerived(db, di);
        CoupledMass += aDonor ? dm : -dm;
    }

    /// <summary>
    /// Merges the window back into the coarse world if it is uniform and quiet: no shards, no fine bond broken
    /// since refinement, and every K × K block one material and component with no damage. Temperatures merge
    /// heat-capacity weighted and gas sums back, so mass is exact and energy is conserved to rounding. The
    /// coarse bonds of the window are restored exactly. Returns false (nothing changed) otherwise.
    /// </summary>
    public bool TryCoarsen()
    {
        if (Fine.HasBodies && Fine.Bodies.Shards.Count > 0) return false;
        if (Fine.CountBonds() != _fineBondsAtRefine) return false;
        int k = K;
        var merged = new List<(int x, int y, ushort mat, ushort comp, double t)>();
        for (int y = Y0; y < Y1; y++)
        for (int x = X0; x < X1; x++)
        {
            int bx = (x - X0) * k, by = (y - Y0) * k;
            var first = Fine.GetCell(bx, by);
            ushort comp0 = Comp(Fine, bx, by);
            double heat = 0, cap = 0;
            for (int dy = 0; dy < k; dy++)
            for (int dx = 0; dx < k; dx++)
            {
                var c = Fine.GetCell(bx + dx, by + dy);
                if (c.MaterialId != first.MaterialId || Comp(Fine, bx + dx, by + dy) != comp0 || c.Damage != 0) return false;
                if (c.IsEmpty) continue;
                double m = Fine.CellMass(c.MaterialId, 0) * Fine.Materials[c.MaterialId].HeatCapacity;
                heat += m * c.Temperature; cap += m;
            }
            if (!first.IsEmpty) merged.Add((x, y, first.MaterialId, comp0, cap > 0 ? heat / cap : first.Temperature));
        }
        // Unseal and un-foreign first so the coarse cells can be authored and gas can flow again.
        SealEdges(seal: false);
        Coarse.IsForeign = null; // a host with several windows re-installs the predicate for the others
        foreach (var (x, y, mat, comp, t) in merged) Coarse.SetCell(x, y, mat, comp, t);
        foreach (var ((x, y), bits) in _coarseBonds)
        {
            var ch = Coarse.ChunkAt(x, y);
            if (ch != null && !ch.Cells[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)].IsEmpty) ch.Bonds[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)] = bits;
        }
        // Gas back: sum K × K fine gas cells into each coarse gas cell.
        var cg = Coarse.Gas; var fg = Fine.Gas;
        int f = CoarseField.Factor, ns = cg.Species.Count;
        for (int gy = Y0 / f; gy < Y1 / f; gy++)
        for (int gx = X0 / f; gx < X1 / f; gx++)
            for (int j = 0; j < k * k; j++)
            {
                int fgx = (gx * f - X0) * k / f + j % k, fgy = (gy * f - Y0) * k / f + j / k;
                var fb = fg.BlockAt(fgx, fgy);
                if (fb == null) continue;
                int fi = CoarseField.LocalIndex(fgx, fgy);
                double e = fb.Energy[fi];
                double mt = 0;
                for (int s = 0; s < ns; s++) mt += fb.SpeciesMass[fi * ns + s];
                for (int s = 0; s < ns; s++)
                {
                    double m = fb.SpeciesMass[fi * ns + s];
                    if (m > 0) cg.AddGasWithEnergy(gx, gy, s, m, mt > 0 ? e * m / mt : 0);
                    fb.SpeciesMass[fi * ns + s] = 0;
                }
                fb.Energy[fi] = 0;
                fg.UpdateDerived(fb, fi);
            }
        // Empty the fine world's cells (it is discarded).
        for (int fy = 0; fy < Fine.HeightInCells; fy++)
            for (int fx = 0; fx < Fine.WidthInCells; fx++)
                if (!Fine.GetCell(fx, fy).IsEmpty) Fine.SetCell(fx, fy, MaterialIds.Vacuum);
        return true;
    }
}
