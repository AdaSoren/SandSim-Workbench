using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SandSim.Core.Harness.GrokBuild;

/// <summary>
/// ISimHarness adapter over Grok Build's sim (model/grok-build). It only drives the sim's public API
/// (World, SlowLayer, CellularAutomaton, EventSolver/EventRunner, WorldSnapshot, DamageAssessment) and reads
/// its state; it changes no sim logic.
///
/// Mapping:
/// - View grid = the sim's fine cell grid (rung 0, BaseCellSize), same x/y indices. World metres in the
///   harness are y-up from the bottom-left; the sim's metres are y-down from the top-left, so y is flipped.
/// - Time: events run in EventRunner on their own CFL steps until every running frame reaches the target
///   time; the slow layer (dt 0.1 s, audited) then catches up; the CA ticks at 60 Hz while no frame runs.
/// - Projectiles are stamped cell by cell with EventSolver.AddProjectile (mass = material density x cell
///   area x 1 m depth); lasers are split into one sim ray per cell across the beam; blasts become an
///   ExplosionSource on the coarse gas grid.
/// - Sub-cell projectiles (round 2, Phase 6 rule): a projectile less than 2 cells across is launched by
///   refining a window around its path (RefinedWindow, K = 2..16 so it is ≥ 3 fine cells across); the event
///   runs in the window's fine world, which keeps its own slow layer, CA and event runner, couples its gas to
///   the scene across the window edge, and merges back when uniform and quiet. Overlays downsample the fine
///   cells onto the view grid.
/// - Injected mass/energy = the sim's own source counter (lasers, blasts) + what this adapter stamped
///   (projectile mass, heat and kinetic energy; brush edits).
/// </summary>
public sealed class GrokBuildHarness : ISimHarness
{
    public const double SlowDt = 0.1;
    public const double CaTickS = 1.0 / 60.0;

    private static readonly OverlayKind[] Supported =
    {
        OverlayKind.Material, OverlayKind.Temperature, OverlayKind.Pressure, OverlayKind.Density,
        OverlayKind.ComponentId, OverlayKind.Damage, OverlayKind.Speed, OverlayKind.ChunkDebug,
    };

    private static readonly SceneInfo[] SceneList = GrokBuildScenes.All.Select(s => new SceneInfo(s.Id, s.Description)).ToArray();

    private World _world = null!;
    private GrokScene _scene = null!;
    private SlowLayer _slow = null!;
    private EventRunner _runner = new();
    private readonly List<Ev> _events = new();
    private DamageBaseline? _baseline;
    private MaterialInfo[] _materials = Array.Empty<MaterialInfo>();
    private GridInfo _grid;
    private double _caClock;
    private double _injectedMass, _injectedEnergy;
    private int _projectileObjects;
    private int _nextEventId;
    /// <summary>Extension: step cap for an event frame in a refined window (it hands off there if not yet
    /// settled). Fine frames are slow (~0.1–0.2 s per event step in Debug for a 4x window) and the lattice
    /// clamped at the window edge rings, so they rarely meet the quiet rule; the impact itself is resolved in
    /// the first few hundred steps.</summary>
    public int RefinedMaxSteps { get; set; } = 1000;
    private double _mergedSourceEnergy, _mergedLost; // books of windows that merged back

    /// <summary>Gas below this density (kg/m³, about 0.1 % of sea-level air) has no temperature in the
    /// overlay (or <c>max_temperature</c>); see NOTES, round 2, finding (b).</summary>
    public const double GasTemperatureMinDensity = 1e-3;

    /// <summary>Largest refinement factor for a sub-cell projectile (fine cell = scene cell / K).</summary>
    public const int MaxRefine = 16;
    /// <summary>Largest fine world a refinement may create, cells.</summary>
    public const long MaxRefinedCells = 4_000_000;

    private sealed class Window
    {
        public RefinedWindow R = null!;
        public SlowLayer Slow = null!;
        public EventRunner Runner = new();
        public double CaClock, T0;
        public GridInfo Grid;
    }
    private readonly List<Window> _windows = new();
    private EventRunner? _launchRunner;
    private Window? _launchWin;

    /// <summary>Refined windows currently open (round 2), for tests and tools.</summary>
    public IReadOnlyList<RefinedWindow> RefinedWindows => _windows.Select(w => w.R).ToList();

    public GrokBuildHarness() => LoadScene("hull-section");

    public string Name => "grok-build";
    public IReadOnlyList<SceneInfo> Scenes => SceneList;
    public string? CurrentSceneId { get; private set; }
    public GridInfo Grid => _grid;
    public double SimTime { get; private set; }
    public double SuggestedDt => 0.02;
    public IReadOnlyList<MaterialInfo> Materials => _materials;
    public IReadOnlyList<OverlayKind> SupportedOverlays => Supported;
    /// <summary>The sim's world, for tests and tools that want more than the interface gives.</summary>
    public World World => _world;
    /// <summary>Message of the last failed step (e.g. the conservation audit's exception).</summary>
    public string? LastError { get; private set; }

    public void LoadScene(string sceneId)
    {
        var scene = GrokBuildScenes.All.FirstOrDefault(s => s.Id == sceneId)
                    ?? throw new ArgumentException($"Unknown scene '{sceneId}'. Known: {string.Join(", ", SceneList.Select(s => s.Id))}");
        _scene = scene;
        _world = scene.Build();
        _slow = new SlowLayer(_world, SlowDt);
        _runner = new EventRunner();
        _events.Clear();
        _baseline = null;
        _caClock = 0;
        _injectedMass = _injectedEnergy = 0;
        _projectileObjects = 0;
        _nextEventId = 0;
        _mergedSourceEnergy = _mergedLost = 0;
        _windows.Clear();
        SimTime = 0;
        LastError = null;
        CurrentSceneId = sceneId;
        _grid = new GridInfo(_world.WidthInCells, _world.HeightInCells, _world.BaseCellSize);
        var t = _world.Materials;
        _materials = new MaterialInfo[t.Count];
        for (int i = 0; i < t.Count; i++)
        {
            uint c = t[i].ColorRgba; // the sim packs R in the low byte
            _materials[i] = new MaterialInfo(i, t.NameOf(i),
                MaterialInfo.Pack((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24)));
        }
    }

