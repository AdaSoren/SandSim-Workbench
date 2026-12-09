using System;
using System.Collections.Generic;
using SandSim.Core.Harness;
using SandSim.Core.Materials;

namespace SandSim.Core.Sim;

/// <summary>
/// The event solver. Matter in an event region is refined into particles (2^rung per base-cell edge) joined by
/// rigid-plastic bonds. Each sub-step applies pairwise impulses only (bonds and contacts), each of which cancels at
/// most the relative velocity along its normal, so momentum is exact and kinetic energy can only go down; what is lost
/// becomes heat in the two particles. Bond impulses are capped by the material's flow stress times the bond area; a
/// capped bond flows plastically and breaks at the material's failure strain. Pinned particles are anchored structure:
/// infinite mass until the impulse they must absorb in a sub-step exceeds what their own bonds can hold.
/// </summary>
public sealed partial class Simulation
{
    public double PClock;
    public int PStep;

    private readonly Dictionary<int, List<int>> _cellMap = new(); // origin base cell -> particles refined from it
    private byte[] _regionBonds = Array.Empty<byte>();           // base bonds of region cells at activation

    // Scratch lists (reused, no allocation per sub-step).
    private readonly List<int> _dyn = new();
    private readonly List<int> _actBonds = new();
    private int[] _bondStamp = Array.Empty<int>();
    private int _bondStampGen;
    private readonly List<int> _pairI = new(), _pairJ = new();
    private readonly List<int> _newlyFree = new();
    private int[] _hashHead = Array.Empty<int>();
    private int[] _hashNext = Array.Empty<int>();
    private readonly List<int> _cand = new();
    private double[] _yieldV = Array.Empty<double>();

    private byte[] RegionBonds
    {
        get
        {
            if (_regionBonds.Length != W.N) _regionBonds = new byte[W.N];
            return _regionBonds;
        }
    }

    // ------------------------------------------------------------------ starting particle mode

    internal void StartParticleMode(SimEvent ev, Body b, double cx, double cy, bool corridor = true)
    {
        if (!AnyParticles()) PClock = Math.Max(b.Clock, Time);
        MarkContact(ev);
        ev.ImpactSpeed = Math.Max(ev.ImpactSpeed, b.MaxPointSpeed);
        if (double.IsNaN(ev.ParticleStartTime)) ev.ParticleStartTime = PClock;
        if (corridor)
        {
            double sp = b.Speed;
            double dx = sp > 0 ? b.Vx / sp : 0, dy = sp > 0 ? b.Vy / sp : 0;
            int rung = Math.Max(RungForCellSize(b.CellSize), b.Kind == BodyKind.Projectile ? ev.Rung : 0);
            double width = b.Kind == BodyKind.Projectile && ev.ProjWidth > 0 ? ev.ProjWidth : Math.Sqrt(b.Count) * b.CellSize;
            AddCorridor(ev, new Corridor(cx, cy, dx, dy, width, rung));
            ev.FinestRung = Math.Max(ev.FinestRung, rung);
        }
        if (b.EventId != 0 && b.EventId != ev.Id && FindEvent(b.EventId) is { } other && other.Active) MergeEvents(ev, other);
        BodyToParticles(b, ev);
        RemoveBody(b);
        Trace("body->particles");
        double width2 = corridor ? Math.Max(ev.ProjWidth, Math.Sqrt(b.Count) * b.CellSize) : 0;
        double r0 = Math.Max(1.5 * W.TileSize * W.Cell, 2 * width2);
        ActivateTilesAround(ev, cx, cy, r0);
        Trace("activate");
        Version++;
    }

    private void AddCorridor(SimEvent ev, Corridor c)
    {
        if (!_corridors.TryGetValue(ev.Id, out var list)) _corridors[ev.Id] = list = new List<Corridor>();
        list.Add(c);
    }

    internal int RungForCell(SimEvent ev, int x, int y)
    {
        if (!_corridors.TryGetValue(ev.Id, out var list)) return 0;
        var (px, py) = W.Centre(x, y);
        int best = 0;
        foreach (var c in list)
        {
            double rx = px - c.X, ry = py - c.Y;
            double t = rx * c.Dx + ry * c.Dy;
            double d;
            if (c.Dx == 0 && c.Dy == 0 || t < -2 * W.Cell) d = Math.Sqrt(rx * rx + ry * ry);
            else d = Math.Abs(rx * c.Dy - ry * c.Dx);
            double r1 = Math.Max(Cfg.FineCorridorProjectileWidths * c.Width, Cfg.FineCorridorMinM);
            int r = d <= r1 ? c.Rung : c.Rung - (int)Math.Ceiling(Math.Log2(d / r1));
            best = Math.Max(best, r);
        }
        return Math.Clamp(best, 0, Cfg.MaxRung);
    }

    // ------------------------------------------------------------------ refinement (activation)

    internal void ActivateTilesAround(SimEvent ev, double x, double y, double radius)
    {
        W.CellAt(x - radius, y + radius, out int x0, out int y0);
        W.CellAt(x + radius, y - radius, out int x1, out int y1);
        x0 = Math.Clamp(x0, 0, W.W - 1); x1 = Math.Clamp(x1, 0, W.W - 1);
        y0 = Math.Clamp(y0, 0, W.H - 1); y1 = Math.Clamp(y1, 0, W.H - 1);
        int tx0 = x0 / W.TileSize, tx1 = x1 / W.TileSize, ty0 = y0 / W.TileSize, ty1 = y1 / W.TileSize;
        for (int ty = ty0; ty <= ty1; ty++)
            for (int tx = tx0; tx <= tx1; tx++)
                EnsureTileActive(ev, ty * W.TilesX + tx);
    }

    internal void EnsureTileActive(SimEvent ev, int t)
    {
        int owner = W.TileOwner[t];
        if (owner == ev.Id) return;
        if (owner != 0)
        {
            var other = FindEvent(owner);
            if (other != null && other.Active) { MergeEvents(ev, other); return; }
        }
        ActivateTile(ev, t);
    }

    private readonly List<int> _newParticles = new();
    private readonly List<int> _bodiesInTile = new();

    private void ActivateTile(SimEvent ev, int t)
    {
        W.TileOwner[t] = ev.Id;
        ev.Tiles.Add(t);
        ev.PeakTiles = Math.Max(ev.PeakTiles, ev.Tiles.Count);
        int tx = t % W.TilesX, ty = t / W.TilesX;
        int xs = tx * W.TileSize, ys = ty * W.TileSize;
        int xe = Math.Min(W.W, xs + W.TileSize), ye = Math.Min(W.H, ys + W.TileSize);
        _newParticles.Clear();
        _bodiesInTile.Clear();
        int firstNew = P.Count;
        var rb = RegionBonds;
        for (int y = ys; y < ye; y++)
            for (int x = xs; x < xe; x++)
            {
                int c = W.Idx(x, y);
                if (W.BodyAt[c] != 0 && !_bodiesInTile.Contains(W.BodyAt[c])) _bodiesInTile.Add(W.BodyAt[c]);
                if (W.Kind[c] == CellKind.Empty) continue;
                rb[c] = W.Bonds[c];
                int rung = RungForCell(ev, x, y);
                // A partly filled cell (a feature thinner than the base cell) near the action is refined until its
                // covered part is at least two particles thick.
                if (rung > 0 && W.IsPartial(c))
                {
                    double thin = Math.Min(W.Sub[4 * c + 1] - W.Sub[4 * c], W.Sub[4 * c + 3] - W.Sub[4 * c + 2]);
                    rung = Math.Clamp(Math.Max(rung, (int)Math.Ceiling(Math.Log2(2 / Math.Max(thin, 1e-3)) - 1e-9)), 0, Cfg.MaxRung);
                    ev.FinestRung = Math.Max(ev.FinestRung, rung);
                }
                CreateCellParticles(ev, c, x, y, rung);
                // Empty the base cell; neighbours outside the region keep their bond bits toward it.
                W.Mat[c] = 0; W.Kind[c] = CellKind.Empty; W.Mass[c] = 0; W.Energy[c] = 0; W.Bonds[c] = 0;
                W.Vx[c] = 0; W.Vy[c] = 0; W.Damage[c] = 0;
            }
        BondNewParticles(firstNew);
        foreach (int id in _bodiesInTile)
        {
            var b = FindBody(id);
            if (b == null) continue;
            if (b.EventId != 0 && b.EventId != ev.Id && FindEvent(b.EventId) is { } oe && oe.Active) MergeEvents(ev, oe);
            BodyToParticles(b, ev);
            RemoveBody(b);
        }
        ev.PeakParticles = Math.Max(ev.PeakParticles, P.Count);
        if (LiveParticleCount() > Cfg.MaxLiveParticles)
            throw new SimAbortException($"event {ev.Id}: refined region exceeds the cap of {Cfg.MaxLiveParticles} live particles");
        _liveDirty = true;
    }

    private int _liveCount;
    private bool _liveDirty = true;
    private int LiveParticleCount()
    {
        if (_liveDirty) { _liveCount = 0; for (int i = 0; i < P.Count; i++) if (P.Alive(i)) _liveCount++; _liveDirty = false; }
        return _liveCount;
    }

