using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>
/// A steady vent (§3, §5): a leak smaller than a cell, represented by an opening area and a
/// discharge coefficient between the gas node at (X, Y) and either the off-scene vacuum or
/// the node at (TargetX, TargetY). Flow follows <see cref="GasField.OrificeFlux"/>.
/// </summary>
public sealed class VentSource
{
    public string Name { get; set; } = "vent";
    /// <summary>Base cell inside the vented volume.</summary>
    public int X { get; set; }
    public int Y { get; set; }
    /// <summary>True: vent to the off-scene vacuum (space). False: into the node at (TargetX, TargetY).</summary>
    public bool ToOffScene { get; set; } = true;
    public int TargetX { get; set; }
    public int TargetY { get; set; }
    /// <summary>Effective opening area, m^2 (may be far smaller than a cell face).</summary>
    public double AreaM2 { get; set; }
    public double DischargeCoefficient { get; set; } = 0.6;
    /// <summary>Cumulative mass through the vent (positive = out of (X, Y)), kg.</summary>
    public double MassVentedKg { get; set; }
    /// <summary>Rate in the last gas sub-step, kg/s.</summary>
    public double LastRateKgS { get; set; }
}

/// <summary>
/// The slow layer's coarse gas field (§3). Gas is never a fine-cell material.
///
/// The scene is cut into blocks of <see cref="BlockSize"/>² base cells. Inside each
/// block, every 4-connected region of open (empty) fine cells is one coarse
/// <b>node</b>, so a node never straddles a wall and gas cannot leak through a
/// hull of any thickness. Each node holds a mass per gas species and an internal
/// energy (ideal gas): T = U / Σ m·cv, p = Σ m·R_s · T / V.
///
/// Nodes in neighbouring blocks that share open fine-cell faces are joined by a
/// face. Gas flows across a face, from high to low "effective" pressure
/// (p_a − p_b − ρ̄·(φ_b − φ_a), i.e. corrected for hydrostatics so gravity
/// stratifies the gas and density differences drive convection), at an orifice
/// rate A·min(√(2ρΔp), ρc) (Bernoulli, choked at large Δp), with a limiter
/// that never overshoots equalisation. Moved mass carries its share of internal energy, and its
/// change in gravitational potential is paid from / added to internal energy,
/// so U + Σm·φ is conserved exactly. Free expansion into vacuum therefore
/// keeps T (Joule expansion of an ideal gas).
///
/// Nodes are rebuilt when the solid layout changes (CA motion, paint); gas is
/// remapped by overlapping fine cells, conserving mass and energy.
/// </summary>
public sealed class GasField
{
    /// <summary>Gas with pressure below this is treated as vacuum (no gas faces, radiation allowed), Pa.</summary>
    public const double VacuumPressurePa = 1.0;
    /// <summary>Ratio of specific heats used for the sound speed (flux scale only).</summary>
    public const double Gamma = 1.4;
    /// <summary>
    /// When no face has an effective pressure difference above this (Pa), the field is
    /// at rest and the remaining sub-steps of a slow step are skipped.
    /// </summary>
    public double RestPressurePa { get; set; } = 0.01;
    /// <summary>Open regions smaller than this (cells) are merged into a face-connected neighbour node.</summary>
    public int MinNodeCells { get; set; } = 16;

    private readonly World _w;
    private readonly GasSpecies[] _species;
    private readonly int _s;
    private readonly double[] _cv;
    private readonly double[] _rs;
    private long _builtLayout = -1;

    // Per base cell (y * Width + x): node id, -1 if not open.
    private int[] _nodeOfCell;

    // Nodes.
    private int _n;
    private double[] _vol = Array.Empty<double>();
    private double[] _cx = Array.Empty<double>();
    private double[] _cy = Array.Empty<double>();
    private double[] _phi = Array.Empty<double>();
    private int[] _cells = Array.Empty<int>();
    private int[] _block = Array.Empty<int>();
    private double[] _mass = Array.Empty<double>();   // _n * _s
    private double[] _mtot = Array.Empty<double>();
    private double[] _u = Array.Empty<double>();
    private double[] _rm = Array.Empty<double>();     // Σ m R_s
    private double[] _cm = Array.Empty<double>();     // Σ m cv
    private int[] _degree = Array.Empty<int>();
    private double[] _speed = Array.Empty<double>();  // diagnostic: mean flow speed through the node, m/s

    // Faces between nodes.
    private int _f;
    private int[] _fa = Array.Empty<int>();
    private int[] _fb = Array.Empty<int>();
    private double[] _farea = Array.Empty<double>();
    private double[] _fflow = Array.Empty<double>();  // mass moved a->b during the current slow step, kg
    // Faces to the off-scene vacuum (open edge).
    private int _e;
    private int[] _en = Array.Empty<int>();
    private double[] _earea = Array.Empty<double>();

    public GasField(World w, int blockSize = 8)
    {
        if (blockSize < 1 || blockSize > World.ChunkSize || (World.ChunkSize % blockSize) != 0)
            throw new ArgumentOutOfRangeException(nameof(blockSize), "Block size must divide the chunk size.");
        _w = w;
        BlockSize = blockSize;
        _species = w.Materials.Species;
        _s = _species.Length;
        _cv = new double[_s];
        _rs = new double[_s];
        for (int i = 0; i < _s; i++)
        {
            _cv[i] = _species[i].CvJKgK;
            _rs[i] = _species[i].SpecificR;
        }
        BlocksX = (w.WidthCells + blockSize - 1) / blockSize;
        BlocksY = (w.HeightCells + blockSize - 1) / blockSize;
        _nodeOfCell = new int[w.WidthCells * w.HeightCells];
        Rebuild();
    }

