using System;
using System.Collections.Generic;

namespace SandSim.Core;

/// <summary>
/// One chunk's worth of coarse gas cells (8×8 coarse cells of 8×8 fine cells each). Flat arrays:
/// species masses (kg, [cell * speciesCount + s]) and internal energy (J). Derived pressure,
/// temperature and open volume are refreshed by <see cref="CoarseField.UpdateDerived"/>.
/// </summary>
public sealed class CoarseBlock
{
    public const int CellsPerSide = Chunk.Size / CoarseField.Factor; // 8
    public const int CellCount = CellsPerSide * CellsPerSide;

    public int ChunkX { get; }
    public int ChunkY { get; }
    public double[] SpeciesMass { get; }
    public double[] Energy { get; } = new double[CellCount];
    /// <summary>Open (gas-holding) volume per coarse cell, m³ (unit depth).</summary>
    public double[] Volume { get; } = new double[CellCount];
    public double[] Pressure { get; } = new double[CellCount];
    public double[] Temperature { get; } = new double[CellCount];

    public CoarseBlock(int chunkX, int chunkY, int speciesCount)
    {
        ChunkX = chunkX;
        ChunkY = chunkY;
        SpeciesMass = new double[CellCount * speciesCount];
    }
}

/// <summary>
/// The slow layer's coarse sparse gas field: pressure, temperature and species mix per coarse cell
/// (architecture §3). Blocks exist only where gas has been placed or has flowed. Gas lives in the open
/// (empty) fine cells of a coarse cell; solids and powders take up volume but hold no gas.
/// </summary>
public sealed class CoarseField
{
    /// <summary>Fine cells per coarse cell edge.</summary>
    public const int Factor = 8;

    private readonly World _world;
    private readonly CoarseBlock?[] _blocks;
    private readonly List<CoarseBlock> _allocated = new();

    public SpeciesTable Species { get; }
    public int WidthInCells { get; }
    public int HeightInCells { get; }
    public IReadOnlyList<CoarseBlock> Blocks => _allocated;

    /// <summary>Maximum Gauss–Seidel equalisation sweeps per slow step (pressure equalises far faster
    /// than the slow dt, so the layer relaxes it quasi-statically rather than resolving acoustics).</summary>
    public int MaxSweeps { get; set; } = 64;

    /// <summary>Sweeps stop early once no face moves more than this × <see cref="ReferencePressure"/> worth of
    /// donor pressure (φ·P_donor).</summary>
    public double SweepTolerance { get; set; } = 1e-7;

    /// <summary>Sweeps used by the last <see cref="Step"/>.</summary>
    public int LastSweeps { get; private set; }

    public CoarseField(World world, SpeciesTable species)
    {
        _world = world;
        Species = species;
        WidthInCells = world.WidthInCells / Factor;
        HeightInCells = world.HeightInCells / Factor;
        _blocks = new CoarseBlock?[world.WidthInChunks * world.HeightInChunks];
    }

    /// <summary>Coarse cell edge in metres (rung 0).</summary>
    public double CellSize => _world.BaseCellSize * Factor;

    public bool InBounds(int cx, int cy) => (uint)cx < (uint)WidthInCells && (uint)cy < (uint)HeightInCells;

    public CoarseBlock? BlockAt(int cx, int cy)
        => InBounds(cx, cy) ? _blocks[(cy / CoarseBlock.CellsPerSide) * _world.WidthInChunks + cx / CoarseBlock.CellsPerSide] : null;

    public CoarseBlock GetOrCreateBlockAt(int cx, int cy)
    {
        if (!InBounds(cx, cy)) throw new ArgumentOutOfRangeException(nameof(cx));
        int bx = cx / CoarseBlock.CellsPerSide, by = cy / CoarseBlock.CellsPerSide;
        int slot = by * _world.WidthInChunks + bx;
        var b = _blocks[slot];
        if (b == null)
        {
            b = new CoarseBlock(bx, by, Species.Count);
            _blocks[slot] = b;
            _allocated.Add(b);
            RefreshVolumes(b);
        }
        return b;
    }

    public static int LocalIndex(int cx, int cy)
        => (cy % CoarseBlock.CellsPerSide) * CoarseBlock.CellsPerSide + cx % CoarseBlock.CellsPerSide;

    // ---- Queries -------------------------------------------------------------------------------

    public double SpeciesMassAt(int cx, int cy, int species)
    {
        var b = BlockAt(cx, cy);
        return b == null ? 0 : b.SpeciesMass[LocalIndex(cx, cy) * Species.Count + species];
    }

    public double MassAt(int cx, int cy)
    {
        var b = BlockAt(cx, cy);
        if (b == null) return 0;
        int o = LocalIndex(cx, cy) * Species.Count;
        double m = 0;
        for (int s = 0; s < Species.Count; s++) m += b.SpeciesMass[o + s];
        return m;
    }

    public double EnergyAt(int cx, int cy) { var b = BlockAt(cx, cy); return b == null ? 0 : b.Energy[LocalIndex(cx, cy)]; }
    public double PressureAt(int cx, int cy) { var b = BlockAt(cx, cy); return b == null ? 0 : b.Pressure[LocalIndex(cx, cy)]; }
    public double TemperatureAt(int cx, int cy) { var b = BlockAt(cx, cy); return b == null ? 0 : b.Temperature[LocalIndex(cx, cy)]; }
    public double VolumeAt(int cx, int cy) { var b = BlockAt(cx, cy); return b == null ? OpenVolume(cx, cy) : b.Volume[LocalIndex(cx, cy)]; }

