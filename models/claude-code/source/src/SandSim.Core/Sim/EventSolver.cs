using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>An explosion source (§4): heat deposited into the gas of a region over a short window.</summary>
public sealed class ExplosionSource
{
    public double X { get; init; }
    public double Y { get; init; }
    public double RadiusM { get; init; }
    public double EnergyJ { get; init; }
    public double DurationS { get; init; }
    public double StartS { get; init; }
    public double DepositedJ { get; set; }
    public bool Finished => DepositedJ >= EnergyJ * (1 - 1e-12);
}

/// <summary>
/// The event solver (Phase 4a). A frame is a set of chunks it owns. Inside them it steps the
/// coarse gas at an acoustic CFL step (sub-cycled) and a dynamic wall lattice at its own,
/// much smaller step; outside, the slow layer keeps running and is the boundary condition.
///
/// - **Pre-roll**: a frame opens on the chunks a source covers plus a one-chunk halo.
/// - **Growth**: after every event step, a face between an owned and a slow-layer node whose
///   pressure jump exceeds <see cref="GrowthDpPa"/> claims the far chunk plus a halo.
/// - **Wall loading**: overpressure (relative to the pressure when the chunk was claimed) on
///   the faces of structural cells is an impulse on a persistent lattice (the 3a fracture
///   solver, edge nodes held by the rest of the structure). The kinetic energy it adds is
///   taken from the gas node that pushed, so energy moves, never appears.
/// - **Settle**: sources finished, no bond broke and no chunk was claimed for
///   <see cref="SettleQuietS"/> of event time. Handoff: the lattice's energy becomes heat,
///   detached pieces become bodies, and a crack that runs right through a wall between two
///   gas compartments is handed to the slow layer as a steady vent source.
/// </summary>
public sealed partial class EventSolver
{
    private readonly Simulation _sim;
    private World W => _sim.World;
    private GasField Gas => _sim.Gas;
    private float[] _refP = Array.Empty<float>();

    public EventSolver(Simulation sim) => _sim = sim;

    /// <summary>Pressure jump across a frame boundary face that claims the next chunk, Pa.</summary>
    public double GrowthDpPa { get; set; } = 1000;
    /// <summary>Halo of chunks claimed around anything reached.</summary>
    public int HaloChunks { get; set; } = 1;
    /// <summary>Courant number for the gas sub-step (relative to a coarse block).</summary>
    public double Courant { get; set; } = 0.5;
    /// <summary>A face inside a frame with a pressure jump above this keeps the frame active, Pa.</summary>
    public double ActiveDpPa { get; set; } = 5000;
    /// <summary>Smallest acceptable event step; below it the solver stops with an error rather than stall, s.</summary>
    public double MinDtS { get; set; } = 1e-7;
    /// <summary>Quiet event time before a frame settles, s.</summary>
    public double SettleQuietS { get; set; } = 0.25;
    /// <summary>Longest a frame may run, s (then it is settled anyway).</summary>
    public double MaxFrameS { get; set; } = 30;
    /// <summary>Structural cells within this distance of a source join the wall lattice, m.</summary>
    public double LatticeRangeM { get; set; } = 2.5;
    /// <summary>Opening assumed for a through-crack handed off as a vent, m (times the slab depth = area).</summary>
    public double CrackOpeningM { get; set; } = 0.001;
    public double VentDischargeCoefficient { get; set; } = 0.6;

    public IEnumerable<EventFrame> Running => _sim.Frames.FindAll(f => f.Status == EventFrameStatus.Running);
    public bool AnyRunning => _sim.Frames.Exists(f => f.Status == EventFrameStatus.Running);

    // ------------------------------------------------------------ opening

    /// <summary>Open a frame for an explosion: heat into the gas within radius over a window (booked as injected).</summary>
    public EventFrame Explode(double xm, double ym, double radiusM, double energyJ, double durationS)
    {
        var first = BeforeLaunch(out bool replayable);
        var f = ExplodeCore(xm, ym, radiusM, energyJ, durationS);
        AfterLaunch(f, first, replayable, "explosion", $"{energyJ:G3} J at ({xm:F2}, {ym:F2}) m", e => e.Explode(xm, ym, radiusM, energyJ, durationS));
        return f;
    }

