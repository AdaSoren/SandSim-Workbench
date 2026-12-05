using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>
/// Cellular-automaton motion for powder and liquid cells under a vector
/// gravity field. Only chunks with a dirty rect are visited; settled chunks sleep.
///
/// Each movable cell carries a velocity and a sub-cell offset (its centre of
/// mass inside the cell). Per sub-step: v += a·dt, offset += v·dt/dx; when the
/// offset leaves the cell the cell moves one cell (into empty space, or by
/// swapping with a lighter fluid). Blocked motion loses its velocity
/// component (inelastic). A cell resting against something in the gravity
/// direction may slide to a free diagonal (powder) or also sideways (liquid).
///
/// Energy: every update compares the cell's mechanical energy (½mv² + m·φ)
/// before and after. Any loss becomes heat in the cell (so the total is
/// conserved); any gain is removed by slowing the cell, or the move is
/// refused. Motion therefore can never create energy.
/// </summary>
public sealed class CaSolver
{
    /// <summary>Upper bound on a CA sub-step, s.</summary>
    public double MaxSubStepS { get; set; } = 0.01;
    /// <summary>Fraction of a cell a cell may travel per sub-step.</summary>
    public double Courant { get; set; } = 0.5;
    /// <summary>Below this acceleration (m/s^2) a cell has no "down" and does not slide.</summary>
    public double MinSlideAccel { get; set; } = 1e-3;
    /// <summary>
    /// Powder may step sideways to gravity only if that lowers its potential by at least this
    /// fraction of |a|·dx (a friction threshold; 0.2 is about an 11 degree tilt).
    /// </summary>
    public double PowderSideSlideMinDrop { get; set; } = 0.2;
    /// <summary>Maximum depth of the chain update (a cell first updates the movable cell blocking it).</summary>
    public int MaxChainDepth { get; set; } = 128;

    private uint _rng;
    private byte _stamp;
    private double _maxSpeed;
    private readonly List<int> _order = new();

    // 8 directions in world frame (+y up), counter-clockwise from +x.
    private static readonly int[] DirX = { 1, 1, 0, -1, -1, -1, 0, 1 };
    private static readonly int[] DirY = { 0, 1, 1, 1, 0, -1, -1, -1 };

    internal (uint Rng, byte Stamp) CaptureRandom() => (_rng, _stamp);
    internal void RestoreRandom(uint rng, byte stamp) { _rng = rng; _stamp = stamp; }

    public CaSolver(uint seed = 12345)
    {
        _rng = seed == 0 ? 1u : seed;
    }

    /// <summary>Sub-steps taken in the last <see cref="Step"/>.</summary>
    public int LastSubSteps { get; private set; }
    public double LastMinDt { get; private set; }
    /// <summary>Cells moved in the last <see cref="Step"/>.</summary>
    public long LastMoves { get; private set; }

    /// <summary>Advance the CA by <paramref name="dt"/> seconds in CFL-limited sub-steps.</summary>
    public void Step(World w, double dt)
    {
        LastSubSteps = 0;
        LastMoves = 0;
        LastMinDt = dt;
        double amax = MaxAcceleration(w);
        double done = 0;
        while (done < dt - 1e-15)
        {
            double sub = Math.Min(MaxSubStepS, dt - done);
            double dx = w.BaseCellSizeM;
            double vBound = _maxSpeed + amax * sub;
            if (vBound * sub > Courant * dx)
                sub = Math.Max(1e-9, Courant * dx / Math.Max(vBound, 1e-12));
            // Do not leave a sliver at the end.
            if (dt - done - sub < 1e-12) sub = dt - done;
            SubStep(w, sub);
            done += sub;
            LastSubSteps++;
            LastMinDt = Math.Min(LastMinDt, sub);
        }
    }

    private static double MaxAcceleration(World w)
    {
        var g = w.Gravity;
        return g.Mode switch
        {
            GravityMode.Uniform => Math.Sqrt(g.Ax * g.Ax + g.Ay * g.Ay),
            // Peak of the Plummer profile: 2 mu / (3 sqrt(3) eps^2).
            GravityMode.Point => 2 * g.Mu / (3 * Math.Sqrt(3) * g.SofteningM * g.SofteningM),
            _ => 0,
        };
    }