    public double TotalMass()
    {
        double m = 0;
        foreach (var b in _allocated) foreach (double v in b.SpeciesMass) m += v;
        return m;
    }

    public double TotalEnergy()
    {
        double e = 0;
        foreach (var b in _allocated) foreach (double v in b.Energy) e += v;
        return e;
    }

    // ---- Authoring -----------------------------------------------------------------------------

    /// <summary>Adds gas of one species at a temperature to a coarse cell (energy = m·cv·T).</summary>
    public void AddGas(int cx, int cy, int species, double massKg, double temperatureK)
    {
        if (massKg < 0) throw new ArgumentOutOfRangeException(nameof(massKg));
        var b = GetOrCreateBlockAt(cx, cy);
        int i = LocalIndex(cx, cy);
        b.SpeciesMass[i * Species.Count + species] += massKg;
        b.Energy[i] += massKg * Species[species].Cv * temperatureK;
        UpdateDerived(b, i);
    }

    /// <summary>Adds gas of one species carrying exactly <paramref name="energyJ"/> of internal energy
    /// (e.g. a vaporised cell's heat, so no energy is created or lost in the phase change).</summary>
    public void AddGasWithEnergy(int cx, int cy, int species, double massKg, double energyJ)
    {
        if (massKg < 0 || energyJ < 0) throw new ArgumentOutOfRangeException(nameof(massKg));
        var b = GetOrCreateBlockAt(cx, cy);
        int i = LocalIndex(cx, cy);
        b.SpeciesMass[i * Species.Count + species] += massKg;
        b.Energy[i] += energyJ;
        UpdateDerived(b, i);
    }

    /// <summary>Total mass of one species in the field, kg.</summary>
    public double TotalSpeciesMass(int species)
    {
        double m = 0;
        foreach (var b in _allocated)
            for (int i = 0; i < CoarseBlock.CellCount; i++) m += b.SpeciesMass[i * Species.Count + species];
        return m;
    }

    /// <summary>Fills every coarse cell whose open fine cells all lie inside the predicate region
    /// with one species at the given pressure and temperature (ideal gas).</summary>
    public void FillRegion(Func<int, int, bool> fineCellInside, int species, double pressurePa, double temperatureK)
    {
        double rSpecific = SpeciesTable.GasConstant / Species[species].MolarMass;
        for (int cy = 0; cy < HeightInCells; cy++)
        for (int cx = 0; cx < WidthInCells; cx++)
        {
            bool any = false, all = true;
            for (int fy = cy * Factor; fy < (cy + 1) * Factor; fy++)
            for (int fx = cx * Factor; fx < (cx + 1) * Factor; fx++)
            {
                if (!_world.GetCell(fx, fy).IsEmpty) continue;
                if (fineCellInside(fx, fy)) any = true; else all = false;
            }
            if (!any || !all) continue;
            double v = OpenVolume(cx, cy);
            AddGas(cx, cy, species, pressurePa * v / (rSpecific * temperatureK), temperatureK);
        }
    }

    // ---- Geometry ------------------------------------------------------------------------------

    /// <summary>Open volume of a coarse cell from its empty fine cells, m³.</summary>
    public double OpenVolume(int cx, int cy)
    {
        int open = 0;
        for (int fy = cy * Factor; fy < (cy + 1) * Factor; fy++)
        for (int fx = cx * Factor; fx < (cx + 1) * Factor; fx++)
            if (_world.GetCell(fx, fy).IsEmpty) open++;
        double s = _world.BaseCellSize;
        return open * s * s;
    }

    /// <summary>
    /// Fraction (0–1) of the shared face between coarse cell (cx, cy) and its +x (dir 0) or +y (dir 1)
    /// neighbour where both adjacent fine cells are empty. Gas only crosses open fine faces, so a wall
    /// between coarse cells blocks it.
    /// </summary>
    public double FaceOpenFraction(int cx, int cy, int dir)
    {
        int open = 0;
        for (int k = 0; k < Factor; k++)
        {
            int ax, ay, bx, by;
            if (dir == 0) { ax = (cx + 1) * Factor - 1; ay = cy * Factor + k; bx = ax + 1; by = ay; }
            else { ax = cx * Factor + k; ay = (cy + 1) * Factor - 1; bx = ax; by = ay + 1; }
            if (_world.InBounds(bx, by) && _world.GetCell(ax, ay).IsEmpty && _world.GetCell(bx, by).IsEmpty) open++;
        }
        return open / (double)Factor;
    }

    /// <summary>
    /// Coarse cells whose open fine cells form more than one connected region (a wall running through
    /// the cell). Gas in such a cell would bridge the regions, so authored scenes should have none.
    /// </summary>
    public List<(int cx, int cy)> FindSplitCells()
    {
        var result = new List<(int, int)>();
        var seen = new bool[Factor * Factor];
        var stack = new Stack<int>();
        for (int cy = 0; cy < HeightInCells; cy++)
        for (int cx = 0; cx < WidthInCells; cx++)
        {
            Array.Clear(seen);
            int regions = 0;
            for (int start = 0; start < Factor * Factor; start++)
            {
                if (seen[start] || !_world.GetCell(cx * Factor + start % Factor, cy * Factor + start / Factor).IsEmpty) continue;
                regions++;
                stack.Push(start);
                while (stack.Count > 0)
                {
                    int i = stack.Pop();
                    int lx = i % Factor, ly = i / Factor;
                    if (seen[i] || !_world.GetCell(cx * Factor + lx, cy * Factor + ly).IsEmpty) continue;
                    seen[i] = true;
                    if (lx > 0) stack.Push(i - 1);
                    if (lx < Factor - 1) stack.Push(i + 1);
                    if (ly > 0) stack.Push(i - Factor);
                    if (ly < Factor - 1) stack.Push(i + Factor);
                }
            }
            if (regions > 1) result.Add((cx, cy));
        }
        return result;
    }