    public int BlockSize { get; }
    public int BlocksX { get; }
    public int BlocksY { get; }
    public int NodeCount => _n;
    public int FaceCount => _f;
    public int SpeciesCount => _s;
    public GasSpecies[] Species => _species;

    /// <summary>Gas sub-steps taken in the last <see cref="Step"/>.</summary>
    public int LastSubSteps { get; private set; }
    public double LastMinDt { get; private set; }
    /// <summary>Gas that could not be remapped because its whole region filled with solid (kept in the audit).</summary>
    public double TrappedMassKg { get; private set; }
    public double TrappedEnergyJ { get; private set; }

    // ------------------------------------------------------------ queries

    public int NodeAt(int x, int y) => _w.InBounds(x, y) ? _nodeOfCell[y * _w.WidthCells + x] : -1;
    public double NodeVolume(int n) => _vol[n];
    public double NodeMass(int n) => _mtot[n];
    public double NodeMass(int n, int species) => _mass[n * _s + species];
    public double NodeEnergy(int n) => _u[n];
    public double NodeTemperature(int n) => _cm[n] > 0 ? _u[n] / _cm[n] : 0;
    public double NodePressure(int n) => _vol[n] > 0 && _cm[n] > 0 ? _rm[n] * _u[n] / _cm[n] / _vol[n] : 0;
    public double NodeDensity(int n) => _vol[n] > 0 ? _mtot[n] / _vol[n] : 0;
    public double NodeFlowSpeed(int n) => _speed[n];
    public (double X, double Y) NodeCentroid(int n) => (_cx[n], _cy[n]);
    public double NodeSpecificHeat(int n) => _cm[n]; // J/K of the whole node
    public bool IsVacuum(int n) => n < 0 || NodePressure(n) < VacuumPressurePa;

    public double PressureAt(int x, int y) { int n = NodeAt(x, y); return n < 0 ? 0 : NodePressure(n); }
    public double TemperatureAt(int x, int y) { int n = NodeAt(x, y); return n < 0 || _mtot[n] <= 0 ? double.NaN : NodeTemperature(n); }

    /// <summary>Total gas mass on the scene (excluding the off-scene store), kg.</summary>
    public double TotalMass()
    {
        double m = TrappedMassKg;
        for (int i = 0; i < _n; i++) m += _mtot[i];
        return m;
    }

    /// <summary>Total gas energy: internal + gravitational potential (+ trapped), J.</summary>
    public double TotalEnergy()
    {
        double e = TrappedEnergyJ;
        for (int i = 0; i < _n; i++) e += _u[i] + _mtot[i] * _phi[i];
        return e;
    }

    public double TotalSpeciesMass(int species)
    {
        double m = 0;
        for (int i = 0; i < _n; i++) m += _mass[i * _s + species];
        return m;
    }

    // ------------------------------------------------------------ authoring / sources

    /// <summary>
    /// Fill open cells inside a world rectangle with a species at a pressure and temperature
    /// (scene setup). Returns the mass added.
    /// </summary>
    public double Fill(int species, double xm, double ym, double wm, double hm, double pressurePa, double temperatureK)
    {
        EnsureTopology();
        double cs = _w.BaseCellSizeM, cellVol = cs * cs * _w.SlabDepthM;
        double rho = pressurePa / (_rs[species] * temperatureK);
        double added = 0;
        for (int y = 0; y < _w.HeightCells; y++)
        {
            for (int x = 0; x < _w.WidthCells; x++)
            {
                int n = _nodeOfCell[y * _w.WidthCells + x];
                if (n < 0) continue;
                var (cx, cy) = _w.CellCentre(x, y);
                if (cx < xm || cx >= xm + wm || cy < ym || cy >= ym + hm) continue;
                double m = rho * cellVol;
                AddToNode(n, species, m, m * _cv[species] * temperatureK);
                added += m;
            }
        }
        return added;
    }

    /// <summary>Add gas mass (with its internal energy, J) to a node. The caller books it.</summary>
    public void AddToNode(int n, int species, double mass, double internalEnergyJ)
    {
        _mass[n * _s + species] += mass;
        _mtot[n] += mass;
        _u[n] += internalEnergyJ;
        _rm[n] += mass * _rs[species];
        _cm[n] += mass * _cv[species];
    }

    /// <summary>Add heat (J, may be negative but not below zero internal energy) to a node.</summary>
    public void AddHeat(int n, double joules)
    {
        _u[n] = Math.Max(0, _u[n] + joules);
    }

    /// <summary>Gravitational potential at a node's centroid, J/kg.</summary>
    public double NodePotential(int n) => _phi[n];

    /// <summary>Remove all gas from the nodes covering the given cells (brush "vacuum"). Returns (mass, energy incl. PE) removed.</summary>
    public (double Mass, double Energy) RemoveAt(int x, int y)
    {
        int n = NodeAt(x, y);
        if (n < 0 || _mtot[n] <= 0) return (0, 0);
        // Remove the fraction of the node this one cell represents.
        double frac = 1.0 / _cells[n];
        double dm = _mtot[n] * frac, de = _u[n] * frac + dm * _phi[n];
        Scale(n, 1 - frac);
        return (dm, de);
    }