    private uint NextRandom()
    {
        uint x = _rng;
        x ^= x << 13; x ^= x >> 17; x ^= x << 5;
        _rng = x;
        return x;
    }

    /// <summary>One CA sub-step over the awake chunks.</summary>
    public void SubStep(World w, double dt)
    {
        _stamp = (byte)(_stamp == 255 ? 1 : _stamp + 1);
        _maxSpeed = 0;
        _dt = dt;
        w.BeginSubStep();

        // Visit awake chunks lowest potential first, so cells nearer the "bottom" move out of the way first.
        _order.Clear();
        for (int c = 0; c < w.Chunks.Length; c++)
            if (w.Chunks[c].Awake != 0) _order.Add(c);
        if (_order.Count == 0) return;
        double half = World.ChunkSize * 0.5 * w.BaseCellSizeM;
        _order.Sort((a, b) =>
        {
            var ca = w.Chunks[a]; var cb = w.Chunks[b];
            double pa = w.Gravity.Potential(ca.Cx * World.ChunkSize * w.BaseCellSizeM + half, w.HeightM - ca.Cy * World.ChunkSize * w.BaseCellSizeM - half);
            double pb = w.Gravity.Potential(cb.Cx * World.ChunkSize * w.BaseCellSizeM + half, w.HeightM - cb.Cy * World.ChunkSize * w.BaseCellSizeM - half);
            int cmp = pa.CompareTo(pb);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        bool flipX = (NextRandom() & 1) != 0;
        foreach (int c in _order)
        {
            ref Chunk ch = ref w.Chunks[c];
            int r = ch.Rung;
            int bx = ch.Cx * World.ChunkSize, by = ch.Cy * World.ChunkSize;
            // Dirty rectangle in base cells, snapped to the chunk's cells (anchors every r base cells).
            int x0 = bx + (ch.MinX & ~(r - 1)), x1 = Math.Min(bx + ch.MaxX, w.WidthCells - 1);
            int y0 = by + (ch.MinY & ~(r - 1)), y1 = Math.Min(by + ch.MaxY, w.HeightCells - 1);
            x1 = x0 + (x1 - x0) / r * r; y1 = y0 + (y1 - y0) / r * r;
            var (cxm, cym) = w.CellCentre((x0 + x1) / 2, (y0 + y1) / 2);
            var (gax, gay) = w.Gravity.Acceleration(cxm, cym);
            bool rowsOuter = Math.Abs(gay) >= Math.Abs(gax);
            // Screen y grows down; gravity with gay < 0 points down the screen, so visit high y first.
            bool yDesc = gay < 0;
            bool xDesc = rowsOuter ? flipX : gax < 0;
            if (rowsOuter)
            {
                for (int yi = 0; yi <= y1 - y0; yi += r)
                {
                    int y = yDesc ? y1 - yi : y0 + yi;
                    for (int xi = 0; xi <= x1 - x0; xi += r)
                        UpdateCell(w, xDesc ? x1 - xi : x0 + xi, y, dt);
                }
            }
            else
            {
                for (int xi = 0; xi <= x1 - x0; xi += r)
                {
                    int x = xDesc ? x1 - xi : x0 + xi;
                    for (int yi = 0; yi <= y1 - y0; yi += r)
                        UpdateCell(w, x, flipX ? y1 - yi : y0 + yi, dt);
                }
            }
        }
    }

    private enum Target { Blocked, Empty, Swap, Exit }

    /// <summary>Can the cell at (x, y) move by (sx, sy) (world frame, +y up)?</summary>
    private Target Probe(World w, int x, int y, int sx, int sy, in Material self)
    {
        int r = w.RungAt(x, y);
        int tx = x + sx * r, ty = y - sy * r;
        if (!w.InBounds(tx, ty))
            return w.Edge == EdgeMode.Open ? Target.Exit : Target.Blocked;
        // A cell moves only within its own rung: a chunk of another rung is a wall to it
        // (crossing would need resampling; refine / coarsen is 6b).
        if (w.RungAt(tx, ty) != r)
            return Target.Blocked;
        // No corner cutting: a diagonal move needs one of the two side cells free.
        if (sx != 0 && sy != 0)
        {
            bool sideA = w.InBounds(x + sx * r, y) && w.RungAt(x + sx * r, y) == r && w.MaterialAt(x + sx * r, y) == 0;
            bool sideB = w.InBounds(x, y - sy * r) && w.RungAt(x, y - sy * r) == r && w.MaterialAt(x, y - sy * r) == 0;
            if (!sideA && !sideB) return Target.Blocked;
        }
        ref Cell t = ref w.CellAt(tx, ty);
        if (t.Material == 0) return Target.Empty;
        ref readonly Material tm = ref w.Materials[t.Material];
        // A denser movable cell may sink through a lighter liquid.
        if (tm.Phase == MaterialPhase.Liquid && self.DensityKgM3 > tm.DensityKgM3 && t.BodyId == 0)
            return Target.Swap;
        return Target.Blocked;
    }

    private int _depth;
    private double _dt;

    /// <summary>
    /// Probe, but if a movable cell that has not been updated this sub-step is in the way,
    /// update it first (it may move away). Keeps trains of moving cells together whatever
    /// the scan order.
    /// </summary>
    private Target ProbeChained(World w, int x, int y, int sx, int sy, in Material self)
    {
        int r = w.RungAt(x, y);
        int tx = x + sx * r, ty = y - sy * r;
        if (_depth < MaxChainDepth && w.InBounds(tx, ty) && w.RungAt(tx, ty) == r)
        {
            ref Cell t = ref w.CellAt(tx, ty);
            if (t.Material != 0 && t.Stamp != _stamp && t.BodyId == 0 && w.IsMovable(t))
            {
                _depth++;
                UpdateCell(w, tx, ty, _dt);
                _depth--;
            }
        }
        return Probe(w, x, y, sx, sy, self);
    }

    private void UpdateCell(World w, int x, int y, double dt)
    {
        int i = w.Index(x, y);
        ref Cell c = ref w.Cells[i];
        if (c.Material == 0 || c.Stamp == _stamp || c.BodyId != 0) return;
        ref readonly Material m = ref w.Materials[c.Material];
        if (!w.IsMovable(c)) return;
        // Stamp first so a chain update cannot come back to this cell.
        c.Stamp = _stamp;

        int r = w.RungAt(x, y);
        double dx = w.BaseCellSizeM * r;
        double mass = w.CellMass(c.Material, r);
        var (px, py) = w.MassCentre(x, y, c);
        double eOld = 0.5 * mass * ((double)c.VxMs * c.VxMs + (double)c.VyMs * c.VyMs) + mass * w.Gravity.Potential(px, py);
        var (ax, ay) = w.Gravity.Acceleration(px, py);

        double vx = c.VxMs + ax * dt, vy = c.VyMs + ay * dt;
        double ox = c.OffX + vx * dt / dx, oy = c.OffY + vy * dt / dx;
        int sx = ox > 0.5 ? 1 : ox < -0.5 ? -1 : 0;
        int sy = oy > 0.5 ? 1 : oy < -0.5 ? -1 : 0;

        int mx = 0, my = 0;
        Target kind = Target.Blocked;
        if (sx != 0 || sy != 0)
        {
            kind = ProbeChained(w, x, y, sx, sy, m);
            if (kind != Target.Blocked)
            {
                mx = sx; my = sy;
            }
            else if (sx != 0 && sy != 0)
            {
                // Diagonal blocked: try the axis with the larger overshoot first.
                bool xFirst = Math.Abs(ox) >= Math.Abs(oy);
                for (int k = 0; k < 2 && kind == Target.Blocked; k++)
                {
                    bool useX = (k == 0) == xFirst;
                    int tx = useX ? sx : 0, ty = useX ? 0 : sy;
                    kind = ProbeChained(w, x, y, tx, ty, m);
                    if (kind != Target.Blocked) { mx = tx; my = ty; }
                }
            }
            // Components that could not be followed are blocked: inelastic stop.
            // A cell blocked by a movable cell moving the same way keeps at most that cell's speed
            // (a falling column or a drifting block moves as a train instead of stopping).
            if (sx != 0 && mx != sx) { vx = BlockedSpeed(w, x + sx * r, y, sx, vx, true, r); ox = Math.Clamp(ox, -0.5, 0.5); }
            if (sy != 0 && my != sy) { vy = BlockedSpeed(w, x, y - sy * r, sy, vy, false, r); oy = Math.Clamp(oy, -0.5, 0.5); }
        }

        bool slid = false;
        if (mx == 0 && my == 0)
        {
            // Not moving on its own: slide if resting against something in the gravity direction.
            double amag = Math.Sqrt(ax * ax + ay * ay);
            if (amag > MinSlideAccel)
            {
                int gd = Direction8(ax, ay);
                if (Probe(w, x, y, DirX[gd], DirY[gd], m) == Target.Blocked)
                {
                    int first = (NextRandom() & 1) == 0 ? 1 : -1;
                    for (int k = 0; k < 2 && !slid; k++)
                    {
                        int d = (gd + (k == 0 ? first : -first) + 8) & 7;
                        kind = Probe(w, x, y, DirX[d], DirY[d], m);
                        if (kind != Target.Blocked) { mx = DirX[d]; my = DirY[d]; slid = true; }
                    }
                    // Sideways (90 degrees off the quantised gravity direction): liquids always may;
                    // powder only if it is clearly downhill (a curved field), so a powder pile
                    // under uniform gravity still stands at its angle of repose.
                    for (int k = 0; k < 2 && !slid; k++)
                    {
                        int d = (gd + (k == 0 ? 2 * first : -2 * first) + 8) & 7;
                        if (m.Phase != MaterialPhase.Liquid)
                        {
                            var (cx0, cy0) = w.CoarseCentre(x, y);
                            var (cx1, cy1) = w.CoarseCentre(x + DirX[d] * r, y - DirY[d] * r);
                            if (!w.InBounds(x + DirX[d] * r, y - DirY[d] * r)) continue;
                            double drop = w.Gravity.Potential(cx0, cy0) - w.Gravity.Potential(cx1, cy1);
                            if (drop < PowderSideSlideMinDrop * amag * dx) continue;
                        }
                        kind = Probe(w, x, y, DirX[d], DirY[d], m);
                        if (kind != Target.Blocked) { mx = DirX[d]; my = DirY[d]; slid = true; }
                    }
                }
            }
        }

        // New offset relative to the destination cell, kept inside it. A free move carries the
        // centre of mass across the boundary; a slide moves the grain by one whole cell and keeps
        // its offset (it stays pressed toward gravity, so the step is a clean cell-to-cell drop).
        double nox = slid ? Math.Clamp(ox, -0.5, 0.5) : Math.Clamp(ox - mx, -0.5, 0.5);
        double noy = slid ? Math.Clamp(oy, -0.5, 0.5) : Math.Clamp(oy - my, -0.5, 0.5);
        int nx = x + mx * r, ny = y - my * r;

        if (kind == Target.Exit && (mx != 0 || my != 0))
        {
            // Leaves through an open edge: book it in the off-scene store with all its energy.
            w.OffSceneMassKg += mass;
            w.OffSceneEnergyJ += eOld + mass * m.SpecificHeatJKgK * c.TemperatureK;
            c = default;
            w.ComponentIds[i] = 0;
            w.LayoutVersion++;
            w.MarkDirtyAround(x, y);
            LastMoves++;
            return;
        }

        bool moving = mx != 0 || my != 0;
        bool swap = moving && kind == Target.Swap;

        // Energy check on the candidate state (values rounded to their stored float precision).
        float fvx = (float)vx, fvy = (float)vy, fox = (float)nox, foy = (float)noy;
        double eNew = MechanicalEnergy(w, nx, ny, fox, foy, fvx, fvy, mass);
        double otherOld = 0, otherNew = 0, otherMass = 0;
        if (swap)
        {
            ref Cell o = ref w.CellAt(nx, ny);
            otherMass = w.CellMass(o.Material, r);
            otherOld = MechanicalEnergy(w, nx, ny, o.OffX, o.OffY, o.VxMs, o.VyMs, otherMass);
            otherNew = MechanicalEnergy(w, x, y, 0f, 0f, o.VxMs, o.VyMs, otherMass);
        }
        double excess = (eNew + otherNew) - (eOld + otherOld);
        if (excess > 0)
        {
            double ke = 0.5 * mass * ((double)fvx * fvx + (double)fvy * fvy);
            if (ke > excess * (1 + 1e-9) + 1e-300)
            {
                double s = Math.Sqrt((ke - excess) / ke) * (1 - 1e-7);
                fvx = (float)(fvx * s); fvy = (float)(fvy * s);
                eNew = MechanicalEnergy(w, nx, ny, fox, foy, fvx, fvy, mass);
            }
            if ((eNew + otherNew) - (eOld + otherOld) > 0)
            {
                // Cannot pay for it: stay put, keep the old offset, drop velocity.
                moving = false; swap = false; nx = x; ny = y;
                fox = c.OffX; foy = c.OffY; fvx = 0; fvy = 0;
                otherOld = otherNew = 0;
                eNew = MechanicalEnergy(w, x, y, fox, foy, 0f, 0f, mass);
            }
        }
        double loss = (eOld + otherOld) - (eNew + otherNew);

        bool changed = moving || fvx != c.VxMs || fvy != c.VyMs || fox != c.OffX || foy != c.OffY;
        c.VxMs = fvx; c.VyMs = fvy; c.OffX = fox; c.OffY = foy;
        if (loss > 0)
            c.TemperatureK += loss / (mass * m.SpecificHeatJKgK);
        c.Stamp = _stamp;
        double speed = Math.Sqrt((double)fvx * fvx + (double)fvy * fvy);
        if (speed > _maxSpeed) _maxSpeed = speed;

        if (moving)
        {
            int j = w.Index(nx, ny);
            ref Cell t = ref w.Cells[j];
            if (swap)
            {
                t.OffX = 0; t.OffY = 0;
                t.Stamp = _stamp;
            }
            else
            {
                w.LayoutVersion++;
            }
            (w.Cells[i], w.Cells[j]) = (w.Cells[j], w.Cells[i]);
            (w.ComponentIds[i], w.ComponentIds[j]) = (w.ComponentIds[j], w.ComponentIds[i]);
            w.MarkDirtyAround(x, y);
            w.MarkDirtyAround(nx, ny);
            LastMoves++;
        }
        else if (changed)
        {
            w.MarkDirtyAround(x, y);
        }
    }

    /// <summary>Velocity component left after being blocked by the cell at (bx, by) in direction s.</summary>
    private double BlockedSpeed(World w, int bx, int by, int s, double v, bool xAxis, int r)
    {
        if (!w.InBounds(bx, by) || w.RungAt(bx, by) != r) return 0;
        ref Cell b = ref w.CellAt(bx, by);
        if (b.Material == 0 || b.BodyId != 0 || !w.IsMovable(b)) return 0;
        double bv = xAxis ? b.VxMs : b.VyMs;
        if (bv * s <= 0) return 0;
        return s * Math.Min(Math.Abs(v), Math.Abs(bv));
    }

    private static double MechanicalEnergy(World w, int x, int y, float ox, float oy, float vx, float vy, double mass)
    {
        // x, y is the anchor of a cell of size r (r = 1: a base cell); the offset is in its cells.
        double s = w.BaseCellSizeM;
        int r = w.RungAt(x, y);
        double px = (x + r * (0.5 + ox)) * s, py = (w.HeightCells - y - r * (0.5 - oy)) * s;
        return 0.5 * mass * ((double)vx * vx + (double)vy * vy) + mass * w.Gravity.Potential(px, py);
    }

    /// <summary>Nearest of the 8 neighbour directions to (ax, ay).</summary>
    private static int Direction8(double ax, double ay)
    {
        double ang = Math.Atan2(ay, ax);
        int d = (int)Math.Round(ang / (Math.PI / 4));
        return (d + 8) & 7;
    }
}