    internal void RefreshVolumes(CoarseBlock b)
    {
        for (int i = 0; i < CoarseBlock.CellCount; i++)
        {
            int cx = b.ChunkX * CoarseBlock.CellsPerSide + i % CoarseBlock.CellsPerSide;
            int cy = b.ChunkY * CoarseBlock.CellsPerSide + i / CoarseBlock.CellsPerSide;
            b.Volume[i] = OpenVolume(cx, cy);
            UpdateDerived(b, i);
        }
    }

    /// <summary>Recomputes temperature and pressure of one coarse cell from mass, energy and volume.</summary>
    public void UpdateDerived(CoarseBlock b, int i)
    {
        int o = i * Species.Count;
        double heatCap = 0, moles = 0;
        for (int s = 0; s < Species.Count; s++)
        {
            double m = b.SpeciesMass[o + s];
            heatCap += m * Species[s].Cv;
            moles += m / Species[s].MolarMass;
        }
        double t = heatCap > 0 ? b.Energy[i] / heatCap : 0;
        b.Temperature[i] = t;
        b.Pressure[i] = b.Volume[i] > 0 ? moles * SpeciesTable.GasConstant * t / b.Volume[i] : 0;
    }

    // ---- Stepping ------------------------------------------------------------------------------

    private struct Face
    {
        public int Ax, Ay, Bx, By;
        /// <summary>Open fraction of the face (0–1).</summary>
        public double Open;
        /// <summary>True for a face from A to open space beyond the scene edge (B is out of bounds).</summary>
        public bool ToSpace;
    }

    private Face[] _faces = Array.Empty<Face>();
    private int _faceCount, _facesBlockCount = -1;
    private long _geometryVersion = -1;

    /// <summary>
    /// True when the scene's <see cref="World.Edge"/> is <see cref="SceneEdge.OpenToVacuum"/>. Then the edge is open space: gas crossing it leaves the field into an off-scene
    /// reservoir (<see cref="OffSceneMass"/>, <see cref="OffSceneEnergy"/>) that the audit still counts, so
    /// mass is never lost from the books. The energy that gas carries goes with it into the store (it is never re-created). When closed (default)
    /// the scene edge is a wall.
    /// </summary>
    public bool OpenBoundary => _world.Edge == SceneEdge.OpenToVacuum;
    public double OffSceneMass { get; internal set; }
    public double OffSceneEnergy { get; internal set; }

    /// <summary>Steady vent sources (e.g. a residual leak handed off by a settled event).</summary>
    public List<VentSource> Vents { get; } = new();

    /// <summary>Total mass moved by vents so far, kg.</summary>
    public double VentedMass { get; internal set; }

    /// <summary>
    /// Advances the coarse gas by one slow-layer step of length dt:
    /// <list type="number">
    /// <item>Steady vent sources move gas at their orifice rate × dt.</item>
    /// <item>Pressure relaxation toward hydrostatic balance (gravity-aware): each open face moves mass from
    /// the side with excess pressure, carrying the donor's species mix and specific enthalpy (so a vessel
    /// that vents cools, and gas that fills an evacuated space warms, while total energy is only moved).
    /// Faces are swept Gauss–Seidel style up to <see cref="MaxSweeps"/> times; dt does not enter this
    /// quasi-static relaxation because the slow dt is far longer than the acoustic time of a coarse cell.</item>
    /// <item>Convection: where gravity is non-zero and a gas cell is hotter than the one above it (against
    /// gravity), equal fractions of their contents are exchanged at a buoyant rate. No gravity, no exchange.</item>
    /// </list>
    /// Nothing here creates mass or energy.
    /// </summary>
    public void Step(double dt) => Step(dt, null);

    /// <summary>Slow step that leaves faces touching a coarse cell for which <paramref name="skip"/> is true
    /// alone (cells owned by a running event frame; the event solver owns their interior).</summary>
    public void Step(double dt, Func<int, int, bool>? skip)
    {
        // Round 2 (finding a): a vent moves at most 25% of its donor cell per call, which throttled a large
        // breach ~100x at the frame handoff (one 8 cm donor cell vs. a choked flow of kg/s over a 0.1 s slow
        // step). Sub-cycle the vents, with the relaxation sweeps refilling the donor cells in between.
        int sub = 1;
        foreach (var v in Vents)
            if (skip == null || !skip(v.FromX, v.FromY)) sub = Math.Max(sub, (int)Math.Ceiling(VentDemand(v, dt) / 0.25));
        sub = Math.Min(sub, MaxVentSubsteps);
        EnsureFaces();
        int nFaces = _faceCount;
        LastSweeps = 0;
        LastVentSubsteps = sub;
        for (int s = 0; s < sub; s++)
        {
            foreach (var v in Vents)
                if (skip == null || !skip(v.FromX, v.FromY)) ApplyVent(v, dt / sub);
            Relax(nFaces, skip, toSpace: s == sub - 1, s == sub - 1 ? MaxSweeps : VentSubstepSweeps); // edge venting (per sweep, not per dt) once, as before
        }

        for (int k = 0; k < nFaces; k++)
        {
            ref Face f = ref _faces[k];
            if (f.ToSpace || (skip != null && (skip(f.Ax, f.Ay) || skip(f.Bx, f.By)))) continue;
            Convect(in f, dt);
        }
    }

