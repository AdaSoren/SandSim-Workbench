using System;
using System.Collections.Generic;
using System.Numerics;

namespace SandSim.Core;

/// <summary>
/// Phase 1 cellular-automaton motion for powders and liquids, driven by the gravity field and
/// limited to each chunk's dirty rect. Settled chunks sleep. Moves are swaps, so mass is conserved.
/// Behaviour is selected by material phase and density (data), never by material id.
/// </summary>
public static class CellularAutomaton
{
    /// <summary>Statistics for one step.</summary>
    public readonly record struct StepStats(int ActiveChunks, int CellsVisited, int Moves);

    public static StepStats Step(World world)
    {
        uint tick = ++world.Tick;
        var active = new List<Chunk>();
        foreach (var chunk in world.Chunks)
            if (chunk.BeginStep())
                active.Add(chunk);

        // Process chunks furthest along gravity first so falling columns move together.
        if (active.Count > 1)
        {
            var keys = new double[active.Count];
            for (int i = 0; i < active.Count; i++)
            {
                var c = active[i];
                double cx = c.OriginX + 0.5 * Chunk.Size * world.CellSize(c.Rung);
                double cy = c.OriginY + 0.5 * Chunk.Size * world.CellSize(c.Rung);
                Vector2 g = world.Gravity.Sample(cx, cy);
                keys[i] = -(g.X * cx + g.Y * cy);
            }
            var arr = active.ToArray();
            Array.Sort(keys, arr);
            active.Clear();
            active.AddRange(arr);
        }

        int visited = 0, moves = 0;
        foreach (var chunk in active)
        {
            StepChunk(world, chunk, tick, ref visited, ref moves);
            chunk.EndStep();
        }
        return new StepStats(active.Count, visited, moves);
    }

    private static void StepChunk(World world, Chunk chunk, uint tick, ref int visited, ref int moves)
    {
        double cs = world.CellSize(chunk.Rung);
        Vector2 gc = world.Gravity.Sample(chunk.OriginX + 32 * cs, chunk.OriginY + 32 * cs);
        bool yUp = gc.Y > 0 || (gc.Y == 0 && (tick & 1) == 0); // iterate from the "bottom" along gravity
        bool xUp = gc.X > 0 || (gc.X == 0 && (tick & 2) == 0);

        int x0 = chunk.DirtyMinX, x1 = chunk.DirtyMaxX, y0 = chunk.DirtyMinY, y1 = chunk.DirtyMaxY;
        int baseX = chunk.ChunkX << Chunk.Shift, baseY = chunk.ChunkY << Chunk.Shift;
        var materials = world.Materials;

        for (int yi = 0; yi <= y1 - y0; yi++)
        {
            int ly = yUp ? y1 - yi : y0 + yi;
            for (int xi = 0; xi <= x1 - x0; xi++)
            {
                int lx = xUp ? x1 - xi : x0 + xi;
                int idx = Chunk.Index(lx, ly);
                if (chunk.UpdateStamp[idx] == tick)
                    continue;
                visited++;
                ref readonly Material m = ref materials[chunk.Cells[idx].MaterialId];
                if (m.Phase != MaterialPhase.Powder && m.Phase != MaterialPhase.Liquid)
                    continue;
                if (TryMove(world, chunk, idx, baseX + lx, baseY + ly, in m, tick, cs))
                    moves++;
            }
        }
    }

    private static bool TryMove(World world, Chunk chunk, int idx, int x, int y, in Material m, uint tick, double cs)
    {
        Vector2 g = world.Gravity.Sample(chunk.OriginX + ((x & Chunk.Mask) + 0.5) * cs, chunk.OriginY + ((y & Chunk.Mask) + 0.5) * cs);
        int down = GridDirections.Quantize(g);
        if (down < 0)
            return false; // no gravity: grains keep their place (they float)

        int side = (int)(((uint)x * 73856093u ^ (uint)y * 19349663u ^ tick) & 1) == 0 ? 1 : -1;
        if (TryMoveDir(world, chunk, idx, x, y, in m, down, tick)) return true;
        if (TryMoveDir(world, chunk, idx, x, y, in m, GridDirections.Rotate(down, side), tick)) return true;
        if (TryMoveDir(world, chunk, idx, x, y, in m, GridDirections.Rotate(down, -side), tick)) return true;
        if (m.Phase == MaterialPhase.Liquid)
        {
            if (TryDisperse(world, chunk, idx, x, y, in m, down, side, tick)) return true;
            if (TryDisperse(world, chunk, idx, x, y, in m, down, -side, tick)) return true;
        }
        return false;
    }