    private void CreateCellParticles(SimEvent ev, int c, int x, int y, int rung)
    {
        int k = 1 << rung;
        double s = W.Cell / k;
        double m = W.Mass[c] / (k * k), e = W.Energy[c] / (k * k);
        double left = W.Grid.OriginXM + x * W.Cell, top = W.Grid.OriginYM + (W.H - y) * W.Cell;
        PFlags f = PFlags.None;
        var kind = W.Kind[c];
        if (kind == CellKind.Liquid) f |= PFlags.Liquid;
        else if (kind == CellKind.Granular) f |= PFlags.Granular;
        else if ((W.Flags[c] & CellFlags.Anchored) != 0) f |= PFlags.Pinned | PFlags.FromAnchored;
        if ((W.Flags[c] & CellFlags.Strap) != 0) f |= PFlags.Strap;
        if (!_cellMap.TryGetValue(c, out var list)) _cellMap[c] = list = new List<int>(k * k);
        double jit = Cfg.PositionJitterFraction * s;
        // Partly filled cell: only the fine positions inside its covered rectangle get matter (at least one).
        float sx0 = W.Sub[4 * c], sx1 = W.Sub[4 * c + 1], sy0 = W.Sub[4 * c + 2], sy1 = W.Sub[4 * c + 3];
        bool partial = k > 1 && W.IsPartial(c);
        bool In(int a, int b) { double u = (a + 0.5) / k, v = (b + 0.5) / k; return u >= sx0 && u <= sx1 && v >= sy0 && v <= sy1; }
        if (partial)
        {
            int cnt = 0;
            for (int b = 0; b < k; b++) for (int a = 0; a < k; a++) if (In(a, b)) cnt++;
            if (cnt == 0) partial = false; // thinner than one fine particle: spread as before
            else { m = W.Mass[c] / cnt; e = W.Energy[c] / cnt; }
        }
        for (int b = 0; b < k; b++)
            for (int a = 0; a < k; a++)
            {
                if (partial && !In(a, b)) continue;
                int i = P.Add();
                uint h = Hash((uint)c, (uint)(a + 64 * b), 0x9E37u);
                double jx = ((h & 0xFFFF) / 65535.0 * 2 - 1) * jit, jy = (((h >> 16) & 0xFFFF) / 65535.0 * 2 - 1) * jit;
                P.X[i] = left + (a + 0.5) * s + jx;
                P.Y[i] = top - (b + 0.5) * s + jy;
                P.Vx[i] = W.Vx[c]; P.Vy[i] = W.Vy[c];
                P.M[i] = m; P.E[i] = e; P.S[i] = (float)s;
                P.Mat[i] = W.Mat[c]; P.Comp[i] = W.Comp[c]; P.Dmg[i] = W.Damage[c]; P.PeakT[i] = W.PeakT[c];
                P.BondScale[i] = W.BondScale[c] > 0 ? W.BondScale[c] : 1f;
                P.Ev[i] = ev.Id; P.Origin[i] = c; P.Flags[i] = f; P.Tag[i] = 0; P.LastContactStep[i] = PStep;
                list.Add(i);
            }
    }

    /// <summary>Bond particles created since firstNew to each other and to still-pinned particles of neighbouring cells.</summary>
    private void BondNewParticles(int firstNew)
    {
        var rb = RegionBonds;
        for (int i = firstNew; i < P.Count; i++)
        {
            if ((P.Flags[i] & (PFlags.Liquid | PFlags.Granular)) != 0) continue;
            int ci = P.Origin[i];
            if (ci < 0) continue;
            int cx = ci % W.W, cy = ci / W.W;
            for (int dyc = -1; dyc <= 1; dyc++)
                for (int dxc = -1; dxc <= 1; dxc++)
                {
                    int nx = cx + dxc, ny = cy + dyc;
                    if (!W.InGrid(nx, ny)) continue;
                    int cj = W.Idx(nx, ny);
                    if (cj != ci)
                    {
                        int d = DirOf(dxc, dyc);
                        if ((rb[ci] & (1 << d)) == 0) continue;
                    }
                    if (!_cellMap.TryGetValue(cj, out var lst)) continue;
                    foreach (int j in lst)
                    {
                        if (j == i || !P.Alive(j)) continue;
                        bool jNew = j >= firstNew;
                        if (jNew && j < i) continue;
                        if ((P.Flags[j] & (PFlags.Liquid | PFlags.Granular)) != 0) continue;
                        if (!jNew && !P.Pinned(j)) continue;
                        TryBondAdjacent(i, j);
                    }
                }
        }
    }

    private static int DirOf(int dx, int dy)
    {
        for (int d = 0; d < 8; d++) if (World.DX[d] == dx && World.DY[d] == dy) return d;
        return -1;
    }

    private void TryBondAdjacent(int i, int j)
    {
        double si = P.S[i], sj = P.S[j];
        double smin = Math.Min(si, sj), half = 0.5 * (si + sj), tol = 0.2 * smin;
        double dx = Math.Abs(P.X[j] - P.X[i]), dy = Math.Abs(P.Y[j] - P.Y[i]);
        double ex = dx - half, ey = dy - half;
        bool diag;
        if (Math.Abs(ex) < tol && ey < -tol) diag = false;
        else if (Math.Abs(ey) < tol && ex < -tol) diag = false;
        else if (Math.Abs(ex) < tol && Math.Abs(ey) < tol) diag = true;
        else return;
        if (Bonded(i, j)) return;
        AddBond(i, j, diag, smin);
    }

    internal bool Bonded(int i, int j)
    {
        int o = i * ParticleSet.MaxBondsPerParticle;
        for (int k = 0; k < ParticleSet.MaxBondsPerParticle; k++)
        {
            int bk = P.BondSlots[o + k];
            if (bk < 0) continue;
            if (B.Alive[bk] && (B.A[bk] == j || B.B[bk] == j)) return true;
        }
        return false;
    }

    internal void AddBond(int i, int j, bool diag, double sharedLen)
    {
        int oi = FreeSlot(i), oj = FreeSlot(j);
        if (oi < 0 || oj < 0) return; // a particle with a full bond table: rare at rung boundaries, the pair stays unbonded
        double dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
        float len = (float)Math.Sqrt(dx * dx + dy * dy);
        float area = (float)((diag ? Cfg.DiagonalBondAreaFraction : Cfg.AxialBondAreaFraction) * sharedLen * Depth);
        var md = Mats[P.Mat[i]];
        uint h = Hash((uint)(P.X[i] * 1e5 + P.X[j] * 3e5), (uint)(P.Y[i] * 1e5 + P.Y[j] * 3e5), (uint)P.Origin[i]);
        double u = ((h & 0xFFFFFF) + 0.5) / 16777216.0;
        double mod = Math.Max(1, md.WeibullModulus);
        double w = Math.Pow(-Math.Log(u), 1.0 / mod) / Math.Exp(LogGamma(1 + 1.0 / mod));
        w = Math.Clamp(w, 0.3, 2.0);
        int k = B.Add(i, j, len, area, (float)w);
        P.BondSlots[oi] = k; P.BondSlots[oj] = k;
        P.NBond[i]++; P.NBond[j]++;
        P.NBond0[i]++; P.NBond0[j]++;
    }

    private int FreeSlot(int i)
    {
        int o = i * ParticleSet.MaxBondsPerParticle;
        for (int k = 0; k < ParticleSet.MaxBondsPerParticle; k++)
        {
            int bk = P.BondSlots[o + k];
            if (bk < 0 || !B.Alive[bk]) return o + k;
        }
        return -1;
    }

    /// <summary>A rigid body becomes particles of an event, on its own lattice, keeping its internal bonds.</summary>
    internal void BodyToParticles(Body b, SimEvent ev)
    {
        double c = Math.Cos(b.Angle), s = Math.Sin(b.Angle);
        int first = P.Count;
        var index = new Dictionary<(int, int), int>(b.Count);
        double sumMr2 = 0;
        for (int k = 0; k < b.Count; k++) sumMr2 += b.M[k] * (b.Lx[k] * b.Lx[k] + b.Ly[k] * b.Ly[k]);
        // Particles carry no spin of their own: keep the body's angular momentum exactly by scaling the rotational
        // velocity, paying the (small) extra kinetic energy out of the body's heat.
        double omega = b.Omega;
        double extraKe = 0;
        // (Only when the particles' own lever arms can carry the spin; a body whose cells all sit near its centre of
        // mass, e.g. one cell, would need an enormous orbital speed: it is treated like a single cell below.)
        if (sumMr2 > 0.5 * b.Inertia && b.Omega != 0)
        {
            omega = b.Omega * b.Inertia / sumMr2;
            extraKe = 0.5 * sumMr2 * omega * omega - 0.5 * b.Inertia * b.Omega * b.Omega;
        }
        else if (b.Omega != 0)
        {
            // A single cell cannot carry spin: its spin energy becomes heat and its spin angular momentum is booked as lost.
            extraKe = -0.5 * b.Inertia * b.Omega * b.Omega;
            InjL -= b.Inertia * b.Omega;
        }
        double eInt = b.InternalEnergy;
        for (int k = 0; k < b.Count; k++)
        {
            int i = P.Add();
            double rx = c * b.Lx[k] - s * b.Ly[k], ry = s * b.Lx[k] + c * b.Ly[k];
            P.X[i] = b.X + rx; P.Y[i] = b.Y + ry;
            P.Vx[i] = b.Vx - omega * ry; P.Vy[i] = b.Vy + omega * rx;
            P.M[i] = b.M[k];
            P.E[i] = b.E[k] - (eInt > 0 ? extraKe * b.E[k] / eInt : 0);
            P.S[i] = (float)b.CellSize;
            P.Mat[i] = b.Mat[k]; P.Comp[i] = b.Comp[k]; P.Dmg[i] = b.Damage[k]; P.PeakT[i] = b.PeakT[k];
            P.BondScale[i] = b.BondScale[k] > 0 ? b.BondScale[k] : 1f;
            P.Ev[i] = ev.Id; P.Origin[i] = -1; P.Tag[i] = b.Tag != 0 ? b.Tag : b.Id; P.LastContactStep[i] = PStep;
            PFlags f = PFlags.None;
            if (b.CKind[k] == CellKind.Liquid) f |= PFlags.Liquid;
            else if (b.CKind[k] == CellKind.Granular) f |= PFlags.Granular;
            if ((b.Flags[k] & CellFlags.Strap) != 0) f |= PFlags.Strap;
            P.Flags[i] = f;
            index[(b.Ix[k], b.Iy[k])] = i;
        }
        for (int k = 0; k < b.Count; k++)
        {
            for (int d = 0; d < 4; d++)
            {
                if ((b.Bonds[k] & (1 << d)) == 0) continue;
                if (!index.TryGetValue((b.Ix[k] + World.DX[d], b.Iy[k] + World.DY[d]), out int j)) continue;
                int i = index[(b.Ix[k], b.Iy[k])];
                AddBond(i, j, World.IsDiagonal(d), b.CellSize);
            }
        }
        ev.PeakParticles = Math.Max(ev.PeakParticles, P.Count);
        _liveDirty = true;
        if (AuditTrace)
        {
            double pe = 0;
            for (int i = first; i < P.Count; i++) pe += P.E[i] + 0.5 * P.M[i] * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
            TraceLog.Add($"body->particles {b.Id} n={b.Count} body total {b.InternalEnergy + b.KineticEnergy} -> particles {pe}; v=({b.Vx},{b.Vy}) w={b.Omega} I={b.Inertia} sumMr2={sumMr2}");
        }
    }

    // ------------------------------------------------------------------ stepping

