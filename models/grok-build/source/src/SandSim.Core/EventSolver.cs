using System;
using System.Collections.Generic;
using System.Linq;

namespace SandSim.Core;

public sealed class EventSettings
{
    /// <summary>Settle after this many consecutive steps with no bond breaking, no frame growth and all
    /// sources finished (§5 step 4; melting / vaporising arrive in 4c).</summary>
    public int SettleSteps { get; set; } = 100;
    /// <summary>…and for at least this much event time, s (≈ two chunk-crossing times at 340 m/s), so a short
    /// CFL step forced by a fast plume cannot settle the frame before slow interior gas has moved.</summary>
    public double SettleTime { get; set; } = 0.02;
    /// <summary>A chunk is active when a gas cell in it differs from its pre-event pressure by more than this, Pa.</summary>
    public double GrowthPressurePa { get; set; } = 10_000;
    /// <summary>CFL safety factor: dt = factor · coarse cell / fastest sound speed.</summary>
    public double Cfl { get; set; } = 0.5;
    /// <summary>Damping time of event gas flow (numerical / wall friction), s; damped energy returns as heat.</summary>
    public double FlowDampingTime { get; set; } = 0.01;
    public double MaxDt { get; set; } = 1e-3;
    public int MaxSteps { get; set; } = 200_000;
    /// <summary>Lattice free nodes must be slower than this (m/s) for a step to count as quiet.</summary>
    public double QuietSpeed { get; set; } = 1.0;
    /// <summary>A newly opened face still carrying a pressure difference above this at settle is a residual
    /// leak, handed to the slow layer as a steady vent source, Pa.</summary>
    public double LeakPressurePa { get; set; } = 1_000;
}

/// <summary>Explosion source (§4): heat plus the resulting pressure spike, deposited into the gas within
/// <see cref="Radius"/> coarse cells of (Cx, Cy) over <see cref="Duration"/> seconds.</summary>
public sealed class ExplosionSource
{
    public int Cx { get; init; }
    public int Cy { get; init; }
    public int Radius { get; init; } = 1;
    public double Energy { get; init; }
    public double Duration { get; init; } = 1e-3;
    public double Deposited { get; internal set; }
    public bool Finished => Deposited >= Energy;
}

/// <summary>
/// Laser source (§4): a ray from <see cref="Origin"/> (m) along <see cref="Direction"/> delivering
/// <see cref="Power"/> (W per metre of depth) for <see cref="Duration"/> s. The first non-empty cell on the
/// ray absorbs the fraction given by its emissivity (the rest is reflected and never enters the world).
/// Absorbed heat raises the cell's temperature; at the melting point its bonds lose all strength (thermal
/// softening), and at the boiling point the cell vaporises: it becomes empty and its mass and heat go into the
/// coarse field as that material's vapour species. The departing vapour gives the surface behind it a recoil
/// impulse m·v (v = vapour sound speed at the boiling point) along the beam, and that kinetic energy is taken
/// from the vapour's heat.
/// </summary>
public sealed class LaserSource
{
    public System.Numerics.Vector2 Origin { get; init; }
    public System.Numerics.Vector2 Direction { get; init; } = new(1, 0);
    public double Power { get; init; }
    public double Duration { get; init; }
    public double Elapsed { get; internal set; }
    public double Absorbed { get; internal set; }
    public bool Finished => Elapsed >= Duration;
}

/// <summary>
/// Event solver for one frame (§4, §5). The frame starts as the pre-roll window (seed chunk plus a one-chunk
/// halo), not the whole object. Each step: CFL dt from the fastest sound speed in the frame; sources deposit;
/// the frame's coarse gas takes one sound-speed-bounded relaxation pass; gas pressure loads the bond lattice
/// of the frame's structural cells, which may break bonds; unanchored pieces become Box2D shards. Any active
/// claimed chunk (pressure moved more than <see cref="EventSettings.GrowthPressurePa"/>) claims its eight
/// neighbours, so the front never reaches the frame edge, where the slow layer is the boundary condition
/// (faces to unclaimed chunks are closed for the event step and skipped by the slow step). Settles after
/// N quiet steps and hands off: newly opened faces still carrying flow become vent sources.
/// </summary>
public sealed class EventSolver
{
    private readonly World _world;
    private readonly Func<int, int, bool> _anchored;
    private readonly bool[] _claimed;
    private readonly Dictionary<(int, int), double> _p0 = new();
    private readonly Dictionary<(int cx, int cy, int dir), double> _open0 = new();
    private FractureSolver? _lattice;
    private (int x0, int y0, int x1, int y1) _latticeRect;
    private ConservationAudit.Totals _start;
    private readonly double _injectedAtStart;