    /// <summary>Largest number of vent sub-cycles per slow step (each followed by the relaxation sweeps).</summary>
    public int MaxVentSubsteps { get; set; } = 32;

    /// <summary>Relaxation sweeps between vent sub-cycles (the last sub-cycle uses <see cref="MaxSweeps"/>).</summary>
    public int VentSubstepSweeps { get; set; } = 8;

    /// <summary>Vent sub-cycles used by the last <see cref="Step(double, Func{int, int, bool}?)"/>.</summary>
    public int LastVentSubsteps { get; private set; }

    /// <summary>Fraction of its donor cell a vent would move in dt at the current state (uncapped).</summary>
    private double VentDemand(VentSource v, double dt)
    {
        var src = BlockAt(v.FromX, v.FromY);
        if (src == null) return 0;
        int si = LocalIndex(v.FromX, v.FromY);
        double m = MassAt(v.FromX, v.FromY);
        if (m <= 0) return 0;
        double rate = v.MassFlowRate(src.Pressure[si], src.Temperature[si], 1 + PvOverE(src, si), m / Math.Max(MolesAt(src, si), 1e-300));
        return rate * dt / m;
    }

    private void Relax(int nFaces, Func<int, int, bool>? skip, bool toSpace, int maxSweeps)
    {
        for (int sweep = 0; sweep < maxSweeps; sweep++)
        {
            LastSweeps++;
            double maxFrac = 0;
            bool forward = (sweep & 1) == 0;
            for (int k = 0; k < nFaces; k++)
            {
                ref Face f = ref _faces[forward ? k : nFaces - 1 - k];
                if (skip != null && (skip(f.Ax, f.Ay) || (!f.ToSpace && skip(f.Bx, f.By)))) continue;
                // Venting to open space never "converges", so only interior faces decide when to stop.
                if (f.ToSpace) { if (toSpace) RelaxToSpace(in f); }
                else maxFrac = Math.Max(maxFrac, RelaxFace(in f));
            }
            if (maxFrac < SweepTolerance) break;
        }
    }

    private void EnsureFaces()
    {
        if (_geometryVersion != _world.GeometryVersion || _facesBlockCount != _allocated.Count)
        {
            foreach (var b in _allocated.ToArray()) RefreshVolumes(b);
            _faceCount = BuildFaces();
            _facesBlockCount = _allocated.Count;
            _geometryVersion = _world.GeometryVersion;
        }
    }

    /// <summary>Faces (a → +x or +y neighbour b) replaced by a vent source: no pressure relaxation across them.</summary>
    public HashSet<(int ax, int ay, int bx, int by)> SealedFaces { get; } = new();

    /// <summary>Seals a face for relaxation (its flow is carried by a vent source instead).</summary>
    public void SealFace(int ax, int ay, int bx, int by)
    {
        if (bx < ax || by < ay) { (ax, bx) = (bx, ax); (ay, by) = (by, ay); }
        SealedFaces.Add((ax, ay, bx, by));
        _geometryVersion = -1; // rebuild the face list
    }

    /// <summary>Re-opens a sealed face (round 2: a refined window merged back).</summary>
    public void UnsealFace(int ax, int ay, int bx, int by)
    {
        if (bx < ax || by < ay) { (ax, bx) = (bx, ax); (ay, by) = (by, ay); }
        if (SealedFaces.Remove((ax, ay, bx, by))) _geometryVersion = -1;
    }

