using System;
using System.Collections.Generic;

namespace SandSim.Core;

/// <summary>
/// Phase 3a fracture in our own bond system (no Box2D). Structural cells in a region become point masses
/// joined by their intact bonds, modelled as axial springs (stiffness from Young's modulus; +x/+y bonds
/// k = E·1 m, diagonals k = E/(2√2)·1 m so the square lattice resists shear and bends). An impulse sets
/// initial velocities; the lattice is integrated with velocity Verlet at a CFL-limited dt; a bond breaks
/// when its tensile strain exceeds BondStrength / E (the weaker of its two cells). Displacements are a
/// local scratch state: cells do not move in the world, only bonds are broken (and cell damage counted).
/// Mechanical energy only ever falls (light damping, broken bonds release their stored energy) — the
/// dissipated part is lost, never created.
/// </summary>
public sealed class FractureSolver
{
    private readonly World _world;
    private readonly int _x0, _y0, _w, _h;
    private readonly int[] _cellIndex; // rect-local -> node index, -1 if none
    private readonly List<(int x, int y)> _nodes = new();
    private readonly double[] _mass, _ux, _uy, _vx, _vy, _fx, _fy;
    private readonly bool[] _fixed;
    private readonly List<Spring> _springs = new();

    private struct Spring
    {
        public int A, B, Bit;
        public double K, Rest, MaxStrain, Rest0, Failure;
        public bool Broken;
    }

    public readonly record struct Result(int BrokenBonds, int Steps, double Time, double Dt,
        double InjectedEnergy, double MaxMechanicalEnergy, double FinalMechanicalEnergy);

    /// <summary>Time constant of the light velocity damping, s.</summary>
    public double DampingTime { get; set; } = 2e-3;

    /// <summary>
    /// When true (event solver), damping acts only on relative motion: a dashpot along each intact spring with
    /// damping ratio <see cref="SpringDampingRatio"/>, so free bodies keep their momentum. When false (3a/3b
    /// default), velocities decay with <see cref="DampingTime"/>.
    /// </summary>
    public bool RelativeDamping { get; set; }
    public double SpringDampingRatio { get; set; } = 0.1;

    /// <summary>
    /// Builds the lattice for structural cells in the inclusive-exclusive rectangle. Cells for which
    /// <paramref name="anchored"/> is true are held fixed (supports).
    /// </summary>
    public FractureSolver(World world, int x0, int y0, int x1, int y1, Func<int, int, bool> anchored)
    {
        _world = world;
        _x0 = x0; _y0 = y0; _w = x1 - x0; _h = y1 - y0;
        _cellIndex = new int[_w * _h];
        Array.Fill(_cellIndex, -1);
        double s = world.BaseCellSize;
        var fixedList = new List<bool>();
        var massList = new List<double>();
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            ref readonly var m = ref world.Materials[world.GetMaterial(x, y)];
            if (!m.IsStructural) continue;
            _cellIndex[(y - y0) * _w + (x - x0)] = _nodes.Count;
            _nodes.Add((x, y));
            massList.Add(m.Density * s * s);
            fixedList.Add(anchored(x, y));
        }
        int n = _nodes.Count;
        _mass = massList.ToArray();
        _fixed = fixedList.ToArray();
        _ux = new double[n]; _uy = new double[n]; _vx = new double[n]; _vy = new double[n];
        _fx = new double[n]; _fy = new double[n];
        _ex = new double[n]; _ey = new double[n];
        _contactRun = new bool[n]; _everContact = new bool[n]; _brokenNode = new bool[n];
        _eNode = new double[n]; _hNode = new double[n];
        for (int i = 0; i < n; i++)
        {
            if (!_fixed[i]) _freeIdx.Add(i);
            ref readonly var mi = ref world.Materials[world.GetMaterial(_nodes[i].x, _nodes[i].y)];
            _eNode[i] = mi.YoungsModulus;
            _hNode[i] = mi.BondStrength > 0 ? 3.0 * mi.BondStrength : double.PositiveInfinity;
        }