    private (int, double) AdvanceParticles(double tEnd)
    {
        int n = 0;
        double minDt = double.PositiveInfinity;
        while (true)
        {
            if (!AnyParticles()) { PClock = Math.Max(PClock, tEnd); break; }
            double h = ParticleDt();
            if (double.IsPositiveInfinity(h))
            {
                // Nothing moves: every particle is pinned. Settle now.
                HandoffAll(force: true);
                continue;
            }
            if (PClock + h > tEnd + 1e-15) break;
            _lastH = h;
            ParticleSubstep(h);
            Trace("particle substep");
            PClock += h;
            AdvanceOwnedBodies(PClock, stopAtParticles: false);
            n++;
            minDt = Math.Min(minDt, h);
            foreach (var ev in Events)
            {
                if (!ev.Active || ev.Tiles.Count == 0 && ParticleCountOfCached(ev.Id) == 0) continue;
                ev.SubSteps++;
                ev.MinDt = Math.Min(ev.MinDt, h);
                ev.Clock = Math.Max(ev.Clock, PClock);
                MaybeRecordFrame(ev, PClock);
            }
            if (PStep % Math.Max(1, Cfg.ClusterCheckEvery) == 0) { CheckClusters(); Trace("cluster check"); }
            if (n > Cfg.MaxEventSubSteps)
                throw new SimAbortException($"event solver took more than {Cfg.MaxEventSubSteps} sub-steps in one call (runaway)");
        }
        CompactParticlesIfNeeded();
        return (n, minDt);
    }

    private int ParticleCountOfCached(int ev)
    {
        for (int i = 0; i < P.Count; i++) if (P.Ev[i] == ev && P.Alive(i)) return 1;
        return 0;
    }