    /// <summary>
    /// Event-solver gas step (§4: gas in a frame is still the coarse field, sub-cycled in time): explicit
    /// staggered acoustics on faces with both cells in the frame. Each face carries a flow velocity u (A → B):
    /// u += −dt·(P_B − P_A)/(ρ̄·dx), damped with time constant <paramref name="dampingTime"/>; mass then moves
    /// upwind (ρ_donor·u·open·dx·dt, capped at 20% of the donor per face) carrying the donor's species mix and
    /// specific enthalpy. The face flow's kinetic energy is stored per face (<see cref="FlowKineticEnergy"/>,
    /// audited) and every change in it is taken from / returned to the two cells' internal energy, and damping
    /// returns it as heat, so total energy is only moved. Faces to unclaimed cells are closed (the slow layer is
    /// the boundary condition there); frame cells on an open scene edge vent at the free-expansion rate.
    /// Call with dt ≤ ~0.5 · cell / sound speed.
    /// </summary>
    public void EventStep(Func<int, int, bool> inFrame, double dt, double dampingTime = 0.01)
    {
        EnsureFaces();
        double dx = CellSize;
        double decay = Math.Exp(-dt / dampingTime);
        var plan = new List<(int face, double phi, bool aDonor)>();
        for (int k = 0; k < _faceCount; k++)
        {
            ref Face f = ref _faces[k];
            if (!inFrame(f.Ax, f.Ay) || (!f.ToSpace && !inFrame(f.Bx, f.By))) continue;
            if (f.ToSpace)
            {
                var src = BlockAt(f.Ax, f.Ay);
                if (src == null) continue;
                int si = LocalIndex(f.Ax, f.Ay);
                if (src.Pressure[si] <= 0) continue;
                double gamma = 1 + PvOverE(src, si);
                plan.Add((k, 0.2 * Courant(src, si, f.Ax, f.Ay, dt) * Math.Min(f.Open / gamma, 0.5 / gamma), true));
                continue;
            }
            var ba = BlockAt(f.Ax, f.Ay);
            var bb = BlockAt(f.Bx, f.By);
            int ia = LocalIndex(f.Ax, f.Ay), ib = LocalIndex(f.Bx, f.By);
            double ma = ba == null ? 0 : MassAt(f.Ax, f.Ay), mb = bb == null ? 0 : MassAt(f.Bx, f.By);
            if (ma <= 0 && mb <= 0) continue;
            double va = VolumeAt(f.Ax, f.Ay), vb = VolumeAt(f.Bx, f.By);
            if (va <= 0 || vb <= 0) continue;
            double rhoA = ma / va, rhoB = mb / vb, rho = 0.5 * (rhoA + rhoB);
            double pa = ba == null ? 0 : ba.Pressure[ia], pb = bb == null ? 0 : bb.Pressure[ib];
            double area = f.Open * dx;
            double mFace = rho * area * dx;
            var key = (f.Ax, f.Ay, f.Bx, f.By);
            _faceFlow.TryGetValue(key, out var flow);
            double u = flow.Ke > 0 && mFace > 0 ? Math.Sign(flow.U) * Math.Sqrt(2 * flow.Ke / mFace) : 0;
            double uNew = (u - dt * (pb - pa) / (rho * dx)) * decay;
            // Cap by Courant number and by the donor's share (20% per face per step).
            double donorRho = uNew >= 0 ? rhoA : rhoB, donorM = uNew >= 0 ? ma : mb;
            if (donorM <= 0) uNew = 0;
            double uMax = Math.Min(0.5 * dx / dt, donorM > 0 ? 0.2 * donorM / (donorRho * area * dt) : 0);
            uNew = Math.Clamp(uNew, -uMax, uMax);
            double keNew = 0.5 * mFace * uNew * uNew;
            double dKe = keNew - flow.Ke;
            // Kinetic energy comes from (or returns to) the two cells' internal energy, half each.
            double ea = ba == null ? 0 : ba.Energy[ia], eb = bb == null ? 0 : bb.Energy[ib];
            if (dKe > 0)
            {
                double avail = 0.25 * (ea + eb);
                if (dKe > avail) { keNew = flow.Ke + avail; uNew = Math.Sign(uNew) * Math.Sqrt(2 * keNew / Math.Max(mFace, 1e-300)); dKe = avail; }
                double fa = ea + eb > 0 ? ea / (ea + eb) : 0.5;
                if (ba != null) { ba.Energy[ia] -= dKe * fa; UpdateDerived(ba, ia); }
                if (bb != null) { bb.Energy[ib] -= dKe * (1 - fa); UpdateDerived(bb, ib); }
            }
            else if (dKe < 0)
            {
                // Returned (deceleration or damping) as heat, shared by mass so a near-empty cell is not
                // handed a large energy (which would give it an absurd temperature and sound speed).
                double fa = ma / (ma + mb);
                if (ba != null && ma > 0) { ba.Energy[ia] -= dKe * fa; UpdateDerived(ba, ia); }
                if (bb != null && mb > 0) { bb.Energy[ib] -= dKe * (1 - fa); UpdateDerived(bb, ib); }
            }
            FlowKineticEnergy += keNew - flow.Ke;
            _faceFlow[key] = (uNew, keNew);
            if (uNew != 0 && donorM > 0)
                plan.Add((k, Math.Abs(uNew) * donorRho * area * dt / donorM, uNew > 0));
        }
        foreach (var (k, phi, aDonor) in plan)
        {
            ref Face f = ref _faces[k];
            if (!(phi > 0)) continue;
            if (f.ToSpace)
            {
                var src = BlockAt(f.Ax, f.Ay)!;
                int si = LocalIndex(f.Ax, f.Ay);
                Transfer(src, si, null, 0, phi, 1 + PvOverE(src, si));
                continue;
            }
            var s = aDonor ? BlockAt(f.Ax, f.Ay) : BlockAt(f.Bx, f.By);
            if (s == null) continue;
            int i = aDonor ? LocalIndex(f.Ax, f.Ay) : LocalIndex(f.Bx, f.By);
            var dst = aDonor ? GetOrCreateBlockAt(f.Bx, f.By) : GetOrCreateBlockAt(f.Ax, f.Ay);
            int di = aDonor ? LocalIndex(f.Bx, f.By) : LocalIndex(f.Ax, f.Ay);
            Transfer(s, i, dst, di, phi, 1 + PvOverE(s, i));
        }
    }

    private readonly Dictionary<(int, int, int, int), (double U, double Ke)> _faceFlow = new();

    /// <summary>Kinetic energy held in event-step face flows, J (counted by the audit).</summary>
    public double FlowKineticEnergy { get; private set; }

    /// <summary>Returns all face-flow kinetic energy to the adjacent cells as heat (event handoff: the slow
    /// layer is quasi-static and carries no flow).</summary>
    public void ThermaliseFlows()
    {
        foreach (var ((ax, ay, bx, by), flow) in _faceFlow)
        {
            if (flow.Ke <= 0) continue;
            var ba = BlockAt(ax, ay); var bb = BlockAt(bx, by);
            double ma = ba == null ? 0 : MassAt(ax, ay), mb = bb == null ? 0 : MassAt(bx, by);
            double fa = ma + mb > 0 ? ma / (ma + mb) : 1;
            ba ??= GetOrCreateBlockAt(ax, ay);
            ba.Energy[LocalIndex(ax, ay)] += flow.Ke * fa; UpdateDerived(ba, LocalIndex(ax, ay));
            if (fa < 1) { bb!.Energy[LocalIndex(bx, by)] += flow.Ke * (1 - fa); UpdateDerived(bb, LocalIndex(bx, by)); }
        }
        _faceFlow.Clear();
        FlowKineticEnergy = 0;
    }