    // ------------------------------------------------------------ recording hooks (5a)

    private SimState BeforeLaunch(out bool replayable)
    {
        // A first frame is a full world state; if another frame is mid-flight its internal state
        // (lattices, sources) is not in it, so this one cannot be re-simmed on its own.
        replayable = !AnyRunning;
        _sim.PrepareFirstScan();
        return _sim.CaptureState();
    }

    private void AfterLaunch(EventFrame? f, SimState first, bool replayable, string kind, string what, Func<EventSolver, EventFrame?> repeat)
    {
        if (f == null) { _sim.DiscardFirstScan(); return; }
        var launch = new SourceLaunch { StepIndex = first.StepIndex, T = first.SimTime, Kind = kind, Description = what, Repeat = repeat };
        _sim.BeginRecording(f, first, launch, replayable);
        // The launch may already have merged this frame into a running one (or absorbed one).
        foreach (var o in _sim.Frames)
        {
            if (o.Status == EventFrameStatus.Merged && o.MergedIntoId == f.Id && o.Recording != null && o.Recording.MergedIntoId == 0)
                _sim.MergeRecordings(f, o, W.SimTime);
        }
        if (f.Status == EventFrameStatus.Merged)
        {
            var s = _sim.Frames.Find(x => x.Id == f.MergedIntoId);
            if (s != null) _sim.MergeRecordings(s, f, W.SimTime);
        }
    }

    private EventFrame ExplodeCore(double xm, double ym, double radiusM, double energyJ, double durationS)
    {
        var src = new ExplosionSource { X = xm, Y = ym, RadiusM = radiusM, EnergyJ = energyJ, DurationS = Math.Max(durationS, 1e-6), StartS = W.SimTime };
        var frame = new EventFrame { Id = _sim.Frames.Count + 1, Cause = "explosion", RaisedAtS = W.SimTime, Status = EventFrameStatus.Running };
        frame.Sources.Add(src);
        frame.LastActivityS = W.SimTime;
        // Pre-roll window: the chunks the source covers, plus a halo.
        var (cx0, cy0) = W.WorldToCell(xm - radiusM, ym + radiusM);
        var (cx1, cy1) = W.WorldToCell(xm + radiusM, ym - radiusM);
        var initial = new HashSet<int>();
        for (int y = Math.Max(0, cy0); y <= Math.Min(W.HeightCells - 1, cy1); y += 8)
            for (int x = Math.Max(0, cx0); x <= Math.Min(W.WidthCells - 1, cx1); x += 8)
                initial.Add(W.ChunkIndexOf(x, y));
        initial.Add(W.ChunkIndexOf(Math.Clamp(W.WorldToCell(xm, ym).X, 0, W.WidthCells - 1), Math.Clamp(W.WorldToCell(xm, ym).Y, 0, W.HeightCells - 1)));
        if (_refP.Length != W.WidthCells * W.HeightCells) _refP = new float[W.WidthCells * W.HeightCells];
        foreach (int c in initial) Claim(frame, c);
        frame.Growth.Add((W.SimTime, frame.Chunks.Count));
        _sim.Frames.Add(frame);
        _sim.RaiseFrameEvent(frame);
        // Wall lattice near the source.
        BuildLattice(frame, src);
        MergeTouching(W.SimTime);
        PublishOwnership();
        return frame;
    }

