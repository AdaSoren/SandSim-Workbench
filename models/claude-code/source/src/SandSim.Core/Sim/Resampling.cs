using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>Outcome of trying to change one chunk's rung.</summary>
public readonly record struct ResampleResult(bool Done, string Reason, double HeatJ);

/// <summary>
/// Refine and coarsen chunks (§2.4, 6b). Mass is conserved exactly (a block of fine cells of
/// one material is the coarse cell's mass), thermal energy is conserved (the coarse cell's
/// temperature is the capacity-weighted mean), and any change of gravitational potential
/// from moving mass to the new cell centres is balanced against heat, so energy is never
/// gained. Kinetic energy left in a coarsened block (only tiny, "quiet" motion is allowed)
/// becomes heat.
/// </summary>
public static class Resampling
{
    /// <summary>Largest speed a cell may have for its block to count as quiet, m/s.</summary>
    public const double QuietSpeedMs = 1e-3;

    /// <summary>Split every cell of a chunk into cells of a finer rung.</summary>
    public static ResampleResult Refine(World w, int c, int newRung)
    {
        ref Chunk ch = ref w.Chunks[c];
        int r = ch.Rung;
        if (newRung >= r) return new(false, $"chunk is already at rung {r}", 0);
        if (HasBodyShadow(w, c)) return new(false, "a rigid body overlaps the chunk", 0);
        int k = r / newRung, n = ch.CellsPerSide;
        int slot = c * World.CellsPerChunkSlot;
        int bx = ch.Cx * World.ChunkSize, by = ch.Cy * World.ChunkSize;
        var old = new Cell[World.CellsPerChunkSlot];
        var oldComp = new int[World.CellsPerChunkSlot];
        Array.Copy(w.Cells, slot, old, 0, old.Length);
        Array.Copy(w.ComponentIds, slot, oldComp, 0, oldComp.Length);
        // Potential before (coarse cells at their mass centres).
        var pe0 = new double[old.Length];
        for (int ly = 0; ly < n; ly++)
            for (int lx = 0; lx < n; lx++)
            {
                int i = ly * World.ChunkSize + lx;
                if (old[i].Material == 0) continue;
                var (px, py) = w.MassCentre(bx + lx * r, by + ly * r, old[i]);
                pe0[i] = w.CellMass(old[i].Material, r) * w.Gravity.Potential(px, py);
            }
        Array.Clear(w.Cells, slot, World.CellsPerChunkSlot);
        Array.Clear(w.ComponentIds, slot, World.CellsPerChunkSlot);
        Array.Clear(w.Bonds, slot, World.CellsPerChunkSlot);
        ch.Rung = newRung;
        int nn = ch.CellsPerSide;
        double heat = 0;
        for (int ly = 0; ly < n; ly++)
            for (int lx = 0; lx < n; lx++)
            {
                int i = ly * World.ChunkSize + lx;
                if (old[i].Material == 0) continue;
                double m = w.CellMass(old[i].Material, newRung);
                double pe1 = 0;
                for (int b = 0; b < k; b++)
                    for (int a = 0; a < k; a++)
                    {
                        int fx = lx * k + a, fy = ly * k + b;
                        int j = slot + fy * World.ChunkSize + fx;
                        var cell = old[i];
                        cell.OffX = 0; cell.OffY = 0; cell.Stamp = 0;
                        w.Cells[j] = cell;
                        w.ComponentIds[j] = oldComp[i];
                        var (px, py) = w.CoarseCentre(bx + fx * newRung, by + fy * newRung);
                        pe1 += m * w.Gravity.Potential(px, py);
                    }
                // Potential gained by re-centring is paid from the cells' heat; lost potential becomes heat.
                double d = pe0[i] - pe1;
                if (d != 0)
                {
                    double cap = k * k * m * w.Materials[old[i].Material].SpecificHeatJKgK;
                    double dT = d / cap;
                    for (int b = 0; b < k; b++)
                        for (int a = 0; a < k; a++)
                            w.Cells[slot + (ly * k + b) * World.ChunkSize + lx * k + a].TemperatureK += dT;
                    heat += d;
                }
            }
        _ = nn;
        // Fine structural cells of one object are intact material: bond them (inside the chunk and to fine neighbours).
        w.BondRegion(bx - 1, by - 1, Math.Min(bx + World.ChunkSize, w.WidthCells - 1), Math.Min(by + World.ChunkSize, w.HeightCells - 1));
        Touched(w, c);
        return new(true, "", heat);
    }