    /// <summary>Local Courant number of a donor cell, min(1, c·dt / cell): how far its signal travels this step.</summary>
    private double Courant(CoarseBlock b, int i, int cx, int cy, double dt)
    {
        double m = MassAt(cx, cy);
        if (m <= 0 || b.Pressure[i] <= 0) return 0;
        double c = Math.Sqrt((1 + PvOverE(b, i)) * b.Pressure[i] * b.Volume[i] / m);
        return Math.Min(1, c * dt / CellSize);
    }

    /// <summary>Fastest sound speed √(γP/ρ) among gas cells in the frame, m/s (0 if none).</summary>
    public double MaxSoundSpeed(Func<int, int, bool> inFrame)
    {
        double c = 0;
        foreach (var b in _allocated)
        {
            int x0 = b.ChunkX * CoarseBlock.CellsPerSide, y0 = b.ChunkY * CoarseBlock.CellsPerSide;
            for (int i = 0; i < CoarseBlock.CellCount; i++)
            {
                int cx = x0 + (i % CoarseBlock.CellsPerSide), cy = y0 + i / CoarseBlock.CellsPerSide;
                if (b.Pressure[i] <= 0 || !inFrame(cx, cy)) continue;
                double m = MassAt(cx, cy);
                if (m <= 0) continue;
                double gamma = 1 + PvOverE(b, i);
                c = Math.Max(c, Math.Sqrt(gamma * b.Pressure[i] * b.Volume[i] / m));
            }
        }
        return c;
    }

    /// <summary>Adds internal energy (heat) to a gas cell, J. Creates a block if needed (no gas: no effect on
    /// pressure, so callers should target cells with gas).</summary>
    public void AddEnergy(int cx, int cy, double joules)
    {
        var b = GetOrCreateBlockAt(cx, cy);
        int i = LocalIndex(cx, cy);
        b.Energy[i] += joules;
        UpdateDerived(b, i);
    }

    /// <summary>Collects open faces touching any allocated block.</summary>
    private int BuildFaces()
    {
        int n = 0;
        void Push(Face f)
        {
            if (n == _faces.Length) Array.Resize(ref _faces, Math.Max(64, n * 2));
            _faces[n++] = f;
        }
        void Add(int ax, int ay, int dir)
        {
            int bx = dir == 0 ? ax + 1 : ax, by = dir == 0 ? ay : ay + 1;
            if (!InBounds(ax, ay) || !InBounds(bx, by)) return;
            if (SealedFaces.Count > 0 && SealedFaces.Contains((ax, ay, bx, by))) return;
            double open = FaceOpenFraction(ax, ay, dir);
            if (open > 0) Push(new Face { Ax = ax, Ay = ay, Bx = bx, By = by, Open = open });
        }
        void AddSpace(int ax, int ay, int sx, int sy)
        {
            // Fraction of A's fine cells along that scene edge that are empty.
            int open = 0;
            for (int k = 0; k < Factor; k++)
            {
                int fx = sx != 0 ? (sx > 0 ? (ax + 1) * Factor - 1 : ax * Factor) : ax * Factor + k;
                int fy = sy != 0 ? (sy > 0 ? (ay + 1) * Factor - 1 : ay * Factor) : ay * Factor + k;
                if (_world.GetCell(fx, fy).IsEmpty) open++;
            }
            if (open > 0) Push(new Face { Ax = ax, Ay = ay, Bx = ax + sx, By = ay + sy, Open = open / (double)Factor, ToSpace = true });
        }
        foreach (var b in _allocated.ToArray())
        {
            int x0 = b.ChunkX * CoarseBlock.CellsPerSide, y0 = b.ChunkY * CoarseBlock.CellsPerSide;
            for (int ly = 0; ly < CoarseBlock.CellsPerSide; ly++)
            for (int lx = 0; lx < CoarseBlock.CellsPerSide; lx++)
            {
                int cx = x0 + lx, cy = y0 + ly;
                Add(cx, cy, 0);
                Add(cx, cy, 1);
                if (lx == 0 && BlockAt(cx - 1, cy) == null) Add(cx - 1, cy, 0);
                if (ly == 0 && BlockAt(cx, cy - 1) == null) Add(cx, cy - 1, 1);
                if (OpenBoundary)
                {
                    if (cx == 0) AddSpace(cx, cy, -1, 0);
                    if (cy == 0) AddSpace(cx, cy, 0, -1);
                    if (cx == WidthInCells - 1) AddSpace(cx, cy, 1, 0);
                    if (cy == HeightInCells - 1) AddSpace(cx, cy, 0, 1);
                }
            }
        }
        return n;
    }

    /// <summary>k = P·V / E for a cell's mix (= γ − 1 for a single ideal gas). 0 if empty.</summary>
    private double PvOverE(CoarseBlock b, int i)
    {
        int o = i * Species.Count;
        double heatCap = 0, moles = 0;
        for (int sp = 0; sp < Species.Count; sp++)
        {
            double m = b.SpeciesMass[o + sp];
            heatCap += m * Species[sp].Cv;
            moles += m / Species[sp].MolarMass;
        }
        return heatCap > 0 ? moles * SpeciesTable.GasConstant / heatCap : 0;
    }