    private void Claim(EventFrame frame, int chunk)
    {
        var ch = W.Chunks[chunk];
        for (int dy = -HaloChunks; dy <= HaloChunks; dy++)
            for (int dx = -HaloChunks; dx <= HaloChunks; dx++)
            {
                int cx = ch.Cx + dx, cy = ch.Cy + dy;
                if (cx < 0 || cy < 0 || cx >= W.ChunksX || cy >= W.ChunksY) continue;
                int c = cy * W.ChunksX + cx;
                if (!frame.Chunks.Add(c)) continue;
                if (OwnedByOther(frame, c)) continue; // keep the reference the other frame took
                // Reference pressure for wall loading: the slow-layer state when the chunk is taken over.
                int x0 = cx * World.ChunkSize, y0 = cy * World.ChunkSize;
                for (int y = y0; y < Math.Min(W.HeightCells, y0 + World.ChunkSize); y++)
                    for (int x = x0; x < Math.Min(W.WidthCells, x0 + World.ChunkSize); x++)
                        _refP[y * W.WidthCells + x] = (float)Gas.PressureAt(x, y);
            }
    }

    private bool OwnedByOther(EventFrame frame, int chunk)
    {
        foreach (var f in _sim.Frames)
            if (f != frame && f.Status == EventFrameStatus.Running && f.Chunks.Contains(chunk)) return true;
        return false;
    }

    private void PublishOwnership()
    {
        var all = new HashSet<int>();
        foreach (var f in _sim.Frames)
            if (f.Status == EventFrameStatus.Running) all.UnionWith(f.Chunks);
        Gas.SetOwnedChunks(all.Count > 0 ? all : null);
    }

    private void BuildLattice(EventFrame frame, ExplosionSource src)
    {
        var cells = new List<(int, int)>();
        double r2 = (src.RadiusM + LatticeRangeM) * (src.RadiusM + LatticeRangeM);
        var (x0, y0) = W.WorldToCell(src.X - src.RadiusM - LatticeRangeM, src.Y + src.RadiusM + LatticeRangeM);
        var (x1, y1) = W.WorldToCell(src.X + src.RadiusM + LatticeRangeM, src.Y - src.RadiusM - LatticeRangeM);
        for (int y = Math.Max(0, y0); y <= Math.Min(W.HeightCells - 1, y1); y++)
            for (int x = Math.Max(0, x0); x <= Math.Min(W.WidthCells - 1, x1); x++)
            {
                ref Cell c = ref W.CellAt(x, y);
                if ((c.Flags & CellFlags.Structural) == 0 || c.BodyId != 0) continue;
                if (InAnyLattice(x, y)) continue; // already driven by another source's lattice
                var (wx, wy) = W.CellCentre(x, y);
                if ((wx - src.X) * (wx - src.X) + (wy - src.Y) * (wy - src.Y) > r2) continue;
                cells.Add((x, y));
            }
        if (cells.Count > 0) frame.Lattices.Add(new FractureSolver(W, cells));
    }

    private bool InAnyLattice(int x, int y)
    {
        foreach (var f in _sim.Frames)
        {
            if (f.Status != EventFrameStatus.Running) continue;
            foreach (var l in f.Lattices) if (l.Contains(x, y)) return true;
        }
        return false;
    }

    // ------------------------------------------------------------ stepping

    /// <summary>Advance every running frame by dt (s) of sim time.</summary>
    public void Step(double dt)
    {
        if (!AnyRunning) return;
        double t = 0;
        while (t < dt - 1e-15)
        {
            // Adaptive CFL: a function of the state of the owned gas only.
            double cmax = Gas.MaxSoundSpeed(Gas.FrameMask);
            double L = Gas.BlockSize * W.BaseCellSizeM;
            double h = cmax > 0 ? Courant * L / cmax : dt;
            if (h < MinDtS) throw new InvalidOperationException($"event step collapsed to {h:G3} s (sound speed {cmax:G3} m/s)");
            h = Math.Min(h, SourceDtLimit());
            h = Math.Min(h, dt - t);
            double now = W.SimTime - dt + t; // SimTime is advanced by the caller after this step
            foreach (var f in _sim.Frames)
            {
                if (f.Status != EventFrameStatus.Running) continue;
                foreach (var s in f.Sources) Deposit(s, now, h);
                foreach (var l in f.Lasers) Fire(f, l, now, h);
                foreach (var p in f.Projectiles) Fly(f, p, h, now + h);
            }
            Gas.StepOwned(h);
            foreach (var f in _sim.Frames)
            {
                if (f.Status != EventFrameStatus.Running) continue;
                f.EventSteps++;
                f.MinDtS = Math.Min(f.MinDtS, h);
                f.MaxDtS = Math.Max(f.MaxDtS, h);
                LoadWalls(f, h, now + h);
                foreach (var p in f.Projectiles) CheckRelease(f, p, now + h);
                if (Grow(f) || Active(f)) f.LastActivityS = now + h;
            }
            MergeTouching(now + h);
            PublishOwnership();
            t += h;
            foreach (var f in _sim.Frames.ToArray())
            {
                if (f.Status != EventFrameStatus.Running) continue;
                double tNow = W.SimTime - dt + t;
                bool sourcesDone = f.Sources.TrueForAll(s => s.Finished)
                    && f.Lasers.TrueForAll(l => l.Finished(tNow))
                    && f.Projectiles.TrueForAll(p => p.State != ProjectileState.Contact);
                if ((sourcesDone && tNow - f.LastActivityS >= SettleQuietS) || tNow - f.RaisedAtS >= MaxFrameS)
                    Settle(f, tNow);
            }
            if (!AnyRunning) break;
        }
    }