    // ---------------------------------------------------------------- stepping

    public StepResult Step(double dt)
    {
        var r = new StepResult { Status = StepStatus.Ok, MinDtS = double.PositiveInfinity };
        if (!(dt > 0)) { r.MinDtS = 0; return r; }
        double target = SimTime + dt;
        try
        {
            // 1. Event frames (fast layer) until every running frame has reached the target time.
            StepFrames(_runner, target, ref r);
            foreach (var w in _windows) StepFrames(w.Runner, target, ref r);
            // 2. Slow layer (audited) and CA.
            int slowSteps = _slow.CatchUp(target);
            r.SubSteps += slowSteps;
            if (slowSteps > 0 && SlowDt < r.MinDtS) r.MinDtS = SlowDt;
            foreach (var w in _windows)
            {
                while (w.T0 + w.Slow.Time + 0.5 * SlowDt <= target)
                {
                    w.Slow.Step();
                    r.SubSteps++;
                    // Gas coupling across the window edge, only while neither side has a running frame (each
                    // frame audits its own world against its start). Audited here over both worlds.
                    if (_runner.Running.Count == 0 && w.Runner.Running.Count == 0)
                    {
                        var before = Sum(ConservationAudit.Measure(_world), ConservationAudit.Measure(w.R.Fine));
                        w.R.CoupleGas();
                        var after = Sum(ConservationAudit.Measure(_world), ConservationAudit.Measure(w.R.Fine));
                        ConservationAudit.Check(before, after, $"refined-window gas coupling (t = {SimTime:F2} s)");
                    }
                }
            }
            _caClock += dt;
            while (_caClock >= CaTickS)
            {
                _caClock -= CaTickS;
                if (_runner.Running.Count == 0)
                {
                    CellularAutomaton.Step(_world);
                    r.SubSteps++;
                }
            }
            foreach (var w in _windows)
            {
                w.CaClock += dt;
                while (w.CaClock >= CaTickS)
                {
                    w.CaClock -= CaTickS;
                    if (w.Runner.Running.Count == 0) { CellularAutomaton.Step(w.R.Fine); r.SubSteps++; }
                }
            }
            // 3. Coarsen windows back where uniform and quiet (6b rules); damaged ones stay fine.
            if (_runner.Running.Count == 0)
                foreach (var w in _windows.Where(w => w.Runner.Running.Count == 0).ToArray())
                    if (w.R.TryCoarsen())
                    {
                        _mergedSourceEnergy += w.R.Fine.Events.InjectedEnergy;
                        _mergedLost += w.Slow.RadiatedEnergy;
                        _windows.Remove(w);
                        RebuildForeign();
                    }
        }
        catch (ConservationViolationException e)
        {
            LastError = e.Message;
            r.Status = StepStatus.Failed;
        }
        r.AdvancedS = dt;
        SimTime = target;
        if (double.IsPositiveInfinity(r.MinDtS)) r.MinDtS = dt;
        return r;
    }

    private static ConservationAudit.Totals Sum(ConservationAudit.Totals a, ConservationAudit.Totals b) => new(a.Mass + b.Mass, a.Energy + b.Energy);

    private void StepFrames(EventRunner runner, double target, ref StepResult r)
    {
        while (runner.Running.Count > 0 && runner.Running.Min(s => s.AbsoluteTime) < target)
        {
            runner.Step();
            r.SubSteps++;
            foreach (var s in runner.Running)
                if (s.MinDt < r.MinDtS) r.MinDtS = s.MinDt;
            // EventRunner hands off only settled frames; RunUntilSettled also stops at MaxSteps. Do the same.
            foreach (var s in runner.Running.Where(s => s.Steps >= s.Settings.MaxSteps).ToArray())
            {
                s.Handoff();
                runner.Running.Remove(s);
                runner.Finished.Add(s);
            }
        }
    }

    /// <summary>The scene world treats every open window as foreign (its CA and conduction stay out).</summary>
    private void RebuildForeign()
    {
        var wins = _windows.Select(w => w.R).ToArray();
        _world.IsForeign = wins.Length == 0 ? null : (x, y) => { foreach (var w in wins) if (w.Contains(x, y)) return true; return false; };
    }

    private Window? WindowAt(int x, int y) => _windows.FirstOrDefault(w => w.R.Contains(x, y));

    // ---------------------------------------------------------------- events

    private sealed class Ev
    {
        public int Id;
        public string Kind = "", Name = "";
        public EventSolver Solver = null!;
        public EventRunner Runner = null!;
        public Window? Win;
        public double T0;
        public FrameSnapshot? First, Last;
    }

    public IReadOnlyList<EventStatus> Events => _events.Select(Status).ToList();

    private EventStatus Status(Ev e)
    {
        var s = e.Solver;
        var rec = s.Recording;
        var last = rec?.LastFrame;
        EventState state;
        int mergedInto = 0;
        double tEnd = double.NaN;
        if (e.Runner.Running.Contains(s)) state = EventState.Running;
        else if (last != null && last.EndReason.StartsWith("MergedInto", StringComparison.Ordinal))
        {
            state = EventState.MergedInto;
            int frameId = s.Frame.MergedInto ?? (int.TryParse(last.EndReason.AsSpan(11), out int m) ? m : 0);
            mergedInto = _events.FirstOrDefault(o => o.Runner == e.Runner && o.Solver.Frame.Id == frameId)?.Id ?? 0;
            tEnd = last.TEnd;
        }
        else
        {
            state = last?.EndReason == "Aborted" ? EventState.Aborted : EventState.Settled;
            tEnd = last?.TEnd ?? s.Frame.TEnd;
        }
        return new EventStatus(e.Id, e.Kind, e.Name, state, e.T0, tEnd, mergedInto,
            rec != null, last != null && last.Stamp.Length > 0);
    }