    /// <summary>Moves fraction φ of the donor's mass, and fraction φ·(1 + k) of its energy (specific
    /// enthalpy), from cell (si of src) to cell (di of dst), or off-scene when dst is null.</summary>
    private void Transfer(CoarseBlock src, int si, CoarseBlock? dst, int di, double phi, double enthalpyFactor)
    {
        int n = Species.Count;
        for (int sp = 0; sp < n; sp++)
        {
            double dm = src.SpeciesMass[si * n + sp] * phi;
            src.SpeciesMass[si * n + sp] -= dm;
            if (dst != null) dst.SpeciesMass[di * n + sp] += dm; else OffSceneMass += dm;
        }
        double de = src.Energy[si] * phi * enthalpyFactor;
        src.Energy[si] -= de;
        if (dst != null) dst.Energy[di] += de; else OffSceneEnergy += de;
        UpdateDerived(src, si);
        if (dst != null) UpdateDerived(dst, di);
    }

    /// <summary>Moves mass across one face toward hydrostatic balance. Returns φ·P_donor / P_ref.</summary>
    private double RelaxFace(in Face f)
    {
        if (!FacePhi(in f, out bool aDonor, out double phi)) return 0;
        var src = aDonor ? BlockAt(f.Ax, f.Ay)! : BlockAt(f.Bx, f.By)!;
        int si = aDonor ? LocalIndex(f.Ax, f.Ay) : LocalIndex(f.Bx, f.By);
        double pd = src.Pressure[si];
        double gamma = 1 + PvOverE(src, si);
        var dst = aDonor ? GetOrCreateBlockAt(f.Bx, f.By) : GetOrCreateBlockAt(f.Ax, f.Ay);
        int di = aDonor ? LocalIndex(f.Bx, f.By) : LocalIndex(f.Ax, f.Ay);
        Transfer(src, si, dst, di, phi, gamma);
        return phi * pd / ReferencePressure;
    }

    /// <summary>The fraction of the donor's contents that would balance face f (no state change).</summary>
    private bool FacePhi(in Face f, out bool aDonor, out double phi)
    {
        aDonor = false; phi = 0;
        var ba = BlockAt(f.Ax, f.Ay);
        var bb = BlockAt(f.Bx, f.By);
        int ia = LocalIndex(f.Ax, f.Ay), ib = LocalIndex(f.Bx, f.By);
        double pa = ba == null ? 0 : ba.Pressure[ia], pb = bb == null ? 0 : bb.Pressure[ib];
        // Hydrostatic offset: in balance P_b = P_a + ρ̄ g·(r_b − r_a).
        double hydro = 0;
        if (_world.Gravity.Kind != GravityKind.None && pa > 0 && pb > 0)
        {
            double cs = CellSize;
            double mx = (f.Ax + f.Bx + 1) * 0.5 * cs, my = (f.Ay + f.By + 1) * 0.5 * cs;
            var g = _world.Gravity.Sample(mx, my);
            double gd = g.X * (f.Bx - f.Ax) * cs + g.Y * (f.By - f.Ay) * cs;
            double rho = 0.5 * (MassAt(f.Ax, f.Ay) / ba!.Volume[ia] + MassAt(f.Bx, f.By) / bb!.Volume[ib]);
            hydro = rho * gd;
        }
        double drive = pa + hydro - pb; // > 0: a pushes into b
        if (drive == 0) return false;
        aDonor = drive > 0;
        var src = aDonor ? ba : bb;
        if (src == null) return false;
        int si = aDonor ? ia : ib;
        double pd = src.Pressure[si];
        double vd = src.Volume[si];
        double vr = aDonor ? VolumeAt(f.Bx, f.By) : VolumeAt(f.Ax, f.Ay);
        if (pd <= 0 || vd <= 0 || vr <= 0) return false;
        double gamma = 1 + PvOverE(src, si);
        // Donor pressure scales by (1 − γφ), receiver gains γφ·Pd·Vd/Vr, so balance needs
        // φ = |drive| / (γ Pd (1 + Vd/Vr)); capped so at most half the donor's energy moves.
        phi = f.Open * Math.Abs(drive) / (gamma * pd * (1 + vd / vr));
        phi = Math.Min(phi, 0.5 / gamma);
        return phi > 0;
    }

    /// <summary>Pressure scale for the sweep convergence test (1 atm): sweeps stop when no face moves more
    /// than <see cref="SweepTolerance"/> × this in pressure terms (≈ 0.01 Pa by default).</summary>
    public const double ReferencePressure = 101_325.0;

    /// <summary>Vents a scene-edge cell into open space (zero pressure, unbounded volume).</summary>
    private double RelaxToSpace(in Face f)
    {
        var src = BlockAt(f.Ax, f.Ay);
        if (src == null) return 0;
        int si = LocalIndex(f.Ax, f.Ay);
        if (src.Pressure[si] <= 0) return 0;
        double gamma = 1 + PvOverE(src, si);
        double phi = Math.Min(f.Open / gamma, 0.5 / gamma);
        Transfer(src, si, null, 0, phi, gamma);
        return phi;
    }