    private double ParticleDt()
    {
        double best = double.PositiveInfinity, vmax = 0;
        for (int i = 0; i < P.Count; i++)
        {
            var f = P.Flags[i];
            if ((f & (PFlags.Dead | PFlags.Pinned)) != 0) continue;
            var md = Mats[P.Mat[i]];
            double c = (f & PFlags.Liquid) != 0 ? md.LiquidSoundSpeed : md.SoundSpeed;
            double v = Math.Sqrt(P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
            double h = P.S[i] / (v + c);
            if (h < best) best = h;
            if (v > vmax) vmax = v;
        }
        _pVmax = vmax;
        return best * Cfg.Cfl;
    }

    private void ParticleSubstep(double h)
    {
        PStep++;
        BuildParticleOccupancy(); // current, so nothing that reads it depends on the caller's outer step
        // Dynamic particles and the bonds that touch them.
        _dyn.Clear();
        for (int i = 0; i < P.Count; i++) if ((P.Flags[i] & (PFlags.Dead | PFlags.Pinned)) == 0) _dyn.Add(i);
        CollectActiveBonds();
        // External field.
        if (HasGravity)
            foreach (int i in _dyn)
            {
                var (gx, gy) = GravityAt(P.X[i], P.Y[i]);
                P.Vx[i] += gx * h; P.Vy[i] += gy * h;
            }
        FindContacts(h);
        for (int k = 0; k < _actBonds.Count; k++) PrepareBond(_actBonds[k], h);
        Trace("gravity+contacts found");
        for (int i = 0; i < P.Count; i++) { P.AbsX[i] = 0; P.AbsY[i] = 0; }
        int iters = Math.Max(1, Cfg.BondIterations);
        for (int it = 0; it < iters; it++)
        {
            double e0 = AuditTrace || TraceLite ? PEnergy() : 0;
            for (int k = 0; k < _actBonds.Count; k++) SolveBond(_actBonds[k], h);
            double e1 = AuditTrace || TraceLite ? PEnergy() : 0;
            for (int p = 0; p < _pairI.Count; p++) SolveContact(_pairI[p], _pairJ[p], h, it == 0);
            if (AuditTrace || TraceLite)
            {
                double e2 = PEnergy(), tol = TraceLite ? 1 : 1e-6;
                if (e1 - e0 > tol) TraceLog.Add($"step {PStep} bonds it{it}: +{e1 - e0:E3}");
                if (e2 - e1 > tol) TraceLog.Add($"step {PStep} contacts it{it}: +{e2 - e1:E3}");
            }
            // Newly released particles join the dynamic set for the rest of the sub-step.
            if (_newlyFree.Count > 0)
            {
                foreach (int i in _newlyFree)
                {
                    _dyn.Add(i);
                    int before = _actBonds.Count;
                    AddBondsOf(i);
                    for (int k = before; k < _actBonds.Count; k++) PrepareBond(_actBonds[k], h);
                }
                _newlyFree.Clear();
            }
        }
        // Drift.
        foreach (int i in _dyn)
        {
            if ((P.Flags[i] & PFlags.Pinned) != 0) continue;
            P.X[i] += P.Vx[i] * h; P.Y[i] += P.Vy[i] * h;
        }
        Trace("solve+drift");
        PostSubstep();
        Trace("bond failure, phase change, regions");
    }

    private double PEnergy()
    {
        double e = 0;
        for (int i = 0; i < P.Count; i++) if (P.Alive(i)) e += P.E[i] + 0.5 * P.M[i] * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
        return e;
    }

    private void CollectActiveBonds()
    {
        if (_bondStamp.Length < B.Count) Array.Resize(ref _bondStamp, Math.Max(B.Count, _bondStamp.Length * 2));
        _bondStampGen++;
        if (_bondStampGen == int.MaxValue) { Array.Clear(_bondStamp); _bondStampGen = 1; }
        _actBonds.Clear();
        foreach (int i in _dyn) AddBondsOf(i);
    }

    private void AddBondsOf(int i)
    {
        if (_bondStamp.Length < B.Count) Array.Resize(ref _bondStamp, Math.Max(B.Count, _bondStamp.Length * 2));
        int o = i * ParticleSet.MaxBondsPerParticle;
        for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
        {
            int k = P.BondSlots[o + s];
            if (k < 0 || !B.Alive[k] || _bondStamp[k] == _bondStampGen) continue;
            _bondStamp[k] = _bondStampGen;
            _actBonds.Add(k);
            B.Acc[k] = 0;
        }
    }

    // ---- contacts

    private static long CellKey(long ix, long iy) => (ix * 73856093L) ^ (iy * 19349663L);

    private void FindContacts(double h)
    {
        _pairI.Clear(); _pairJ.Clear();
        if (_dyn.Count == 0) return;
        // Candidates: dynamic particles and pinned particles on a free or damaged surface near them.
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue, smax = 0, vmax = 0;
        foreach (int i in _dyn)
        {
            minX = Math.Min(minX, P.X[i]); maxX = Math.Max(maxX, P.X[i]);
            minY = Math.Min(minY, P.Y[i]); maxY = Math.Max(maxY, P.Y[i]);
            smax = Math.Max(smax, P.S[i]);
            vmax = Math.Max(vmax, Math.Abs(P.Vx[i]) + Math.Abs(P.Vy[i]));
        }
        double reach = 2 * smax + vmax * h + W.Cell;
        minX -= reach; maxX += reach; minY -= reach; maxY += reach;
        _cand.Clear();
        double smin = double.MaxValue, smaxAll = 0;
        for (int i = 0; i < P.Count; i++)
        {
            var f = P.Flags[i];
            if ((f & PFlags.Dead) != 0) continue;
            if ((f & PFlags.Pinned) != 0 && P.NBond[i] >= 8 && P.NBond[i] >= P.NBond0[i]) continue;
            double x = P.X[i], y = P.Y[i];
            if (x < minX || x > maxX || y < minY || y > maxY) continue;
            _cand.Add(i);
            smin = Math.Min(smin, P.S[i]); smaxAll = Math.Max(smaxAll, P.S[i]);
        }
        if (_cand.Count == 0) return;
        double hc = smin;
        int size = 1;
        while (size < 2 * _cand.Count) size <<= 1;
        int mask = size - 1;
        if (_hashHead.Length < size) _hashHead = new int[size];
        Array.Fill(_hashHead, -1, 0, size);
        if (_hashNext.Length < P.Count) _hashNext = new int[Math.Max(P.Count, _hashNext.Length * 2)];
        foreach (int i in _cand)
        {
            long ix = (long)Math.Floor(P.X[i] / hc), iy = (long)Math.Floor(P.Y[i] / hc);
            int slot = (int)(CellKey(ix, iy) & mask);
            _hashNext[i] = _hashHead[slot];
            _hashHead[slot] = i;
        }
        double cf = Cfg.ContactFraction;
        foreach (int i in _dyn)
        {
            double si = P.S[i];
            double vi = Math.Abs(P.Vx[i]) + Math.Abs(P.Vy[i]);
            double rq = 0.5 * (si + smaxAll) * cf + (vi + vmax) * h;
            int r = (int)Math.Ceiling(rq / hc);
            long cx = (long)Math.Floor(P.X[i] / hc), cy = (long)Math.Floor(P.Y[i] / hc);
            for (long yy = cy - r; yy <= cy + r; yy++)
                for (long xx = cx - r; xx <= cx + r; xx++)
                {
                    int slot = (int)(CellKey(xx, yy) & mask);
                    for (int j = _hashHead[slot]; j >= 0; j = _hashNext[j])
                    {
                        if (j == i) continue;
                        // The hash may hold other cells in the same slot: check the cell.
                        if ((long)Math.Floor(P.X[j] / hc) != xx || (long)Math.Floor(P.Y[j] / hc) != yy) continue;
                        bool jDyn = (P.Flags[j] & PFlags.Pinned) == 0;
                        if (jDyn && j < i) continue; // dynamic pairs once
                        double dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
                        double rc = 0.5 * (si + P.S[j]) * cf;
                        double vrel = Math.Abs(P.Vx[j] - P.Vx[i]) + Math.Abs(P.Vy[j] - P.Vy[i]);
                        double lim = rc + vrel * h;
                        if (dx * dx + dy * dy >= lim * lim) continue;
                        if (Bonded(i, j)) continue;
                        _pairI.Add(i); _pairJ.Add(j);
                    }
                }
        }
    }

    private double PairYieldVelocity(int ma, int mb)
    {
        int n = Mats.Count;
        if (_yieldV.Length != n * n)
        {
            _yieldV = new double[n * n];
            for (int a = 0; a < n; a++) for (int b = 0; b < n; b++) _yieldV[a * n + b] = a == 0 || b == 0 ? 0 : YieldVelocity(a, b);
        }
        return _yieldV[ma * n + mb];
    }

    private void SolveContact(int i, int j, double h, bool firstIter)
    {
        double wi = P.InvMass(i), wj = P.InvMass(j);
        if (wi + wj == 0) return;
        double dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
        double d = Math.Sqrt(dx * dx + dy * dy);
        double nx, ny;
        if (d < 1e-12)
        {
            double rvx = P.Vx[i] - P.Vx[j], rvy = P.Vy[i] - P.Vy[j], rv = Math.Sqrt(rvx * rvx + rvy * rvy);
            if (rv < 1e-12) return;
            nx = rvx / rv; ny = rvy / rv;
        }
        else { nx = dx / d; ny = dy / d; }
        double rc = Cfg.ContactFraction * 0.5 * (P.S[i] + P.S[j]);
        double gap = d - rc;
        double vn = (P.Vx[j] - P.Vx[i]) * nx + (P.Vy[j] - P.Vy[i]) * ny;
        double target;
        bool touching = gap <= 0;
        if (!touching) target = -gap / h;
        else
        {
            double e = 0;
            if (-vn < PairYieldVelocity(P.Mat[i], P.Mat[j]))
                e = Math.Sqrt(Math.Max(0, Mats[P.Mat[i]].Restitution * Mats[P.Mat[j]].Restitution));
            target = Math.Max(0, -e * vn);
        }
        if (vn >= target) return;
        double J = (target - vn) / (wi + wj);
        if (wi == 0 && TryRelease(i, -J * nx, -J * ny, h)) { wi = P.InvMass(i); J = (target - vn) / (wi + wj); }
        if (wj == 0 && TryRelease(j, J * nx, J * ny, h)) { wj = P.InvMass(j); J = (target - vn) / (wi + wj); }
        ApplyPair(i, j, -J * nx, -J * ny, wi, wj);
        double loss = -0.5 * J * (vn + target);
        if (touching)
        {
            // Only an impact counts as contact for settling (pieces drifting together at the same speed do not).
            if (-vn > Cfg.SettleSpeedMs) { P.LastContactStep[i] = PStep; P.LastContactStep[j] = PStep; }
            // Coulomb friction, capped by the normal impulse of this pass.
            double mu = Math.Sqrt(Mats[P.Mat[i]].Friction * Mats[P.Mat[j]].Friction);
            double tx = -ny, ty = nx;
            double vt = (P.Vx[j] - P.Vx[i]) * tx + (P.Vy[j] - P.Vy[i]) * ty;
            double jt = Math.Clamp(-vt / (wi + wj), -mu * J, mu * J);
            if (jt != 0)
            {
                ApplyPair(i, j, -jt * tx, -jt * ty, wi, wj);
                loss += -(jt * vt + 0.5 * jt * jt * (wi + wj));
            }
        }
        if (loss > 0) { P.E[i] += 0.5 * loss; P.E[j] += 0.5 * loss; }
    }

    /// <summary>Apply impulse (ix, iy) to i and the opposite to j; pinned ends book theirs to the anchor ledger.</summary>
    private void ApplyPair(int i, int j, double ix, double iy, double wi, double wj)
    {
        if (wi > 0) { P.Vx[i] += ix * wi; P.Vy[i] += iy * wi; }
        else { P.AbsX[i] += ix; P.AbsY[i] += iy; AnchorPx += ix; AnchorPy += iy; AnchorL += P.X[i] * iy - P.Y[i] * ix; }
        if (wj > 0) { P.Vx[j] -= ix * wj; P.Vy[j] -= iy * wj; }
        else { P.AbsX[j] -= ix; P.AbsY[j] -= iy; AnchorPx -= ix; AnchorPy -= iy; AnchorL -= P.X[j] * iy - P.Y[j] * ix; }
    }

    /// <summary>A pinned particle asked to absorb (jx, jy) more this sub-step: released if that exceeds its hold.</summary>
    private bool TryRelease(int i, double jx, double jy, double h)
    {
        double ax = P.AbsX[i] + jx, ay = P.AbsY[i] + jy;
        double need = Math.Sqrt(ax * ax + ay * ay);
        if (need <= HoldCapacity(i) * h) return false;
        P.Flags[i] &= ~PFlags.Pinned;
        _newlyFree.Add(i);
        return true;
    }

    /// <summary>Force (N) with which a pinned particle is held: its bonds to fixed matter at the material's yield stress.</summary>
    private double HoldCapacity(int i)
    {
        var md = Mats[P.Mat[i]];
        double scale = md.StrengthScale(md.TemperatureFromE(P.E[i] / P.M[i])) * P.BondScale[i];
        double cap = 0;
        int o = i * ParticleSet.MaxBondsPerParticle;
        for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
        {
            int k = P.BondSlots[o + s];
            if (k < 0 || !B.Alive[k]) continue;
            int j = B.A[k] == i ? B.B[k] : B.A[k];
            if (!P.Pinned(j)) continue;
            cap += md.YieldPa * B.Area[k] * B.Weib[k];
        }
        // Bonds to static cells outside the region, through the faces of its origin cell.
        int c = P.Origin[i];
        if (c >= 0)
        {
            int cx = c % W.W, cy = c / W.W;
            double left = W.Grid.OriginXM + cx * W.Cell, top = W.Grid.OriginYM + (W.H - cy) * W.Cell;
            double s0 = P.S[i];
            bool atW = P.X[i] - left < s0, atE = left + W.Cell - P.X[i] < s0, atN = top - P.Y[i] < s0, atS = P.Y[i] - (top - W.Cell) < s0;
            byte rb = RegionBonds[c];
            for (int d = 0; d < 8; d++)
            {
                if ((rb & (1 << d)) == 0) continue;
                int nx = cx + World.DX[d], ny = cy + World.DY[d];
                if (!W.InGrid(nx, ny) || W.TileOwner[W.TileOf(nx, ny)] != 0) continue;
                bool face = (World.DX[d] == 0 || (World.DX[d] > 0 ? atE : atW)) && (World.DY[d] == 0 || (World.DY[d] > 0 ? atS : atN));
                if (!face) continue;
                double frac = World.IsDiagonal(d) ? Cfg.DiagonalBondAreaFraction : Cfg.AxialBondAreaFraction;
                cap += md.YieldPa * frac * s0 * Depth;
            }
        }
        return cap * scale;
    }

    // ---- bonds

    /// <summary>Capacities are fixed for the whole sub-step (heating inside the iterations must not shrink them under
    /// the impulse already accumulated, or a bond could push back and create energy).</summary>
    private void PrepareBond(int k, double h)
    {
        int i = B.A[k], j = B.B[k];
        double dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
        var (capT, capC) = BondCaps(k, i, j, Math.Sqrt(dx * dx + dy * dy));
        B.CapT[k] = capT * h; B.CapC[k] = capC * h;
        B.Acc[k] = 0; B.Yielded[k] = false;
    }

    private void SolveBond(int k, double h)
    {
        int i = B.A[k], j = B.B[k];
        double wi = P.InvMass(i), wj = P.InvMass(j);
        if (wi + wj == 0) return;
        double dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
        double L = Math.Sqrt(dx * dx + dy * dy);
        if (L < 1e-12) return;
        double nx = dx / L, ny = dy / L;
        double vrel = (P.Vx[j] - P.Vx[i]) * nx + (P.Vy[j] - P.Vy[i]) * ny;
        if (vrel == 0) return;
        double capT = B.CapT[k], capC = B.CapC[k];
        double acc = B.Acc[k];
        double jneed = vrel / (wi + wj);
        double J = Math.Clamp(acc + jneed, -capC, capT) - acc;
        // Release a pinned end whose hold this load exceeds; it then answers with its own mass.
        if (wi == 0 && TryRelease(i, J * nx, J * ny, h) || wj == 0 && TryRelease(j, -J * nx, -J * ny, h))
        {
            wi = P.InvMass(i); wj = P.InvMass(j);
            jneed = vrel / (wi + wj);
            J = Math.Clamp(acc + jneed, -capC, capT) - acc;
        }
        // Never against the relative motion (keeps every bond impulse dissipative).
        if (jneed > 0) J = Math.Clamp(J, 0, jneed); else J = Math.Clamp(J, jneed, 0);
        if (Math.Abs(J) < Math.Abs(jneed) * (1 - 1e-9)) B.Yielded[k] = true;
        if (J == 0) return;
        B.Acc[k] = acc + J;
        ApplyPair(i, j, J * nx, J * ny, wi, wj);
        double loss = J * vrel - 0.5 * J * J * (wi + wj);
        if (loss > 0) { P.E[i] += 0.5 * loss; P.E[j] += 0.5 * loss; }
    }

    /// <summary>Tension and compression capacity (N) of a bond: flow stress (yield hardening toward the tensile strength
    /// with strain), softened by temperature, times the bond area and its Weibull factor.</summary>
    private (double T, double C) BondCaps(int k, int i, int j, double L)
    {
        var mi = Mats[P.Mat[i]]; var mj = Mats[P.Mat[j]];
        var md = mi.YieldPa <= mj.YieldPa ? mi : mj;
        double ti = mi.TemperatureFromE(P.E[i] / P.M[i]), tj = mj.TemperatureFromE(P.E[j] / P.M[j]);
        double scale = Math.Min(mi.StrengthScale(ti), mj.StrengthScale(tj)) * Math.Min(P.BondScale[i], P.BondScale[j]);
        double strain = L / B.LOrig[k] - 1;
        double hard = Math.Clamp(Math.Abs(strain) / Math.Max(1e-6, md.FailureStrain), 0, 1);
        double flowT = md.YieldPa + (md.TensilePa - md.YieldPa) * hard;
        double a = B.Area[k] * B.Weib[k] * scale;
        double comp = Math.Max(md.CompressivePa, md.YieldPa);
        // Compression stiffens as the bond is crushed (the lattice cannot pass through itself).
        double crush = strain < 0 ? 1 / Math.Max(0.05, 1 + strain * 2) : 1;
        return (flowT * a, comp * a * crush);
    }

    // ---- after the sub-step: strain, phase, leaving the grid, growth

    private void PostSubstep()
    {
        // Bonds: strain to failure; molten ends let go.
        for (int n = 0; n < _actBonds.Count; n++)
        {
            int k = _actBonds[n];
            if (!B.Alive[k]) continue;
            int i = B.A[k], j = B.B[k];
            double dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
            double strain = Math.Sqrt(dx * dx + dy * dy) / B.LOrig[k] - 1;
            var mi = Mats[P.Mat[i]]; var mj = Mats[P.Mat[j]];
            double ef = Math.Min(mi.FailureStrain, mj.FailureStrain) * B.Weib[k];
            bool fail = strain > ef || strain < -Math.Min(0.5, 3 * ef) || strain > 1.0;
            if (!fail && ((P.Flags[i] | P.Flags[j]) & PFlags.Liquid) != 0) fail = true;
            if (fail) BreakBond(k);
        }
        var x0 = W.Grid.OriginXM; var y0 = W.Grid.OriginYM;
        double x1 = x0 + W.Grid.WidthM, y1 = y0 + W.Grid.HeightM;
        foreach (int i in _dyn)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            double x = P.X[i], y = P.Y[i];
            if (x < x0 || x >= x1 || y < y0 || y >= y1)
            {
                double ke = 0.5 * P.M[i] * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
                BookOutflow(P.M[i], P.E[i] + ke + (HasGravity ? P.M[i] * PotentialAt(x, y) : 0), P.Vx[i], P.Vy[i], x, y);
                KillParticle(i);
                continue;
            }
            PhaseChange(i);
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            GrowRegionNear(i);
        }
    }