    public bool TryLaunchEvent(EventSpec spec, out int eventId, out string? error)
    {
        eventId = 0;
        error = null;
        _launchRunner = null; _launchWin = null;
        try
        {
            EventSolver? ev = spec switch
            {
                ProjectileSpec p => LaunchProjectile(p, out error),
                LaserSpec l => LaunchLaser(l, out error),
                BlastSpec b => LaunchBlast(b, out error),
                _ => Fail($"Unknown event type '{spec.Kind}'.", out error),
            };
            if (ev == null) return false;
            var runner = _launchRunner ?? _runner;
            runner.Add(ev);
            eventId = ++_nextEventId;
            _events.Add(new Ev { Id = eventId, Kind = spec.Kind, Name = string.IsNullOrEmpty(spec.Name) ? spec.Kind : spec.Name, Solver = ev, Runner = runner, Win = _launchWin, T0 = SimTime });
            return true;
        }
        catch (InvalidOperationException e)
        {
            error = "The sim refused the event: " + e.Message;
            return false;
        }
    }

    private static EventSolver? Fail(string message, out string? error) { error = message; return null; }

    private EventSolver Open(int seedX, int seedY, string reason) => Open(_world, _scene.Anchors(_world), seedX, seedY, reason);

    private EventSolver Open(World w, AnchorSpec anchors, int seedX, int seedY, string reason)
    {
        _baseline ??= DamageBaseline.Capture(_world, _scene.Enclosed(_world));
        var ev = EventSolver.Open(w, SimTime, seedX, seedY, anchors, reason, record: true);
        _scene.Tune(ev.Settings);
        if (w != _world)
        {
            // Refined frames: lattice steps are K times shorter on K² as many nodes, so settle on the quick rule
            // (the 4c plate tests') and cap the step count; gas keeps flowing in the window's slow layer after handoff.
            ev.Settings.SettleSteps = Math.Min(ev.Settings.SettleSteps, 20);
            ev.Settings.SettleTime = Math.Min(ev.Settings.SettleTime, 1e-3);
            ev.Settings.MaxSteps = Math.Min(ev.Settings.MaxSteps, RefinedMaxSteps);
        }
        _baseline.Watch(ev, w);
        return ev;
    }

    /// <summary>Adds a component to the scene world and every window (their registries stay id-aligned).</summary>
    private Component AddComponent(int objectId, string tag)
    {
        var c = _world.Components.Add(objectId, tag);
        foreach (var w in _windows)
            if (w.R.Fine.Components.Add(objectId, tag).Id != c.Id) throw new InvalidOperationException("component registries out of step");
        return c;
    }

    private bool OwnedByRunningFrame(int x, int y) => _world.Events.RunningOwnsChunk(x >> Chunk.Shift, y >> Chunk.Shift);

    /// <summary>Harness metres (y up) to the sim's metres (y down).</summary>
    private Vector2 ToSim(double x, double y) => new((float)(x - _grid.OriginXM), (float)(_grid.HeightM - (y - _grid.OriginYM)));

    private EventSolver? LaunchProjectile(ProjectileSpec p, out string? error)
    {
        error = null;
        if (p.MassKg != null || p.DensityKgM3 != null || p.ThicknessM != null)
            return Fail("Grok Build sets projectile mass from the material (density x cell area x 1 m depth); massKg, densityKgM3 and thicknessM overrides are not supported.", out error);
        string want = (p.Material ?? "").Trim().ToLowerInvariant();
        if (want == "steel") want = "wall"; // the sim's steel-like structural material is called "wall"
        int mat = -1;
        for (int i = 1; i < _world.Materials.Count; i++)
            if (string.Equals(_world.Materials.NameOf(i), want, StringComparison.OrdinalIgnoreCase)) mat = i;
        if (mat < 0)
            return Fail($"Unknown material '{p.Material}'. Known: {string.Join(", ", _materials.Skip(1).Select(m => m.Name))} (steel = wall).", out error);
        if (!_world.Materials[mat].IsStructural)
            return Fail($"Projectiles are lattice bodies in this sim; '{_world.Materials.NameOf(mat)}' is not structural.", out error);

        var placed = EventGeometry.Place(p, _grid);
        // Phase 6 rule: a projectile less than 2 cells across is launched by refining around its path.
        if (EventGeometry.MinExtentM(p) < 2 * _grid.CellSizeM && _grid.TryWorldToCellIndex(placed.StartX, placed.StartY, out int scx, out int scy))
            return LaunchRefined(p, mat, placed.StartX, placed.StartY, scx, scy, out error);
        if (placed.Problem != null)
            return Fail(placed.Problem, out error);
        if (placed.Cells.Any(c => WindowAt(c.X, c.Y) != null))
            return Fail("Projectile start is inside a refined window; launch it from outside, or launch a sub-cell projectile (it refines its own path).", out error);
        return Stamp(_world, _grid, _scene.Anchors(_world), p, mat, placed, "harness projectile", out error);
    }

    private EventSolver? Stamp(World world, GridInfo grid, AnchorSpec anchors, ProjectileSpec p, int mat, ProjectilePlacement placed, string reason, out string? error)
    {
        error = null;
        var cells = placed.Cells;
        var (sx, sy) = (placed.StartX, placed.StartY);
        foreach (var (x, y) in cells)
        {
            if (!world.GetCell(x, y).IsEmpty)
                return Fail($"Projectile start overlaps matter at cell ({x},{y}); start it further from the target.", out error);
            if (world.Events.RunningOwnsChunk(x >> Chunk.Shift, y >> Chunk.Shift))
                return Fail("Projectile start is inside a running event frame.", out error);
        }

        var (vx, vy) = EventGeometry.ProjectileVelocity(p);
        var comp = AddComponent(1000 + ++_projectileObjects, string.IsNullOrEmpty(p.Name) ? "projectile" : p.Name);
        var ev = Open(world, anchors, cells[0].X, cells[0].Y, reason);
        // Bottom-to-top, right-to-left so each new cell finds its +x / +y neighbours and bonds to them.
        double mass = 0, heat = 0, ke = 0;
        var m = world.Materials[mat];
        foreach (var (x, y) in cells.OrderByDescending(c => c.Y).ThenByDescending(c => c.X))
        {
            var (wx, wy) = grid.CellCentreToWorld(x, y);
            double rx = wx - sx, ry = wy - sy;
            double cvx = vx - p.SpinRadS * ry, cvy = vy + p.SpinRadS * rx; // v + w x r, y up
            ev.AddProjectile((ushort)mat, x, y, 1, 1, new Vector2((float)cvx, (float)-cvy), comp.Id);
            double cm = world.CellMass((ushort)mat, 0);
            mass += cm;
            heat += cm * m.HeatCapacity * world.GetCell(x, y).Temperature;
            ke += 0.5 * cm * (cvx * cvx + cvy * cvy);
        }
        _injectedMass += mass;
        _injectedEnergy += heat + ke;
        return ev;
    }

