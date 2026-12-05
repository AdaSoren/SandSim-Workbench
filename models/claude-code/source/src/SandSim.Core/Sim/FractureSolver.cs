using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>Outcome of a fracture solve.</summary>
public readonly record struct FractureResult(
    int Nodes, int BondsAtStart, int BondsBroken, int Steps, double Dt, double DurationS,
    double InjectedEnergyJ, double HeatJ, double MaxStrainRatio);

/// <summary>
/// Our fracture solver (§2.5, Phase 3a): the bond lattice of a region's
/// structural cells, run as a dynamic mass–spring lattice.
///
/// Every structural cell is a node with the cell's mass. Every intact bond is a
/// spring: axial bonds k = E·depth, diagonal bonds k = E·depth/2 (rest length
/// dx or dx·√2), with a dashpot on the relative velocity along the bond
/// (fraction of critical damping). A bond breaks when its strain exceeds
/// strength/E in tension (or 4× that in compression); the world's bond bit is
/// cleared. Anchored cells do not move. Explicit (symplectic Euler) at a
/// CFL step 0.3·dx/c, c = √(E/ρ) of the stiffest material in the region.
///
/// Cells keep their grid positions (lattice displacements are small and are
/// dropped at the end; detached pieces become rigid bodies in 3b). Energy: the
/// kinetic energy given by an impulse is an external input the caller books;
/// all mechanical energy (dissipated, released by broken bonds, or left
/// ringing at the end) ends as heat in the lattice cells, so energy is
/// conserved exactly and never created. The lattice ignores gravity during the
/// short dynamic solve.
/// </summary>
public sealed class FractureSolver
{
    private readonly World _w;
    private readonly int[] _nodeOfCell;   // base cell (y*W+x) -> node, -1 if none
    private readonly List<int> _cx = new(), _cy = new();
    // Lattice coordinates of each node in units of the node spacing _h (= the cell size for an
    // ordinary lattice; a sub-cell lattice splits each cell into _sub x _sub nodes, 6b).
    private readonly List<int> _gx = new(), _gy = new();
    private readonly int _sub = 1;
    private readonly double _h;
    private readonly Dictionary<int, List<int>>? _nodesOfCell;
    // Sub-cell lattice: springs crossing a cell face map to a world bond, which breaks once
    // half the face's springs have; springs inside a cell count towards the cell's damage.
    private int[] _sWorld = Array.Empty<int>();
    private readonly List<(int X, int Y, int Dx, int Dy, int Full, int Broken, bool Gone)> _worldBonds = new();
    private readonly Dictionary<int, (int Total, int Broken)> _inner = new();
    private double[] _m = Array.Empty<double>();
    private double[] _ux = Array.Empty<double>(), _uy = Array.Empty<double>();
    private double[] _vx = Array.Empty<double>(), _vy = Array.Empty<double>();
    private double[] _fx = Array.Empty<double>(), _fy = Array.Empty<double>();
    private double[] _heat = Array.Empty<double>();
    private bool[] _fixed = Array.Empty<bool>();
    // Springs.
    private int[] _sa = Array.Empty<int>(), _sb = Array.Empty<int>();
    private double[] _sk = Array.Empty<double>(), _sl = Array.Empty<double>(), _sdamp = Array.Empty<double>();
    private double[] _sFailT = Array.Empty<double>(), _sFailC = Array.Empty<double>();
    private bool[] _sBroken = Array.Empty<bool>();
    private int _nSprings;
    private double _injected;

    /// <summary>Fraction of critical damping on each bond.</summary>
    public double DampingRatio { get; set; } = 0.05;
    /// <summary>Compressive failure strain as a multiple of the tensile one.</summary>
    public double CompressionFactor { get; set; } = 4.0;
    public double Courant { get; set; } = 0.3;

    /// <summary>Build the lattice over the structural cells inside a grid rectangle (inclusive).</summary>
    public FractureSolver(World w, int x0, int y0, int x1, int y1) : this(w, RegionCells(w, x0, y0, x1, y1)) { }