    /// <summary>Liquid levelling: walk up to <see cref="LiquidDispersion"/> cells sideways (perpendicular to
    /// gravity) over passable cells and jump to the first one that has room below it.</summary>
    private static bool TryDisperse(World world, Chunk chunk, int idx, int x, int y, in Material m, int down, int side, uint tick)
    {
        int perp = GridDirections.Rotate(down, 2 * side);
        int px = GridDirections.Dx[perp], py = GridDirections.Dy[perp];
        int gx = GridDirections.Dx[down], gy = GridDirections.Dy[down];
        for (int k = 1; k <= LiquidDispersion; k++)
        {
            int tx = x + k * px, ty = y + k * py;
            if (!CanEnter(world, chunk.Rung, tx, ty, in m, tick))
                return false;
            if (CanEnter(world, chunk.Rung, tx + gx, ty + gy, in m, tick))
                return Swap(world, chunk, idx, x, y, tx, ty, tick);
        }
        return false;
    }

    /// <summary>Maximum sideways distance (cells) a liquid cell looks for a lower spot each step.</summary>
    public const int LiquidDispersion = 16;

    private static bool CanEnter(World world, byte rung, int tx, int ty, in Material m, uint tick)
    {
        if (!world.InBounds(tx, ty))
            return false;
        if (world.IsForeign != null && world.IsForeign(tx, ty))
            return false; // that space is owned by another rung's layer (Phase 6)
        var dst = world.ChunkAt(tx, ty);
        if (dst == null)
            return true; // unallocated = vacuum
        if (dst.Rung != rung)
            return false; // Phase 1: no motion across rungs (Phase 6)
        int dstIdx = Chunk.Index(tx & Chunk.Mask, ty & Chunk.Mask);
        ref readonly Material t = ref world.Materials[dst.Cells[dstIdx].MaterialId];
        if (t.Phase == MaterialPhase.Empty)
            return true;
        // Denser movers displace lighter liquids, unless that liquid already moved this tick.
        return t.Phase == MaterialPhase.Liquid && m.Density > t.Density && dst.UpdateStamp[dstIdx] != tick;
    }

    private static bool Swap(World world, Chunk src, int srcIdx, int x, int y, int tx, int ty, uint tick)
    {
        var dst = world.GetOrCreateChunkAt(tx, ty, src.Rung);
        int dstIdx = Chunk.Index(tx & Chunk.Mask, ty & Chunk.Mask);
        (src.Cells[srcIdx], dst.Cells[dstIdx]) = (dst.Cells[dstIdx], src.Cells[srcIdx]);
        (src.ComponentIds[srcIdx], dst.ComponentIds[dstIdx]) = (dst.ComponentIds[dstIdx], src.ComponentIds[srcIdx]);
        dst.UpdateStamp[dstIdx] = tick;
        world.GeometryVersion++;
        if (!src.Cells[srcIdx].IsEmpty)
            src.UpdateStamp[srcIdx] = tick; // a displaced liquid also counts as moved
        world.MarkDirty(x, y);
        world.MarkDirty(tx, ty);
        if (world.Materials[dst.Cells[dstIdx].MaterialId].Phase == MaterialPhase.Liquid)
        {
            // Resting liquid up to LiquidDispersion cells away may now find the vacated spot.
            int r = LiquidDispersion + 1;
            world.MarkDirtyRect(x - r, y - r, x + r, y + r);
        }
        return true;
    }

    private static bool TryMoveDir(World world, Chunk src, int srcIdx, int x, int y, in Material m, int dir, uint tick)
    {
        int dx = GridDirections.Dx[dir], dy = GridDirections.Dy[dir];
        int tx = x + dx, ty = y + dy;
        // No squeezing diagonally between two solid cells.
        if (dx != 0 && dy != 0 && IsSolid(world, x + dx, y) && IsSolid(world, x, y + dy))
            return false;
        if (!CanEnter(world, src.Rung, tx, ty, in m, tick))
            return false;
        return Swap(world, src, srcIdx, x, y, tx, ty, tick);
    }

    private static bool IsSolid(World world, int x, int y)
        => !world.InBounds(x, y) || world.Materials[world.GetMaterial(x, y)].Phase == MaterialPhase.Solid;
}