    /// <summary>
    /// Round 2: refine a window around the projectile's path (start to first matter along its velocity, plus a
    /// margin) by the smallest power of two K that makes it ≥ 3 fine cells across, then launch it there.
    /// </summary>
    private EventSolver? LaunchRefined(ProjectileSpec p, int mat, double sx, double sy, int scx, int scy, out string? error)
    {
        error = null;
        double cs = _grid.CellSizeM, ext = EventGeometry.MinExtentM(p);
        if (!(ext > 0)) return Fail("Projectile has no size.", out error);
        int k = 2;
        while (k < MaxRefine && ext / (cs / k) < 3) k *= 2;
        if (ext / (cs / k) < 2)
            return Fail($"Projectile ({ext * 1000:0.###} mm across) is too small even refined {MaxRefine}x (fine cell {cs / MaxRefine * 1000:0.###} mm); the limit is 2 fine cells across.", out error);
        var (vx, vy) = EventGeometry.ProjectileVelocity(p);
        double speed = Math.Sqrt(vx * vx + vy * vy);
        int hx = scx, hy = scy;
        if (speed > 0 && FirstHit(sx, sy, vx / speed, vy / speed, null, stopAtWindow: true) is { } hit) (hx, hy) = hit;
        double size = p.Shape switch
        {
            ProjectileShape.Circle => 2 * p.RadiusM,
            ProjectileShape.Polygon when p.Vertices.Count > 0 => 2 * p.Vertices.Max(v => Math.Sqrt(v[0] * v[0] + v[1] * v[1])),
            _ => Math.Sqrt(p.LengthM * p.LengthM + p.WidthM * p.WidthM),
        };
        int reach = (int)Math.Ceiling(size / cs) + 2;
        const int margin = 6; // scene cells around the path (crater, spall, frame growth; the window is clamped there)
        var (x0, y0, x1, y1) = RefinedWindow.Align(_world, k, Math.Min(scx, hx) - margin - reach, Math.Min(scy, hy) - margin - reach,
            Math.Max(scx, hx) + margin + reach + 1, Math.Max(scy, hy) + margin + reach + 1);
        var win = _windows.FirstOrDefault(w => w.R.Intersects(x0, y0, x1, y1));
        if (win != null && !(win.R.K == k && win.R.X0 <= x0 && win.R.Y0 <= y0 && win.R.X1 >= x1 && win.R.Y1 >= y1))
            return Fail($"The path needs a {k}x refined window ({x0},{y0})–({x1},{y1}) that overlaps an existing {win.R.K}x window " +
                        $"({win.R.X0},{win.R.Y0})–({win.R.X1},{win.R.Y1}); wait until it merges back, or use a size that needs the same refinement inside it.", out error);
        if (win == null)
        {
            if ((long)(x1 - x0) * (y1 - y0) * k * k > MaxRefinedCells)
                return Fail($"The path is too long to refine {k}x (window {(x1 - x0) * cs:0.##} x {(y1 - y0) * cs:0.##} m would be over {MaxRefinedCells:N0} fine cells); start it closer to the target.", out error);
            for (int cy = y0 >> Chunk.Shift; cy <= (y1 - 1) >> Chunk.Shift; cy++)
                for (int cx = x0 >> Chunk.Shift; cx <= (x1 - 1) >> Chunk.Shift; cx++)
                    if (_world.Events.RunningOwnsChunk(cx, cy))
                        return Fail("The region to refine is inside a running event frame; wait until it settles.", out error);
            _baseline ??= DamageBaseline.Capture(_world, _scene.Enclosed(_world));
            var r = RefinedWindow.Refine(_world, k, x0, y0, x1, y1);
            win = new Window
            {
                R = r, Slow = new SlowLayer(r.Fine, SlowDt), T0 = SimTime,
                Grid = new GridInfo(r.Fine.WidthInCells, r.Fine.HeightInCells, cs / k, _grid.OriginXM + r.X0 * cs, _grid.OriginYM + (_grid.Height - r.Y1) * cs),
            };
            _windows.Add(win);
            RebuildForeign();
        }
        var placed = EventGeometry.Place(p, win.Grid);
        if (placed.Problem != null) return Fail("In the refined window: " + placed.Problem, out error);
        var a = _scene.Anchors(_world);
        var R = win.R;
        var rects = a.Rects.Select(q => (Math.Max(0, (q.x0 - R.X0) * R.K), Math.Max(0, (q.y0 - R.Y0) * R.K),
                Math.Min(R.Fine.WidthInCells, (q.x1 - R.X0) * R.K), Math.Min(R.Fine.HeightInCells, (q.y1 - R.Y0) * R.K)))
            .Where(q => q.Item3 > q.Item1 && q.Item4 > q.Item2).ToArray();
        var anchors = new AnchorSpec(a.Materials, rects, a.RectMaterial) { BorderWidth = 2 };
        var ev = Stamp(R.Fine, win.Grid, anchors, p, mat, placed, $"harness projectile (refined {R.K}x)", out error);
        if (ev != null) { _launchRunner = win.Runner; _launchWin = win; }
        return ev;
    }