    private void Deposit(ExplosionSource s, double now, double h)
    {
        if (s.Finished) return;
        double end = s.StartS + s.DurationS;
        double e = now + h >= end
            ? s.EnergyJ - s.DepositedJ // close the window exactly
            : s.EnergyJ * Math.Max(0, Math.Min(now + h, end) - Math.Max(now, s.StartS)) / s.DurationS;
        if (e <= 0) return;
        var nodes = new List<int>();
        double vol = 0;
        for (int n = 0; n < Gas.NodeCount; n++)
        {
            if (Gas.NodeMass(n) <= 0) continue;
            var (cx, cy) = Gas.NodeCentroid(n);
            if ((cx - s.X) * (cx - s.X) + (cy - s.Y) * (cy - s.Y) > s.RadiusM * s.RadiusM) continue;
            nodes.Add(n);
            vol += Gas.NodeVolume(n);
        }
        if (nodes.Count == 0)
        {
            var (x, y) = W.WorldToCell(s.X, s.Y);
            int n = Gas.NodeAt(x, y);
            if (n < 0 || Gas.NodeMass(n) <= 0) { s.DepositedJ = s.EnergyJ; return; } // nothing to heat: the source fizzles
            nodes.Add(n); vol = Gas.NodeVolume(n);
        }
        foreach (int n in nodes) Gas.AddHeat(n, e * Gas.NodeVolume(n) / vol);
        W.InjectedEnergyJ += e;
        s.DepositedJ += e;
    }

    private static readonly (int Dx, int Dy)[] Faces4 = { (1, 0), (-1, 0), (0, 1), (0, -1) };

    /// <summary>Blast overpressure on the lattice's wall faces for h seconds, then advance the lattice.</summary>
    private void LoadWalls(EventFrame f, double h, double tEnd)
    {
        double peak = 0;
        foreach (int c in f.Chunks)
        {
            var ch = W.Chunks[c];
            int x0 = ch.Cx * World.ChunkSize, y0 = ch.Cy * World.ChunkSize;
            for (int y = y0; y < Math.Min(W.HeightCells, y0 + World.ChunkSize); y += Gas.BlockSize)
                for (int x = x0; x < Math.Min(W.WidthCells, x0 + World.ChunkSize); x += Gas.BlockSize)
                    peak = Math.Max(peak, Gas.PressureAt(x, y));
        }
        f.PeakPressurePa = Math.Max(f.PeakPressurePa, peak);
        foreach (var lat in f.Lattices) LoadLattice(f, lat, h, tEnd);
    }