    public EventFrame Frame { get; }
    public EventSettings Settings { get; } = new();
    public List<ExplosionSource> Sources { get; } = new();
    public List<LaserSource> Lasers { get; } = new();
    /// <summary>Cells vaporised, cells melted, vapour mass added (kg) and recoil impulse delivered so far (N·s/m).</summary>
    public int Vaporised { get; private set; }
    public int Melted { get; private set; }
    public double VapourMass { get; private set; }
    public System.Numerics.Vector2 RecoilImpulse { get; private set; }
    private readonly Dictionary<(int, int), FractureSolver.NodeState> _pending = new();
    private readonly Dictionary<(int, int, int), double> _plastic = new();
    /// <summary>Residual (permanent) lattice displacement of cells that stayed in the grid, m, at handoff.</summary>
    public Dictionary<(int x, int y), System.Numerics.Vector2> ResidualDisplacement { get; } = new();
    private readonly HashSet<(int, int)> _melted = new();
    private readonly Dictionary<(int, int), int> _freeSteps = new();
    private readonly List<(int x, int y, double fx, double fy, double remaining)> _recoils = new();
    /// <summary>A free lattice group that has interacted and then touched nothing for this many steps leaves
    /// the event as a Box2D shard.</summary>
    public int DetachAfterFreeSteps { get; set; } = 5;
    public List<Shard> Shards { get; } = new();
    public List<VentSource> HandedOffVents { get; } = new();
    /// <summary>Event time since t0, s.</summary>
    public double Time { get; private set; }
    public int Steps { get; private set; }
    public int BrokenBonds { get; private set; }
    public int QuietSteps { get; private set; }
    public double QuietTime { get; private set; }
    public bool Settled => QuietSteps >= Settings.SettleSteps && QuietTime >= Settings.SettleTime;
    public double Injected { get; private set; }
    public double MinDt { get; private set; } = double.PositiveInfinity;
    public double MaxDtUsed { get; private set; }
    /// <summary>Chunk count after each step (frame growth history).</summary>
    public List<int> ChunkHistory { get; } = new();
    /// <summary>Event time at which each chunk was claimed (0 for the pre-roll window), s.</summary>
    public Dictionary<(int cx, int cy), double> ClaimTime { get; } = new();

    private EventSolver(World world, EventFrame frame, Func<int, int, bool> anchored)
    {
        _world = world;
        Frame = frame;
        _anchored = anchored;
        _claimed = new bool[world.WidthInChunks * world.HeightInChunks];
        _start = ConservationAudit.Measure(world);
        _injectedAtStart = world.Events.InjectedEnergy;
        foreach (var c in frame.Chunks.ToArray()) Claim(c.cx, c.cy);
        frame.InitialChunkCount = frame.Chunks.Count;
        frame.State = EventFrameState.Running;
    }

    /// <summary>Opens a frame at sim time t0 around fine cell (x, y) (pre-roll window: its chunk plus halo).
    /// <paramref name="anchored"/> marks structural cells held fixed (the parent object's frame).</summary>
    public static EventSolver Open(World world, double t0, int x, int y, Func<int, int, bool> anchored, string reason)
    {
        var frame = world.Events.Raise(world, t0, reason, new[] { (x, y) });
        return new EventSolver(world, frame, anchored);
    }

    /// <summary>Opens a frame with anchors given as data; with <paramref name="record"/>, stores the first frame
    /// (full world snapshot at t0 plus every participant and source added before the first step) and, at
    /// handoff, the last frame (§7).</summary>
    public static EventSolver Open(World world, double t0, int x, int y, AnchorSpec anchors, string reason, bool record = false)
    {
        byte[]? snapshot = record ? WorldSnapshot.Full(world) : null;
        var ev = Open(world, t0, x, y, anchors.Predicate(world), reason);
        if (record)
            ev.Recording = new EventRecording
            {
                FirstFrame = new EventSetup
                {
                    EventId = ev.Frame.Id, T0 = t0, Seed = (x, y), Reason = reason, Anchors = anchors,
                    MaterialTableVersion = world.Materials.Version, World = snapshot!,
                },
            };
        return ev;
    }