    /// <summary>Buoyant exchange between two gas cells when the one further along gravity is hotter.</summary>
    private void Convect(in Face f, double dt)
    {
        if (_world.Gravity.Kind == GravityKind.None) return;
        var ba = BlockAt(f.Ax, f.Ay);
        var bb = BlockAt(f.Bx, f.By);
        if (ba == null || bb == null) return;
        int ia = LocalIndex(f.Ax, f.Ay), ib = LocalIndex(f.Bx, f.By);
        double ta = ba.Temperature[ia], tb = bb.Temperature[ib];
        if (ta <= 0 || tb <= 0) return;
        double cs = CellSize;
        var g = _world.Gravity.Sample((f.Ax + f.Bx + 1) * 0.5 * cs, (f.Ay + f.By + 1) * 0.5 * cs);
        double gd = g.X * (f.Bx - f.Ax) + g.Y * (f.By - f.Ay); // > 0: b is "below" a
        if (gd == 0) return;
        double tLow = gd > 0 ? tb : ta, tHigh = gd > 0 ? ta : tb;
        if (tLow <= tHigh) return; // stable stratification
        // Buoyant turnover rate ~ sqrt(|g|·(ΔT/T) / L), per face, capped.
        double rate = Math.Sqrt(Math.Abs(gd) * (tLow - tHigh) / tHigh / cs);
        double beta = Math.Min(0.25, f.Open * rate * dt);
        if (!(beta > 0)) return;
        // Swap equal volumes (β of the smaller cell's volume): at equal pressure the energy densities match,
        // so the swap carries heat upward without disturbing the pressure balance.
        double va = ba.Volume[ia], vb = bb.Volume[ib];
        if (va <= 0 || vb <= 0) return;
        double dv = beta * Math.Min(va, vb);
        double fa = dv / va, fb = dv / vb;
        int n = Species.Count;
        for (int sp = 0; sp < n; sp++)
        {
            double ma = ba.SpeciesMass[ia * n + sp] * fa, mb = bb.SpeciesMass[ib * n + sp] * fb;
            ba.SpeciesMass[ia * n + sp] += mb - ma;
            bb.SpeciesMass[ib * n + sp] += ma - mb;
        }
        double ea = ba.Energy[ia] * fa, eb = bb.Energy[ib] * fb;
        ba.Energy[ia] += eb - ea;
        bb.Energy[ib] += ea - eb;
        UpdateDerived(ba, ia);
        UpdateDerived(bb, ib);
    }

    /// <summary>Moves gas through a vent at its choked-orifice rate for dt (bounded by half the source mass).</summary>
    private void ApplyVent(VentSource v, double dt)
    {
        var src = BlockAt(v.FromX, v.FromY);
        if (src == null) return;
        int si = LocalIndex(v.FromX, v.FromY);
        double m = MassAt(v.FromX, v.FromY);
        if (m <= 0) return;
        double rate = v.MassFlowRate(src.Pressure[si], src.Temperature[si], 1 + PvOverE(src, si), m / Math.Max(MolesAt(src, si), 1e-300));
        double phi = Math.Min(rate * dt / m, 0.25);
        if (!(phi > 0)) return;
        double gamma = 1 + PvOverE(src, si);
        CoarseBlock? dst = null;
        int di = 0;
        if (InBounds(v.ToX, v.ToY)) { dst = GetOrCreateBlockAt(v.ToX, v.ToY); di = LocalIndex(v.ToX, v.ToY); }
        else if (!OpenBoundary) return; // nowhere to go
        VentedMass += m * phi;
        Transfer(src, si, dst, di, phi, gamma);
    }

    private double MolesAt(CoarseBlock b, int i)
    {
        double moles = 0;
        for (int sp = 0; sp < Species.Count; sp++) moles += b.SpeciesMass[i * Species.Count + sp] / Species[sp].MolarMass;
        return moles;
    }
}

/// <summary>
/// A steady vent: gas flows from one coarse cell to another (or off-scene through an open boundary) through
/// an orifice of effective width <see cref="OrificeWidth"/> (m, per metre of depth in 2D), at the
/// isentropic orifice rate (choked when the pressure ratio is high enough). Used for small leaks handed to
/// the slow layer (architecture §3, §5).
/// </summary>
public sealed class VentSource
{
    public int FromX { get; }
    public int FromY { get; }
    public int ToX { get; }
    public int ToY { get; }
    /// <summary>Effective orifice width, m (area per metre of depth).</summary>
    public double OrificeWidth { get; }
    public double DischargeCoefficient { get; }
    /// <summary>Downstream pressure assumed for the rate, Pa (0 = vacuum).</summary>
    public double BackPressure { get; set; }

    public VentSource(int fromX, int fromY, int toX, int toY, double orificeWidth, double dischargeCoefficient = 0.62)
    {
        FromX = fromX; FromY = fromY; ToX = toX; ToY = toY;
        OrificeWidth = orificeWidth;
        DischargeCoefficient = dischargeCoefficient;
    }

    /// <summary>Mass flow, kg/s, for upstream stagnation pressure p (Pa), temperature t (K), ratio of specific
    /// heats gamma and molar mass molarMass (kg/mol).</summary>
    public double MassFlowRate(double p, double t, double gamma, double molarMass)
    {
        if (p <= BackPressure || t <= 0) return 0;
        double r = SpeciesTable.GasConstant / molarMass;
        double critical = Math.Pow(2 / (gamma + 1), gamma / (gamma - 1));
        double ratio = BackPressure / p;
        double a = DischargeCoefficient * OrificeWidth;
        if (ratio <= critical)
            return a * p * Math.Sqrt(gamma / (r * t)) * Math.Pow(2 / (gamma + 1), (gamma + 1) / (2 * (gamma - 1)));
        return a * p * Math.Sqrt(2 * gamma / ((gamma - 1) * r * t) * (Math.Pow(ratio, 2 / gamma) - Math.Pow(ratio, (gamma + 1) / gamma)));
    }
}