    private EventSolver? LaunchLaser(LaserSpec l, out string? error)
    {
        error = null;
        var (dx, dy) = EventGeometry.Direction(l.DirectionDeg);
        double cs = _grid.CellSizeM;
        int rays = Math.Max(1, (int)Math.Round(l.BeamWidthM / cs));
        double duration = l.Continuous ? 1e9 : l.PulseDurationS;
        if (!(duration > 0)) return Fail("Pulse duration must be > 0.", out error);
        var origins = new List<(double X, double Y)>();
        (int x, int y)? seed = null;
        for (int i = 0; i < rays; i++)
        {
            double off = rays == 1 ? 0 : (i - (rays - 1) * 0.5) * (l.BeamWidthM / rays);
            double ox = l.OriginXM - dy * off, oy = l.OriginYM + dx * off;
            origins.Add((ox, oy));
            var hit = FirstHit(ox, oy, dx, dy, l.RangeM);
            if (_hitWindow) return Fail("The beam reaches a refined window (opened by a sub-cell projectile); lasers into refined regions are not supported yet. Wait until it merges back.", out error);
            if (hit != null && (seed == null || i == rays / 2)) seed = hit;
        }
        if (seed == null) return Fail("The beam hits no matter in the grid.", out error);
        var ev = Open(seed.Value.x, seed.Value.y, "harness laser");
        var dir = new Vector2((float)dx, (float)-dy);
        foreach (var (ox, oy) in origins)
            ev.Lasers.Add(new LaserSource { Origin = ToSim(ox, oy), Direction = dir, Power = l.PowerW / rays, Duration = duration });
        return ev;
    }

    private bool _hitWindow;

    private (int x, int y)? FirstHit(double ox, double oy, double dx, double dy, double? range, bool stopAtWindow = false)
    {
        _hitWindow = false;
        double max = range ?? EventGeometry.RayExitDistance(ox, oy, dx, dy, _grid);
        double step = 0.25 * _grid.CellSizeM;
        for (double t = 0; t <= max; t += step)
        {
            if (!_grid.TryWorldToCellIndex(ox + dx * t, oy + dy * t, out int x, out int y))
            {
                if (t > 0) continue;
                continue;
            }
            if (WindowAt(x, y) != null) { _hitWindow = true; if (stopAtWindow) return (x, y); return null; }
            if (!_world.GetCell(x, y).IsEmpty) return (x, y);
        }
        return null;
    }

    private EventSolver? LaunchBlast(BlastSpec b, out string? error)
    {
        error = null;
        if (!_grid.TryWorldToCellIndex(b.CenterXM, b.CenterYM, out int x, out int y))
            return Fail("Blast centre is outside the grid.", out error);
        if (!(b.EnergyJ > 0)) return Fail("Blast energy must be > 0.", out error);
        int radius = Math.Max(1, (int)Math.Round(b.RadiusM / (CoarseField.Factor * _grid.CellSizeM)));
        int rc = (radius + 1) * CoarseField.Factor;
        if (_windows.Any(w => w.R.Intersects(x - rc, y - rc, x + rc, y + rc)))
            return Fail("The blast is at or next to a refined window (opened by a sub-cell projectile); blasts into refined regions are not supported yet. Wait until it merges back.", out error);
        var ev = Open(x, y, "harness blast");
        ev.Sources.Add(new ExplosionSource
        {
            Cx = x / CoarseField.Factor, Cy = y / CoarseField.Factor, Radius = radius,
            Energy = b.EnergyJ, Duration = Math.Max(b.DurationS, 1e-4),
        });
        return ev;
    }

    public FrameSnapshot? GetEventFrame(int eventId, EventFrameWhich which)
    {
        var e = _events.FirstOrDefault(v => v.Id == eventId);
        var rec = e?.Solver.Recording;
        if (e == null || rec == null) return null;
        if (which == EventFrameWhich.First)
        {
            if (e.First != null) return e.First;
            var w = WorldSnapshot.Read(rec.FirstFrame.World);
            foreach (var p in rec.FirstFrame.Projectiles) // participants are stamped after the snapshot
                for (int y = p.Y0; y < p.Y0 + p.H; y++)
                    for (int x = p.X0; x < p.X0 + p.W; x++)
                        w.SetCell(x, y, p.Material, p.ComponentId);
            return e.First = Snapshot(w, rec.FirstFrame.T0, e.Solver, e.Win?.R);
        }
        var last = rec.LastFrame;
        if (last == null || last.Stamp.Length == 0) return null;
        if (e.Last != null) return e.Last;
        var lw = WorldSnapshot.Read(rec.FirstFrame.World);
        WorldSnapshot.Apply(lw, last.Stamp);
        return e.Last = Snapshot(lw, last.TEnd, e.Solver, e.Win?.R);
    }

    /// <summary>A frame on the view grid. For an event in a refined window, <paramref name="w"/> is the fine
    /// world's frame, drawn (downsampled) over the scene's current state.</summary>
    private FrameSnapshot Snapshot(World w, double t, EventSolver s, RefinedWindow? win)
    {
        var snap = new FrameSnapshot(t, _grid);
        foreach (var kind in Supported)
        {
            if (kind == OverlayKind.ChunkDebug) continue;
            var data = new float[_grid.CellCount];
            if (win == null ? ReadOverlay(w, kind, data) : ReadOverlay(_world, kind, data) && Downsample(win, w, kind, data)) snap.Overlays[kind] = data;
        }
        int id = _events.FirstOrDefault(e => e.Solver == s)?.Id ?? s.Frame.Id;
        foreach (var (cx, cy) in s.Frame.Chunks)
            snap.Rects.Add(FrameRect(cx, cy, win, id));
        if (win != null) snap.Rects.Add(new DebugRect(win.X0, win.Y0, win.X1 - win.X0, win.Y1 - win.Y0, DebugRectKind.RefinedWindow, win.K));
        return snap;
    }