    /// <summary>First / last frames of this event, if it is being recorded.</summary>
    public EventRecording? Recording { get; private set; }
    private bool _setupSealed;

    /// <summary>
    /// A body participant (§4): a w×h block of <paramref name="material"/> stamped into empty cells at (x0, y0),
    /// bonded to itself, entering the lattice with velocity v (m/s). Its motion is carried by the lattice
    /// (geometrically nonlinear springs plus penalty contact), so it can strike, pit or perforate a target.
    /// </summary>
    public void AddProjectile(ushort material, int x0, int y0, int w, int h, System.Numerics.Vector2 v, ushort componentId = 0)
    {
        if (_setupSealed) throw new InvalidOperationException("Participants must be added before the first step.");
        Recording?.FirstFrame.Projectiles.Add(new ProjectileSpec(material, x0, y0, w, h, v, componentId));
        for (int y = y0; y < y0 + h; y++)
            for (int x = x0; x < x0 + w; x++)
            {
                if (!_world.GetCell(x, y).IsEmpty) throw new InvalidOperationException($"Projectile cell ({x},{y}) is occupied.");
                _world.SetCell(x, y, material, componentId);
            }
        _world.BuildBonds(x0, y0, x0 + w, y0 + h);
        // The participant arrives from outside the scene: its mass and heat join the event's books.
        double added = 0, heat = 0;
        for (int y = y0; y < y0 + h; y++)
            for (int x = x0; x < x0 + w; x++)
            {
                var c = _world.GetCell(x, y);
                double m = _world.CellMass(c.MaterialId, 0);
                added += m; heat += m * _world.Materials[c.MaterialId].HeatCapacity * c.Temperature;
            }
        _start = new ConservationAudit.Totals(_start.Mass + added, _start.Energy + heat);
        for (int y = y0; y < y0 + h; y++)
            for (int x = x0; x < x0 + w; x++)
                _pending[(x, y)] = new FractureSolver.NodeState(0, 0, v.X, v.Y, false, false);
        int cx = x0 >> Chunk.Shift, cy = y0 >> Chunk.Shift;
        for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) Claim(cx + dx, cy + dy);
        _lattice = null;
    }

    public bool InFrameCoarse(int cx, int cy)
    {
        int kx = cx >> 3, ky = cy >> 3;
        return _world.HasChunkSlot(kx, ky) && _claimed[ky * _world.WidthInChunks + kx];
    }

    private bool Claim(int kx, int ky)
    {
        if (!_world.HasChunkSlot(kx, ky)) return false;
        int idx = ky * _world.WidthInChunks + kx;
        if (_claimed[idx]) return false;
        _claimed[idx] = true;
        Frame.Chunks.Add((kx, ky));
        ClaimTime[(kx, ky)] = Time;
        var gas = _world.Gas;
        int n = CoarseBlock.CellsPerSide;
        for (int ly = 0; ly < n; ly++)
        for (int lx = 0; lx < n; lx++)
        {
            int cx = kx * n + lx, cy = ky * n + ly;
            _p0[(cx, cy)] = gas.PressureAt(cx, cy);
            Snap(cx, cy, 0); Snap(cx, cy, 1); Snap(cx - 1, cy, 0); Snap(cx, cy - 1, 1);
        }
        SaveLattice();
        return true;

        void Snap(int cx, int cy, int dir)
        {
            if (!gas.InBounds(cx, cy) || _open0.ContainsKey((cx, cy, dir))) return;
            _open0[(cx, cy, dir)] = gas.FaceOpenFraction(cx, cy, dir);
        }
    }

    public void Step()
    {
        if (!_setupSealed)
        {
            _setupSealed = true;
            if (Recording != null)
            {
                var f = Recording.FirstFrame;
                foreach (var e in Sources) f.Explosions.Add(new ExplosionSpec(e.Cx, e.Cy, e.Radius, e.Energy, e.Duration));
                foreach (var l in Lasers) f.Lasers.Add(new LaserSpec(l.Origin, l.Direction, l.Power, l.Duration));
                EventRecording.CopySettings(Settings, f.Settings);
                f.DetachAfterFreeSteps = DetachAfterFreeSteps;
            }
        }
        var gas = _world.Gas;
        Func<int, int, bool> inFrame = InFrameCoarse;
        double c = Math.Max(gas.MaxSoundSpeed(inFrame), 1);
        double dt = Math.Min(Settings.MaxDt, Settings.Cfl * gas.CellSize / c);
        // Moving bodies in the lattice: no node may cross more than half a fine cell per step.
        double vBody = _lattice != null ? _lattice.MaxFreeSpeed()
            : _pending.Count > 0 ? _pending.Values.Max(p => Math.Sqrt(p.Vx * p.Vx + p.Vy * p.Vy)) : 0;
        if (vBody > 0) dt = Math.Min(dt, Settings.Cfl * _world.BaseCellSize / vBody);
        MinDt = Math.Min(MinDt, dt); MaxDtUsed = Math.Max(MaxDtUsed, dt);

        int vaporisedBefore = Vaporised, meltedBefore = Melted;
        foreach (var l in Lasers) Fire(l, dt);
        foreach (var s in Sources) Deposit(s, dt);
        gas.EventStep(inFrame, dt, Settings.FlowDampingTime);

        int broken = StepLattice(dt, out double latticeSpeed);
        if (_world.HasBodies && _world.Bodies.Shards.Count > 0) _world.Bodies.Step(dt);
        bool phaseChange = Vaporised != vaporisedBefore || Melted != meltedBefore;

        // Growth: an active chunk claims its neighbours (one-chunk halo ahead of the front).
        bool grew = false;
        foreach (var (kx, ky) in Frame.Chunks.ToArray())
        {
            if (!ChunkActive(kx, ky)) continue;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                grew |= Claim(kx + dx, ky + dy);
        }
        ChunkHistory.Add(Frame.Chunks.Count);

        bool sourcesDone = Sources.All(s => s.Finished) && Lasers.All(l => l.Finished);
        bool quiet = broken == 0 && !grew && sourcesDone && _recoils.Count == 0 && !phaseChange && latticeSpeed < Settings.QuietSpeed;
        QuietSteps = quiet ? QuietSteps + 1 : 0;
        QuietTime = quiet ? QuietTime + dt : 0;
        Time += dt;
        Steps++;

        var now = ConservationAudit.Measure(_world);
        string ctx = $"event {Frame.Id} step {Steps} (t0 + {Time:E3} s)";
        if (Math.Abs(now.Mass - _start.Mass) > ConservationAudit.RelativeTolerance * Math.Max(_start.Mass, 1e-30))
            throw new ConservationViolationException($"{ctx}: mass {_start.Mass:R} -> {now.Mass:R}");
        double allowed = _start.Energy + (_world.Events.InjectedEnergy - _injectedAtStart); // all frames' sources
        if (now.Energy - allowed > ConservationAudit.RelativeTolerance * Math.Abs(allowed))
            throw new ConservationViolationException($"{ctx}: energy {now.Energy:R} J exceeds start + injected {allowed:R} J");
        Stepped?.Invoke(this);
    }

    /// <summary>Raised after every event step (7a: the damage baseline samples peak temperatures here).</summary>
    public event Action<EventSolver>? Stepped;

    /// <summary>Runs until settled (or MaxSteps), then hands off. Returns true if it settled.</summary>
    public bool RunUntilSettled()
    {
        while (!Settled && Steps < Settings.MaxSteps) Step();
        bool settled = Settled;
        Handoff();
        return settled;
    }

    private void Deposit(ExplosionSource s, double dt)
    {
        if (s.Finished) return;
        double e = Math.Min(s.Energy - s.Deposited, s.Energy * dt / s.Duration);
        var gas = _world.Gas;
        var cells = new List<(int, int, double)>();
        double vol = 0;
        for (int y = s.Cy - s.Radius; y <= s.Cy + s.Radius; y++)
        for (int x = s.Cx - s.Radius; x <= s.Cx + s.Radius; x++)
        {
            if (!gas.InBounds(x, y) || gas.MassAt(x, y) <= 0) continue;
            double v = gas.VolumeAt(x, y);
            cells.Add((x, y, v)); vol += v;
        }
        if (vol <= 0) { s.Deposited = s.Energy; return; } // nothing to heat: source fizzles
        foreach (var (x, y, v) in cells) gas.AddEnergy(x, y, e * v / vol);
        s.Deposited += e;
        Injected += e;
        _world.Events.InjectedEnergy += e;
    }

    private bool ChunkActive(int kx, int ky)
    {
        var gas = _world.Gas;
        int n = CoarseBlock.CellsPerSide;
        for (int ly = 0; ly < n; ly++)
        for (int lx = 0; lx < n; lx++)
        {
            int cx = kx * n + lx, cy = ky * n + ly;
            if (Math.Abs(gas.PressureAt(cx, cy) - _p0[(cx, cy)]) > Settings.GrowthPressurePa) return true;
        }
        return false;
    }

    private void SaveLattice()
    {
        if (_lattice == null) return;
        foreach (var kv in _lattice.ExportState()) _pending[kv.Key] = kv.Value;
        foreach (var kv in _lattice.ExportPlastic()) _plastic[kv.Key] = kv.Value;
        _lattice = null;
    }

    private Func<int, int, bool> Supports => (x, y) => _anchored(x, y) || !InFrameFine(x, y);

    private int StepLattice(double dt, out double maxSpeed)
    {
        maxSpeed = 0;
        EnsureLattice();
        var lat = _lattice!;
        var gas = _world.Gas;
        double s = _world.BaseCellSize;
        bool any = false;
        foreach (var (x, y) in lat.FreeNodes)
        {
            double fx = 0, fy = 0;
            for (int d = 0; d < 4; d++)
            {
                int nx = x + (d == 0 ? 1 : d == 1 ? -1 : 0), ny = y + (d == 2 ? 1 : d == 3 ? -1 : 0);
                if (!_world.InBounds(nx, ny) || !_world.GetCell(nx, ny).IsEmpty) continue;
                double p = gas.PressureAt(nx / CoarseField.Factor, ny / CoarseField.Factor);
                fx += p * s * (x - nx); fy += p * s * (y - ny); // pushes from the gas into the cell
            }
            lat.SetExternalForce(x, y, fx, fy);
            any = true;
        }
        // Ablation recoil: a steady force on the backing cell while that cell's vapour departs.
        for (int k = _recoils.Count - 1; k >= 0; k--)
        {
            var (x, y, rfx, rfy, rem) = _recoils[k];
            double t = Math.Min(dt, rem);
            if (t > 0 && lat.FreeNodes.Contains((x, y)))
            {
                var f0 = lat.ExternalForceAt(x, y);
                lat.SetExternalForce(x, y, f0.fx + rfx * t / dt, f0.fy + rfy * t / dt);
                RecoilImpulse += new System.Numerics.Vector2((float)(rfx * t), (float)(rfy * t));
            }
            if (rem - t <= 0) _recoils.RemoveAt(k); else _recoils[k] = (x, y, rfx, rfy, rem - t);
        }
        if (!any) return 0;
        var r = lat.Run(dt);
        BrokenBonds += r.BrokenBonds;
        maxSpeed = lat.MaxFreeSpeed();

        // Large motion: claim the chunks moving lattice nodes have reached (debris AABB, plus halo).
        bool claimed = false;
        foreach (var (x, y) in lat.FreeNodes)
        {
            var u = lat.DisplacementAt(x, y);
            if (Math.Abs(u.X) < s && Math.Abs(u.Y) < s) continue;
            int px = (int)Math.Floor(((x + 0.5) * s + u.X) / s), py = (int)Math.Floor(((y + 0.5) * s + u.Y) / s);
            if (!_world.InBounds(px, py)) continue;
            int kx = px >> Chunk.Shift, ky = py >> Chunk.Shift;
            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) claimed |= ClaimNoSave(kx + dx, ky + dy);
        }

        // Fragments and participants that have interacted and then touched nothing for a few steps leave the
        // event as Box2D shards (at their displaced position, with their lattice momentum).
        var (rx0, ry0, rx1, ry1) = _latticeRect;
        bool detached = false;
        // While a source is still acting, its targets stay in the event (a laser keeps heating the same body).
        bool sourcesActive = Sources.Any(x => !x.Finished) || Lasers.Any(x => !x.Finished);
        foreach (var group in FractureSolver.BondedGroups(_world, rx0, ry0, rx1, ry1))
        {
            if (group.Any(c => Supports(c.x, c.y))) continue;
            bool interacted = false, touching = false;
            int minFree = int.MaxValue;
            foreach (var cell in group)
            {
                interacted |= lat.Interacted(cell.x, cell.y);
                bool t = lat.InContactLastRun(cell.x, cell.y);
                touching |= t;
                int n = t ? 0 : _freeSteps.GetValueOrDefault(cell) + 1;
                _freeSteps[cell] = n;
                minFree = Math.Min(minFree, n);
            }
            if (!interacted || touching || minFree < DetachAfterFreeSteps || sourcesActive) continue;
            Shards.Add(_world.Bodies.DetachGroup(lat, group, displaced: true));
            detached = true;
        }
        if (detached) _world.Bodies.RebuildStaticColliders();
        if (detached || claimed) SaveLattice();
        return r.BrokenBonds;
    }

    private void AddDamage(int x, int y, double fraction)
    {
        var chunk = _world.ChunkAt(x, y);
        if (chunk == null) return;
        ref var c = ref chunk.Cells[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)];
        int add = (int)Math.Round(Math.Min(1, fraction) * 65535 / 8); // one of the cell's 8 bonds
        c.Damage = (ushort)Math.Min(ushort.MaxValue, c.Damage + add);
    }

    private void EnsureLattice()
    {
        if (_lattice == null)
        {
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
            foreach (var (kx, ky) in Frame.Chunks)
            {
                x0 = Math.Min(x0, kx * Chunk.Size); y0 = Math.Min(y0, ky * Chunk.Size);
                x1 = Math.Max(x1, (kx + 1) * Chunk.Size); y1 = Math.Max(y1, (ky + 1) * Chunk.Size);
            }
            _latticeRect = (x0, y0, x1, y1);
            _lattice = new FractureSolver(_world, x0, y0, x1, y1, Supports) { Contacts = true, RelativeDamping = true };
            _lattice.ImportState(_pending);
            _lattice.ImportPlastic(_plastic);
            _pending.Clear();
        }
    }

    private bool ClaimNoSave(int kx, int ky)
    {
        var lat = _lattice;
        _lattice = null; // Claim would save; we save once below
        bool c = Claim(kx, ky);
        _lattice = lat;
        return c;
    }

    private void Fire(LaserSource l, double dt)
    {
        if (l.Finished) return;
        double step = Math.Min(dt, l.Duration - l.Elapsed);
        l.Elapsed += step;
        double s = _world.BaseCellSize;
        var dir = System.Numerics.Vector2.Normalize(l.Direction);
        // March the ray in quarter cells to the first non-empty cell.
        int hx = -1, hy = -1;
        for (double t = 0; t < 4 * (_world.WidthInCells + _world.HeightInCells); t += 0.25)
        {
            double px = l.Origin.X / s + dir.X * t, py = l.Origin.Y / s + dir.Y * t;
            int x = (int)Math.Floor(px), y = (int)Math.Floor(py);
            if (!_world.InBounds(x, y)) return;
            if (!_world.GetCell(x, y).IsEmpty) { hx = x; hy = y; break; }
        }
        if (hx < 0) return;
        var chunk = _world.ChunkAt(hx, hy)!;
        ref var c = ref chunk.Cells[Chunk.Index(hx & Chunk.Mask, hy & Chunk.Mask)];
        ref readonly var m = ref _world.Materials[c.MaterialId];
        double e = l.Power * step * m.Emissivity;
        double cellMass = m.Density * s * s;
        c.Temperature += e / (cellMass * m.HeatCapacity);
        l.Absorbed += e;
        Injected += e;
        _world.Events.InjectedEnergy += e;
        if (c.Temperature >= m.MeltingPointK && _melted.Add((hx, hy))) { Melted++; SaveLattice(); }
        if (c.Temperature < m.BoilingPointK) return;

        // Vaporise: cell → empty, its mass and heat → vapour species in the coarse field, recoil behind it.
        ushort mat = c.MaterialId;
        double heat = cellMass * m.HeatCapacity * c.Temperature;
        int sp = SpeciesTable.VapourOf(mat);
        ref readonly var vs = ref _world.Gas.Species[sp];
        double gamma = 1 + SpeciesTable.GasConstant / (vs.MolarMass * vs.Cv);
        double v = Math.Sqrt(gamma * SpeciesTable.GasConstant * m.BoilingPointK / vs.MolarMass);
        double ke = 0.5 * cellMass * v * v;
        if (ke > heat) { ke = heat; v = Math.Sqrt(2 * heat / cellMass); }
        SaveLattice();
        _world.SetCell(hx, hy, MaterialIds.Vacuum);
        _world.Gas.AddGasWithEnergy(hx / CoarseField.Factor, hy / CoarseField.Factor, sp, cellMass, heat - ke);
        Vaporised++;
        VapourMass += cellMass;
        // The vapour leaves back along the ray; the next solid cell along the beam takes the recoil.
        for (double t = 0.25; t < 3; t += 0.25)
        {
            int x = (int)Math.Floor(hx + 0.5 + dir.X * t), y = (int)Math.Floor(hy + 0.5 + dir.Y * t);
            if (!_world.InBounds(x, y) || (x == hx && y == hy)) continue;
            if (_world.GetCell(x, y).IsEmpty) continue;
            // Spread over the time this cell took to boil off at the current absorbed power.
            double j = cellMass * v;
            double tau = Math.Max(dt, cellMass * m.HeatCapacity * Math.Max(m.BoilingPointK - BondLimits.SofteningStartK, 1) / Math.Max(l.Power * m.Emissivity, 1e-30));
            _recoils.Add((x, y, j * dir.X / tau, j * dir.Y / tau, tau));
            break;
        }
    }

    /// <summary>Absolute sim time of this frame, s.</summary>
    public double AbsoluteTime => Frame.T0 + Time;

    /// <summary>True if the two frames' chunk sets overlap or touch (adjacent, including diagonally).</summary>
    public bool Touches(EventSolver other)
    {
        foreach (var (ax, ay) in Frame.Chunks)
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if (other.Frame.Chunks.Contains((ax + dx, ay + dy))) return true;
        return false;
    }

    /// <summary>
    /// §4.1 merge: the earlier t0 (or the larger frame if equal) survives; its window becomes the union (the
    /// absorbed frame's pre-event baselines are kept); sources and shards are unioned; the stricter CFL
    /// policy is used; the other frame is closed as merged-into and a merge record is written.
    /// Returns the survivor.
    /// </summary>
    public static EventSolver Merge(EventSolver a, EventSolver b)
    {
        bool aSurvives = a.Frame.T0 < b.Frame.T0 || (a.Frame.T0 == b.Frame.T0 && a.Frame.Chunks.Count >= b.Frame.Chunks.Count);
        var (s, o) = aSurvives ? (a, b) : (b, a);
        double t = Math.Max(s.AbsoluteTime, o.AbsoluteTime);
        s.Time = t - s.Frame.T0; // align the survivor's clock to the later of the two (≤ one step apart)
        foreach (var kv in o._p0) s._p0.TryAdd(kv.Key, kv.Value);
        foreach (var kv in o._open0) s._open0.TryAdd(kv.Key, kv.Value);
        foreach (var (kx, ky) in o.Frame.Chunks)
        {
            int idx = ky * s._world.WidthInChunks + kx;
            if (s._claimed[idx]) continue;
            s._claimed[idx] = true;
            s.Frame.Chunks.Add((kx, ky));
            s.ClaimTime[(kx, ky)] = s.Time;
        }
        // One-chunk halo around the combined window (claims snapshot baselines for any new chunks).
        foreach (var (kx, ky) in s.Frame.Chunks.ToArray())
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                s.Claim(kx + dx, ky + dy);
        s.Sources.AddRange(o.Sources);
        s.Shards.AddRange(o.Shards);
        s.Injected += o.Injected;
        s.BrokenBonds += o.BrokenBonds;
        s.Settings.Cfl = Math.Min(s.Settings.Cfl, o.Settings.Cfl);
        s.Settings.MaxDt = Math.Min(s.Settings.MaxDt, o.Settings.MaxDt);
        s.SaveLattice(); o.SaveLattice();
        foreach (var kv in o._pending) s._pending.TryAdd(kv.Key, kv.Value);
        s.Lasers.AddRange(o.Lasers);
        s.QuietSteps = 0; s.QuietTime = 0;
        o.Frame.State = EventFrameState.Closed;
        o.Frame.MergedInto = s.Frame.Id;
        s._mergedFrom.Add(o.Frame.Id);
        if (o.Recording != null)
            o.Recording.LastFrame = new EventHandoff { TEnd = t, EndReason = "MergedInto " + s.Frame.Id };
        o.Frame.TEnd = t;
        s._world.Events.Merges.Add(new FrameMerge(t, s.Frame.Id, o.Frame.Id, s.Frame.Chunks.ToArray()));
        return s;
    }

    private bool InFrameFine(int x, int y) => InFrameCoarse(x / CoarseField.Factor, y / CoarseField.Factor);

    /// <summary>§5 handoff: residual leaks (faces opened by the event that still carry a pressure difference)
    /// become steady vent sources in the slow layer, and the frame releases its chunks.</summary>
    public void Handoff()
    {
        Frame.State = EventFrameState.Settling;
        var gas = _world.Gas;
        gas.ThermaliseFlows();
        // Every lattice group no longer held by a support leaves as a shard at its displaced position.
        if (_pending.Count > 0 || _plastic.Count > 0) EnsureLattice(); // rebuild to stamp
        if (_lattice != null)
        {
            // Stamp (§5): plastic strain becomes ductile damage on the cells; residual displacement is recorded.
            foreach (var (ax, ay, bx, by, f) in _lattice.PlasticDamage())
            {
                AddDamage(ax, ay, f); AddDamage(bx, by, f);
            }
            foreach (var (x, y) in _lattice.FreeNodes)
            {
                var u = _lattice.DisplacementAt(x, y);
                if (u.LengthSquared() > 1e-12f) ResidualDisplacement[(x, y)] = u;
            }
            var (rx0, ry0, rx1, ry1) = _latticeRect;
            bool any = false;
            foreach (var group in FractureSolver.BondedGroups(_world, rx0, ry0, rx1, ry1))
            {
                if (group.Any(c => Supports(c.x, c.y))) continue;
                Shards.Add(_world.Bodies.DetachGroup(_lattice, group, displaced: true));
                any = true;
            }
            if (any) _world.Bodies.RebuildStaticColliders();
            _lattice = null;
        }
        foreach (var ((cx, cy, dir), open0) in _open0)
        {
            int bx = dir == 0 ? cx + 1 : cx, by = dir == 0 ? cy : cy + 1;
            if (!gas.InBounds(bx, by)) continue;
            double open = gas.FaceOpenFraction(cx, cy, dir);
            if (open <= open0 + 1e-9) continue;
            double pa = gas.PressureAt(cx, cy), pb = gas.PressureAt(bx, by);
            if (Math.Abs(pa - pb) <= Settings.LeakPressurePa) continue;
            var v = pa > pb
                ? new VentSource(cx, cy, bx, by, (open - open0) * gas.CellSize)
                : new VentSource(bx, by, cx, cy, (open - open0) * gas.CellSize);
            gas.Vents.Add(v);
            gas.SealFace(cx, cy, bx, by);
            HandedOffVents.Add(v);
        }
        Frame.State = EventFrameState.Closed;
        Frame.TEnd = Frame.T0 + Time;
        if (Recording != null)
        {
            var stamp = WorldSnapshot.Stamp(_world, Frame.Chunks);
            Recording.LastFrame = new EventHandoff
            {
                TEnd = Frame.TEnd,
                EndReason = !Settled ? "Aborted" : HandedOffVents.Count > 0 ? "VentHandoff" : "Settled",
                Stamp = stamp,
                StateHash = WorldSnapshot.Hash(stamp),
            };
            Recording.LastFrame.MergedFrom.AddRange(_mergedFrom);
            Recording.MergeLog.AddRange(_world.Events.Merges.Where(m => m.SurvivorId == Frame.Id));
        }
    }

    private readonly List<int> _mergedFrom = new();
}