    private void Scale(int n, double k)
    {
        for (int s = 0; s < _s; s++) _mass[n * _s + s] *= k;
        _mtot[n] *= k; _u[n] *= k; _rm[n] *= k; _cm[n] *= k;
    }

    // ------------------------------------------------------------ topology

    /// <summary>Rebuild nodes if the solid layout changed since the last build.</summary>
    // ------------------------------------------------------------ event frames (4a)

    /// <summary>
    /// Nodes owned by running event frames (indexed by node; null = none). The slow layer skips
    /// faces, open edges, vents and convection that touch an owned node; the event solver steps
    /// exactly those faces (the slow-layer node on the other side of a boundary face is the
    /// boundary condition, and the flux across it is conservative).
    /// </summary>
    public bool[]? FrameMask { get; private set; }
    private bool[]? _ownedChunks;

    /// <summary>Set the chunks owned by running event frames (null or empty = none).</summary>
    public void SetOwnedChunks(ICollection<int>? chunks)
    {
        if (chunks == null || chunks.Count == 0) { _ownedChunks = null; FrameMask = null; return; }
        _ownedChunks = new bool[_w.Chunks.Length];
        foreach (int c in chunks) _ownedChunks[c] = true;
        UpdateFrameMask();
    }

    private void UpdateFrameMask()
    {
        if (_ownedChunks == null) { FrameMask = null; return; }
        var m = new bool[_n];
        for (int i = 0; i < _n; i++) m[i] = _ownedChunks[NodeChunk(i)];
        FrameMask = m;
    }

    /// <summary>True if node n lies in a chunk owned by a running event frame.</summary>
    public bool IsOwned(int n) => Owned(n);

    private bool Owned(int n) => FrameMask != null && n >= 0 && n < FrameMask.Length && FrameMask[n];

    /// <summary>Gas compartment (set of nodes connected by faces) id of node n.</summary>
    public int CompartmentId(int n)
    {
        Compartment(n);
        return _compartmentOf![n];
    }

    /// <summary>True if the compartment of node n reaches an open scene edge.</summary>
    public bool CompartmentHasOpenEdge(int n)
    {
        var comp = Compartment(n);
        for (int k = 0; k < _e; k++) if (comp.Contains(_en[k])) return true;
        return false;
    }

    /// <summary>Topology version the node indices belong to (changes on every rebuild).</summary>
    public long BuiltLayout => _builtLayout;

    /// <summary>Chunk index that holds node n (its block lies in one chunk).</summary>
    public int NodeChunk(int n)
    {
        int b = _block[n];
        return _w.ChunkIndexOf((b % BlocksX) * BlockSize, (b / BlocksX) * BlockSize);
    }

    /// <summary>Number of faces / face endpoints for iteration by the event solver.</summary>
    public (int A, int B) Face(int f) => (_fa[f], _fb[f]);

    /// <summary>Pressure difference across face f (a minus b), with the hydrostatic correction, Pa.</summary>
    public double FaceDp(int f)
    {
        int a = _fa[f], b = _fb[f];
        double rho = (_mtot[a] + _mtot[b]) / (_vol[a] + _vol[b]);
        return NodePressure(a) - NodePressure(b) - rho * (_phi[b] - _phi[a]);
    }

    /// <summary>Largest sound speed over the given nodes (all if mask is null), m/s.</summary>
    public double MaxSoundSpeed(bool[]? mask)
    {
        double cmax = 0;
        for (int i = 0; i < _n; i++)
        {
            if (mask != null && !mask[i]) continue;
            if (_mtot[i] <= 0 || _cm[i] <= 0 || NodePressure(i) < VacuumPressurePa) continue;
            cmax = Math.Max(cmax, Math.Sqrt(Gamma * (_rm[i] / _mtot[i]) * (_u[i] / _cm[i])));
        }
        return cmax;
    }

    /// <summary>One event-solver gas step of dt over the faces and edges touching owned nodes. Returns max |Δp|.</summary>
    public double StepOwned(double dt)
    {
        EnsureTopology();
        if (FrameMask == null) return 0;
        _inside = true;
        try { SubStep(dt, out double maxDp); return maxDp; }
        finally { _inside = false; }
    }

    /// <summary>Remove internal energy from a node (work done by the gas on a wall), J.</summary>
    public void RemoveEnergy(int n, double joules)
    {
        if (joules <= 0) return;
        if (joules >= _u[n]) throw new InvalidOperationException("Removing more internal energy than the node holds.");
        _u[n] -= joules;
    }

    private bool _inside;

    /// <summary>True if this face / edge node is handled by the current pass (slow layer or event solver).</summary>
    private bool Mine(int a, int b)
    {
        if (FrameMask == null) return !_inside;
        bool touches = Owned(a) || (b >= 0 && Owned(b));
        return _inside ? touches : !touches;
    }

    internal void Capture(SimState s)
    {
        EnsureTopology();
        s.GasNodes = _n;
        s.GasMass = (double[])_mass.Clone();
        s.GasU = (double[])_u.Clone();
        s.GasMtot = (double[])_mtot.Clone(); s.GasRm = (double[])_rm.Clone(); s.GasCm = (double[])_cm.Clone();
        foreach (var v in Vents) s.Vents.Add(CloneVent(v));
    }

    internal static VentSource CloneVent(VentSource v) => new()
    {
        Name = v.Name, X = v.X, Y = v.Y, ToOffScene = v.ToOffScene, TargetX = v.TargetX, TargetY = v.TargetY,
        AreaM2 = v.AreaM2, DischargeCoefficient = v.DischargeCoefficient, MassVentedKg = v.MassVentedKg, LastRateKgS = v.LastRateKgS,
    };