    /// <summary>
    /// Merge a chunk's cells into a coarser rung, only if every block is uniform and quiet:
    /// all empty, or one material, component and flag set, undamaged, all internal bonds
    /// intact, no rigid body, and slower than <see cref="QuietSpeedMs"/>.
    /// </summary>
    public static ResampleResult Coarsen(World w, int c, int newRung)
    {
        ref Chunk ch = ref w.Chunks[c];
        int r = ch.Rung;
        if (newRung <= r) return new(false, $"chunk is already at rung {r}", 0);
        if (newRung > World.ChunkSize) return new(false, "rung too coarse", 0);
        int k = newRung / r, n = ch.CellsPerSide, nn = n / k;
        int slot = c * World.CellsPerChunkSlot;
        int bx = ch.Cx * World.ChunkSize, by = ch.Cy * World.ChunkSize;
        // Check every block first.
        for (int cy = 0; cy < nn; cy++)
            for (int cx = 0; cx < nn; cx++)
            {
                int i0 = slot + (cy * k) * World.ChunkSize + cx * k;
                ref readonly Cell first = ref w.Cells[i0];
                int comp = w.ComponentIds[i0];
                for (int b = 0; b < k; b++)
                    for (int a = 0; a < k; a++)
                    {
                        int fx = cx * k + a, fy = cy * k + b;
                        int i = slot + fy * World.ChunkSize + fx;
                        ref readonly Cell cell = ref w.Cells[i];
                        if (cell.BodyId != 0) return new(false, "a rigid body overlaps the chunk", 0);
                        if (cell.Material != first.Material) return new(false, $"mixed materials in a {newRung}x block", 0);
                        if (cell.Material == 0) continue;
                        if (w.ComponentIds[i] != comp) return new(false, "mixed component ids in a block", 0);
                        if (cell.Flags != first.Flags) return new(false, "mixed flags in a block", 0);
                        if (cell.Damage != 0) return new(false, "damaged cells", 0);
                        if (Math.Abs(cell.VxMs) > QuietSpeedMs || Math.Abs(cell.VyMs) > QuietSpeedMs) return new(false, "moving cells", 0);
                        if ((cell.Flags & CellFlags.Structural) != 0)
                        {
                            int x = bx + fx * r, y = by + fy * r;
                            // Bonds to the right / down / diagonals inside the block must be intact.
                            foreach (var (dx, dy, bit) in World.OwnedBonds)
                            {
                                int ax = a + dx, ay = b + dy;
                                if (ax < 0 || ax >= k || ay < 0 || ay >= k) continue;
                                if ((w.Bonds[i] & bit) == 0) return new(false, "broken bonds", 0);
                            }
                            _ = x; _ = y;
                        }
                    }
            }
        // Build the coarse cells.
        var cells = new Cell[nn * nn];
        var comps = new int[nn * nn];
        var dE = new double[nn * nn];
        for (int cy = 0; cy < nn; cy++)
            for (int cx = 0; cx < nn; cx++)
            {
                int i0 = slot + (cy * k) * World.ChunkSize + cx * k;
                var first = w.Cells[i0];
                if (first.Material == 0) continue;
                double m = w.CellMass(first.Material, r);
                double tSum = 0, pe0 = 0, ke = 0;
                for (int b = 0; b < k; b++)
                    for (int a = 0; a < k; a++)
                    {
                        int fx = cx * k + a, fy = cy * k + b;
                        ref readonly Cell cell = ref w.Cells[slot + fy * World.ChunkSize + fx];
                        tSum += cell.TemperatureK;
                        var (px, py) = w.MassCentre(bx + fx * r, by + fy * r, cell);
                        pe0 += m * w.Gravity.Potential(px, py);
                        ke += 0.5 * m * ((double)cell.VxMs * cell.VxMs + (double)cell.VyMs * cell.VyMs);
                    }
                var coarse = first;
                coarse.TemperatureK = tSum / (k * k);
                coarse.VxMs = 0; coarse.VyMs = 0; coarse.OffX = 0; coarse.OffY = 0; coarse.Stamp = 0;
                int ci = cy * nn + cx;
                cells[ci] = coarse;
                comps[ci] = w.ComponentIds[i0];
                double ccx = (bx + cx * newRung + 0.5 * newRung) * w.BaseCellSizeM;
                double ccy = (w.HeightCells - by - cy * newRung - 0.5 * newRung) * w.BaseCellSizeM;
                double pe1 = k * k * m * w.Gravity.Potential(ccx, ccy);
                dE[ci] = (pe0 - pe1) + ke; // to heat (negative: paid from heat)
            }
        // Bonds owned by neighbours into this chunk, and all bonds inside it, go (coarse cells are unbonded).
        for (int y = by; y < Math.Min(by + World.ChunkSize, w.HeightCells); y++)
            for (int x = bx; x < Math.Min(bx + World.ChunkSize, w.WidthCells); x++)
                if (x == bx || y == by || x == bx + World.ChunkSize - 1 || y == by + World.ChunkSize - 1) w.ClearBondsAt(x, y);
        Array.Clear(w.Cells, slot, World.CellsPerChunkSlot);
        Array.Clear(w.ComponentIds, slot, World.CellsPerChunkSlot);
        Array.Clear(w.Bonds, slot, World.CellsPerChunkSlot);
        ch.Rung = newRung;
        double heat = 0;
        for (int cy = 0; cy < nn; cy++)
            for (int cx = 0; cx < nn; cx++)
            {
                int ci = cy * nn + cx;
                if (cells[ci].Material == 0) continue;
                var cell = cells[ci];
                double cap = w.CellMass(cell.Material, newRung) * w.Materials[cell.Material].SpecificHeatJKgK;
                cell.TemperatureK += dE[ci] / cap;
                heat += dE[ci];
                int i = slot + cy * World.ChunkSize + cx;
                w.Cells[i] = cell;
                w.ComponentIds[i] = comps[ci];
            }
        Touched(w, c);
        return new(true, "", heat);
    }

    private static bool HasBodyShadow(World w, int c)
    {
        int slot = c * World.CellsPerChunkSlot;
        for (int i = slot; i < slot + World.CellsPerChunkSlot; i++) if (w.Cells[i].BodyId != 0) return true;
        return false;
    }

    private static void Touched(World w, int c)
    {
        w.LayoutVersion++;
        w.SolidVersion++;
        w.BondVersion++;
        var ch = w.Chunks[c];
        int bx = ch.Cx * World.ChunkSize, by = ch.Cy * World.ChunkSize;
        w.MarkDirty(bx, by);
        w.MarkDirty(Math.Min(bx + World.ChunkSize - 1, w.WidthCells - 1), Math.Min(by + World.ChunkSize - 1, w.HeightCells - 1));
    }
}
