using System;
using System.Collections.Generic;
using System.Numerics;

namespace SandSim.Core;

/// <summary>Grid-shape helpers for shards: rectangle cover and marching-squares outlines.</summary>
public static class Shapes
{
    /// <summary>
    /// Covers the occupied cells of a w×h mask exactly with axis-aligned rectangles (row runs merged
    /// downward when they line up). Rectangles are inclusive-exclusive in mask cell coordinates.
    /// </summary>
    public static List<(int x0, int y0, int x1, int y1)> RectangleCover(bool[] mask, int w, int h)
    {
        var used = new bool[mask.Length];
        var rects = new List<(int, int, int, int)>();
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            if (!mask[y * w + x] || used[y * w + x]) continue;
            int x1 = x;
            while (x1 < w && mask[y * w + x1] && !used[y * w + x1]) x1++;
            int y1 = y + 1;
            while (y1 < h)
            {
                bool ok = true;
                for (int k = x; k < x1 && ok; k++) ok = mask[y1 * w + k] && !used[y1 * w + k];
                if (!ok) break;
                y1++;
            }
            for (int yy = y; yy < y1; yy++) for (int k = x; k < x1; k++) used[yy * w + k] = true;
            rects.Add((x, y, x1, y1));
        }
        return rects;
    }

    /// <summary>
    /// Marching-squares outline of the occupied cells (iso 0.5, samples at cell centres), as closed loops
    /// in mask cell coordinates (cell (i, j) has its centre at (i + 0.5, j + 0.5)). Saddles are resolved
    /// as connected, matching the 8-neighbour bond lattice.
    /// </summary>
    public static List<List<Vector2>> MarchingSquares(bool[] mask, int w, int h)
    {
        bool At(int x, int y) => (uint)x < (uint)w && (uint)y < (uint)h && mask[y * w + x];
        // Segments between edge midpoints of the dual grid square whose corners are cell centres
        // (x, y), (x+1, y), (x+1, y+1), (x, y+1) for x in [-1, w), y in [-1, h).
        var segs = new List<(Vector2 a, Vector2 b)>();
        for (int y = -1; y < h; y++)
        for (int x = -1; x < w; x++)
        {
            int c = (At(x, y) ? 1 : 0) | (At(x + 1, y) ? 2 : 0) | (At(x + 1, y + 1) ? 4 : 0) | (At(x, y + 1) ? 8 : 0);
            if (c == 0 || c == 15) continue;
            float cx = x + 0.5f, cy = y + 0.5f;
            var top = new Vector2(cx + 0.5f, cy);
            var right = new Vector2(cx + 1, cy + 0.5f);
            var bottom = new Vector2(cx + 0.5f, cy + 1);
            var left = new Vector2(cx, cy + 0.5f);
            switch (c)
            {
                case 1: segs.Add((left, top)); break;
                case 2: segs.Add((top, right)); break;
                case 3: segs.Add((left, right)); break;
                case 4: segs.Add((right, bottom)); break;
                case 5: segs.Add((left, bottom)); segs.Add((right, top)); break; // connected saddle
                case 6: segs.Add((top, bottom)); break;
                case 7: segs.Add((left, bottom)); break;
                case 8: segs.Add((bottom, left)); break;
                case 9: segs.Add((bottom, top)); break;
                case 10: segs.Add((top, left)); segs.Add((bottom, right)); break; // connected saddle
                case 11: segs.Add((bottom, right)); break;
                case 12: segs.Add((right, left)); break;
                case 13: segs.Add((right, top)); break;
                case 14: segs.Add((top, left)); break;
            }
        }
        // Chain segments into loops by matching endpoints.
        var byStart = new Dictionary<Vector2, List<int>>();
        for (int i = 0; i < segs.Count; i++)
        {
            if (!byStart.TryGetValue(segs[i].a, out var l)) byStart[segs[i].a] = l = new List<int>();
            l.Add(i);
        }
        var usedSeg = new bool[segs.Count];
        var loops = new List<List<Vector2>>();
        for (int i = 0; i < segs.Count; i++)
        {
            if (usedSeg[i]) continue;
            var loop = new List<Vector2>();
            int cur = i;
            while (cur >= 0 && !usedSeg[cur])
            {
                usedSeg[cur] = true;
                loop.Add(segs[cur].a);
                int next = -1;
                if (byStart.TryGetValue(segs[cur].b, out var cands))
                    foreach (int k in cands) if (!usedSeg[k]) { next = k; break; }
                cur = next;
            }
            loops.Add(loop);
        }
        return loops;
    }

    /// <summary>Absolute area of a polygon (shoelace).</summary>
    public static double Area(IReadOnlyList<Vector2> poly)
    {
        double a = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var p = poly[i];
            var q = poly[(i + 1) % poly.Count];
            a += (double)p.X * q.Y - (double)q.X * p.Y;
        }
        return Math.Abs(a) / 2;
    }
}