    /// <summary>Rebuild the nodes from the (already restored) cells and load the stored gas into them.</summary>
    internal void Restore(SimState s)
    {
        _n = 0; _mtot = Array.Empty<double>(); // nothing to remap
        Rebuild();
        if (_n != s.GasNodes) throw new InvalidOperationException($"restored layout has {_n} gas nodes, the state {s.GasNodes}");
        Array.Copy(s.GasMass, _mass, _mass.Length);
        Array.Copy(s.GasU, _u, _u.Length);
        Array.Copy(s.GasMtot, _mtot, _n);
        Array.Copy(s.GasRm, _rm, _n);
        Array.Copy(s.GasCm, _cm, _n);
        Vents.Clear();
        foreach (var v in s.Vents) Vents.Add(CloneVent(v));
    }

    public void EnsureTopology()
    {
        if (_builtLayout != _w.LayoutVersion)
            Rebuild();
    }

    /// <summary>Recompute nodes and faces from the fine cells, remapping existing gas.</summary>
    public void Rebuild()
    {
        int W = _w.WidthCells, H = _w.HeightCells, B = BlockSize;
        int[] oldNodeOfCell = _nodeOfCell;
        int oldN = _n;
        double[] oldMass = _mass, oldU = _u, oldPhi = _phi, oldMtot = _mtot;
        bool hadGas = false;
        for (int i = 0; i < oldN; i++) if (oldMtot[i] > 0) { hadGas = true; break; }

        var nodeOfCell = new int[W * H];
        Array.Fill(nodeOfCell, -1);
        var cells = new List<int>();
        var block = new List<int>();
        var sumX = new List<double>();
        var sumY = new List<double>();
        var stack = new Stack<int>();
        double cs = _w.BaseCellSizeM;
        for (int by = 0; by < BlocksY; by++)
        {
            for (int bx = 0; bx < BlocksX; bx++)
            {
                int x0 = bx * B, y0 = by * B, x1 = Math.Min(W, x0 + B), y1 = Math.Min(H, y0 + B);
                for (int y = y0; y < y1; y++)
                {
                    for (int x = x0; x < x1; x++)
                    {
                        int ci = y * W + x;
                        if (nodeOfCell[ci] >= 0 || _w.MaterialAt(x, y) != 0) continue;
                        int id = cells.Count;
                        int count = 0; double sx = 0, sy = 0;
                        nodeOfCell[ci] = id;
                        stack.Push(ci);
                        while (stack.Count > 0)
                        {
                            int c = stack.Pop();
                            int cx = c % W, cy = c / W;
                            count++;
                            var (wx, wy) = _w.CellCentre(cx, cy);
                            sx += wx; sy += wy;
                            for (int k = 0; k < 4; k++)
                            {
                                int nx = cx + (k == 0 ? 1 : k == 1 ? -1 : 0), ny = cy + (k == 2 ? 1 : k == 3 ? -1 : 0);
                                if (nx < x0 || nx >= x1 || ny < y0 || ny >= y1) continue;
                                int nc = ny * W + nx;
                                if (nodeOfCell[nc] >= 0 || _w.MaterialAt(nx, ny) != 0) continue;
                                nodeOfCell[nc] = id;
                                stack.Push(nc);
                            }
                        }
                        cells.Add(count);
                        block.Add(by * BlocksX + bx);
                        sumX.Add(sx);
                        sumY.Add(sy);
                    }
                }
            }
        }

        MergeSmallRegions(nodeOfCell, cells, block, sumX, sumY);
        int n = cells.Count;
        double cellVol = cs * cs * _w.SlabDepthM;
        _n = n;
        _cells = cells.ToArray();
        _block = block.ToArray();
        _vol = new double[n];
        _cx = new double[n];
        _cy = new double[n];
        _phi = new double[n];
        for (int i = 0; i < n; i++)
        {
            _vol[i] = _cells[i] * cellVol;
            _cx[i] = sumX[i] / _cells[i];
            _cy[i] = sumY[i] / _cells[i];
            _phi[i] = _w.Gravity.Potential(_cx[i], _cy[i]);
        }
        _mass = new double[n * _s];
        _mtot = new double[n];
        _u = new double[n];
        _rm = new double[n];
        _cm = new double[n];
        _degree = new int[n];
        _speed = new double[n];

        // Faces: open fine-cell pairs (4-adjacent) in different nodes.
        var faceIndex = new Dictionary<long, int>();
        var fa = new List<int>(); var fb = new List<int>(); var farea = new List<double>();
        double faceArea = cs * _w.SlabDepthM;
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int a = nodeOfCell[y * W + x];
                if (a < 0) continue;
                for (int k = 0; k < 2; k++)
                {
                    int nx = x + (k == 0 ? 1 : 0), ny = y + (k == 1 ? 1 : 0);
                    if (nx >= W || ny >= H) continue;
                    int b = nodeOfCell[ny * W + nx];
                    if (b < 0 || b == a) continue;
                    int lo = Math.Min(a, b), hi = Math.Max(a, b);
                    long key = ((long)lo << 32) | (uint)hi;
                    if (!faceIndex.TryGetValue(key, out int f))
                    {
                        f = fa.Count;
                        faceIndex[key] = f;
                        fa.Add(lo); fb.Add(hi); farea.Add(0);
                    }
                    farea[f] += faceArea;
                }
            }
        }
        _f = fa.Count;
        _fa = fa.ToArray(); _fb = fb.ToArray(); _farea = farea.ToArray();
        _fflow = new double[_f];
        for (int f = 0; f < _f; f++) { _degree[_fa[f]]++; _degree[_fb[f]]++; }

        // Faces to off-scene vacuum along an open edge.
        var en = new List<int>(); var ea = new List<double>();
        if (_w.Edge == EdgeMode.Open)
        {
            var edgeArea = new Dictionary<int, double>();
            void Edge(int x, int y)
            {
                int a = nodeOfCell[y * W + x];
                if (a >= 0) edgeArea[a] = edgeArea.GetValueOrDefault(a) + faceArea;
            }
            for (int x = 0; x < W; x++) { Edge(x, 0); Edge(x, H - 1); }
            for (int y = 0; y < H; y++) { Edge(0, y); Edge(W - 1, y); }
            foreach (var (node, area) in edgeArea) { en.Add(node); ea.Add(area); _degree[node]++; }
        }
        _e = en.Count;
        _en = en.ToArray(); _earea = ea.ToArray();
        _nodeOfCell = nodeOfCell;
        _builtLayout = _w.LayoutVersion;
        UpdateFrameMask();

        if (hadGas)
            Remap(oldNodeOfCell, oldN, oldMass, oldU, oldPhi, oldMtot);
    }

    /// <summary>
    /// Merge open regions smaller than <see cref="MinNodeCells"/> into the face-connected
    /// neighbour region they share the most faces with (so a merged node is still one
    /// connected open region: it never crosses a wall). Avoids tiny nodes (a hole through a
    /// wall, a pocket in a sand pile) becoming flow bottlenecks.
    /// </summary>
    private void MergeSmallRegions(int[] nodeOfCell, List<int> cells, List<int> block, List<double> sumX, List<double> sumY)
    {
        int W = _w.WidthCells, H = _w.HeightCells;
        int count = cells.Count;
        var parent = new int[count];
        for (int i = 0; i < count; i++) parent[i] = i;
        int Find(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
        var size = new int[count];
        for (int i = 0; i < count; i++) size[i] = cells[i];
        for (int pass = 0; pass < 8; pass++)
        {
            // Contact counts between (root) regions.
            var contact = new Dictionary<long, int>();
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int a = nodeOfCell[y * W + x];
                    if (a < 0) continue;
                    for (int k = 0; k < 2; k++)
                    {
                        int nx = x + (k == 0 ? 1 : 0), ny = y + (k == 1 ? 1 : 0);
                        if (nx >= W || ny >= H) continue;
                        int b = nodeOfCell[ny * W + nx];
                        if (b < 0) continue;
                        int ra = Find(a), rb = Find(b);
                        if (ra == rb) continue;
                        long key = ((long)Math.Min(ra, rb) << 32) | (uint)Math.Max(ra, rb);
                        contact[key] = contact.GetValueOrDefault(key) + 1;
                    }
                }
            var best = new Dictionary<int, (int Other, int Contact)>();
            foreach (var (key, c) in contact)
            {
                int ra = (int)(key >> 32), rb = (int)(key & 0xffffffff);
                foreach (var (small, other) in new[] { (ra, rb), (rb, ra) })
                {
                    if (size[small] >= MinNodeCells) continue;
                    if (!best.TryGetValue(small, out var cur) || c > cur.Contact || (c == cur.Contact && size[other] > size[cur.Other]))
                        best[small] = (other, c);
                }
            }
            if (best.Count == 0) break;
            foreach (var (small, (other, _)) in best)
            {
                int rs = Find(small), ro = Find(other);
                if (rs == ro || size[rs] >= MinNodeCells) continue;
                parent[rs] = ro;
                size[ro] += size[rs];
            }
        }
        // Relabel to compact ids.
        var newId = new int[count];
        Array.Fill(newId, -1);
        var nc = new List<int>(); var nb = new List<int>(); var nx2 = new List<double>(); var ny2 = new List<double>();
        for (int i = 0; i < count; i++)
        {
            int r = Find(i);
            if (newId[r] < 0) { newId[r] = nc.Count; nc.Add(0); nb.Add(block[r]); nx2.Add(0); ny2.Add(0); }
            int id = newId[r];
            nc[id] += cells[i]; nx2[id] += sumX[i]; ny2[id] += sumY[i];
        }
        if (nc.Count == count) return;
        for (int c = 0; c < nodeOfCell.Length; c++)
            if (nodeOfCell[c] >= 0) nodeOfCell[c] = newId[Find(nodeOfCell[c])];
        cells.Clear(); cells.AddRange(nc);
        block.Clear(); block.AddRange(nb);
        sumX.Clear(); sumX.AddRange(nx2);
        sumY.Clear(); sumY.AddRange(ny2);
    }

    /// <summary>Move gas from the old nodes to the new ones by overlapping fine cells.</summary>
    private void Remap(int[] oldNodeOfCell, int oldN, double[] oldMass, double[] oldU, double[] oldPhi, double[] oldMtot)
    {
        int W = _w.WidthCells, H = _w.HeightCells;
        // overlap[(old, new)] = shared open cells
        var overlap = new Dictionary<long, int>();
        var shared = new int[oldN];
        for (int c = 0; c < oldNodeOfCell.Length; c++)
        {
            int o = oldNodeOfCell[c];
            if (o < 0 || oldMtot[o] <= 0) continue;
            int nn = _nodeOfCell[c];
            if (nn < 0) continue;
            long key = ((long)o << 32) | (uint)nn;
            overlap[key] = overlap.GetValueOrDefault(key) + 1;
            shared[o]++;
        }
        foreach (var (key, count) in overlap)
        {
            int o = (int)(key >> 32), nn = (int)(key & 0xffffffff);
            Transfer(o, nn, count / (double)shared[o], oldMass, oldU, oldPhi);
        }
        // Old nodes that lost every open cell: push their gas to a new node next to them.
        for (int o = 0; o < oldN; o++)
        {
            if (oldMtot[o] <= 0 || shared[o] > 0) continue;
            int target = -1;
            for (int c = 0; c < oldNodeOfCell.Length && target < 0; c++)
            {
                if (oldNodeOfCell[c] != o) continue;
                int x = c % W, y = c / W;
                for (int dy = -2; dy <= 2 && target < 0; dy++)
                    for (int dx = -2; dx <= 2 && target < 0; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx >= 0 && ny >= 0 && nx < W && ny < H && _nodeOfCell[ny * W + nx] >= 0)
                            target = _nodeOfCell[ny * W + nx];
                    }
            }
            if (target >= 0)
            {
                Transfer(o, target, 1.0, oldMass, oldU, oldPhi);
            }
            else
            {
                TrappedMassKg += oldMtot[o];
                TrappedEnergyJ += oldU[o] + oldMtot[o] * oldPhi[o];
            }
        }
    }

    private void Transfer(int o, int nn, double frac, double[] oldMass, double[] oldU, double[] oldPhi)
    {
        double m = 0;
        for (int s = 0; s < _s; s++)
        {
            double ms = oldMass[o * _s + s] * frac;
            if (ms == 0) continue;
            _mass[nn * _s + s] += ms;
            _rm[nn] += ms * _rs[s];
            _cm[nn] += ms * _cv[s];
            m += ms;
        }
        _mtot[nn] += m;
        // Potential change between old and new centroids is paid from internal energy.
        _u[nn] += oldU[o] * frac - m * (_phi[nn] - oldPhi[o]);
        if (_u[nn] < 0) _u[nn] = 0;
    }

    // ------------------------------------------------------------ transport

    /// <summary>
    /// Advance gas transport by dt (s), sub-cycled at an acoustic CFL step.
    /// Energy lost through an open edge is booked into the world's off-scene store.
    /// </summary>
    public void Step(double dt)
    {
        EnsureTopology();
        LastSubSteps = 0;
        LastMinDt = dt;
        double cmax = 0;
        for (int i = 0; i < _n; i++)
        {
            if (_mtot[i] <= 0 || _cm[i] <= 0 || Owned(i)) continue;
            double c = Math.Sqrt(Gamma * (_rm[i] / _mtot[i]) * (_u[i] / _cm[i]));
            if (c > cmax) cmax = c;
        }
        Array.Clear(_speed);
        // Steady vents act once per slow step: a small leak's time constant is far longer than dt.
        double ventDp = 0;
        foreach (var v in Vents)
            StepVent(v, dt, ref ventDp);
        if (cmax <= 0) return;
        double restDp = RestPressurePa;
        double L = BlockSize * _w.BaseCellSizeM;
        double sub = Math.Min(dt, 0.5 * L / cmax);
        Array.Clear(_fflow);
        int steps = (int)Math.Ceiling(dt / sub - 1e-9);
        sub = dt / steps;
        for (int k = 0; k < steps; k++)
        {
            SubStep(sub, out double maxDp);
            LastSubSteps++;
            if (maxDp < restDp) break; // at rest (hydrostatic balance): nothing left to do this step
        }
        LastMinDt = sub;
        if (_w.Gravity.Mode != GravityMode.None)
        {
            for (int k = 0; k < ConvectionSubSteps; k++)
                ConvectiveExchange(dt / ConvectionSubSteps);
        }
        // Diagnostic flow speed per node: net mass through each face over the slow step.
        for (int f = 0; f < _f; f++)
        {
            double q = Math.Abs(_fflow[f]) / dt;
            if (q == 0) continue;
            int a = _fa[f], b = _fb[f];
            double rho = (_mtot[a] + _mtot[b]) / (_vol[a] + _vol[b]);
            if (rho <= 0) continue;
            double v = q / (rho * _farea[f]);
            _speed[a] = Math.Max(_speed[a], v);
            _speed[b] = Math.Max(_speed[b], v);
        }
    }

    private double SubStep(double dt, out double maxDp)
    {
        double moved = 0;
        maxDp = 0;
        for (int f = 0; f < _f; f++)
        {
            int a = _fa[f], b = _fb[f];
            if (_mtot[a] <= 0 && _mtot[b] <= 0) continue;
            if (!Mine(a, b)) continue;
            double pa = NodePressure(a), pb = NodePressure(b);
            double rho = (_mtot[a] + _mtot[b]) / (_vol[a] + _vol[b]);
            double dp = pa - pb - rho * (_phi[b] - _phi[a]);
            if (dp == 0) continue;
            if (Math.Abs(dp) > maxDp) maxDp = Math.Abs(dp);
            int d = dp > 0 ? a : b, r = dp > 0 ? b : a;
            if (_mtot[d] <= 0) continue;
            double adp = Math.Abs(dp);
            double rd = _rm[d] / _mtot[d], td = _u[d] / _cm[d];
            double c = Math.Sqrt(Gamma * rd * td);
            double dm = _farea[f] * OrificeFlux(_mtot[d] / _vol[d], adp, c) * dt;
            // Never overshoot: at most half of what would equalise the pair, shared by the busier node's faces.
            double eq = adp / (rd * Math.Max(td, 1e-6)) * (_vol[a] * _vol[b] / (_vol[a] + _vol[b]));
            int deg = Math.Max(_degree[a], _degree[b]);
            dm = Math.Min(dm, 0.5 * eq / deg);
            dm = Math.Min(dm, 0.5 * _mtot[d] / Math.Max(1, _degree[d]));
            if (!(dm > 0)) continue;
            Move(d, r, dm);
            _fflow[f] += d == a ? dm : -dm;
            moved += dm;
        }
        for (int k = 0; k < _e; k++)
        {
            int d = _en[k];
            if (_mtot[d] <= 0) continue;
            if (!Mine(d, -1)) continue;
            double p = NodePressure(d);
            if (p <= 0) continue;
            if (p > maxDp) maxDp = p;
            double rd = _rm[d] / _mtot[d], td = _u[d] / _cm[d];
            double c = Math.Sqrt(Gamma * rd * td);
            double dm = _earea[k] * OrificeFlux(_mtot[d] / _vol[d], p, c) * dt;
            dm = Math.Min(dm, 0.5 * _mtot[d] / Math.Max(1, _degree[d]));
            if (!(dm > 0)) continue;
            double frac = dm / _mtot[d];
            double du = _u[d] * frac;
            _w.OffSceneMassKg += dm;
            _w.OffSceneEnergyJ += du + dm * _phi[d];
            Scale(d, 1 - frac);
            moved += dm;
        }
        return moved;
    }

    /// <summary>Scale on the buoyant exchange rate rho·A·v (v = sqrt(g·L·Δθ/θ)).</summary>
    public double ConvectionCoefficient { get; set; } = 0.5;
    public int ConvectionSubSteps { get; set; } = 4;

    /// <summary>
    /// Convective exchange (a convective-adjustment parameterisation; the gas has no momentum,
    /// so buoyant overturning is not produced by the pressure flux alone). Across each face
    /// whose lower node (along the local gravity) is lighter at equal pressure (higher R·T)
    /// than the node above, equal masses are swapped at a rate rho·A·v with the buoyant
    /// velocity v = sqrt(g·L·Δθ/θ). Equal masses keep every node's mass and the potential
    /// energy unchanged; internal energy and species just change places, so mass and energy
    /// are exactly conserved. With gravity off nothing happens.
    /// </summary>
    private void ConvectiveExchange(double dt)
    {
        for (int f = 0; f < _f; f++)
        {
            int a = _fa[f], b = _fb[f];
            if (_mtot[a] <= 0 || _mtot[b] <= 0) continue;
            if (!Mine(a, b)) continue;
            double dx = _cx[b] - _cx[a], dy = _cy[b] - _cy[a];
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len <= 0) continue;
            var (gx, gy) = _w.Gravity.Acceleration(0.5 * (_cx[a] + _cx[b]), 0.5 * (_cy[a] + _cy[b]));
            double gAlong = (gx * dx + gy * dy) / len; // < 0: b is above a
            if (Math.Abs(gAlong) < 1e-9) continue;
            int lo = gAlong < 0 ? a : b, up = gAlong < 0 ? b : a;
            double thLo = _rm[lo] / _mtot[lo] * (_u[lo] / _cm[lo]);
            double thUp = _rm[up] / _mtot[up] * (_u[up] / _cm[up]);
            if (thLo <= thUp * (1 + 1e-9)) continue;
            // Only the part of the gravity along the line between the centroids drives the swap.
            double v = Math.Sqrt(Math.Abs(gAlong) * len * (thLo - thUp) / thUp);
            double rho = (_mtot[a] + _mtot[b]) / (_vol[a] + _vol[b]);
            double dm = ConvectionCoefficient * rho * _farea[f] * v * dt;
            dm = Math.Min(dm, 0.25 * _mtot[lo] * _mtot[up] / (_mtot[lo] + _mtot[up]));
            if (!(dm > 0)) continue;
            Swap(lo, up, dm);
            _speed[lo] = Math.Max(_speed[lo], v * ConvectionCoefficient);
            _speed[up] = Math.Max(_speed[up], v * ConvectionCoefficient);
        }
    }

    /// <summary>Swap dm kg between two nodes (each keeps its mass; composition and energy change places).</summary>
    private void Swap(int a, int b, double dm)
    {
        double fa = dm / _mtot[a], fb = dm / _mtot[b];
        double ma = 0, mb = 0;
        for (int s = 0; s < _s; s++)
        {
            double xa = _mass[a * _s + s] * fa, xb = _mass[b * _s + s] * fb;
            _mass[a * _s + s] += xb - xa;
            _mass[b * _s + s] += xa - xb;
            ma += xa; mb += xb;
        }
        double ua = _u[a] * fa, ub = _u[b] * fb;
        _u[a] += ub - ua; _u[b] += ua - ub;
        double ra = _rm[a] * fa, rb = _rm[b] * fb, ca = _cm[a] * fa, cb = _cm[b] * fb;
        _rm[a] += rb - ra; _rm[b] += ra - rb;
        _cm[a] += cb - ca; _cm[b] += ca - cb;
        // ma == mb == dm up to rounding; keep the totals consistent with the species sums.
        _mtot[a] += mb - ma; _mtot[b] += ma - mb;
    }

    /// <summary>
    /// Mass flux density through an opening, kg/(m^2 s): Bernoulli sqrt(2 rho dp) for small
    /// differences, capped at the choked value rho c.
    /// </summary>
    public static double OrificeFlux(double rho, double dp, double c) =>
        Math.Min(Math.Sqrt(2 * rho * dp), rho * c);

    // ------------------------------------------------------------ vents

    /// <summary>Steady vent sources (§3): sub-cell leaks handed to the slow layer.</summary>
    public List<VentSource> Vents { get; } = new();

    /// <summary>
    /// One slow step of a vent. The vent drains its whole compartment (all nodes connected to
    /// the vent node by open faces) in proportion to their mass, so the slow layer does not
    /// need to resolve the flow inside the compartment. The rate follows the orifice law at the
    /// vent node's state; the step uses the exact exponential decay for that rate, so any dt
    /// is stable.
    /// </summary>
    private void StepVent(VentSource v, double dt, ref double maxDp)
    {
        v.LastRateKgS = 0;
        int a = NodeAt(v.X, v.Y);
        if (a < 0 || _mtot[a] <= 0) return;
        if (Owned(a)) return; // inside a running event frame
        int b = v.ToOffScene ? -1 : NodeAt(v.TargetX, v.TargetY);
        if (!v.ToOffScene && b < 0) return;
        var compA = Compartment(a);
        if (b >= 0 && compA.Contains(b)) return; // already connected: no separate leak
        double pa = NodePressure(a), pb = b < 0 ? 0 : NodePressure(b);
        double dp = pa - pb;
        if (dp <= 0) return; // vents only flow outward from (X, Y)
        maxDp = Math.Max(maxDp, dp);
        double rd = _rm[a] / _mtot[a], td = _u[a] / _cm[a];
        double c = Math.Sqrt(Gamma * rd * td);
        double rate = v.DischargeCoefficient * v.AreaM2 * OrificeFlux(_mtot[a] / _vol[a], dp, c); // kg/s
        double mComp = 0;
        foreach (int n in compA) mComp += _mtot[n];
        if (mComp <= 0 || rate <= 0) return;
        double dm = mComp * (1 - Math.Exp(-rate * dt / mComp));
        if (b >= 0)
        {
            // Into another compartment: never past equalisation.
            double eq = dp / (rd * Math.Max(td, 1e-6)) * (_vol[a] * _vol[b] / (_vol[a] + _vol[b]));
            dm = Math.Min(dm, 0.5 * eq);
        }
        if (!(dm > 0)) return;
        double frac = dm / mComp;
        foreach (int n in compA)
        {
            double mn = _mtot[n] * frac;
            if (mn <= 0) continue;
            if (b < 0)
            {
                _w.OffSceneMassKg += mn;
                _w.OffSceneEnergyJ += _u[n] * frac + mn * _phi[n];
                Scale(n, 1 - frac);
            }
            else
            {
                Move(n, b, mn);
            }
        }
        v.MassVentedKg += dm;
        v.LastRateKgS = dm / dt;
    }

    /// <summary>Nodes reachable from n through faces (the gas compartment), cached per topology.</summary>
    private HashSet<int> Compartment(int n)
    {
        if (_compartmentOf == null || _compartmentLayout != _builtLayout)
        {
            _compartmentOf = new int[_n];
            Array.Fill(_compartmentOf, -1);
            _compartments.Clear();
            var adj = new List<int>[_n];
            for (int i = 0; i < _n; i++) adj[i] = new List<int>();
            for (int f = 0; f < _f; f++) { adj[_fa[f]].Add(_fb[f]); adj[_fb[f]].Add(_fa[f]); }
            for (int i = 0; i < _n; i++)
            {
                if (_compartmentOf[i] >= 0) continue;
                var set = new HashSet<int>();
                var st = new Stack<int>();
                st.Push(i);
                _compartmentOf[i] = _compartments.Count;
                while (st.Count > 0)
                {
                    int k = st.Pop();
                    set.Add(k);
                    foreach (int j in adj[k])
                        if (_compartmentOf[j] < 0) { _compartmentOf[j] = _compartments.Count; st.Push(j); }
                }
                _compartments.Add(set);
            }
            _compartmentLayout = _builtLayout;
        }
        return _compartments[_compartmentOf[n]];
    }

    private int[]? _compartmentOf;
    private long _compartmentLayout = -2;
    private readonly List<HashSet<int>> _compartments = new();

    /// <summary>Move dm kg of gas (all species in proportion) from node d to node r.</summary>
    private void Move(int d, int r, double dm)
    {
        double frac = dm / _mtot[d];
        double keep = 1 - frac;
        double moved = 0;
        for (int s = 0; s < _s; s++)
        {
            int id = d * _s + s;
            double ms = _mass[id];
            if (ms == 0) continue;
            double x = ms * frac;
            _mass[id] = ms - x;
            _mass[r * _s + s] += x;
            moved += x;
        }
        double du = _u[d] * frac;
        double dpe = moved * (_phi[r] - _phi[d]);
        _u[d] -= du;
        _u[r] += du - dpe;
        double drm = _rm[d] * frac, dcm = _cm[d] * frac;
        _rm[d] *= keep; _cm[d] *= keep;
        _rm[r] += drm; _cm[r] += dcm;
        _mtot[d] -= moved;
        _mtot[r] += moved;
        if (_u[r] < 0)
        {
            // Pathological (gas lifted with no internal energy left): undo, never create energy.
            throw new InvalidOperationException("Gas transport would need negative internal energy.");
        }
    }
}