/// <summary>
/// Runs several event frames at once (§4.1) on one sim-time axis: always steps the frame that is furthest
/// behind (each on its own CFL dt), merges any two running frames that overlap or touch, and hands off each
/// frame when it settles.
/// </summary>
public sealed class EventRunner
{
    public List<EventSolver> Running { get; } = new();
    public List<EventSolver> Finished { get; } = new();
    /// <summary>(absolute time, number of running frames) after each step.</summary>
    public List<(double t, int frames)> History { get; } = new();
    public int Steps { get; private set; }

    public void Add(EventSolver s) => Running.Add(s);

    public void Step()
    {
        var next = Running.MinBy(s => s.AbsoluteTime)!;
        next.Step();
        Steps++;
        bool merged;
        do
        {
            merged = false;
            for (int i = 0; i < Running.Count && !merged; i++)
            for (int j = i + 1; j < Running.Count && !merged; j++)
            {
                if (!Running[i].Touches(Running[j])) continue;
                var a = Running[i]; var b = Running[j];
                var survivor = EventSolver.Merge(a, b);
                Running.Remove(survivor == a ? b : a);
                merged = true;
            }
        } while (merged);
        foreach (var s in Running.Where(s => s.Settled).ToArray())
        {
            s.Handoff();
            Running.Remove(s);
            Finished.Add(s);
        }
        History.Add((Running.Count > 0 ? Running.Min(s => s.AbsoluteTime) : next.AbsoluteTime, Running.Count));
    }

    public bool RunUntilAllSettled(int maxSteps = 400_000)
    {
        while (Running.Count > 0 && Steps < maxSteps) Step();
        return Running.Count == 0;
    }
}