    private static List<(int X, int Y)> RegionCells(World w, int x0, int y0, int x1, int y1)
    {
        var cells = new List<(int, int)>();
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(w.WidthCells - 1, x1); y1 = Math.Min(w.HeightCells - 1, y1);
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                ref Cell c = ref w.CellAt(x, y);
                if ((c.Flags & CellFlags.Structural) == 0 || c.BodyId != 0) continue;
                cells.Add((x, y));
            }
        return cells;
    }

    /// <summary>Build the lattice over a given set of structural cells (e.g. one bonded group).</summary>
    public FractureSolver(World w, IReadOnlyList<(int X, int Y)> cells)
    {
        _w = w;
        _nodeOfCell = new int[w.WidthCells * w.HeightCells];
        Array.Fill(_nodeOfCell, -1);
        foreach (var (x, y) in cells)
        {
            if (_nodeOfCell[y * w.WidthCells + x] >= 0) continue;
            _nodeOfCell[y * w.WidthCells + x] = _cx.Count;
            _cx.Add(x); _cy.Add(y);
            _gx.Add(x); _gy.Add(y);
        }
        _h = w.BaseCellSizeM;
        int n = _cx.Count;
        _m = new double[n]; _ux = new double[n]; _uy = new double[n]; _vx = new double[n]; _vy = new double[n];
        _fx = new double[n]; _fy = new double[n]; _heat = new double[n]; _fixed = new bool[n];
        for (int i = 0; i < n; i++)
        {
            ref Cell c = ref w.CellAt(_cx[i], _cy[i]);
            _m[i] = w.CellMass(c.Material);
            _fixed[i] = (c.Flags & CellFlags.Anchored) != 0;
            // A cell bonded to structure outside the lattice is held by it: the region's edge is fixed.
            if (!_fixed[i] && HasOutsideBond(w, _cx[i], _cy[i])) { _fixed[i] = true; EdgeFixedNodes++; }
        }
        var sa = new List<int>(); var sb = new List<int>();
        var sk = new List<double>(); var sl = new List<double>(); var sd = new List<double>();
        var ft = new List<double>(); var fc = new List<double>();
        double dx = w.BaseCellSizeM, depth = w.SlabDepthM;
        double maxC = 0;
        for (int i = 0; i < n; i++)
        {
            int x = _cx[i], y = _cy[i];
            ref readonly Material ma = ref w.Materials[w.CellAt(x, y).Material];
            maxC = Math.Max(maxC, Math.Sqrt(ma.YoungsModulusPa / ma.DensityKgM3));
            foreach (var (ddx, ddy, bit) in World.OwnedBonds)
            {
                int nx = x + ddx, ny = y + ddy;
                if (!w.InBounds(nx, ny)) continue;
                int j = _nodeOfCell[ny * w.WidthCells + nx];
                if (j < 0 || (w.Bonds[w.Index(x, y)] & bit) == 0) continue;
                ref readonly Material mb = ref w.Materials[w.CellAt(nx, ny).Material];
                bool diag = ddx != 0 && ddy != 0;
                // Bond between two materials: series stiffness, weaker strength.
                double e = 2 * ma.YoungsModulusPa * mb.YoungsModulusPa / (ma.YoungsModulusPa + mb.YoungsModulusPa);
                double strength = Math.Min(ma.BondStrengthPa, mb.BondStrengthPa);
                double k = e * depth * (diag ? 0.5 : 1.0);
                double mred = _m[i] * _m[j] / (_m[i] + _m[j]);
                sa.Add(i); sb.Add(j); sk.Add(k); sl.Add(diag ? dx * Math.Sqrt(2) : dx);
                sd.Add(DampingRatio * 2 * Math.Sqrt(k * mred));
                ft.Add(strength / e); fc.Add(CompressionFactor * strength / e);
            }
        }
        _nSprings = sa.Count;
        _sa = sa.ToArray(); _sb = sb.ToArray(); _sk = sk.ToArray(); _sl = sl.ToArray(); _sdamp = sd.ToArray();
        _sFailT = ft.ToArray(); _sFailC = fc.ToArray(); _sBroken = new bool[_nSprings];
        MaxWaveSpeed = maxC;
        Dt = maxC > 0 ? Courant * dx / maxC : 1e-6;
    }

    /// <summary>
    /// Sub-cell lattice (6b): a disk of radius <paramref name="radiusM"/> around a world point,
    /// each structural rung-1 cell split into <paramref name="sub"/> x <paramref name="sub"/>
    /// nodes (spacing dx/sub), so a projectile smaller than a cell meets a lattice finer than
    /// itself. Springs inside a cell are intact material; springs across a cell face exist
    /// only where the world bond does. Nodes next to material outside the disk are held.
    /// The world keeps its cells: at the end a face's world bond breaks once half of the
    /// face's springs have broken, broken inner springs become the cell's damage, and all
    /// heat goes to the parent cells.
    /// </summary>
    public FractureSolver(World w, double cxm, double cym, double radiusM, int sub)
    {
        _w = w;
        _sub = Math.Max(1, sub);
        _h = w.BaseCellSizeM / _sub;
        _nodeOfCell = new int[w.WidthCells * w.HeightCells];
        Array.Fill(_nodeOfCell, -1);
        _nodesOfCell = new Dictionary<int, List<int>>();
        int S = _sub;
        double h = _h;
        double heightM = w.HeightCells * w.BaseCellSizeM;
        // Sub-grid coordinates of the disk's bounding box.
        int gx0 = (int)Math.Floor((cxm - radiusM) / h), gx1 = (int)Math.Ceiling((cxm + radiusM) / h);
        int gy0 = (int)Math.Floor((heightM - cym - radiusM) / h), gy1 = (int)Math.Ceiling((heightM - cym + radiusM) / h);
        var nodeAt = new Dictionary<long, int>();
        long Key(int gx, int gy) => ((long)gy << 32) ^ (uint)gx;
        bool Solid(int gx, int gy, out int x, out int y)
        {
            x = Math.DivRem(gx, S, out _); y = Math.DivRem(gy, S, out _);
            if (gx < 0 || gy < 0) { x = -1; y = -1; return false; }
            if (!w.InBounds(x, y)) return false;
            ref readonly Cell c = ref w.CellAt(x, y);
            return (c.Flags & CellFlags.Structural) != 0 && c.BodyId == 0 && c.Material != 0;
        }
        for (int gy = gy0; gy <= gy1; gy++)
            for (int gx = gx0; gx <= gx1; gx++)
            {
                double px = (gx + 0.5) * h, py = heightM - (gy + 0.5) * h;
                if ((px - cxm) * (px - cxm) + (py - cym) * (py - cym) > radiusM * radiusM) continue;
                if (!Solid(gx, gy, out int x, out int y) || w.RungAt(x, y) != 1) continue;
                int id = _cx.Count;
                nodeAt[Key(gx, gy)] = id;
                _cx.Add(x); _cy.Add(y); _gx.Add(gx); _gy.Add(gy);
                int ci = y * w.WidthCells + x;
                if (_nodeOfCell[ci] < 0) _nodeOfCell[ci] = id;
                if (!_nodesOfCell.TryGetValue(ci, out var list)) _nodesOfCell[ci] = list = new List<int>();
                list.Add(id);
            }
        int n = _cx.Count;
        _m = new double[n]; _ux = new double[n]; _uy = new double[n]; _vx = new double[n]; _vy = new double[n];
        _fx = new double[n]; _fy = new double[n]; _heat = new double[n]; _fixed = new bool[n];
        // Two sub-positions joined as material: same cell, or across a face / corner with a world bond.
        bool Joined(int ax, int ay, int bx, int by) =>
            (ax == bx && ay == by) || (w.InBounds(bx, by) && w.RungAt(bx, by) != 1) || w.Bonded(ax, ay, bx - ax, by - ay);
        var sa = new List<int>(); var sb = new List<int>();
        var sk = new List<double>(); var sl = new List<double>(); var sd = new List<double>();
        var ft = new List<double>(); var fc = new List<double>(); var swb = new List<int>();
        var wbIndex = new Dictionary<(int, int, int, int), int>();
        double depth = w.SlabDepthM, maxC = 0;
        for (int i = 0; i < n; i++)
        {
            ref Cell c = ref w.CellAt(_cx[i], _cy[i]);
            _m[i] = w.CellMass(c.Material) / (S * S);
            _fixed[i] = (c.Flags & CellFlags.Anchored) != 0;
        }
        for (int i = 0; i < n; i++)
        {
            int gx = _gx[i], gy = _gy[i], x = _cx[i], y = _cy[i];
            ref readonly Material ma = ref w.Materials[w.CellAt(x, y).Material];
            maxC = Math.Max(maxC, Math.Sqrt(ma.YoungsModulusPa / ma.DensityKgM3));
            // Held: joined material next to this node that is not in the lattice.
            if (!_fixed[i])
                for (int dy = -1; dy <= 1 && !_fixed[i]; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int ngx = gx + dx, ngy = gy + dy;
                        if (nodeAt.ContainsKey(Key(ngx, ngy))) continue;
                        if (!Solid(ngx, ngy, out int nx, out int ny)) continue;
                        if (!Joined(x, y, nx, ny)) continue;
                        _fixed[i] = true; EdgeFixedNodes++; break;
                    }
            foreach (var (ddx, ddy, _) in World.OwnedBonds)
            {
                if (!nodeAt.TryGetValue(Key(gx + ddx, gy + ddy), out int j)) continue;
                int bx = _cx[j], by = _cy[j];
                if (!Joined(x, y, bx, by)) continue;
                ref readonly Material mb = ref w.Materials[w.CellAt(bx, by).Material];
                bool diag = ddx != 0 && ddy != 0;
                double e = 2 * ma.YoungsModulusPa * mb.YoungsModulusPa / (ma.YoungsModulusPa + mb.YoungsModulusPa);
                double strength = Math.Min(ma.BondStrengthPa, mb.BondStrengthPa);
                double k = e * depth * (diag ? 0.5 : 1.0);
                double mred = _m[i] * _m[j] / (_m[i] + _m[j]);
                sa.Add(i); sb.Add(j); sk.Add(k); sl.Add(diag ? h * Math.Sqrt(2) : h);
                sd.Add(DampingRatio * 2 * Math.Sqrt(k * mred));
                ft.Add(strength / e); fc.Add(CompressionFactor * strength / e);
                if (x == bx && y == by)
                {
                    swb.Add(-1);
                    int ci = y * w.WidthCells + x;
                    var t = _inner.GetValueOrDefault(ci);
                    _inner[ci] = (t.Total + 1, t.Broken);
                }
                else
                {
                    // Normalise the world bond to its owner (as World.BondSlot does).
                    World.BondSlot(x, y, bx - x, by - y, out int ox, out int oy, out _);
                    int odx = ox == x && oy == y ? bx - x : x - bx, ody = ox == x && oy == y ? by - y : y - by;
                    var key = (ox, oy, odx, ody);
                    if (!wbIndex.TryGetValue(key, out int wb))
                    {
                        wb = _worldBonds.Count;
                        wbIndex[key] = wb;
                        // A whole face carries S axial and 2(S-1) diagonal springs; a corner one diagonal.
                        int full = (odx != 0 && ody != 0) ? 1 : 3 * S - 2;
                        _worldBonds.Add((ox, oy, odx, ody, full, 0, false));
                    }
                    swb.Add(wb);
                }
            }
        }
        _nSprings = sa.Count;
        _sa = sa.ToArray(); _sb = sb.ToArray(); _sk = sk.ToArray(); _sl = sl.ToArray(); _sdamp = sd.ToArray();
        _sFailT = ft.ToArray(); _sFailC = fc.ToArray(); _sBroken = new bool[_nSprings];
        _sWorld = swb.ToArray();
        MaxWaveSpeed = maxC;
        Dt = maxC > 0 ? Courant * h / maxC : 1e-6;
    }

    /// <summary>True if a node lies within one node spacing of a world point.</summary>
    public bool HasNodeNear(double x, double y)
    {
        for (int i = 0; i < NodeCount; i++)
        {
            var (nx, ny) = NodeCentre(i);
            if ((nx - x) * (nx - x) + (ny - y) * (ny - y) <= _h * _h) return true;
        }
        return false;
    }

    /// <summary>Finished early (sub-cell impact lattice after its projectile left): no longer advanced.</summary>
    public bool Done { get; set; }

    /// <summary>Cells per side of each node block (1 for an ordinary lattice).</summary>
    public int SubDivision => _sub;
    /// <summary>Springs broken inside cells of a sub-cell lattice (they do not break world bonds).</summary>
    public int SubBondsBroken { get; private set; }

    /// <summary>World centre of node i (metres, +y up).</summary>
    private (double X, double Y) NodeCentre(int i) =>
        ((_gx[i] + 0.5) * _h, _w.HeightCells * _w.BaseCellSizeM - (_gy[i] + 0.5) * _h);

    private IEnumerable<int> NodesOf(int x, int y)
    {
        int ci = y * _w.WidthCells + x;
        if (_nodesOfCell != null) return _nodesOfCell.TryGetValue(ci, out var l) ? l : Array.Empty<int>();
        int i = _nodeOfCell[ci];
        return i >= 0 ? new[] { i } : Array.Empty<int>();
    }

    private bool HasOutsideBond(World w, int x, int y)
    {
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if ((dx == 0 && dy == 0) || !w.InBounds(x + dx, y + dy)) continue;
                if (_nodeOfCell[(y + dy) * w.WidthCells + x + dx] < 0 && w.Bonded(x, y, dx, dy)) return true;
            }
        return false;
    }

    /// <summary>Nodes held fixed because they are bonded to structure outside the lattice.</summary>
    public int EdgeFixedNodes { get; }

    /// <summary>True if the cell is a node of this lattice.</summary>
    public bool Contains(int x, int y) => _w.InBounds(x, y) && _nodeOfCell[y * _w.WidthCells + x] >= 0;

    /// <summary>
    /// Give one node an impulse (N·s, world frame +y up). Returns the kinetic energy it added
    /// (negative if the impulse slowed the node): the caller pays it from its source (e.g. the
    /// gas doing work on the wall). Fixed nodes take nothing (returns 0).
    /// </summary>
    public double AddNodeImpulse(int x, int y, double jx, double jy)
    {
        if (!Contains(x, y)) return 0;
        int i = _nodeOfCell[y * _w.WidthCells + x];
        if (_fixed[i]) return 0;
        double before = 0.5 * _m[i] * (_vx[i] * _vx[i] + _vy[i] * _vy[i]);
        _vx[i] += jx / _m[i];
        _vy[i] -= jy / _m[i];
        double de = 0.5 * _m[i] * (_vx[i] * _vx[i] + _vy[i] * _vy[i]) - before;
        _injected += de;
        return de;
    }

    /// <summary>Velocity of a node (world frame, +y up), m/s.</summary>
    public (double Vx, double Vy) NodeVelocity(int x, int y)
    {
        if (!Contains(x, y)) return (0, 0);
        int i = _nodeOfCell[y * _w.WidthCells + x];
        return (_vx[i], -_vy[i]);
    }

    public double NodeMass(int x, int y) => Contains(x, y) ? _m[_nodeOfCell[y * _w.WidthCells + x]] : 0;

    public int NodeCount => _cx.Count;
    /// <summary>Grid cell of node i.</summary>
    public (int X, int Y) NodeCell(int i) => (_cx[i], _cy[i]);
    public int SpringCount => _nSprings;
    public double MaxWaveSpeed { get; }
    /// <summary>Lattice time step (CFL), s.</summary>
    public double Dt { get; }

    /// <summary>
    /// Give the structural cells within <paramref name="radiusM"/> of a world point a total
    /// impulse (N·s) along a direction (degrees CCW from +x). Returns the kinetic energy
    /// added (the caller books it as injected energy).
    /// </summary>
    public double ApplyImpulse(double xm, double ym, double radiusM, double impulseNs, double directionDeg)
    {
        var hit = new List<int>();
        double mass = 0;
        for (int i = 0; i < NodeCount; i++)
        {
            if (_fixed[i]) continue;
            var (cx, cy) = NodeCentre(i);
            if ((cx - xm) * (cx - xm) + (cy - ym) * (cy - ym) > radiusM * radiusM) continue;
            hit.Add(i);
            mass += _m[i];
        }
        if (hit.Count == 0) return 0;
        double v = impulseNs / mass;
        double ang = directionDeg * Math.PI / 180;
        // World +y up; lattice y grows down the grid.
        double vx = v * Math.Cos(ang), vy = -v * Math.Sin(ang);
        double ke = 0;
        foreach (int i in hit)
        {
            double before = 0.5 * _m[i] * (_vx[i] * _vx[i] + _vy[i] * _vy[i]);
            _vx[i] += vx; _vy[i] += vy;
            ke += 0.5 * _m[i] * (_vx[i] * _vx[i] + _vy[i] * _vy[i]) - before;
        }
        _injected += ke;
        return ke;
    }

    /// <summary>Kinetic + elastic energy currently in the lattice, J.</summary>
    public double MechanicalEnergy()
    {
        double e = 0;
        for (int i = 0; i < NodeCount; i++) e += 0.5 * _m[i] * (_vx[i] * _vx[i] + _vy[i] * _vy[i]);
        double dx = _w.BaseCellSizeM;
        for (int s = 0; s < _nSprings; s++)
        {
            if (_sBroken[s]) continue;
            double ext = Extension(s, dx, out _, out _);
            e += 0.5 * _sk[s] * ext * ext;
        }
        return e;
    }

    private double Extension(int s, double dx, out double nx, out double ny)
    {
        int a = _sa[s], b = _sb[s];
        double px = (_gx[b] - _gx[a]) * _h + _ux[b] - _ux[a];
        double py = (_gy[b] - _gy[a]) * _h + _uy[b] - _uy[a];
        double len = Math.Sqrt(px * px + py * py);
        nx = px / len; ny = py / len;
        return len - _sl[s];
    }

    /// <summary>
    /// Run the lattice for <paramref name="durationS"/> seconds, breaking bonds in the world
    /// as they fail. At the end all remaining mechanical energy becomes heat.
    /// </summary>
    public FractureResult Run(double durationS)
    {
        Advance(durationS);
        return Finish();
    }

    private int _runBonds0 = -1, _runBroken, _runSteps;
    private double _runDuration, _runMaxRatio;

    /// <summary>Peak strain / failure strain since the last <see cref="Finish"/>.</summary>
    public double MaxRatioSoFar => _runMaxRatio;

    /// <summary>Bonds broken since the last <see cref="Finish"/>.</summary>
    public int BrokenSoFar => _runBroken;

    /// <summary>
    /// Advance the lattice by durationS without the wrap-up: motion and elastic energy are kept,
    /// so loads can be applied between calls. Returns bonds broken in this call.
    /// </summary>
    public int Advance(double durationS)
    {
        if (_runBonds0 < 0)
        {
            _runBonds0 = 0;
            for (int s = 0; s < _nSprings; s++) if (!_sBroken[s]) _runBonds0++;
            _runBroken = 0; _runSteps = 0; _runDuration = 0; _runMaxRatio = 0;
        }
        int steps = Math.Max(1, (int)Math.Ceiling(durationS / Dt - 1e-9));
        double dt = durationS / steps;
        double dx = _w.BaseCellSizeM;
        int n = NodeCount, broken = 0;
        double maxRatio = _runMaxRatio;
        for (int step = 0; step < steps; step++)
        {
            Array.Clear(_fx); Array.Clear(_fy);
            for (int s = 0; s < _nSprings; s++)
            {
                if (_sBroken[s]) continue;
                int a = _sa[s], b = _sb[s];
                double ext = Extension(s, dx, out double nx, out double ny);
                double strain = ext / _sl[s];
                double ratio = strain >= 0 ? strain / _sFailT[s] : -strain / _sFailC[s];
                if (ratio > maxRatio) maxRatio = ratio;
                if (ratio > 1)
                {
                    // The bond's stored elastic energy is released as heat in its two cells.
                    double stored = 0.5 * _sk[s] * ext * ext;
                    _heat[a] += 0.5 * stored; _heat[b] += 0.5 * stored;
                    _sBroken[s] = true;
                    if (_sub == 1)
                    {
                        broken++;
                        _w.BreakBond(_cx[a], _cy[a], _cx[b] - _cx[a], _cy[b] - _cy[a]);
                    }
                    else if (_sWorld[s] < 0)
                    {
                        SubBondsBroken++;
                        int ci = _cy[a] * _w.WidthCells + _cx[a];
                        var t = _inner[ci];
                        _inner[ci] = (t.Total, t.Broken + 1);
                    }
                    else
                    {
                        SubBondsBroken++;
                        var wb = _worldBonds[_sWorld[s]];
                        wb.Broken++;
                        if (!wb.Gone && 2 * wb.Broken >= wb.Full)
                        {
                            wb.Gone = true;
                            broken++;
                            _w.BreakBond(wb.X, wb.Y, wb.Dx, wb.Dy);
                        }
                        _worldBonds[_sWorld[s]] = wb;
                    }
                    continue;
                }
                double rv = (_vx[b] - _vx[a]) * nx + (_vy[b] - _vy[a]) * ny;
                double f = _sk[s] * ext + _sdamp[s] * rv;
                // Dashpot power is dissipated: heat in both cells.
                double p = _sdamp[s] * rv * rv * dt;
                _heat[a] += 0.5 * p; _heat[b] += 0.5 * p;
                _fx[a] += f * nx; _fy[a] += f * ny;
                _fx[b] -= f * nx; _fy[b] -= f * ny;
            }
            if (_ind != null) IndenterForces(dt);
            for (int i = 0; i < n; i++)
            {
                if (_fixed[i]) continue;
                _vx[i] += _fx[i] / _m[i] * dt;
                _vy[i] += _fy[i] / _m[i] * dt;
                _ux[i] += _vx[i] * dt;
                _uy[i] += _vy[i] * dt;
            }
        }
        _runBroken += broken;
        _runSteps += steps;
        _runDuration += durationS;
        _runMaxRatio = maxRatio;
        return broken;
    }

    private bool[]? _free;
    private int _freeAtBroken = -1;

    /// <summary>
    /// True if node i is no longer connected through intact bonds to a held (fixed) node:
    /// a piece that has broken free. Recomputed when bonds break.
    /// </summary>
    public bool IsFree(int x, int y)
    {
        if (!Contains(x, y)) return false;
        int brokenNow = 0;
        for (int s = 0; s < _nSprings; s++) if (_sBroken[s]) brokenNow++;
        if (_free == null || _freeAtBroken != brokenNow)
        {
            int n = NodeCount;
            var adj = new List<int>[n];
            for (int i = 0; i < n; i++) adj[i] = new List<int>();
            for (int s = 0; s < _nSprings; s++)
                if (!_sBroken[s]) { adj[_sa[s]].Add(_sb[s]); adj[_sb[s]].Add(_sa[s]); }
            var held = new bool[n];
            var st = new Stack<int>();
            for (int i = 0; i < n; i++) if (_fixed[i]) { held[i] = true; st.Push(i); }
            while (st.Count > 0)
            {
                int k = st.Pop();
                foreach (int j in adj[k]) if (!held[j]) { held[j] = true; st.Push(j); }
            }
            _free = new bool[n];
            bool any = false;
            for (int i = 0; i < n; i++) { _free[i] = !held[i]; any |= _free[i]; }
            // With no held node at all (a lattice of a free object) nothing counts as broken free.
            if (!any || Array.TrueForAll(_fixed, f => !f)) Array.Clear(_free);
            _freeAtBroken = brokenNow;
        }
        foreach (int i in NodesOf(x, y)) if (!_free[i]) return false;
        return true;
    }

    /// <summary>Bond-connected groups of free nodes (pieces that broke free), as grid cells.</summary>
    public List<List<(int X, int Y)>> FreeGroups()
    {
        var groups = new List<List<(int, int)>>();
        int n = NodeCount;
        if (n == 0) return groups;
        IsFree(_cx[0], _cy[0]); // refresh
        var adj = new List<int>[n];
        for (int i = 0; i < n; i++) adj[i] = new List<int>();
        for (int s = 0; s < _nSprings; s++)
            if (!_sBroken[s]) { adj[_sa[s]].Add(_sb[s]); adj[_sb[s]].Add(_sa[s]); }
        var seen = new bool[n];
        for (int i = 0; i < n; i++)
        {
            if (!_free![i] || seen[i]) continue;
            var g = new List<(int, int)>();
            var cellsSeen = new HashSet<(int, int)>();
            var st = new Stack<int>();
            st.Push(i); seen[i] = true;
            while (st.Count > 0)
            {
                int k = st.Pop();
                // A cell is part of a free piece only if all of its nodes are free (sub-cell lattices).
                if (cellsSeen.Add((_cx[k], _cy[k])) && IsFree(_cx[k], _cy[k])) g.Add((_cx[k], _cy[k]));
                foreach (int j in adj[k]) if (!seen[j]) { seen[j] = true; st.Push(j); }
            }
            if (g.Count > 0) groups.Add(g);
        }
        return groups;
    }

    /// <summary>
    /// Take the bulk motion out of a set of nodes (a piece that broke free): returns its mean
    /// velocity (world frame, +y up) and removes its bulk kinetic energy ½·M·V² from the
    /// lattice's pending energy, so that energy can leave as rigid-body motion instead of heat.
    /// </summary>
    public (double Vx, double Vy, double KineticJ) ExtractBulkMotion(IReadOnlyList<(int X, int Y)> cells)
    {
        double m = 0, px = 0, py = 0;
        var idx = new List<int>();
        foreach (var (x, y) in cells)
        {
            if (!Contains(x, y)) continue;
            foreach (int i in NodesOf(x, y))
            {
                idx.Add(i);
                m += _m[i]; px += _m[i] * _vx[i]; py += _m[i] * _vy[i];
            }
        }
        if (m <= 0) return (0, 0, 0);
        double vx = px / m, vy = py / m;
        double ke = 0.5 * m * (vx * vx + vy * vy);
        // Never take out more than the lattice holds.
        if (ke > _injected) { double k = Math.Sqrt(Math.Max(0, _injected) / ke); vx *= k; vy *= k; ke = 0.5 * m * (vx * vx + vy * vy); }
        foreach (int i in idx) { _vx[i] -= vx; _vy[i] -= vy; }
        _injected -= ke;
        return (vx, -vy, ke);
    }

    // ------------------------------------------------------------ rigid indenter (4c)

    private sealed class Indenter
    {
        public int[] Nodes = Array.Empty<int>();
        public double[] Gaps = Array.Empty<double>();
        public double Mass, V, S, Dx, Dy, Kc;
        public double PeakForce, LastForce;
    }
    private Indenter? _ind;

    /// <summary>True while a rigid indenter (projectile) is in contact with the lattice.</summary>
    public bool HasIndenter => _ind != null;

    /// <summary>
    /// Couple a rigid projectile to the lattice (penalty contact, compression only) on every node
    /// in its corridor ahead (within halfWidthM of the line from its front face along its direction). Its kinetic energy ½·m·v² joins the lattice's energy budget, so contact,
    /// fracture and dissipation are all counted; <see cref="ReleaseIndenter"/> takes back what
    /// the projectile still carries. Direction in world frame (+y up).
    /// </summary>
    public double AttachIndenter(double frontX, double frontY, double halfWidthM, double massKg, double speedMs, double dirX, double dirY)
    {
        // Every node in the corridor ahead of the projectile's front, with its gap to the front face.
        var nodes = new List<int>(); var gaps = new List<double>();
        double dx = _h;
        for (int i = 0; i < NodeCount; i++)
        {
            var (cx, cy) = NodeCentre(i);
            double rx = cx - frontX, ry = cy - frontY;
            double along = rx * dirX + ry * dirY;
            double lateral = Math.Abs(rx * dirY - ry * dirX);
            if (lateral > halfWidthM || along < 0) continue;
            nodes.Add(i);
            gaps.Add(Math.Max(0, along - 0.5 * dx));
        }
        if (nodes.Count == 0) return 0;
        double kc = 0;
        foreach (int i in nodes) kc = Math.Max(kc, _w.Materials[_w.CellAt(_cx[i], _cy[i]).Material].YoungsModulusPa * _w.SlabDepthM);
        _ind = new Indenter { Nodes = nodes.ToArray(), Gaps = gaps.ToArray(), Mass = massKg, V = speedMs, S = 0, Dx = dirX, Dy = -dirY, Kc = kc };
        double ke = 0.5 * massKg * speedMs * speedMs;
        _injected += ke;
        return ke;
    }

    private void IndenterForces(double dt)
    {
        var d = _ind!;
        double total = 0;
        for (int k = 0; k < d.Nodes.Length; k++)
        {
            int i = d.Nodes[k];
            double pen = d.S - d.Gaps[k] - (_ux[i] * d.Dx + _uy[i] * d.Dy);
            if (pen <= 0) continue;
            double f = d.Kc * pen;
            _fx[i] += f * d.Dx; _fy[i] += f * d.Dy;
            total += f;
        }
        d.PeakForce = Math.Max(d.PeakForce, total);
        d.LastForce = total;
        d.V -= total / d.Mass * dt;
        d.S += d.V * dt;
    }

    /// <summary>Indenter speed along its direction (negative = rebounding), m/s.</summary>
    public double IndenterSpeed => _ind?.V ?? 0;
    public double IndenterPeakForceN => _ind?.PeakForce ?? 0;
    /// <summary>Contact force at the last lattice step, N.</summary>
    public double IndenterForceN => _ind?.LastForce ?? 0;
    /// <summary>Distance the projectile has moved since contact, m.</summary>
    public double IndenterTravelM => _ind?.S ?? 0;
    /// <summary>Travel at the last release, m.</summary>
    public double IndenterTravelLastM { get; private set; }

    /// <summary>
    /// Detach the projectile: returns its speed along the original direction and removes its
    /// kinetic energy from the lattice budget (capped so the lattice is never left negative).
    /// </summary>
    public double ReleaseIndenter()
    {
        if (_ind == null) return 0;
        IndenterTravelLastM = _ind.S;
        double v = _ind.V, m = _ind.Mass;
        double ke = 0.5 * m * v * v;
        if (ke > _injected) { v = Math.Sign(v) * Math.Sqrt(2 * Math.Max(0, _injected) / m); ke = 0.5 * m * v * v; }
        _injected -= ke;
        _ind = null;
        return v;
    }

    /// <summary>Kinetic + elastic energy still in the lattice (not yet heat), J.</summary>
    public double PendingEnergyJ => _injected;

    /// <summary>
    /// Wrap up: whatever is still ringing is damped out as heat; the total heat deposited
    /// equals the energy put in since the last wrap-up. Cells keep their grid positions.
    /// </summary>
    public FractureResult Finish()
    {
        int n = NodeCount;
        int bonds0 = Math.Max(0, _runBonds0), broken = _runBroken, steps = _runSteps;
        double durationS = _runDuration, maxRatio = _runMaxRatio;
        double dt = steps > 0 ? durationS / steps : Dt;
        _runBonds0 = -1;
        double heatTracked = 0;
        for (int i = 0; i < n; i++) heatTracked += _heat[i];
        double target = _injected;
        // Scale tracked heat so the total deposited equals exactly the energy injected
        // (the explicit integrator's small energy error is absorbed here, never created).
        double residual = target - heatTracked;
        double ke = 0;
        for (int i = 0; i < n; i++) ke += 0.5 * _m[i] * (_vx[i] * _vx[i] + _vy[i] * _vy[i]) + 1e-300;
        double deposited = 0;
        for (int i = 0; i < n; i++)
        {
            double q = _heat[i];
            if (residual > 0)
                q += residual * (0.5 * _m[i] * (_vx[i] * _vx[i] + _vy[i] * _vy[i]) + 1e-300) / ke;
            else if (heatTracked > 0)
                q *= target / heatTracked;
            ref Cell c = ref _w.CellAt(_cx[i], _cy[i]);
            c.TemperatureK += q / (_w.CellMass(c.Material) * _w.Materials[c.Material].SpecificHeatJKgK);
            c.VxMs = 0; c.VyMs = 0;
            deposited += q;
            _heat[i] = 0;
            _vx[i] = _vy[i] = _ux[i] = _uy[i] = 0;
        }
        // Sub-cell lattice: broken inner springs are damage of their cell.
        foreach (var (ci, t) in _inner)
            if (t.Broken > 0 && t.Total > 0)
            {
                ref Cell c = ref _w.Cells[_w.Index(ci % _w.WidthCells, ci / _w.WidthCells)];
                c.Damage = Math.Max(c.Damage, (float)Math.Min(1.0, (double)t.Broken / t.Total));
            }
        var result = new FractureResult(n, bonds0, broken, steps, dt, durationS, _injected, deposited, maxRatio);
        _injected = 0;
        return result;
    }

    /// <summary>Grid cells at the two ends of spring s.</summary>
    public (int Ax, int Ay, int Bx, int By) SpringCells(int s) => (_cx[_sa[s]], _cy[_sa[s]], _cx[_sb[s]], _cy[_sb[s]]);

    /// <summary>
    /// Quasi-static load (slow layer, 3c): small-displacement equilibrium of the lattice under
    /// gravity on every node, anchored nodes fixed, solved by Jacobi-preconditioned conjugate
    /// gradients. Returns each spring's strain as a fraction of its failure strain (tension or
    /// compression), or null if the system has no anchor (free body: no static solution).
    /// Nothing in the world is changed. Iterations used are in <see cref="LastStaticIterations"/>.
    /// </summary>
    public double[]? SolveStaticRatios(double relTol = 1e-8, int maxIter = 50000)
    {
        int n = NodeCount;
        bool anyFixed = false;
        for (int i = 0; i < n; i++) anyFixed |= _fixed[i];
        if (!anyFixed || n == 0) return null;
        // Unit directions of the springs (grid frame, y down).
        var snx = new double[_nSprings]; var sny = new double[_nSprings];
        for (int s = 0; s < _nSprings; s++)
        {
            double px = _cx[_sb[s]] - _cx[_sa[s]], py = _cy[_sb[s]] - _cy[_sa[s]];
            double len = Math.Sqrt(px * px + py * py);
            snx[s] = px / len; sny[s] = py / len;
        }
        int dof = 2 * n;
        var b = new double[dof];
        for (int i = 0; i < n; i++)
        {
            if (_fixed[i]) continue;
            var (cx, cy) = _w.CellCentre(_cx[i], _cy[i]);
            var (ax, ay) = _w.Gravity.Acceleration(cx, cy);
            b[2 * i] = _m[i] * ax;
            b[2 * i + 1] = -_m[i] * ay; // grid y is down
        }
        var diag = new double[dof];
        for (int s = 0; s < _nSprings; s++)
        {
            if (_sBroken[s]) continue;
            double k = _sk[s]; // N per metre of extension, as in the dynamic solve
            foreach (int node in new[] { _sa[s], _sb[s] })
            {
                diag[2 * node] += k * snx[s] * snx[s];
                diag[2 * node + 1] += k * sny[s] * sny[s];
            }
        }
        void Apply(double[] u, double[] r)
        {
            Array.Clear(r);
            for (int s = 0; s < _nSprings; s++)
            {
                if (_sBroken[s]) continue;
                int a = _sa[s], c = _sb[s];
                double ext = snx[s] * (u[2 * c] - u[2 * a]) + sny[s] * (u[2 * c + 1] - u[2 * a + 1]);
                double f = _sk[s] * ext;
                r[2 * a] -= f * snx[s]; r[2 * a + 1] -= f * sny[s];
                r[2 * c] += f * snx[s]; r[2 * c + 1] += f * sny[s];
            }
            for (int i = 0; i < n; i++) if (_fixed[i]) { r[2 * i] = 0; r[2 * i + 1] = 0; }
        }
        var u = new double[dof];
        var res = (double[])b.Clone();
        var z = new double[dof]; var p = new double[dof]; var q = new double[dof];
        for (int i = 0; i < dof; i++) z[i] = diag[i] > 0 ? res[i] / diag[i] : 0;
        Array.Copy(z, p, dof);
        double rz = Dot(res, z), b2 = Math.Sqrt(Dot(b, b)) + 1e-300;
        int it = 0;
        for (; it < maxIter; it++)
        {
            if (Math.Sqrt(Dot(res, res)) <= relTol * b2) break;
            Apply(p, q);
            double pq = Dot(p, q);
            if (pq <= 0) break;
            double alpha = rz / pq;
            for (int i = 0; i < dof; i++) { u[i] += alpha * p[i]; res[i] -= alpha * q[i]; }
            for (int i = 0; i < dof; i++) z[i] = diag[i] > 0 ? res[i] / diag[i] : 0;
            double rz2 = Dot(res, z);
            double beta = rz2 / rz;
            rz = rz2;
            for (int i = 0; i < dof; i++) p[i] = z[i] + beta * p[i];
        }
        LastStaticIterations = it;
        LastStaticResidual = Math.Sqrt(Dot(res, res)) / b2;
        var ratios = new double[_nSprings];
        for (int s = 0; s < _nSprings; s++)
        {
            if (_sBroken[s]) continue;
            int a = _sa[s], c = _sb[s];
            double ext = snx[s] * (u[2 * c] - u[2 * a]) + sny[s] * (u[2 * c + 1] - u[2 * a + 1]);
            double strain = ext / _sl[s];
            ratios[s] = strain >= 0 ? strain / _sFailT[s] : -strain / _sFailC[s];
        }
        return ratios;
    }

    public int LastStaticIterations { get; private set; }
    public double LastStaticResidual { get; private set; }

    private static double Dot(double[] a, double[] b)
    {
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }

    /// <summary>Bond-connected groups of the region's structural cells (8-connected through intact bonds).</summary>
    public static List<List<(int X, int Y)>> BondedGroups(World w, int x0, int y0, int x1, int y1)
    {
        var groups = new List<List<(int, int)>>();
        var seen = new HashSet<(int, int)>();
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                if (!w.InBounds(x, y) || (w.CellAt(x, y).Flags & CellFlags.Structural) == 0 || w.CellAt(x, y).BodyId != 0 || seen.Contains((x, y))) continue;
                if (w.RungAt(x, y) != 1) continue; // coarse structure is unbonded static material, never a group
                var g = new List<(int, int)>();
                var st = new Stack<(int, int)>();
                st.Push((x, y)); seen.Add((x, y));
                while (st.Count > 0)
                {
                    var (cx, cy) = st.Pop();
                    g.Add((cx, cy));
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int nx = cx + dx, ny = cy + dy;
                            if (nx < x0 || ny < y0 || nx > x1 || ny > y1 || seen.Contains((nx, ny))) continue;
                            if (!w.Bonded(cx, cy, dx, dy)) continue;
                            seen.Add((nx, ny));
                            st.Push((nx, ny));
                        }
                }
                groups.Add(g);
            }
        return groups;
    }
}