    private static DebugRect FrameRect(int cx, int cy, RefinedWindow? win, int id)
    {
        if (win == null) return new DebugRect(cx << Chunk.Shift, cy << Chunk.Shift, Chunk.Size, Chunk.Size, DebugRectKind.EventFrame, id);
        int n = Math.Max(1, Chunk.Size / win.K);
        return new DebugRect(win.X0 + cx * n, win.Y0 + cy * n, n, n, DebugRectKind.EventFrame, id);
    }

    /// <summary>Fine overlay of a window, downsampled onto the view grid: categorical kinds take the most common
    /// non-empty value if at least a quarter of the K × K block is non-empty (so a 2 × 2-fine-cell bullet still
    /// shows); temperature, damage and speed take the max; pressure and density the mean.</summary>
    private bool Downsample(RefinedWindow win, World fine, OverlayKind kind, Span<float> dest)
    {
        var buf = new float[fine.WidthInCells * fine.HeightInCells];
        if (!ReadOverlay(fine, kind, buf)) return false;
        int k = win.K, fw = fine.WidthInCells;
        var counts = new Dictionary<float, int>();
        for (int y = win.Y0; y < win.Y1; y++)
        for (int x = win.X0; x < win.X1; x++)
        {
            int bx = (x - win.X0) * k, by = (y - win.Y0) * k;
            float v;
            if (kind is OverlayKind.Material or OverlayKind.ChunkDebug or OverlayKind.ComponentId)
            {
                counts.Clear();
                int solid = 0;
                for (int dy = 0; dy < k; dy++)
                    for (int dx = 0; dx < k; dx++)
                    {
                        int i = (by + dy) * fw + bx + dx;
                        if (fine.GetCell(bx + dx, by + dy).IsEmpty && !(buf[i] > 0)) continue;
                        solid++;
                        counts[buf[i]] = counts.GetValueOrDefault(buf[i]) + 1;
                    }
                // Any matter in the block shows (mode of the non-empty fine cells), so sub-cell bodies stay
                // visible on the view grid; sub-cell gaps (a crack, a small pit) do not show.
                v = solid > 0 && counts.Count > 0 ? counts.MaxBy(c => c.Value).Key : 0;
            }
            else
            {
                bool mean = kind is OverlayKind.Pressure or OverlayKind.Density;
                double acc = mean ? 0 : double.NegativeInfinity; int n = 0;
                for (int dy = 0; dy < k; dy++)
                    for (int dx = 0; dx < k; dx++)
                    {
                        float f = buf[(by + dy) * fw + bx + dx];
                        if (float.IsNaN(f)) continue;
                        n++;
                        acc = mean ? acc + f : Math.Max(acc, f);
                    }
                v = n == 0 ? float.NaN : (float)(mean ? acc / n : acc);
            }
            dest[y * _grid.Width + x] = v;
        }
        return true;
    }

    // ---------------------------------------------------------------- overlays

    public OverlayInfo DescribeOverlay(OverlayKind kind) => kind switch
    {
        OverlayKind.Material => new(kind, "material id", true, 0, _materials.Length, false),
        OverlayKind.ChunkDebug => new(kind, "material id", true, 0, _materials.Length, false),
        OverlayKind.ComponentId => new(kind, "component id", true, 0, 16, false),
        OverlayKind.Temperature => new(kind, "K (cells; gas where empty)", false, 200, 3000, false),
        OverlayKind.Pressure => new(kind, "Pa (gas, coarse 8x8 cells)", false, 1, 2e5, true),
        OverlayKind.Density => new(kind, "kg/m3 (material; gas where empty)", false, 0.01, 20000, true),
        OverlayKind.Damage => new(kind, "fraction (cell damage / 65535)", false, 0, 1, false),
        OverlayKind.Speed => new(kind, "m/s (rigid shards only)", false, 0.1, 1000, true),
        _ => new(kind, "", false, 0, 1, false),
    };

    public bool ReadOverlay(OverlayKind kind, Span<float> dest)
    {
        if (!ReadOverlay(_world, kind, dest)) return false;
        foreach (var w in _windows) Downsample(w.R, w.R.Fine, kind, dest);
        return true;
    }