    private void LoadLattice(EventFrame f, FractureSolver lat, double h, double tEnd)
    {
        if (lat.Done) return; // a finished sub-cell impact lattice: already rung down into heat
        if (lat.SubDivision > 1)
        {
            // Sub-cell impact lattices are driven by their projectile only (gas loads whole cells).
            if (lat.Advance(h) > 0) f.LastActivityS = tEnd;
            return;
        }
        double area = W.BaseCellSizeM * W.SlabDepthM;
        // Impulse per wall cell from each gas face; the energy it adds comes out of the gas node
        // that pushed hardest on it (or the frame's most energetic node if that one cannot pay).
        for (int i = 0; i < lat.NodeCount; i++)
        {
            var (x, y) = lat.NodeCell(i);
            if (lat.IsFree(x, y)) continue; // broken free: it moves off with its momentum, not pushed in place
            double jx = 0, jy = 0, best = 0;
            int payer = -1;
            foreach (var (dx, dy) in Faces4)
            {
                int gx = x + dx, gy = y + dy;
                if (!W.InBounds(gx, gy) || W.MaterialAt(gx, gy) != 0) continue;
                int n = Gas.NodeAt(gx, gy);
                if (n < 0 || Gas.IsVacuum(n)) continue; // vacuum neither pushes nor takes energy back
                double dp = Gas.NodePressure(n) - _refP[gy * W.WidthCells + gx];
                if (dp == 0) continue;
                // Gas pushes from (gx, gy) into the cell: direction -(dx, dy) in the grid (y down).
                double j = dp * area * h;
                jx += -dx * j;
                jy += dy * j; // grid +y is world -y
                if (Math.Abs(j) > best) { best = Math.Abs(j); payer = n; }
            }
            if ((jx == 0 && jy == 0) || payer < 0) continue;
            double de = lat.AddNodeImpulse(x, y, jx, jy);
            if (de == 0) continue;
            PayFromGas(payer, de);
            f.WallWorkJ += de;
        }
        int broken = lat.Advance(h);
        if (broken > 0) f.LastActivityS = tEnd;
    }

    private void PayFromGas(int n, double joules)
    {
        if (joules == 0) return;
        if (joules < 0) { Gas.AddHeat(n, -joules); return; }
        if (joules < 0.5 * Gas.NodeEnergy(n)) { Gas.RemoveEnergy(n, joules); return; }
        int rich = -1;
        for (int k = 0; k < Gas.NodeCount; k++)
            if (Gas.IsOwned(k) && (rich < 0 || Gas.NodeEnergy(k) > Gas.NodeEnergy(rich))) rich = k;
        Gas.RemoveEnergy(rich, joules);
    }

    /// <summary>True while a strong pressure jump remains between the frame's own nodes (the blast is still spreading).</summary>
    private bool Active(EventFrame f)
    {
        for (int k = 0; k < Gas.FaceCount; k++)
        {
            var (a, b) = Gas.Face(k);
            if (!f.Chunks.Contains(Gas.NodeChunk(a)) || !f.Chunks.Contains(Gas.NodeChunk(b))) continue;
            if (Math.Abs(Gas.FaceDp(k)) >= ActiveDpPa) return true;
        }
        return false;
    }

    /// <summary>Claim chunks a pressure jump has reached. Returns true if the frame grew.</summary>
    private bool Grow(EventFrame f)
    {
        var claim = new List<int>();
        for (int k = 0; k < Gas.FaceCount; k++)
        {
            var (a, b) = Gas.Face(k);
            int ca = Gas.NodeChunk(a), cb = Gas.NodeChunk(b);
            bool ia = f.Chunks.Contains(ca), ib = f.Chunks.Contains(cb);
            if (ia == ib) continue;
            if (Math.Abs(Gas.FaceDp(k)) < GrowthDpPa) continue;
            claim.Add(ia ? cb : ca);
        }
        if (claim.Count == 0) return false;
        int before = f.Chunks.Count;
        foreach (int c in claim) Claim(f, c);
        if (f.Chunks.Count == before) return false;
        f.Growth.Add((W.SimTime, f.Chunks.Count));
        return true;
    }

    // ------------------------------------------------------------ merge (4b)