    internal void BreakBond(int k)
    {
        if (!B.Alive[k]) return;
        B.Alive[k] = false;
        int i = B.A[k], j = B.B[k];
        P.NBond[i]--; P.NBond[j]--;
        BondsBroken++;
        double h0 = W.Cell;
        foreach (int p in new[] { i, j })
        {
            double w = (P.S[p] / h0) * (P.S[p] / h0);
            int c = P.Comp[p];
            if (c > 0 && c < CompBrokenBondWeight.Length) CompBrokenBondWeight[c] += w;
            if (P.NBond0[p] > 0) P.Dmg[p] = Math.Min(1f, P.Dmg[p] + 1f / P.NBond0[p]);
        }
    }

    /// <summary>
    /// Drop dead particles and broken bonds while events stay active (the set is otherwise only emptied when every event
    /// has handed off, so a long blast or a busy battle would keep every particle it ever made). Order is kept, so the
    /// result does not change; called between outer steps, when no particle index is held anywhere but the particle
    /// and bond tables and the cell map.
    /// </summary>
    private void CompactParticles()
    {
        int n = P.Count;
        if (n < Cfg.CompactMinParticles) return;
        int live = 0;
        for (int i = 0; i < n; i++) if ((P.Flags[i] & PFlags.Dead) == 0) live++;
        if (n - live < Cfg.CompactDeadFraction * n || live == n) return;
        var map = new int[n];
        int j = 0;
        for (int i = 0; i < n; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) { map[i] = -1; continue; }
            if (j != i) P.MoveTo(i, j);
            map[i] = j++;
        }
        P.Count = j;
        var bmap = new int[B.Count];
        int bj = 0;
        for (int k = 0; k < B.Count; k++)
        {
            int a = map[B.A[k]], b = map[B.B[k]];
            if (!B.Alive[k] || a < 0 || b < 0) { bmap[k] = -1; continue; }
            if (bj != k) B.MoveTo(k, bj);
            B.A[bj] = a; B.B[bj] = b;
            bmap[k] = bj++;
        }
        B.Count = bj;
        for (int q = 0; q < j * ParticleSet.MaxBondsPerParticle; q++)
        {
            int k = P.BondSlots[q];
            if (k >= 0) P.BondSlots[q] = bmap[k];
        }
        var empty = new List<int>();
        foreach (var (cell, list) in _cellMap)
        {
            int w = 0;
            for (int r = 0; r < list.Count; r++) { int m = map[list[r]]; if (m >= 0) list[w++] = m; }
            list.RemoveRange(w, list.Count - w);
            if (w == 0) empty.Add(cell);
        }
        foreach (int c in empty) _cellMap.Remove(c);
        P.ShrinkTo(Math.Max(1024, 2 * P.Count));
        B.ShrinkTo(Math.Max(4096, 2 * B.Count));
        _bondStamp = Array.Empty<int>(); _bondStampGen = 1;
        _liveDirty = true;
        ParticleCompactions++;
    }

    public int ParticleCompactions;

    private void KillParticle(int i)
    {
        int o = i * ParticleSet.MaxBondsPerParticle;
        for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
        {
            int k = P.BondSlots[o + s];
            if (k >= 0 && B.Alive[k]) BreakBond(k);
        }
        P.Flags[i] = PFlags.Dead;
        P.M[i] = 0; P.E[i] = 0; P.Vx[i] = 0; P.Vy[i] = 0;
        _liveDirty = true;
    }

    /// <summary>Melting releases bonds; past the boiling plateau the vapour fraction leaves for the gas field.</summary>
    private void PhaseChange(int i)
    {
        var md = Mats[P.Mat[i]];
        double m = P.M[i];
        if (m <= 0) return;
        double e = P.E[i] / m;
        double t = md.TemperatureFromE(e);
        if (t > P.PeakT[i]) P.PeakT[i] = (float)t;
        if (e > md.EBoilStart && HoldVapour(i))
        {
            if ((P.Flags[i] & PFlags.Vapour) == 0)
            {
                P.Flags[i] |= PFlags.Vapour | PFlags.Liquid;
                P.Flags[i] &= ~PFlags.Pinned;
                int ob = i * ParticleSet.MaxBondsPerParticle;
                for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
                {
                    int k = P.BondSlots[ob + s];
                    if (k >= 0 && B.Alive[k]) BreakBond(k);
                }
            }
            return;
        }
        P.Flags[i] &= ~PFlags.Vapour;
        if (e > md.EBoilStart)
        {
            double f = md.LatentVapour > 0 ? Math.Min(1, (e - md.EBoilStart) / md.LatentVapour) : 1;
            double mv = f * m;
            double vx = P.Vx[i], vy = P.Vy[i];
            double ke = 0.5 * mv * (vx * vx + vy * vy);
            if (f >= 1 - 1e-12)
            {
                double eTot = P.E[i] + ke;
                if (!AddVapour(P.X[i], P.Y[i], P.Mat[i], m, eTot, m * vx, m * vy))
                    BookOutflow(m, eTot, vx, vy, P.X[i], P.Y[i]);
                VaporisedMass += m;
                KillParticle(i);
                return;
            }
            double eVap = mv * md.EBoilEnd;
            if (!AddVapour(P.X[i], P.Y[i], P.Mat[i], mv, eVap + ke, mv * vx, mv * vy))
                BookOutflow(mv, eVap + ke, vx, vy, P.X[i], P.Y[i]);
            VaporisedMass += mv;
            P.M[i] = m - mv;
            P.E[i] = P.M[i] * md.EBoilStart;
            e = md.EBoilStart;
        }
        if ((P.Flags[i] & PFlags.Liquid) == 0 && md.LiquidFraction(e) >= 0.5)
        {
            P.Flags[i] |= PFlags.Liquid;
            P.Flags[i] &= ~PFlags.Pinned;
            int o = i * ParticleSet.MaxBondsPerParticle;
            for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
            {
                int k = P.BondSlots[o + s];
                if (k >= 0 && B.Alive[k]) BreakBond(k);
            }
        }
        else if ((P.Flags[i] & PFlags.Liquid) != 0 && md.LiquidFraction(e) < 0.5)
            P.Flags[i] &= ~PFlags.Liquid; // refrozen droplet: an unbonded solid piece
    }

    public double VaporisedMass;

    /// <summary>A boiling particle stays a (vapour) particle while it is in contact or has matter within two base cells
    /// ahead of it, so a vaporised hypervelocity projectile still delivers its momentum to what it hits.</summary>
    private bool HoldVapour(int i)
    {
        if (PStep - P.LastContactStep[i] < Cfg.VapourHoldSteps) return true;
        double vx = P.Vx[i], vy = P.Vy[i];
        double v = Math.Sqrt(vx * vx + vy * vy);
        if (v < 1e-6) return false;
        W.CellAt(P.X[i], P.Y[i], out int ox, out int oy);
        for (int k = 1; k <= 4; k++)
        {
            double d = 0.5 * k * W.Cell;
            if (!W.CellAt(P.X[i] + vx / v * d, P.Y[i] + vy / v * d, out int x, out int y)) return false;
            if (x == ox && y == oy) continue;
            int c = W.Idx(x, y);
            if (W.Kind[c] != CellKind.Empty || W.BodyAt[c] != 0) return true;
            if (ParticlesIn(c) && W.TileOwner[W.TileOf(x, y)] != 0) return true;
        }
        return false;
    }

    /// <summary>A moving particle next to static matter outside the region pulls that matter's tile into the event.</summary>
    private void GrowRegionNear(int i)
    {
        if (!W.CellAt(P.X[i], P.Y[i], out int cx, out int cy)) return;
        int ev = P.Ev[i];
        double v2 = P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i];
        // A liquid only carries the event into new tiles while it flows fast: the slow push of a pressure wave through a
        // full tank does not pull the whole tank into the event (its far side stays in the slow layer).
        if ((P.Flags[i] & PFlags.Liquid) != 0 && v2 < Cfg.LiquidGrowSpeedMs * Cfg.LiquidGrowSpeedMs) return;
        int reach = 1 + (int)Math.Min(3, Math.Sqrt(v2) * 1e-4); // fast particles look a little further ahead
        for (int dy = -reach; dy <= reach; dy++)
            for (int dx = -reach; dx <= reach; dx++)
            {
                int x = cx + dx, y = cy + dy;
                if (!W.InGrid(x, y)) continue;
                int t = W.TileOf(x, y);
                if (W.TileOwner[t] == ev) continue;
                int c = W.Idx(x, y);
                if (W.Kind[c] == CellKind.Empty && W.BodyAt[c] == 0 && W.TileOwner[t] == 0) continue;
                var e = FindEvent(ev);
                if (e != null) EnsureTileActive(e, t);
            }
    }

    // ------------------------------------------------------------------ clusters, settling and handoff

    private int[] _uf = Array.Empty<int>();
    private bool AllLiquid(List<int> members)
    {
        foreach (int i in members) if ((P.Flags[i] & PFlags.Liquid) == 0) return false;
        return true;
    }

    private int Find(int a) { while (_uf[a] != a) { _uf[a] = _uf[_uf[a]]; a = _uf[a]; } return a; }

    /// <summary>
    /// Group dynamic particles into clusters by intact bonds. Free clusters (not attached to pinned structure) that have
    /// not touched anything for a while become rigid bodies; if everything left is at rest, the event hands off.
    /// </summary>
    private void CheckClusters()
    {
        int n = P.Count;
        if (_uf.Length < n) _uf = new int[Math.Max(n, _uf.Length * 2)];
        for (int i = 0; i < n; i++) _uf[i] = i;
        for (int k = 0; k < B.Count; k++)
        {
            if (!B.Alive[k]) continue;
            int a = Find(B.A[k]), b = Find(B.B[k]);
            if (a != b) _uf[a] = b;
        }
        var clusters = new Dictionary<int, ClusterInfo>();
        for (int i = 0; i < n; i++)
        {
            if (!P.Alive(i) || (P.Flags[i] & PFlags.Vapour) != 0) continue;
            int r = Find(i);
            if (!clusters.TryGetValue(r, out var ci)) { ci = new ClusterInfo(); clusters[r] = ci; }
            ci.Members.Add(i);
            if (P.Pinned(i)) ci.Pinned = true;
            double v2 = P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i];
            ci.MaxV2 = Math.Max(ci.MaxV2, v2);
            // Recent: within 2 cluster checks, or within the time this particle needs to cross two base cells.
            double window = Math.Max(2 * Cfg.ClusterCheckEvery, _lastH > 0 ? 2 * W.Cell / (Math.Sqrt(v2) + 1e-9) / _lastH : 0);
            if (PStep - P.LastContactStep[i] < window) ci.RecentContact = true;
        }
        double impact = 0;
        foreach (var ev in Events) if (ev.Active) impact = Math.Max(impact, ev.ImpactSpeed);
        double settle = Math.Max(Cfg.SettleSpeedMs, Cfg.SettleFractionOfImpact * impact);
        double quiet2 = Cfg.QuietSpeedMs * Cfg.QuietSpeedMs, settle2 = settle * settle;
        bool allQuiet = true;
        var toBody = new List<ClusterInfo>();
        foreach (var ci in clusters.Values)
        {
            // Held by the structure, or resting against something: settled once slow.
            if (ci.Pinned || ci.RecentContact)
            {
                if (ci.MaxV2 > settle2) allQuiet = false;
                continue;
            }
            // Free and touching nothing: a rigid body from now on (unless it is not moving at all). Fast molten droplets
            // stay particles: a melt has no strength, and merging the droplets that share a cell into one rigid body
            // would average away the spread of the spray (the debris cloud behind a bumper).
            if (ci.MaxV2 > quiet2 && !(ci.MaxV2 > Cfg.DropletKeepSpeedMs * Cfg.DropletKeepSpeedMs && AllLiquid(ci.Members))) toBody.Add(ci);
        }
        if (DebugClusters && PStep % 2048 == 0)
            foreach (var ci in clusters.Values)
            {
                int i0 = ci.Members[0];
                TraceLog.Add($"pc={PClock:E3} cluster n={ci.Members.Count} pinned={ci.Pinned} contact={ci.RecentContact} vmax={Math.Sqrt(ci.MaxV2):F2} at ({P.X[i0]:F3},{P.Y[i0]:F3}) flags={P.Flags[i0]} s={P.S[i0]}");
            }
        foreach (var group in MergeSharingCells(toBody)) { ClusterToBody(group); Trace("cluster->body"); }
        // Settle when nothing moves any more, or force it when an event has been in particle mode for too long
        // with only slow motion left.
        bool force = false;
        foreach (var ev in Events)
        {
            if (!ev.Active || double.IsNaN(ev.ParticleStartTime)) continue;
            if (PClock - ev.ParticleStartTime > MaxParticleModeS) force = true;
        }
        if (allQuiet || force) HandoffAll(force);
    }

    /// <summary>Longest an event stays in particle mode before slow leftovers are handed off regardless (sim seconds).</summary>
    public double MaxParticleModeS = 0.005;
    public bool DebugClusters;
    private double _lastH;

    /// <summary>Free clusters that share a view cell travel together: they become one body (one id per cell).</summary>
    private List<List<int>> MergeSharingCells(List<ClusterInfo> list)
    {
        var result = new List<List<int>>();
        if (list.Count == 0) return result;
        var parent = new int[list.Count];
        for (int k = 0; k < parent.Length; k++) parent[k] = k;
        int F(int a) { while (parent[a] != a) a = parent[a] = parent[parent[a]]; return a; }
        var owner = new Dictionary<int, int>();
        for (int k = 0; k < list.Count; k++)
        {
            // Liquid (a spray of slow droplets) merges by tile into blobs: one rigid body per droplet would leave
            // thousands of tiny bodies drifting in zero G. Solid pieces merge only when they share a view cell.
            bool liquid = AllLiquid(list[k].Members);
            foreach (int i in list[k].Members)
            {
                if (!W.CellAt(P.X[i], P.Y[i], out int x, out int y)) continue;
                int c = liquid ? -1 - W.TileOf(x, y) : W.Idx(x, y);
                if (owner.TryGetValue(c, out int o)) { int a = F(o), b = F(k); if (a != b) parent[a] = b; }
                else owner[c] = k;
            }
        }
        var groups = new Dictionary<int, List<int>>();
        for (int k = 0; k < list.Count; k++)
        {
            int r = F(k);
            if (!groups.TryGetValue(r, out var g)) groups[r] = g = new List<int>();
            g.AddRange(list[k].Members);
        }
        result.AddRange(groups.Values);
        return result;
    }

    private sealed class ClusterInfo
    {
        public readonly List<int> Members = new();
        public bool Pinned, RecentContact;
        public double MaxV2;
    }

    /// <summary>Free cluster -> rigid body owned by its event. Momentum and angular momentum are kept exactly; the
    /// kinetic energy of relative motion (and any mismatch from the lattice) goes to heat.</summary>
    private void ClusterToBody(List<int> members)
    {
        if (members.Count == 0) return;
        int ev = P.Ev[members[0]];
        double m = 0, px = 0, py = 0, cxm = 0, cym = 0, ke = 0, eint = 0;
        double smin = double.MaxValue;
        foreach (int i in members)
        {
            double mi = P.M[i];
            m += mi; px += mi * P.Vx[i]; py += mi * P.Vy[i]; cxm += mi * P.X[i]; cym += mi * P.Y[i];
            ke += 0.5 * mi * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
            eint += P.E[i];
            smin = Math.Min(smin, P.S[i]);
        }
        if (m <= 0) return;
        double cx = cxm / m, cy = cym / m;
        double L = 0;
        foreach (int i in members) L += P.M[i] * ((P.X[i] - cx) * (P.Vy[i] - py / m) - (P.Y[i] - cy) * (P.Vx[i] - px / m));
        double s = smin;
        var cells = new Dictionary<(int, int), int>();
        var body = new Body { Id = NextBodyId++, CellSize = s, Clock = PClock, EventId = ev };
        var lists = new List<(int ix, int iy, int mat, short comp, double m, double e, float dmg, float pk, float bs, CellKind kind, CellFlags fl)>();
        var particleCell = new Dictionary<int, int>();
        foreach (int i in members)
        {
            int ix = (int)Math.Floor((P.X[i] - cx) / s), iy = (int)Math.Floor(-(P.Y[i] - cy) / s);
            if (!cells.TryGetValue((ix, iy), out int k))
            {
                k = lists.Count;
                cells[(ix, iy)] = k;
                var kind = (P.Flags[i] & PFlags.Liquid) != 0 ? CellKind.Liquid : (P.Flags[i] & PFlags.Granular) != 0 ? CellKind.Granular : CellKind.Solid;
                lists.Add((ix, iy, P.Mat[i], P.Comp[i], 0, 0, 0, 0, P.BondScale[i], kind, (P.Flags[i] & PFlags.Strap) != 0 ? CellFlags.Strap : CellFlags.None));
            }
            var c = lists[k];
            c.m += P.M[i]; c.e += P.E[i]; c.dmg = Math.Max(c.dmg, P.Dmg[i]); c.pk = Math.Max(c.pk, P.PeakT[i]);
            lists[k] = c;
            particleCell[i] = k;
        }
        int minIx = int.MaxValue, minIy = int.MaxValue;
        foreach (var c in lists) { minIx = Math.Min(minIx, c.ix); minIy = Math.Min(minIy, c.iy); }
        body.Allocate(lists.Count);
        for (int k = 0; k < lists.Count; k++)
        {
            var c = lists[k];
            body.Ix[k] = c.ix - minIx; body.Iy[k] = c.iy - minIy;
            body.Mat[k] = (short)c.mat; body.Comp[k] = c.comp; body.M[k] = c.m; body.E[k] = c.e;
            body.Damage[k] = c.dmg; body.PeakT[k] = c.pk; body.BondScale[k] = c.bs; body.CKind[k] = c.kind; body.Flags[k] = c.fl;
        }
        // Body bonds where any particle bond joins two lattice cells.
        var lookup = new Dictionary<(int, int), int>();
        for (int k = 0; k < body.Count; k++) lookup[(body.Ix[k], body.Iy[k])] = k;
        foreach (int i in members)
        {
            int o = i * ParticleSet.MaxBondsPerParticle;
            for (int sl = 0; sl < ParticleSet.MaxBondsPerParticle; sl++)
            {
                int bk = P.BondSlots[o + sl];
                if (bk < 0 || !B.Alive[bk]) continue;
                int j = B.A[bk] == i ? B.B[bk] : B.A[bk];
                if (!particleCell.TryGetValue(j, out int kj)) continue;
                int ki = particleCell[i];
                if (ki == kj) continue;
                int ddx = body.Ix[kj] - body.Ix[ki], ddy = body.Iy[kj] - body.Iy[ki];
                if (Math.Abs(ddx) > 1 || Math.Abs(ddy) > 1) continue;
                int d = DirOf(ddx, ddy);
                body.Bonds[ki] |= (byte)(1 << d);
                body.Bonds[kj] |= (byte)(1 << World.Opp(d));
            }
        }
        // Lattice frame: (ix + 0.5) s - lx0 relative to the particles' COM.
        double lxc = 0, lyc = 0;
        for (int k = 0; k < body.Count; k++) { lxc += body.M[k] * (body.Ix[k] + minIx + 0.5) * s; lyc += body.M[k] * -(body.Iy[k] + minIy + 0.5) * s; }
        lxc /= m; lyc /= m;
        for (int k = 0; k < body.Count; k++)
        {
            body.Lx[k] = (body.Ix[k] + minIx + 0.5) * s - lxc;
            body.Ly[k] = -(body.Iy[k] + minIy + 0.5) * s - lyc;
        }
        body.RecomputeMassProperties();
        // The body's centre of mass is the particles' centre of mass (the lattice shape is snapped around it), so the
        // momentum, the angular momentum about the origin and the potential energy carry over exactly.
        body.X = cx; body.Y = cy; body.Angle = 0;
        body.Vx = px / m; body.Vy = py / m;
        body.Omega = body.Inertia > 0 ? L / body.Inertia : 0;
        // Particles snapped onto fewer lattice cells can leave the body with far less inertia than the cluster had;
        // its spin must not take more energy than the cluster's motion had (the spin is capped, the angular
        // momentum it cannot carry goes to the anchor ledger, so the momentum metric still balances).
        double keLin = 0.5 * m * (body.Vx * body.Vx + body.Vy * body.Vy);
        if (body.Inertia > 0 && 0.5 * body.Inertia * body.Omega * body.Omega > Math.Max(0, ke - keLin))
        {
            double w = Math.Sign(body.Omega) * Math.Sqrt(2 * Math.Max(0, ke - keLin) / body.Inertia);
            AnchorL += (body.Omega - w) * body.Inertia;
            body.Omega = w;
        }
        double keBody = body.KineticEnergy;
        double dE = ke - keBody; // >= 0 normally: relative motion becomes heat; if negative it is paid from heat
        double eBody = eint + dE;
        double scaleE = eint > 0 ? eBody / eint : 1;
        for (int k = 0; k < body.Count; k++) body.E[k] *= scaleE;
        // Identity: the largest piece carrying a projectile tag keeps the projectile's id.
        int tag = 0; double tagMass = 0;
        var tagMasses = new Dictionary<int, double>();
        foreach (int i in members) if (P.Tag[i] != 0) { tagMasses.TryGetValue(P.Tag[i], out double tm); tagMasses[P.Tag[i]] = tm + P.M[i]; }
        foreach (var kv in tagMasses) if (kv.Value > tagMass) { tagMass = kv.Value; tag = kv.Key; }
        if (tag != 0 && tagMass > 0.5 * m && FindBody(tag) == null && !TagInUseByOtherParticles(tag, members))
        {
            body.Id = tag;
            body.Kind = IsProjectileTag(tag) ? BodyKind.Projectile : BodyKind.Loose;
        }
        else body.Kind = body.Count <= 1 ? BodyKind.Debris : BodyKind.Fragment;
        body.Tag = body.Id;
        if (AuditTrace) TraceLog.Add($"cluster->body n={members.Count} cells={body.Count} m={m} ke={ke} eint={eint} keBody={keBody} eBody={body.InternalEnergy} total {ke + eint} -> {keBody + body.InternalEnergy}, v=({body.Vx},{body.Vy}) w={body.Omega} I={body.Inertia}");
        foreach (int i in members) { P.Flags[i] = PFlags.Dead; P.M[i] = 0; P.E[i] = 0; }
        _liveDirty = true;
        Bodies.Add(body);
        StampBody(body);
        var e = FindEvent(ev);
        if (e != null && e.Active) e.Owned.Add(body); else body.EventId = 0;
    }

    private bool IsProjectileTag(int tag) => _projectileMass.ContainsKey(tag);

    private bool TagInUseByOtherParticles(int tag, List<int> members)
    {
        var set = new HashSet<int>(members);
        for (int i = 0; i < P.Count; i++) if (P.Alive(i) && P.Tag[i] == tag && !set.Contains(i)) return true;
        return false;
    }

    /// <summary>Deposit every particle back on the base grid (coarsening), rebuild base bonds from the particle bonds,
    /// re-anchor what is still joined to the structure, and release the region.</summary>
    private void HandoffAll(bool force)
    {
        // Moving free clusters (not held by anchored structure) become bodies first, whatever their contacts: a free
        // block pushed to a few m/s by a fast hit is "slow" against the impact speed but must keep its momentum.
        for (int i = 0; i < P.Count; i++)
            if (P.Alive(i) && (P.Flags[i] & PFlags.Vapour) != 0) ReleaseVapourParticle(i);
        CheckClustersForBodies();
        var cellOf = new int[P.Count];
        var touched = new HashSet<int>();
        var compMass = new Dictionary<(int cell, int comp), double>();
        for (int i = 0; i < P.Count; i++)
        {
            cellOf[i] = -1;
            if (!P.Alive(i)) continue;
            int c = DepositParticle(i, touched);
            cellOf[i] = c;
            if (c >= 0)
            {
                compMass.TryGetValue((c, P.Comp[i]), out double cm);
                compMass[(c, P.Comp[i])] = cm + P.M[i];
            }
        }
        // Component of a deposited cell: the one with most mass in it.
        var bestComp = new Dictionary<int, (int comp, double m)>();
        foreach (var kv in compMass)
        {
            if (!bestComp.TryGetValue(kv.Key.cell, out var bc) || kv.Value > bc.m) bestComp[kv.Key.cell] = (kv.Key.comp, kv.Value);
        }
        foreach (var kv in bestComp) W.Comp[kv.Key] = (short)kv.Value.comp;
        // Base bonds inside the region from surviving particle bonds.
        var regionCells = new HashSet<int>(touched);
        foreach (var ev in Events)
            foreach (int t in ev.Tiles)
            {
                int tx = t % W.TilesX, ty = t / W.TilesX;
                for (int y = ty * W.TileSize; y < Math.Min(W.H, ty * W.TileSize + W.TileSize); y++)
                    for (int x = tx * W.TileSize; x < Math.Min(W.W, tx * W.TileSize + W.TileSize); x++)
                        regionCells.Add(W.Idx(x, y));
            }
        foreach (int c in regionCells) if (W.Kind[c] != CellKind.Solid) W.Bonds[c] = 0; else W.Bonds[c] = 0;
        for (int k = 0; k < B.Count; k++)
        {
            if (!B.Alive[k]) continue;
            int a = B.A[k], b = B.B[k];
            if (a >= cellOf.Length || b >= cellOf.Length) continue;
            int ca = cellOf[a], cb = cellOf[b];
            if (ca < 0 || cb < 0 || ca == cb) continue;
            if (W.Kind[ca] != CellKind.Solid || W.Kind[cb] != CellKind.Solid) continue;
            int dx = cb % W.W - ca % W.W, dy = cb / W.W - ca / W.W;
            if (Math.Abs(dx) > 1 || Math.Abs(dy) > 1) continue;
            W.SetBond(ca, DirOf(dx, dy), true);
        }
        // Edges of the region: bonds to outside cells survive where the cell still holds its own pinned matter.
        var pinnedOwn = new HashSet<int>();
        for (int i = 0; i < P.Count; i++)
            if (P.Alive(i) && P.Pinned(i) && cellOf[i] == P.Origin[i] && cellOf[i] >= 0) pinnedOwn.Add(cellOf[i]);
        var rb = RegionBonds;
        foreach (int c in regionCells)
        {
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (regionCells.Contains(j)) continue;
                bool outsideHas = (W.Bonds[j] & (1 << World.Opp(d))) != 0;
                if (!outsideHas) continue;
                if (W.Kind[c] == CellKind.Solid && W.Kind[j] == CellKind.Solid && pinnedOwn.Contains(c)) W.SetBond(c, d, true);
                else
                {
                    W.Bonds[j] &= (byte)~(1 << World.Opp(d));
                    int cj = W.Comp[j];
                    if (cj > 0 && cj < CompBrokenBondWeight.Length) CompBrokenBondWeight[cj] += 1;
                }
            }
        }
        // Anchoring: flood from region cells that hold pinned matter or are bonded to anchored cells outside.
        var anchored = new HashSet<int>();
        var stack = new Stack<int>();
        foreach (int c in regionCells)
        {
            if (W.Kind[c] != CellKind.Solid) continue;
            bool seed = pinnedOwn.Contains(c);
            if (!seed)
            {
                int x = c % W.W, y = c / W.W;
                for (int d = 0; d < 8 && !seed; d++)
                {
                    if ((W.Bonds[c] & (1 << d)) == 0) continue;
                    int j = W.Idx(x + World.DX[d], y + World.DY[d]);
                    if (!regionCells.Contains(j) && (W.Flags[j] & CellFlags.Anchored) != 0) seed = true;
                }
            }
            if (seed && anchored.Add(c)) stack.Push(c);
        }
        while (stack.Count > 0)
        {
            int c = stack.Pop();
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                if ((W.Bonds[c] & (1 << d)) == 0) continue;
                int j = W.Idx(x + World.DX[d], y + World.DY[d]);
                if (regionCells.Contains(j) && W.Kind[j] == CellKind.Solid && anchored.Add(j)) stack.Push(j);
            }
        }
        foreach (int c in regionCells)
        {
            if (W.Kind[c] == CellKind.Empty) continue;
            if (anchored.Contains(c)) W.Flags[c] |= CellFlags.Anchored;
            else W.Flags[c] &= ~CellFlags.Anchored;
        }
        // Release the region.
        foreach (var ev in Events)
        {
            foreach (int t in ev.Tiles) W.TileOwner[t] = 0;
            ev.Tiles.Clear();
            if (_corridors.ContainsKey(ev.Id)) _corridors.Remove(ev.Id);
            ev.ParticleStartTime = double.NaN;
        }
        P.Clear(); B.Clear(); _cellMap.Clear();
        Trace("handoff");
        _topologyVersion++;
        foreach (int c in regionCells) GasWakeCell(c);
        _liveDirty = true;
        Version++;
    }

    /// <summary>All of a vapour particle goes into the gas field with its mass, energy and momentum.</summary>
    private void ReleaseVapourParticle(int i)
    {
        double m = P.M[i], vx = P.Vx[i], vy = P.Vy[i];
        double eTot = P.E[i] + 0.5 * m * (vx * vx + vy * vy);
        if (!AddVapour(P.X[i], P.Y[i], P.Mat[i], m, eTot, m * vx, m * vy))
            BookOutflow(m, eTot + (HasGravity ? m * PotentialAt(P.X[i], P.Y[i]) : 0), vx, vy, P.X[i], P.Y[i]);
        VaporisedMass += m;
        KillParticle(i);
    }

    private void CheckClustersForBodies()
    {
        int n = P.Count;
        if (_uf.Length < n) _uf = new int[Math.Max(n, _uf.Length * 2)];
        for (int i = 0; i < n; i++) _uf[i] = i;
        for (int k = 0; k < B.Count; k++)
        {
            if (!B.Alive[k]) continue;
            int a = Find(B.A[k]), b = Find(B.B[k]);
            if (a != b) _uf[a] = b;
        }
        var clusters = new Dictionary<int, ClusterInfo>();
        for (int i = 0; i < n; i++)
        {
            if (!P.Alive(i) || (P.Flags[i] & PFlags.Vapour) != 0) continue;
            int r = Find(i);
            if (!clusters.TryGetValue(r, out var ci)) { ci = new ClusterInfo(); clusters[r] = ci; }
            ci.Members.Add(i);
            if (P.Pinned(i)) ci.Pinned = true;
            ci.MaxV2 = Math.Max(ci.MaxV2, P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
        }
        double settle2 = Cfg.SettleSpeedMs * Cfg.SettleSpeedMs;
        // Cells holding a stored liquid (one that is liquid at room temperature: water, cryogens) in particle form.
        _liqCells.Clear();
        for (int i = 0; i < n; i++)
            if (P.Alive(i) && StoredLiquidParticle(i) && W.CellAt(P.X[i], P.Y[i], out int lx, out int ly)) _liqCells.Add(W.Idx(lx, ly));
        foreach (var ci in clusters.Values)
            if (!ci.Pinned && ci.MaxV2 > settle2 && CanBecomeBody(ci.Members) && !RejoinsAsLiquid(ci)) ClusterToBody(ci.Members);
    }

    private readonly HashSet<int> _liqCells = new();

    private bool StoredLiquidParticle(int i) => (P.Flags[i] & PFlags.Liquid) != 0 && Mats[P.Mat[i]].MeltK < 290;

    /// <summary>
    /// At handoff, a stored liquid (water, a cryogen) slower than <see cref="SimConfig.LiquidRejoinSpeedMs"/> that sits in
    /// the bulk of its liquid (at least 5 of the 9 base cells around it hold liquid particles) or against static matter
    /// is deposited as liquid cells where it is, like a liquid body that touches static matter (LiquidBodyRejoins): its
    /// kinetic energy becomes heat, its momentum goes to the structure. Otherwise the sloshing contents of a struck
    /// tank became thousands of one-cell bodies (k2-1: 8450), and the next small impact in the tank took them all into
    /// its event, cell by cell, until it covered the whole tank. Isolated spray still becomes bodies.
    /// </summary>
    private bool RejoinsAsLiquid(ClusterInfo ci)
    {
        if (ci.MaxV2 > Cfg.LiquidRejoinSpeedMs * Cfg.LiquidRejoinSpeedMs) return false;
        foreach (int i in ci.Members) if (!StoredLiquidParticle(i)) return false;
        int i0 = ci.Members[0];
        if (!W.CellAt(P.X[i0], P.Y[i0], out int x, out int y)) return false;
        int liq = 0;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if (!W.InGrid(nx, ny)) continue;
                int c = W.Idx(nx, ny);
                if (W.Kind[c] != CellKind.Empty && (dx != 0 || dy != 0)) return true; // against static matter
                if (_liqCells.Contains(c)) liq++;
            }
        return liq >= 5;
    }

    private bool CanBecomeBody(List<int> members) => true;

    /// <summary>Put one particle's matter into the base cell under it (or the nearest cell with room). Returns the cell.</summary>
    private int DepositParticle(int i, HashSet<int> touched)
    {
        double m = P.M[i];
        double ke = 0.5 * m * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
        double e = P.E[i] + ke; // residual motion becomes heat
        if (!W.CellAt(P.X[i], P.Y[i], out int x, out int y))
        {
            BookOutflow(m, e + (HasGravity ? m * PotentialAt(P.X[i], P.Y[i]) : 0) - 0 * ke, P.Vx[i], P.Vy[i], P.X[i], P.Y[i]);
            return -1;
        }
        var kind = (P.Flags[i] & PFlags.Liquid) != 0 ? CellKind.Liquid : (P.Flags[i] & PFlags.Granular) != 0 ? CellKind.Granular : CellKind.Solid;
        int mat = P.Mat[i];
        double cap = 1.3 * (kind == CellKind.Liquid ? Mats[mat].LiquidDensity : Mats[mat].Density) * W.CellVolume;
        int target = -1;
        for (int r = 0; r <= 4 && target < 0; r++)
        {
            for (int dy = -r; dy <= r && target < 0; dy++)
                for (int dx = -r; dx <= r && target < 0; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                    int nx = x + dx, ny = y + dy;
                    if (!W.InGrid(nx, ny)) continue;
                    int c = W.Idx(nx, ny);
                    int owner = W.TileOwner[W.TileOf(nx, ny)];
                    if (owner != 0 && owner != P.Ev[i]) continue;
                    if (W.BodyAt[c] != 0) continue;
                    if (W.Kind[c] == CellKind.Empty) target = c;
                    else if (W.Mat[c] == mat && W.Kind[c] == kind && W.Mass[c] + m <= cap) target = c;
                }
        }
        if (target < 0) target = W.Idx(x, y); // no room nearby: merge here (mass and energy kept)
        double gasShift = 0;
        if (W.Kind[target] == CellKind.Empty)
        {
            W.Mat[target] = (short)mat; W.Kind[target] = kind; W.Comp[target] = P.Comp[i];
            W.Mass[target] = 0; W.Energy[target] = 0; W.Damage[target] = 0; W.PeakT[target] = 0;
            W.BondScale[target] = P.BondScale[i]; W.Flags[target] = (P.Flags[i] & PFlags.Strap) != 0 ? CellFlags.Strap : CellFlags.None;
            W.Vx[target] = 0; W.Vy[target] = 0;
            // Gas in the cell moves to a free neighbour (it cannot share a cell with condensed matter).
            gasShift = Gas.Total[target];
            if (gasShift > 0) DisplaceGas(target);
        }
        double mOld = W.Mass[target];
        W.Mass[target] = mOld + m;
        W.Energy[target] += e;
        W.Damage[target] = (float)((W.Damage[target] * mOld + P.Dmg[i] * m) / Math.Max(1e-30, mOld + m));
        W.PeakT[target] = Math.Max(W.PeakT[target], P.PeakT[i]);
        if (HasGravity)
        {
            // Potential energy difference between the particle position and the cell centre is settled through heat.
            var (ccx, ccy) = W.Centre(target % W.W, target / W.W);
            W.Energy[target] += m * (PotentialAt(P.X[i], P.Y[i]) - PotentialAt(ccx, ccy));
        }
        if (kind is CellKind.Granular or CellKind.Liquid) { W.Vx[target] = 0; W.Vy[target] = 0; }
        // Its residual momentum is taken up by the structure it joins (the ship frame).
        AnchorPx += m * P.Vx[i]; AnchorPy += m * P.Vy[i]; AnchorL += m * (P.X[i] * P.Vy[i] - P.Y[i] * P.Vx[i]);
        touched.Add(target);
        return target;
    }

    private void CompactParticlesIfNeeded()
    {
        if (P.Count < 2048) return;
        int alive = LiveParticleCount();
        if (alive > P.Count / 2) return;
        // Rebuild without dead particles; remap bonds.
        var map = new int[P.Count];
        var np = new ParticleSet();
        np.EnsureCapacity(alive + 16);
        for (int i = 0; i < P.Count; i++)
        {
            map[i] = -1;
            if (!P.Alive(i)) continue;
            int j = np.Add();
            map[i] = j;
            np.X[j] = P.X[i]; np.Y[j] = P.Y[i]; np.Vx[j] = P.Vx[i]; np.Vy[j] = P.Vy[i]; np.M[j] = P.M[i]; np.E[j] = P.E[i];
            np.S[j] = P.S[i]; np.Dmg[j] = P.Dmg[i]; np.PeakT[j] = P.PeakT[i]; np.BondScale[j] = P.BondScale[i];
            np.Mat[j] = P.Mat[i]; np.Comp[j] = P.Comp[i]; np.Tag[j] = P.Tag[i]; np.Ev[j] = P.Ev[i]; np.Origin[j] = P.Origin[i];
            np.Flags[j] = P.Flags[i]; np.NBond0[j] = P.NBond0[i]; np.LastContactStep[j] = P.LastContactStep[i];
        }
        var nb = new BondSet();
        for (int k = 0; k < B.Count; k++)
        {
            if (!B.Alive[k]) continue;
            int a = map[B.A[k]], b = map[B.B[k]];
            if (a < 0 || b < 0) continue;
            int o = a * ParticleSet.MaxBondsPerParticle, q = b * ParticleSet.MaxBondsPerParticle;
            int sa = -1, sb = -1;
            for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++) { if (np.BondSlots[o + s] < 0) { sa = o + s; break; } }
            for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++) { if (np.BondSlots[q + s] < 0) { sb = q + s; break; } }
            if (sa < 0 || sb < 0) continue;
            int nk = nb.Add(a, b, B.LOrig[k], B.Area[k], B.Weib[k]);
            np.BondSlots[sa] = nk; np.BondSlots[sb] = nk;
            np.NBond[a]++; np.NBond[b]++;
        }
        foreach (var kv in _cellMap)
        {
            var lst = kv.Value;
            for (int n = lst.Count - 1; n >= 0; n--) { int m = map[lst[n]]; if (m < 0) lst.RemoveAt(n); else lst[n] = m; }
        }
        P = np; B = nb;
        _liveDirty = true;
    }

    // ------------------------------------------------------------------ helpers

    internal static uint Hash(uint a, uint b, uint c)
    {
        uint h = a * 0x9E3779B1u ^ (b + 0x7F4A7C15u) * 0x85EBCA77u ^ (c + 0x165667B1u) * 0xC2B2AE3Du;
        h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12; h *= 0x297A2D39u; h ^= h >> 15;
        return h;
    }

    private static double LogGamma(double x)
    {
        // Lanczos approximation (g = 7, n = 9).
        double[] c = { 0.99999999999980993, 676.5203681218851, -1259.1392167224028, 771.32342877765313, -176.61502916214059,
            12.507343278686905, -0.13857109526572012, 9.9843695780195716e-6, 1.5056327351493116e-7 };
        if (x < 0.5) return Math.Log(Math.PI / Math.Abs(Math.Sin(Math.PI * x))) - LogGamma(1 - x);
        x -= 1;
        double a = c[0];
        double t = x + 7.5;
        for (int i = 1; i < 9; i++) a += c[i] / (x + i);
        return 0.5 * Math.Log(2 * Math.PI) + (x + 0.5) * Math.Log(t) - t + Math.Log(a);
    }
}