    private bool ReadOverlay(World w, OverlayKind kind, Span<float> dest)
    {
        int W = w.WidthInCells, H = w.HeightInCells;
        if (Array.IndexOf(Supported, kind) < 0 || dest.Length < W * H) return false;
        var mats = w.Materials;
        var gas = w.Gas;
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                var chunk = w.ChunkAt(x, y);
                int i = Chunk.Index(x & Chunk.Mask, y & Chunk.Mask);
                Cell c = chunk == null ? default : chunk.Cells[i];
                float v;
                switch (kind)
                {
                    case OverlayKind.Material:
                    case OverlayKind.ChunkDebug:
                        v = c.MaterialId; break;
                    case OverlayKind.ComponentId:
                        v = chunk == null ? 0 : chunk.ComponentIds[i]; break;
                    case OverlayKind.Damage:
                        v = c.IsEmpty ? float.NaN : c.Damage / 65535f; break;
                    case OverlayKind.Speed:
                        v = float.NaN; break;
                    case OverlayKind.Temperature:
                        if (!c.IsEmpty) v = (float)c.Temperature;
                        else
                        {
                            int gx = x / CoarseField.Factor, gy = y / CoarseField.Factor;
                            // Round 2 (finding b): a thin gas front running into vacuum carries next to no mass, and
                            // its temperature (energy / mass) is not meaningful there (it read up to ~33,000 K at
                            // 1e-10 kg/m3). Below GasTemperatureMinDensity it shows as vacuum (NaN).
                            double vol = gas.VolumeAt(gx, gy), m = gas.MassAt(gx, gy);
                            v = m > 1e-12 && vol > 0 && m / vol >= GasTemperatureMinDensity ? (float)gas.TemperatureAt(gx, gy) : float.NaN;
                        }
                        break;
                    case OverlayKind.Pressure:
                        v = c.IsEmpty ? (float)gas.PressureAt(x / CoarseField.Factor, y / CoarseField.Factor) : float.NaN; break;
                    case OverlayKind.Density:
                        if (!c.IsEmpty) v = mats[c.MaterialId].Density;
                        else
                        {
                            int gx = x / CoarseField.Factor, gy = y / CoarseField.Factor;
                            double vol = gas.VolumeAt(gx, gy);
                            v = vol > 0 ? (float)(gas.MassAt(gx, gy) / vol) : 0f;
                        }
                        break;
                    default: v = float.NaN; break;
                }
                dest[y * W + x] = v;
            }
        }
        // Rigid shards live off-grid: draw their cells at their current pose (as WorldRenderer does).
        if (w.HasBodies)
        {
            double cs = w.BaseCellSize;
            foreach (var shard in w.Bodies.Shards)
            {
                float speed = shard.Velocity.Length();
                for (int k = 0; k < shard.Cells.Length; k++)
                {
                    var p = shard.ToWorld(shard.LocalCentres[k]);
                    int x = (int)Math.Floor(p.X / cs), y = (int)Math.Floor(p.Y / cs);
                    if ((uint)x >= (uint)W || (uint)y >= (uint)H) continue;
                    ref readonly var c = ref shard.Cells[k];
                    dest[y * W + x] = kind switch
                    {
                        OverlayKind.Material or OverlayKind.ChunkDebug => c.MaterialId,
                        OverlayKind.ComponentId => shard.ComponentIds[k],
                        OverlayKind.Damage => c.Damage / 65535f,
                        OverlayKind.Speed => speed,
                        OverlayKind.Temperature => (float)c.Temperature,
                        OverlayKind.Density => mats[c.MaterialId].Density,
                        _ => float.NaN,
                    };
                }
            }
        }
        return true;
    }

    public void ReadDebugRects(List<DebugRect> dest)
    {
        foreach (var chunk in _world.Chunks)
        {
            int x0 = chunk.ChunkX << Chunk.Shift, y0 = chunk.ChunkY << Chunk.Shift;
            dest.Add(new DebugRect(x0, y0, Chunk.Size, Chunk.Size, chunk.IsSleeping ? DebugRectKind.ChunkSleeping : DebugRectKind.ChunkAwake));
            if (chunk.NextMaxX >= 0)
                dest.Add(new DebugRect(x0 + chunk.NextMinX, y0 + chunk.NextMinY,
                    chunk.NextMaxX - chunk.NextMinX + 1, chunk.NextMaxY - chunk.NextMinY + 1, DebugRectKind.DirtyRect));
        }
        foreach (var s in _runner.Running)
            foreach (var (cx, cy) in s.Frame.Chunks)
                dest.Add(FrameRect(cx, cy, null, _events.FirstOrDefault(e => e.Solver == s)?.Id ?? s.Frame.Id));
        foreach (var w in _windows)
        {
            dest.Add(new DebugRect(w.R.X0, w.R.Y0, w.R.X1 - w.R.X0, w.R.Y1 - w.R.Y0, DebugRectKind.RefinedWindow, w.R.K));
            foreach (var s in w.Runner.Running)
                foreach (var (cx, cy) in s.Frame.Chunks)
                    dest.Add(FrameRect(cx, cy, w.R, _events.FirstOrDefault(e => e.Solver == s)?.Id ?? 0));
        }
    }

    public CellInfo InspectCell(int x, int y)
    {
        var win = WindowAt(x, y);
        if (win == null) return InspectCell(_world, _runner, x, y, x, y, 1);
        // Refined: report the fine cell at the centre of the view cell's K x K block; mass is the whole block's.
        int k = win.R.K, bx = (x - win.R.X0) * k, by = (y - win.R.Y0) * k;
        var info = InspectCell(win.R.Fine, win.Runner, bx + k / 2, by + k / 2, x, y, k);
        double mass = 0;
        for (int dy = 0; dy < k; dy++)
            for (int dx = 0; dx < k; dx++)
            {
                var c = win.R.Fine.GetCell(bx + dx, by + dy);
                if (!c.IsEmpty) mass += win.R.Fine.CellMass(c.MaterialId, 0);
            }
        info.MassKg = mass;
        return info;
    }

    private CellInfo InspectCell(World world, EventRunner runner, int x, int y, int viewX, int viewY, int refine)
    {
        var _world = world; var _runner = runner;
        var info = new CellInfo { X = viewX, Y = viewY, VelocityXMs = double.NaN, VelocityYMs = double.NaN, MassKg = double.NaN, PressurePa = double.NaN, RefineFactor = refine };
        var chunk = _world.ChunkAt(x, y);
        if (chunk == null) return info;
        var c = chunk.Cells[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)];
        var m = _world.Materials[c.MaterialId];
        int gx = x / CoarseField.Factor, gy = y / CoarseField.Factor;
        info.MaterialId = c.MaterialId;
        info.ComponentId = chunk.ComponentIds[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)];
        info.BodyId = c.BodyId;
        info.Rung = 1 << chunk.Rung;
        info.Flags = c.Flags;
        var owner = _runner.Running.FirstOrDefault(s => s.Frame.Chunks.Contains((x >> Chunk.Shift, y >> Chunk.Shift)));
        info.EventId = owner == null ? 0 : _events.FirstOrDefault(e => e.Solver == owner)?.Id ?? owner.Frame.Id;
        info.Damage = c.Damage / 65535.0;
        info.PressurePa = _world.Gas.PressureAt(gx, gy);
        if (c.IsEmpty)
        {
            double vol = _world.Gas.VolumeAt(gx, gy), gm = _world.Gas.MassAt(gx, gy);
            info.TemperatureK = gm > 1e-12 ? _world.Gas.TemperatureAt(gx, gy) : double.NaN;
            info.DensityKgM3 = vol > 0 ? gm / vol : 0;
            info.MassKg = 0;
        }
        else
        {
            info.TemperatureK = c.Temperature;
            info.DensityKgM3 = m.Density;
            info.MassKg = _world.CellMass(c.MaterialId, chunk.Rung);
        }
        return info;
    }

    // ---------------------------------------------------------------- brush

    public int Paint(in PaintOp op)
    {
        int changed = 0, r = Math.Max(0, op.RadiusCells);
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
        bool structural = false;
        for (int y = op.CenterY - r; y <= op.CenterY + r; y++)
        {
            for (int x = op.CenterX - r; x <= op.CenterX + r; x++)
            {
                if (!_world.InBounds(x, y) || (x - op.CenterX) * (x - op.CenterX) + (y - op.CenterY) * (y - op.CenterY) > r * r) continue;
                if (OwnedByRunningFrame(x, y)) continue; // the event owns these cells until it hands off
                if (WindowAt(x, y) != null) continue; // refined window: its cells live in the fine world (not painted)
                var old = _world.GetCell(x, y);
                double oldMass = old.IsEmpty ? 0 : _world.CellMass(old.MaterialId, 0);
                double oldHeat = oldMass * _world.Materials[old.MaterialId].HeatCapacity * old.Temperature;
                switch (op.Kind)
                {
                    case PaintKind.SetMaterial:
                        if (op.MaterialId <= 0 || op.MaterialId >= _world.Materials.Count || old.MaterialId == op.MaterialId) continue;
                        _world.SetCell(x, y, (ushort)op.MaterialId, 0, old.IsEmpty ? SandSim.Core.Scenes.RoomTemperature : old.Temperature);
                        structural |= _world.Materials[op.MaterialId].IsStructural;
                        break;
                    case PaintKind.SetVacuum:
                        if (old.IsEmpty) continue;
                        _world.SetCell(x, y, MaterialIds.Vacuum);
                        break;
                    case PaintKind.AddHeat:
                        if (old.IsEmpty) continue;
                        var chunk = _world.ChunkAt(x, y)!;
                        chunk.Cells[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)].Temperature = Math.Max(1.0, old.Temperature + op.DeltaTemperatureK);
                        _world.MarkDirty(x, y);
                        break;
                    default: continue;
                }
                var now = _world.GetCell(x, y);
                double newMass = now.IsEmpty ? 0 : _world.CellMass(now.MaterialId, 0);
                _injectedMass += newMass - oldMass;
                _injectedEnergy += newMass * _world.Materials[now.MaterialId].HeatCapacity * now.Temperature - oldHeat;
                changed++;
                x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y);
            }
        }
        if (changed > 0 && structural)
            _world.BuildBonds(Math.Max(0, x0 - 1), Math.Max(0, y0 - 1), Math.Min(_world.WidthInCells, x1 + 2), Math.Min(_world.HeightInCells, y1 + 2));
        return changed;
    }

    // ---------------------------------------------------------------- audit and metrics

    public AuditTotals ReadAudit()
    {
        var t = ConservationAudit.Measure(_world);
        double sourceEnergy = _world.Events.InjectedEnergy, lost = _slow.RadiatedEnergy;
        foreach (var w in _windows)
        {
            t = Sum(t, ConservationAudit.Measure(w.R.Fine));
            sourceEnergy += w.R.Fine.Events.InjectedEnergy;
            lost += w.Slow.RadiatedEnergy;
        }
        return new AuditTotals
        {
            SimTimeS = SimTime,
            MassKg = t.Mass,
            EnergyJ = t.Energy,
            InjectedMassKg = _injectedMass,
            InjectedEnergyJ = sourceEnergy + _injectedEnergy + _mergedSourceEnergy,
            EnergyLostJ = lost + _mergedLost,
        };
    }

    public void ReadMetrics(IDictionary<string, double> dest)
    {
        var worlds = new List<World> { _world };
        worlds.AddRange(_windows.Select(w => w.R.Fine));
        double gasMass = 0, air = 0, vented = 0, offScene = 0, radiated = _slow.RadiatedEnergy + _mergedLost;
        int bonds = 0, shards = 0; double shardMass = 0, shardKe = 0;
        foreach (var w in worlds)
        {
            gasMass += w.Gas.TotalMass(); air += w.Gas.TotalSpeciesMass(SpeciesTable.Air);
            vented += w.Gas.VentedMass; offScene += w.Gas.OffSceneMass;
            bonds += w.CountBonds();
            if (w.HasBodies)
                foreach (var s in w.Bodies.Shards)
                {
                    shards++;
                    shardMass += s.Mass;
                    shardKe += 0.5 * s.Mass * s.Velocity.LengthSquared();
                }
        }
        foreach (var w in _windows) radiated += w.Slow.RadiatedEnergy;
        dest["gas_mass_kg"] = gasMass;
        dest["vapour_mass_kg"] = gasMass - air;
        dest["vented_mass_kg"] = vented;
        dest["off_scene_mass_kg"] = offScene;
        dest["bonds"] = bonds; // fine bonds count individually
        dest["radiated_j"] = radiated;
        dest["slow_steps"] = _slow.Steps;
        dest["running_frames"] = _runner.Running.Count + _windows.Sum(w => w.Runner.Running.Count);
        dest["event_steps"] = _runner.Steps + _windows.Sum(w => w.Runner.Steps);
        dest["shards"] = shards;
        dest["shard_mass_kg"] = shardMass;
        dest["shard_ke_j"] = shardKe;
        dest["refined_windows"] = _windows.Count;
        if (_windows.Count > 0) dest["refine_factor_max"] = _windows.Max(w => w.R.K);
        if (_baseline != null && _events.Count > 0)
        {
            var report = DamageAssessment.Assess(_world, RefinedWindows, _baseline, _events[^1].Id, SimTime);
            foreach (var d in report.Components)
            {
                string key = d.Tag.Replace(' ', '_').ToLowerInvariant();
                dest[$"damage_{key}"] = d.DamageFraction;
                dest[$"bonds_broken_frac_{key}"] = d.FractionBondsBroken;
                dest[$"cells_lost_frac_{key}"] = d.FractionCellsLost;
                if (!double.IsNaN(d.PressureCurrent)) dest[$"pressure_pa_{key}"] = d.PressureCurrent;
            }
        }
    }

    public void Dispose()
    {
        _runner.Running.Clear();
        _events.Clear();
        _windows.Clear();
    }
}