    /// <summary>True if two chunk sets overlap or touch (8-neighbour adjacency).</summary>
    public bool Touch(HashSet<int> a, HashSet<int> b)
    {
        foreach (int c in a)
        {
            var ch = W.Chunks[c];
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int cx = ch.Cx + dx, cy = ch.Cy + dy;
                    if (cx < 0 || cy < 0 || cx >= W.ChunksX || cy >= W.ChunksY) continue;
                    if (b.Contains(cy * W.ChunksX + cx)) return true;
                }
        }
        return false;
    }

    /// <summary>
    /// Merge running frames whose chunk sets overlap or touch (§4.1): the earlier t0 survives
    /// (the larger frame if equal); chunks, sources, wall lattices and diagnostics are unioned;
    /// the other frame is recorded as merged into the survivor, and a merge record is written.
    /// The CFL policy is already shared (one step over all owned gas), so the stricter applies.
    /// </summary>
    private void MergeTouching(double t)
    {
        bool merged = true;
        while (merged)
        {
            merged = false;
            var running = _sim.Frames.FindAll(f => f.Status == EventFrameStatus.Running);
            for (int i = 0; i < running.Count && !merged; i++)
                for (int j = i + 1; j < running.Count && !merged; j++)
                {
                    var a = running[i]; var b = running[j];
                    if (!Touch(a.Chunks, b.Chunks)) continue;
                    var (s, o) = a.RaisedAtS < b.RaisedAtS || (a.RaisedAtS == b.RaisedAtS && a.Chunks.Count >= b.Chunks.Count) ? (a, b) : (b, a);
                    s.Chunks.UnionWith(o.Chunks);
                    s.Sources.AddRange(o.Sources);
                    s.Lasers.AddRange(o.Lasers);
                    s.Projectiles.AddRange(o.Projectiles);
                    s.Lattices.AddRange(o.Lattices);
                    o.Lattices.Clear();
                    s.WallWorkJ += o.WallWorkJ;
                    s.PeakPressurePa = Math.Max(s.PeakPressurePa, o.PeakPressurePa);
                    s.EventSteps = Math.Max(s.EventSteps, o.EventSteps);
                    s.MinDtS = Math.Min(s.MinDtS, o.MinDtS);
                    s.MaxDtS = Math.Max(s.MaxDtS, o.MaxDtS);
                    s.LastActivityS = Math.Max(s.LastActivityS, o.LastActivityS);
                    s.MergedIds.Add(o.Id);
                    s.MergedIds.AddRange(o.MergedIds);
                    s.Merges.Add((t, s.Id, o.Id, s.Chunks.Count));
                    s.Growth.Add((t, s.Chunks.Count));
                    o.Status = EventFrameStatus.Merged;
                    o.MergedIntoId = s.Id;
                    o.SettledAtS = t;
                    o.Detail = $"merged into frame {s.Id} at t={t:F3} s";
                    _sim.MergeRecordings(s, o, t);
                    merged = true;
                }
        }
    }

    // ------------------------------------------------------------ settle and handoff

    private void Settle(EventFrame f, double tNow)
    {
        // Pieces that broke free keep their bulk momentum as rigid bodies; everything else in the
        // lattice (vibration, dissipation, released bonds) becomes heat in the cells where they are.
        foreach (var p in f.Projectiles) if (p.State == ProjectileState.Contact) Release(f, p);
        var velocity = new Dictionary<(int, int), (double, double)>();
        foreach (var lat in f.Lattices)
        {
            foreach (var g in lat.FreeGroups())
            {
                // Only pieces big enough to be rigid bodies keep their momentum; debris keeps nothing (heat).
                if (g.Count < _sim.Bodies.MinShardCells) continue;
                var (vx, vy, ke) = lat.ExtractBulkMotion(g);
                f.BodyKineticJ += ke;
                foreach (var c in g) velocity[c] = (vx, vy);
            }
            var res = lat.Finish();
            f.BondsBroken += res.BondsBroken;
        }
        f.Lattices.Clear();
        // Frame bounds (cells) from its chunks.
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        foreach (int c in f.Chunks)
        {
            var ch = W.Chunks[c];
            x0 = Math.Min(x0, ch.Cx * World.ChunkSize); y0 = Math.Min(y0, ch.Cy * World.ChunkSize);
            x1 = Math.Max(x1, Math.Min(W.WidthCells, (ch.Cx + 1) * World.ChunkSize) - 1);
            y1 = Math.Max(y1, Math.Min(W.HeightCells, (ch.Cy + 1) * World.ChunkSize) - 1);
        }
        f.X0 = x0; f.Y0 = y0; f.X1 = x1; f.Y1 = y1;
        f.Status = EventFrameStatus.Settled;
        f.SettledAtS = tNow;
        PublishOwnership();
        double assigned = 0;
        var bodies = _sim.DetachShards(x0, y0, x1, y1, f.Id, cells =>
        {
            // Momentum of the lattice pieces over the whole body's mass (cells outside the lattice were at
            // rest): kinetic energy can only drop in that merge, never rise.
            double m = 0, px = 0, py = 0;
            foreach (var c in cells)
            {
                double cm = W.CellMass(W.CellAt(c.X, c.Y).Material);
                m += cm;
                if (!velocity.TryGetValue(c, out var v)) continue;
                px += cm * v.Item1; py += cm * v.Item2;
            }
            if (m <= 0) return (0, 0);
            assigned += 0.5 * (px * px + py * py) / m;
            return (px / m, py / m);
        });
        // Whatever bulk kinetic energy the bodies did not take (an inelastic merge) becomes heat in them.
        double leftover = f.BodyKineticJ - assigned;
        if (leftover > 0 && bodies.Count > 0) _sim.Bodies.AddHeatToBodies(bodies, leftover);
        f.BodiesCreated += bodies.Count;
        foreach (var p in f.Projectiles) if (p.State == ProjectileState.Flying) Land(f, p);
        Gas.EnsureTopology();
        foreach (var v in FindCrackLeaks(x0, y0, x1, y1))
        {
            Gas.Vents.Add(v);
            f.HandedOffVents.Add(v);
        }
        CoarsenOnHandoff(f);
        f.Detail = $"{f.EventSteps} event steps, dt {f.MinDtS:G2}..{f.MaxDtS:G2} s; peak {f.PeakPressurePa:G4} Pa; wall work {f.WallWorkJ:G3} J, to bodies {f.BodyKineticJ:G3} J; {f.HandedOffVents.Count} vent(s) handed off"
            + (f.Refined.Count > 0 ? $"; refined {f.Refined.Count} chunk(s), coarsened {f.ChunksCoarsened} back, {f.KeptFine.Count} kept fine" : "");
    }

    /// <summary>
    /// Handoff (§2.4): chunks this frame refined go back to their rung where every block is
    /// uniform and quiet again; damaged, mixed or moving chunks stay fine (with the reason).
    /// </summary>
    private void CoarsenOnHandoff(EventFrame f)
    {
        foreach (var (c, rung) in f.Refined)
        {
            if (W.Chunks[c].Rung >= rung) continue;
            var res = Resampling.Coarsen(W, c, rung);
            if (res.Done) { f.ChunksCoarsened++; f.ResampleHeatJ += res.HeatJ; }
            else f.KeptFine[c] = res.Reason;
        }
        if (f.ChunksCoarsened > 0) { Gas.EnsureTopology(); _sim.CheckAudit("coarsen on handoff"); }
    }

    /// <summary>
    /// Through-cracks: paths along broken axial bonds (cell faces between two structural cells,
    /// through corners no intact diagonal bond crosses)
    /// from a face wetted by one gas compartment to a face wetted by another. Each path is
    /// handed off as a steady vent of area <see cref="CrackOpeningM"/> × slab depth, from the
    /// higher-pressure side.
    /// </summary>
    public List<VentSource> FindCrackLeaks(int x0, int y0, int x1, int y1)
    {
        var vents = new List<VentSource>();
        int W1 = W.WidthCells + 1;
        // Graph on cell corners; an edge is a cell face whose axial bond is broken between two structural cells.
        var adj = new Dictionary<int, List<int>>();
        void Edge(int a, int b)
        {
            if (!adj.TryGetValue(a, out var la)) adj[a] = la = new();
            if (!adj.TryGetValue(b, out var lb)) adj[b] = lb = new();
            la.Add(b); lb.Add(a);
        }
        // Coarse structure carries no bonds but is intact material: it is joined to everything it touches.
        bool Joined(int x, int y, int dx, int dy) => W.RungAt(x, y) != 1 || W.RungAt(x + dx, y + dy) != 1 || W.Bonded(x, y, dx, dy);
        bool Struct(int x, int y) => W.InBounds(x, y) && W.MaterialAt(x, y) != 0 && (W.CellAt(x, y).Flags & CellFlags.Structural) != 0;
        // A corner is open unless an intact diagonal bond crosses it (the material is still joined there).
        bool Open(int cx, int cy) =>
            !(Struct(cx - 1, cy - 1) && Struct(cx, cy) && Joined(cx - 1, cy - 1, 1, 1)) &&
            !(Struct(cx, cy - 1) && Struct(cx - 1, cy) && Joined(cx, cy - 1, -1, 1));
        for (int y = Math.Max(0, y0); y <= Math.Min(W.HeightCells - 1, y1); y++)
            for (int x = Math.Max(0, x0); x <= Math.Min(W.WidthCells - 1, x1); x++)
            {
                if (!Struct(x, y)) continue;
                if (Struct(x + 1, y) && !Joined(x, y, 1, 0) && Open(x + 1, y) && Open(x + 1, y + 1))
                    Edge(y * W1 + x + 1, (y + 1) * W1 + x + 1);
                if (Struct(x, y + 1) && !Joined(x, y, 0, 1) && Open(x, y + 1) && Open(x + 1, y + 1))
                    Edge((y + 1) * W1 + x, (y + 1) * W1 + x + 1);
            }
        if (adj.Count == 0) return vents;
        // Wetting: a corner touching an empty cell belongs to that cell's gas compartment.
        var seen = new HashSet<int>();
        var found = new HashSet<(int, int)>();
        foreach (int start in adj.Keys)
        {
            if (seen.Contains(start)) continue;
            var comp = new List<int>();
            var st = new Stack<int>();
            st.Push(start); seen.Add(start);
            while (st.Count > 0)
            {
                int k = st.Pop();
                comp.Add(k);
                foreach (int j in adj[k]) if (seen.Add(j)) st.Push(j);
            }
            // Gas compartments wetting this crack network, with one sample cell each.
            var wet = new Dictionary<int, (int X, int Y, int Node)>();
            foreach (int k in comp)
            {
                int cx = k % W1, cy = k / W1;
                for (int dy = -1; dy <= 0; dy++)
                    for (int dx = -1; dx <= 0; dx++)
                    {
                        int x = cx + dx, y = cy + dy;
                        if (!W.InBounds(x, y) || W.MaterialAt(x, y) != 0) continue;
                        int n = Gas.NodeAt(x, y);
                        if (n < 0) continue;
                        int cid = Gas.CompartmentId(n);
                        if (!wet.ContainsKey(cid)) wet[cid] = (x, y, n);
                    }
            }
            if (wet.Count < 2) continue;
            // One vent per pair of compartments, from the higher pressure side.
            var list = new List<(int X, int Y, int Node)>(wet.Values);
            list.Sort((a, b) => Gas.NodePressure(b.Node).CompareTo(Gas.NodePressure(a.Node)));
            var hi = list[0];
            for (int i = 1; i < list.Count; i++)
            {
                var lo = list[i];
                var key = (Gas.CompartmentId(hi.Node), Gas.CompartmentId(lo.Node));
                if (!found.Add(key)) continue;
                bool toSpace = Gas.CompartmentHasOpenEdge(lo.Node);
                vents.Add(new VentSource
                {
                    Name = $"crack@{hi.X},{hi.Y}", X = hi.X, Y = hi.Y,
                    ToOffScene = toSpace, TargetX = lo.X, TargetY = lo.Y,
                    AreaM2 = CrackOpeningM * W.SlabDepthM, DischargeCoefficient = VentDischargeCoefficient,
                });
            }
        }
        return vents;
    }
}