        for (int a = 0; a < n; a++)
        {
            var (x, y) = _nodes[a];
            for (int bit = 0; bit < BondDirs.Count; bit++)
            {
                if (!world.HasBond(x, y, bit)) continue;
                int b = NodeAt(x + BondDirs.Dx[bit], y + BondDirs.Dy[bit]);
                if (b < 0 || (_fixed[a] && _fixed[b])) continue; // two supports: never strained
                ref readonly var ma = ref world.Materials[world.GetMaterial(x, y)];
                var (bx, by) = _nodes[b];
                ref readonly var mb = ref world.Materials[world.GetMaterial(bx, by)];
                double e = Math.Min(ma.YoungsModulus, mb.YoungsModulus);
                double strain = BondLimits.BondAllowableStrain(world, x, y, bx, by);
                bool diag = BondDirs.IsDiagonal(bit);
                _springs.Add(new Spring
                {
                    A = a, B = b, Bit = bit,
                    K = diag ? e / (2 * Math.Sqrt(2)) : e,
                    Rest = diag ? s * Math.Sqrt(2) : s,
                    Rest0 = diag ? s * Math.Sqrt(2) : s,
                    MaxStrain = strain,
                    Failure = Math.Min(ma.FailureStrain, mb.FailureStrain),
                });
            }
        }
    }

    public int NodeCount => _nodes.Count;

    /// <summary>Lattice velocity of a structural cell (m/s), or zero if it is not in the lattice.</summary>
    public System.Numerics.Vector2 VelocityAt(int x, int y)
    {
        int i = NodeAt(x, y);
        return i < 0 ? default : new System.Numerics.Vector2((float)_vx[i], (float)_vy[i]);
    }

    private int NodeAt(int x, int y)
    {
        int lx = x - _x0, ly = y - _y0;
        if ((uint)lx >= (uint)_w || (uint)ly >= (uint)_h) return -1;
        return _cellIndex[ly * _w + lx];
    }

    private double _injected;

    /// <summary>
    /// Applies an impulse J (N·s per metre of depth) spread evenly over the free structural cells in the
    /// rectangle: each gets Δv = J / Σm. This is the collision source of §4 in its simplest form.
    /// </summary>
    public void ApplyImpulse(int x0, int y0, int x1, int y1, double jx, double jy)
    {
        var hit = new List<int>();
        double total = 0;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int i = NodeAt(x, y);
                if (i >= 0 && !_fixed[i]) { hit.Add(i); total += _mass[i]; }
            }
        if (total <= 0) throw new InvalidOperationException("Impulse region has no free structural cells.");
        double before = KineticEnergy();
        foreach (int i in hit) { _vx[i] += jx / total; _vy[i] += jy / total; }
        _injected += KineticEnergy() - before;
    }

    private double KineticEnergy()
    {
        double e = 0;
        for (int i = 0; i < _mass.Length; i++) e += 0.5 * _mass[i] * (_vx[i] * _vx[i] + _vy[i] * _vy[i]);
        return e;
    }

    private double ElasticEnergy()
    {
        double e = 0;
        foreach (var sp in _springs)
        {
            if (sp.Broken) continue;
            double ext = Length(sp) - sp.Rest;
            double k = sp.K * _world.BaseCellSize / sp.Rest; // spring constant (N/m per metre depth)
            e += 0.5 * k * ext * ext;
        }
        return e;
    }

    private double Length(in Spring sp)
    {
        var (ax, ay) = _nodes[sp.A];
        var (bx, by) = _nodes[sp.B];
        double s = _world.BaseCellSize;
        double dx = (bx - ax) * s + _ux[sp.B] - _ux[sp.A];
        double dy = (by - ay) * s + _uy[sp.B] - _uy[sp.A];
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public int SpringCount => _springs.Count;

    private readonly double[] _ex, _ey;
    private readonly bool[] _contactRun, _everContact, _brokenNode;
    private readonly HashSet<long> _bonded = new();
    private readonly double[] _eNode, _hNode;
    private readonly List<int> _freeIdx = new();

    /// <summary>Penalty contact between lattice nodes that are not bonded (closer than one cell pushes apart),
    /// so separate bodies (a projectile and a plate, a fragment and its parent) collide inside the lattice.
    /// Off by default (the 3a/3b small-displacement scenarios); the event solver turns it on.</summary>
    public bool Contacts { get; set; }

    private long PairKey(int a, int b) => a < b ? (long)a * _nodes.Count + b : (long)b * _nodes.Count + a;

    /// <summary>Per-cell lattice state, for carrying motion across a lattice rebuild.</summary>
    public readonly record struct NodeState(double Ux, double Uy, double Vx, double Vy, bool EverContact, bool BrokenBond);

    /// <summary>Rest lengths of plastically deformed springs, keyed by owning cell and bond direction.</summary>
    public Dictionary<(int x, int y, int bit), double> ExportPlastic()
    {
        var d = new Dictionary<(int, int, int), double>();
        foreach (var sp in _springs)
            if (!sp.Broken && sp.Rest != sp.Rest0) { var (x, y) = _nodes[sp.A]; d[(x, y, sp.Bit)] = sp.Rest; }
        return d;
    }

    public void ImportPlastic(IReadOnlyDictionary<(int x, int y, int bit), double> rest)
    {
        var springs = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_springs);
        for (int k = 0; k < springs.Length; k++)
        {
            var (x, y) = _nodes[springs[k].A];
            if (rest.TryGetValue((x, y, springs[k].Bit), out double r)) springs[k].Rest = r;
        }
    }

    /// <summary>Plastic strain |rest − rest₀| / rest₀ over failure strain for each deformed spring's two cells
    /// (ductile damage), as (ax, ay, bx, by, fraction).</summary>
    public IEnumerable<(int ax, int ay, int bx, int by, double fraction)> PlasticDamage()
    {
        foreach (var sp in _springs)
        {
            if (sp.Broken || sp.Rest == sp.Rest0 || sp.Failure <= 0) continue;
            var (ax, ay) = _nodes[sp.A];
            var (bx, by) = _nodes[sp.B];
            yield return (ax, ay, bx, by, Math.Abs(sp.Rest - sp.Rest0) / sp.Rest0 / sp.Failure);
        }
    }

    public Dictionary<(int x, int y), NodeState> ExportState()
    {
        var d = new Dictionary<(int, int), NodeState>();
        for (int i = 0; i < _nodes.Count; i++)
            if (!_fixed[i]) d[_nodes[i]] = new NodeState(_ux[i], _uy[i], _vx[i], _vy[i], _everContact[i], _brokenNode[i]);
        return d;
    }

    public void ImportState(IReadOnlyDictionary<(int x, int y), NodeState> state)
    {
        for (int i = 0; i < _nodes.Count; i++)
        {
            if (_fixed[i] || !state.TryGetValue(_nodes[i], out var st)) continue;
            _ux[i] = st.Ux; _uy[i] = st.Uy; _vx[i] = st.Vx; _vy[i] = st.Vy;
            _everContact[i] |= st.EverContact; _brokenNode[i] |= st.BrokenBond;
        }
    }

    /// <summary>Sets the velocity of every free node in the rectangle (a body participant's initial motion).</summary>
    public void SetVelocity(int x0, int y0, int x1, int y1, double vx, double vy)
    {
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int i = NodeAt(x, y);
                if (i >= 0 && !_fixed[i]) { _vx[i] = vx; _vy[i] = vy; }
            }
    }

    public System.Numerics.Vector2 DisplacementAt(int x, int y)
    {
        int i = NodeAt(x, y);
        return i < 0 ? default : new System.Numerics.Vector2((float)_ux[i], (float)_uy[i]);
    }

    /// <summary>True if the node touched a non-bonded node during the last <see cref="Run"/>.</summary>
    public bool InContactLastRun(int x, int y) { int i = NodeAt(x, y); return i >= 0 && _contactRun[i]; }
    /// <summary>True if the node has ever been in contact or lost a bond (it has interacted in this event).</summary>
    public bool Interacted(int x, int y) { int i = NodeAt(x, y); return i >= 0 && (_everContact[i] || _brokenNode[i]); }

    public double MaxFreeSpeed()
    {
        double v = 0;
        foreach (int i in _freeIdx) v = Math.Max(v, _vx[i] * _vx[i] + _vy[i] * _vy[i]);
        return Math.Sqrt(v);
    }

    public (double fx, double fy) ExternalForceAt(int x, int y)
    {
        int i = NodeAt(x, y);
        return i < 0 ? (0, 0) : (_ex[i], _ey[i]);
    }

    /// <summary>Free (non-support) lattice nodes.</summary>
    public IEnumerable<(int x, int y)> FreeNodes
    {
        get { for (int i = 0; i < _nodes.Count; i++) if (!_fixed[i]) yield return _nodes[i]; }
    }

    /// <summary>Sets a steady external force on a node (N per metre of depth), e.g. gas pressure on its faces.</summary>
    public void SetExternalForce(int x, int y, double fx, double fy)
    {
        int i = NodeAt(x, y);
        if (i < 0) return;
        _ex[i] = fx; _ey[i] = fy;
    }

    /// <summary>The two cells joined by lattice spring <paramref name="k"/>.</summary>
    public (int ax, int ay, int bx, int by) SpringCells(int k)
    {
        var sp = _springs[k];
        var (ax, ay) = _nodes[sp.A];
        var (bx, by) = _nodes[sp.B];
        return (ax, ay, bx, by);
    }

    /// <summary>
    /// Quasi-static check (slow layer, §3): linear small-strain equilibrium of the intact lattice under body
    /// weight (world gravity) plus an extra resting mass per node, solved by conjugate gradients. Returns each
    /// spring's tensile strain divided by its <em>current</em> allowable strain (temperature and damage, see
    /// <see cref="BondLimits"/>). Breaks nothing.
    /// </summary>
    public double[] StaticStrainRatios(Func<int, int, double>? extraMassAt = null)
    {
        int n = _nodes.Count;
        double s = _world.BaseCellSize;
        var fx = new double[n]; var fy = new double[n];
        for (int i = 0; i < n; i++)
        {
            if (_fixed[i]) continue;
            var (x, y) = _nodes[i];
            var g = _world.Gravity.Sample((x + 0.5) * s, (y + 0.5) * s);
            double m = _mass[i] + (extraMassAt?.Invoke(x, y) ?? 0);
            fx[i] = m * g.X; fy[i] = m * g.Y;
        }
        // Unit rest directions and axial stiffness per spring.
        int ns = _springs.Count;
        var nx = new double[ns]; var ny = new double[ns]; var kk = new double[ns];
        double kMax = 0;
        for (int k = 0; k < ns; k++)
        {
            var sp = _springs[k];
            var (ax, ay) = _nodes[sp.A];
            var (bx, by) = _nodes[sp.B];
            double dx = bx - ax, dy = by - ay, l = Math.Sqrt(dx * dx + dy * dy);
            nx[k] = dx / l; ny[k] = dy / l;
            kk[k] = sp.Broken ? 0 : sp.K * s / sp.Rest;
            kMax = Math.Max(kMax, kk[k]);
        }
        double reg = 1e-9 * kMax; // keeps loose cells (mechanisms) from making the system singular
        void Apply(double[] ux, double[] uy, double[] ox, double[] oy)
        {
            for (int i = 0; i < n; i++) { ox[i] = _fixed[i] ? 0 : reg * ux[i]; oy[i] = _fixed[i] ? 0 : reg * uy[i]; }
            for (int k = 0; k < ns; k++)
            {
                if (kk[k] == 0) continue;
                int a = _springs[k].A, b = _springs[k].B;
                double e = nx[k] * (ux[b] - ux[a]) + ny[k] * (uy[b] - uy[a]);
                double f = kk[k] * e;
                if (!_fixed[a]) { ox[a] -= f * nx[k]; oy[a] -= f * ny[k]; }
                if (!_fixed[b]) { ox[b] += f * nx[k]; oy[b] += f * ny[k]; }
            }
        }
        var uxs = new double[n]; var uys = new double[n];
        var rx = (double[])fx.Clone(); var ry = (double[])fy.Clone();
        var px = (double[])rx.Clone(); var py = (double[])ry.Clone();
        var qx = new double[n]; var qy = new double[n];
        double rr = Dot(rx, ry, rx, ry), r0 = rr;
        for (int it = 0; it < 8 * n && rr > 1e-24 * r0 && rr > 0; it++)
        {
            Apply(px, py, qx, qy);
            double alpha = rr / Dot(px, py, qx, qy);
            for (int i = 0; i < n; i++)
            {
                uxs[i] += alpha * px[i]; uys[i] += alpha * py[i];
                rx[i] -= alpha * qx[i]; ry[i] -= alpha * qy[i];
            }
            double rrNew = Dot(rx, ry, rx, ry);
            double beta = rrNew / rr;
            rr = rrNew;
            for (int i = 0; i < n; i++) { px[i] = rx[i] + beta * px[i]; py[i] = ry[i] + beta * py[i]; }
        }
        var ratio = new double[ns];
        for (int k = 0; k < ns; k++)
        {
            var sp = _springs[k];
            if (sp.Broken) continue;
            double strain = (nx[k] * (uxs[sp.B] - uxs[sp.A]) + ny[k] * (uys[sp.B] - uys[sp.A])) / sp.Rest;
            var (ax, ay, bx, by) = SpringCells(k);
            double allow = BondLimits.BondAllowableStrain(_world, ax, ay, bx, by);
            ratio[k] = allow > 0 ? Math.Max(0, strain) / allow : double.PositiveInfinity;
        }
        return ratio;

        static double Dot(double[] ax, double[] ay, double[] bx, double[] by)
        {
            double d = 0;
            for (int i = 0; i < ax.Length; i++) d += ax[i] * bx[i] + ay[i] * by[i];
            return d;
        }
    }

    /// <summary>CFL-limited timestep: 0.25 · cell size / fastest elastic wave speed √(E/ρ) present.</summary>
    public double StableDt()
    {
        double cMax = 0;
        foreach (var (x, y) in FreeNodes)
        {
            ref readonly var m = ref _world.Materials[_world.GetMaterial(x, y)];
            cMax = Math.Max(cMax, Math.Sqrt(m.YoungsModulus / m.Density));
        }
        return cMax > 0 ? 0.25 * _world.BaseCellSize / cMax : 1e-6;
    }

    /// <summary>Runs the lattice for the given duration, breaking overstrained bonds in the world.</summary>
    public Result Run(double duration)
    {
        if (_bonded.Count == 0)
            foreach (var sp in _springs) if (!sp.Broken) _bonded.Add(PairKey(sp.A, sp.B));
        Array.Clear(_contactRun);
        double dt = StableDt();
        int steps = (int)Math.Ceiling(duration / dt);
        double damp = Math.Exp(-dt / DampingTime);
        // Relative damping: only nodes still bonded (through any path) to a support are damped toward the
        // support frame; free bodies keep their momentum (spring dashpots damp their internal motion).
        bool[]? grounded = RelativeDamping ? Grounded() : null;
        int broken = 0;
        double maxE = KineticEnergy() + ElasticEnergy();
        ComputeForces(ref broken);
        for (int step = 0; step < steps; step++)
        {
            for (int i = 0; i < _mass.Length; i++)
            {
                if (_fixed[i]) { _vx[i] = _vy[i] = 0; continue; }
                _vx[i] += 0.5 * dt * _fx[i] / _mass[i];
                _vy[i] += 0.5 * dt * _fy[i] / _mass[i];
                _ux[i] += dt * _vx[i];
                _uy[i] += dt * _vy[i];
            }
            ComputeForces(ref broken);
            for (int i = 0; i < _mass.Length; i++)
            {
                if (_fixed[i]) continue;
                double di = grounded == null || grounded[i] ? damp : 1.0;
                _vx[i] = (_vx[i] + 0.5 * dt * _fx[i] / _mass[i]) * di;
                _vy[i] = (_vy[i] + 0.5 * dt * _fy[i] / _mass[i]) * di;
            }
            if ((step & 63) == 0) maxE = Math.Max(maxE, KineticEnergy() + ElasticEnergy());
        }
        double final = KineticEnergy() + ElasticEnergy();
        maxE = Math.Max(maxE, final);
        return new Result(broken, steps, steps * dt, dt, _injected, maxE, final);
    }

    private bool[] Grounded()
    {
        int n = _nodes.Count;
        var adj = new List<int>[n];
        foreach (var sp in _springs)
        {
            if (sp.Broken) continue;
            (adj[sp.A] ??= new List<int>()).Add(sp.B);
            (adj[sp.B] ??= new List<int>()).Add(sp.A);
        }
        var g = new bool[n];
        var stack = new Stack<int>();
        for (int i = 0; i < n; i++) if (_fixed[i]) { g[i] = true; stack.Push(i); }
        while (stack.Count > 0)
        {
            int a = stack.Pop();
            if (adj[a] == null) continue;
            foreach (int b in adj[a]) if (!g[b]) { g[b] = true; stack.Push(b); }
        }
        return g;
    }

    private void ComputeForces(ref int broken)
    {
        Array.Copy(_ex, _fx, _ex.Length);
        Array.Copy(_ey, _fy, _ey.Length);
        double s = _world.BaseCellSize;
        var springs = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_springs);
        for (int k = 0; k < springs.Length; k++)
        {
            ref Spring sp = ref springs[k];
            if (sp.Broken) continue;
            var (ax, ay) = _nodes[sp.A];
            var (bx, by) = _nodes[sp.B];
            double dx = (bx - ax) * s + _ux[sp.B] - _ux[sp.A];
            double dy = (by - ay) * s + _uy[sp.B] - _uy[sp.A];
            double len = Math.Sqrt(dx * dx + dy * dy);
            double strain = (len - sp.Rest) / sp.Rest;
            bool ductile = sp.Failure > sp.MaxStrain;
            if (ductile)
            {
                // Perfectly plastic flow beyond yield (tension or compression): the rest length follows.
                if (strain > sp.MaxStrain) { sp.Rest = len / (1 + sp.MaxStrain); strain = sp.MaxStrain; }
                else if (strain < -sp.MaxStrain) { sp.Rest = len / (1 - sp.MaxStrain); strain = -sp.MaxStrain; }
            }
            if (ductile ? (len - sp.Rest0) / sp.Rest0 > sp.Failure : strain > sp.MaxStrain)
            {
                sp.Broken = true;
                broken++;
                _world.ClearBond(ax, ay, sp.Bit);
                _bonded.Remove(PairKey(sp.A, sp.B));
                _brokenNode[sp.A] = _brokenNode[sp.B] = true;
                AddDamage(ax, ay);
                AddDamage(bx, by);
                continue;
            }
            double kAxial = sp.K * s / sp.Rest;
            double f = kAxial * (len - sp.Rest); // tension > 0
            if (RelativeDamping)
            {
                double dvx = _vx[sp.B] - _vx[sp.A], dvy = _vy[sp.B] - _vy[sp.A];
                double mRed = _fixed[sp.A] ? _mass[sp.B] : _fixed[sp.B] ? _mass[sp.A] : _mass[sp.A] * _mass[sp.B] / (_mass[sp.A] + _mass[sp.B]);
                f += 2 * SpringDampingRatio * Math.Sqrt(kAxial * mRed) * (dvx * dx + dvy * dy) / len;
            }
            double fx = f * dx / len, fy = f * dy / len;
            _fx[sp.A] += fx; _fy[sp.A] += fy;
            _fx[sp.B] -= fx; _fy[sp.B] -= fy;
        }
        if (Contacts && _freeIdx.Count > 0) ContactForces();
    }

    private readonly Dictionary<long, List<int>> _hash = new();

    private void ContactForces()
    {
        double s = _world.BaseCellSize;
        foreach (var l in _hash.Values) l.Clear();
        foreach (int i in _freeIdx)
        {
            var (x, y) = _nodes[i];
            long key = Bucket(Math.Floor(((x + 0.5) * s + _ux[i]) / s), Math.Floor(((y + 0.5) * s + _uy[i]) / s));
            if (!_hash.TryGetValue(key, out var list)) _hash[key] = list = new List<int>(2);
            list.Add(i);
        }
        foreach (int i in _freeIdx)
        {
            var (x, y) = _nodes[i];
            double px = (x + 0.5) * s + _ux[i], py = (y + 0.5) * s + _uy[i];
            int bx = (int)Math.Floor(px / s), by = (int)Math.Floor(py / s);
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                // Supports never move: find them by grid position.
                int j = NodeAt(bx + dx, by + dy);
                if (j >= 0 && _fixed[j]) Contact(i, j, px, py);
                if (_hash.TryGetValue(Bucket(bx + dx, by + dy), out var list))
                    foreach (int k in list) if (k > i) Contact(i, k, px, py);
            }
        }

        void Contact(int a, int b, double px, double py)
        {
            if (a == b || _bonded.Contains(PairKey(a, b))) return;
            var (xb, yb) = _nodes[b];
            double qx = (xb + 0.5) * s + _ux[b], qy = (yb + 0.5) * s + _uy[b];
            double dx = px - qx, dy = py - qy, d = Math.Sqrt(dx * dx + dy * dy);
            if (d >= s || d <= 1e-12) return;
            // Penalty contact, capped at indentation hardness ≈ 3 × the softer yield strength (Tabor) per face.
            double f = Math.Min(Math.Min(_eNode[a], _eNode[b]) * (s - d), Math.Min(_hNode[a], _hNode[b]) * s);
            double nx = dx / d, ny = dy / d;
            _fx[a] += f * nx; _fy[a] += f * ny;
            _fx[b] -= f * nx; _fy[b] -= f * ny;
            _contactRun[a] = _contactRun[b] = _everContact[a] = _everContact[b] = true;
        }
    }

    private static long Bucket(double bx, double by) => ((long)bx << 32) ^ (uint)(int)by;

    private void AddDamage(int x, int y)
    {
        var chunk = _world.ChunkAt(x, y)!;
        ref var c = ref chunk.Cells[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)];
        c.Damage = (ushort)Math.Min(ushort.MaxValue, c.Damage + BondLimits.DamagePerBrokenBond);
    }

    /// <summary>
    /// Groups of structural cells in the rectangle that are still connected by intact bonds (§2.5 step 1).
    /// </summary>
    public static List<List<(int x, int y)>> BondedGroups(World world, int x0, int y0, int x1, int y1)
    {
        var groups = new List<List<(int, int)>>();
        int w = x1 - x0, h = y1 - y0;
        var seen = new bool[w * h];
        var stack = new Stack<(int, int)>();
        for (int sy = y0; sy < y1; sy++)
        for (int sx = x0; sx < x1; sx++)
        {
            if (seen[(sy - y0) * w + sx - x0] || !world.Materials[world.GetMaterial(sx, sy)].IsStructural) continue;
            var group = new List<(int, int)>();
            stack.Push((sx, sy));
            seen[(sy - y0) * w + sx - x0] = true;
            while (stack.Count > 0)
            {
                var (x, y) = stack.Pop();
                group.Add((x, y));
                for (int bit = 0; bit < BondDirs.Count; bit++)
                {
                    // Outgoing bond owned by (x, y), and incoming bond owned by the opposite neighbour.
                    int nx = x + BondDirs.Dx[bit], ny = y + BondDirs.Dy[bit];
                    if (world.HasBond(x, y, bit)) Visit(nx, ny);
                    int ox = x - BondDirs.Dx[bit], oy = y - BondDirs.Dy[bit];
                    if (world.InBounds(ox, oy) && world.HasBond(ox, oy, bit)) Visit(ox, oy);
                }
            }
            groups.Add(group);
        }
        return groups;

        void Visit(int x, int y)
        {
            int lx = x - x0, ly = y - y0;
            if ((uint)lx >= (uint)w || (uint)ly >= (uint)h || seen[ly * w + lx]) return;
            seen[ly * w + lx] = true;
            stack.Push((x, y));
        }
    }
}
