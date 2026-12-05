using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>
/// <see cref="ISimHarness"/> adapter over <see cref="Simulation"/>. Reports only
/// what the sim actually has: events are refused until Phase 4.
/// </summary>
public sealed class SandSimHarness : ISimHarness
{
    public const string HarnessName = "sandsim";

    private readonly MaterialTable _table;
    private readonly SceneLibrary _library;
    private readonly List<MaterialInfo> _materials = new();
    private readonly List<SceneInfo> _scenes = new();
    private readonly List<EventStatus> _events = new();
    private readonly Dictionary<int, string> _eventNames = new();

    /// <summary>Mirror the simulation's event frames into the harness event list.</summary>
    private void RefreshEvents()
    {
        _events.Clear();
        foreach (var f in _sim.Frames)
        {
            var state = f.Status switch
            {
                EventFrameStatus.Running => EventState.Running,
                EventFrameStatus.Merged => EventState.MergedInto,
                EventFrameStatus.Settled => EventState.Settled,
                _ => EventState.Pending,
            };
            double tEnd = f.Status is EventFrameStatus.Settled or EventFrameStatus.Merged ? f.SettledAtS : double.NaN;
            _events.Add(new EventStatus(f.Id, f.Cause, _eventNames.GetValueOrDefault(f.Id, f.Cause), state, f.RaisedAtS, tEnd, f.MergedIntoId,
                StoredState(f.Id, EventFrameWhich.First) != null, StoredState(f.Id, EventFrameWhich.Last) != null));
        }
    }
    private Simulation _sim = null!;

    private static readonly OverlayKind[] Supported =
    {
        OverlayKind.Material, OverlayKind.Temperature, OverlayKind.Pressure, OverlayKind.Density, OverlayKind.ComponentId,
        OverlayKind.Damage, OverlayKind.Speed, OverlayKind.ChunkDebug,
    };

    public SandSimHarness()
    {
        _table = MaterialTable.LoadDefault();
        _library = SceneLibrary.LoadDefault(_table);
        for (int i = 0; i < _table.Count; i++)
            _materials.Add(new MaterialInfo(i, _table.Name(i), _table[i].ColorRgba));
        foreach (var e in _library.Entries)
            _scenes.Add(new SceneInfo(e.Id, e.Description));
        LoadScene(_scenes[0].Id);
    }

    public string Name => HarnessName;
    public IReadOnlyList<SceneInfo> Scenes => _scenes;
    public string? CurrentSceneId { get; private set; }
    public GridInfo Grid { get; private set; }
    public double SimTime => _sim.SimTime;
    public double SuggestedDt => 0.1;
    public IReadOnlyList<MaterialInfo> Materials => _materials;
    public IReadOnlyList<OverlayKind> SupportedOverlays => Supported;
    public IReadOnlyList<EventStatus> Events => _events;

    /// <summary>The live simulation (for tests and tools that want more than the harness surface).</summary>
    public Simulation Simulation => _sim;
    public World World => _sim.World;
    /// <summary>Message of the last failed step (audit violation), or null.</summary>
    public string? LastError { get; private set; }

    public void LoadScene(string sceneId)
    {
        _sim?.Bodies.Dispose();
        _sim = _library.CreateSimulation(sceneId);
        var world = _sim.World;
        _events.Clear();
        _eventNames.Clear();
        _frameCache.Clear();
        CurrentSceneId = sceneId;
        Grid = new GridInfo(world.WidthCells, world.HeightCells, world.BaseCellSizeM);
    }

    public StepResult Step(double dt)
    {
        if (!(dt > 0) || double.IsInfinity(dt))
            return new StepResult { Status = StepStatus.Failed };
        try
        {
            _sim.Step(dt);
        }
        catch (ConservationViolationException ex)
        {
            LastError = ex.Message;
            RefreshEvents();
            return new StepResult { Status = StepStatus.Failed, AdvancedS = 0 };
        }
        RefreshEvents();
        return new StepResult { Status = StepStatus.Ok, SubSteps = _sim.LastSubSteps, AdvancedS = dt, MinDtS = _sim.LastMinDt };
    }

    public OverlayInfo DescribeOverlay(OverlayKind kind)
    {
        var (min, max, log) = OverlayColorizer.DefaultRange(kind);
        string units = kind switch
        {
            OverlayKind.Temperature => "K",
            OverlayKind.Pressure => "Pa",
            OverlayKind.Density => "kg/m^3",
            OverlayKind.Damage => "0-1",
            OverlayKind.Speed => "m/s",
            _ => "id",
        };
        return new OverlayInfo(kind, units, OverlayColorizer.IsCategorical(kind), min, max, log);
    }

    public bool ReadOverlay(OverlayKind kind, Span<float> dest)
    {
        var w = World;
        if (dest.Length < w.WidthCells * w.HeightCells) throw new ArgumentException("Destination too small.", nameof(dest));
        if (Array.IndexOf(Supported, kind) < 0) return false;
        for (int y = 0; y < w.HeightCells; y++)
        {
            for (int x = 0; x < w.WidthCells; x++)
            {
                int i = w.Index(x, y);
                ref Cell c = ref w.Cells[i];
                float v;
                switch (kind)
                {
                    case OverlayKind.Material:
                    case OverlayKind.ChunkDebug:
                        v = c.Material;
                        break;
                    case OverlayKind.ComponentId:
                        v = w.ComponentIds[i];
                        break;
                    case OverlayKind.Damage:
                        v = c.Material == 0 ? float.NaN : c.Damage;
                        break;
                    case OverlayKind.Temperature:
                        v = c.Material != 0 ? (float)c.TemperatureK : GasOr(x, y, n => _sim.Gas.NodeTemperature(n));
                        break;
                    case OverlayKind.Pressure:
                        v = c.Material != 0 ? float.NaN : GasOr(x, y, n => _sim.Gas.NodePressure(n));
                        break;
                    case OverlayKind.Density:
                        v = c.Material != 0 ? (float)_table[c.Material].DensityKgM3 : GasOr(x, y, n => _sim.Gas.NodeDensity(n));
                        break;
                    case OverlayKind.Speed:
                        v = c.Material != 0 ? MathF.Sqrt(c.VxMs * c.VxMs + c.VyMs * c.VyMs) : GasOr(x, y, n => _sim.Gas.NodeFlowSpeed(n));
                        break;
                    default:
                        return false;
                }
                dest[y * w.WidthCells + x] = v;
            }
        }
        return true;
    }

    /// <summary>A gas quantity at an empty cell, NaN where it is vacuum.</summary>
    private float GasOr(int x, int y, Func<int, double> f)
    {
        int n = _sim.Gas.NodeAt(x, y);
        return n < 0 || _sim.Gas.IsVacuum(n) ? float.NaN : (float)f(n);
    }

    public void ReadDebugRects(List<DebugRect> dest)
    {
        var w = World;
        foreach (var ch in w.Chunks)
        {
            int x = ch.Cx * World.ChunkSize, y = ch.Cy * World.ChunkSize;
            int cw = Math.Min(World.ChunkSize, w.WidthCells - x), chh = Math.Min(World.ChunkSize, w.HeightCells - y);
            bool awake = ch.Awake != 0 || ch.HasNext;
            dest.Add(new DebugRect(x, y, cw, chh, awake ? DebugRectKind.ChunkAwake : DebugRectKind.ChunkSleeping, ch.Rung));
            if (ch.HasNext)
            {
                int rx = x + ch.NextMinX, ry = y + ch.NextMinY;
                int rw = Math.Min(ch.NextMaxX - ch.NextMinX + 1, w.WidthCells - rx), rh = Math.Min(ch.NextMaxY - ch.NextMinY + 1, w.HeightCells - ry);
                if (rw > 0 && rh > 0)
                    dest.Add(new DebugRect(rx, ry, rw, rh, DebugRectKind.DirtyRect));
            }
        }
        // Running event frames: one outline per owned chunk.
        foreach (var f in _sim.Frames)
        {
            if (f.Status != EventFrameStatus.Running) continue;
            foreach (int c in f.Chunks)
            {
                var ch = w.Chunks[c];
                int x = ch.Cx * World.ChunkSize, y = ch.Cy * World.ChunkSize;
                dest.Add(new DebugRect(x, y, Math.Min(World.ChunkSize, w.WidthCells - x), Math.Min(World.ChunkSize, w.HeightCells - y), DebugRectKind.EventFrame, f.Id));
            }
        }
    }

    public CellInfo InspectCell(int x, int y)
    {
        var w = World;
        if (!w.InBounds(x, y)) throw new ArgumentOutOfRangeException(nameof(x), $"Cell ({x}, {y}) is outside the grid.");
        var r = w.Report(x, y);
        ref Cell c = ref w.CellAt(x, y);
        bool empty = c.Material == 0;
        var gas = _sim.Gas;
        int node = gas.NodeAt(x, y);
        bool hasGas = empty && node >= 0 && !gas.IsVacuum(node);
        return new CellInfo
        {
            X = x, Y = y, MaterialId = r.MaterialId, ComponentId = r.ComponentId, BodyId = r.BodyId, Rung = r.Rung,
            Flags = (uint)r.Flags, EventId = 0,
            TemperatureK = !empty ? r.TemperatureK : hasGas ? gas.NodeTemperature(node) : double.NaN,
            PressurePa = hasGas ? gas.NodePressure(node) : 0,
            DensityKgM3 = !empty ? _table[c.Material].DensityKgM3 : hasGas ? gas.NodeDensity(node) : 0,
            Damage = c.Damage,
            VelocityXMs = c.VxMs, VelocityYMs = c.VyMs,
            MassKg = r.MassKg,
        };
    }

    public int Paint(in PaintOp op)
    {
        var w = World;
        _sim.Thermal.WakeAll();
        int changed = 0, r = Math.Max(0, op.RadiusCells);
        for (int y = op.CenterY - r; y <= op.CenterY + r; y++)
        {
            for (int x = op.CenterX - r; x <= op.CenterX + r; x++)
            {
                if (!w.InBounds(x, y)) continue;
                int ddx = x - op.CenterX, ddy = y - op.CenterY;
                if (ddx * ddx + ddy * ddy > r * r) continue;
                if (PaintCell(w, x, y, op)) changed++;
            }
        }
        return changed;
    }

    private bool PaintCell(World w, int x, int y, in PaintOp op)
    {
        ref Cell c = ref w.CellAt(x, y);
        int rung = w.RungAt(x, y);
        switch (op.Kind)
        {
            case PaintKind.SetMaterial:
                if (op.MaterialId < 0 || op.MaterialId >= _table.Count || c.Material == op.MaterialId) return false;
                RemoveBooked(w, x, y);
                if (op.MaterialId != 0)
                {
                    w.SetCell(x, y, op.MaterialId, 0);
                    double m = w.CellMass(op.MaterialId, rung);
                    w.InjectedMassKg += m;
                    w.InjectedEnergyJ += w.CellEnergy(x, y, w.CellAt(x, y), m);
                }
                w.MarkDirtyAround(x, y);
                return true;
            case PaintKind.AddHeat:
            {
                if (c.Material == 0) return false;
                double m = w.CellMass(c.Material, rung);
                double before = c.TemperatureK;
                c.TemperatureK = Math.Max(1.0, c.TemperatureK + op.DeltaTemperatureK);
                w.InjectedEnergyJ += m * _table[c.Material].SpecificHeatJKgK * (c.TemperatureK - before);
                w.MarkDirtyAround(x, y);
                return true;
            }
            case PaintKind.SetVacuum:
                if (c.Material == 0)
                {
                    _sim.Gas.EnsureTopology();
                    var (gm, ge) = _sim.Gas.RemoveAt(x, y);
                    if (gm <= 0) return false;
                    w.InjectedMassKg -= gm;
                    w.InjectedEnergyJ -= ge;
                    return true;
                }
                RemoveBooked(w, x, y);
                w.MarkDirtyAround(x, y);
                return true;
            default:
                return false;
        }
    }

    private static void RemoveBooked(World w, int x, int y)
    {
        ref Cell c = ref w.CellAt(x, y);
        if (c.Material == 0) return;
        double m = w.CellMass(c.Material, w.RungAt(x, y));
        w.InjectedMassKg -= m;
        w.InjectedEnergyJ -= w.CellEnergy(x, y, c, m);
        w.SetCell(x, y, 0);
    }

    public bool TryLaunchEvent(EventSpec spec, out int eventId, out string? error)
    {
        eventId = -1;
        error = null;
        if (spec is BlastSpec blast)
        {
            // An explosion source opens a local event frame (Phase 4a). The deposit radius is at least
            // one cell, and the release at least 0.1 ms (the gas field cannot resolve a shorter one).
            double r = Math.Max(blast.RadiusM, World.BaseCellSizeM);
            if (!(blast.EnergyJ > 0))
            {
                error = "A blast needs a positive EnergyJ.";
                return false;
            }
            var f = _sim.Events.Explode(blast.CenterXM, blast.CenterYM, r, blast.EnergyJ, Math.Max(blast.DurationS, 1e-4));
            eventId = f.Id;
            _eventNames[f.Id] = string.IsNullOrEmpty(blast.Name) ? "blast" : blast.Name;
            RefreshEvents();
            return true;
        }
        if (spec is ProjectileSpec ps)
        {
            double cell = World.BaseCellSizeM;
            var place = EventGeometry.Place(ps, Grid);
            if (EventGeometry.MinExtentM(ps) < cell)
            {
                // 6b: smaller than a cell is launched, not refused: the sim refines around its path
                // and meets it with a sub-cell lattice. Only a start off the grid is a problem.
                if (!Grid.TryWorldToCellIndex(place.StartX, place.StartY, out _, out _))
                {
                    error = $"Projectile start ({place.StartX:G4}, {place.StartY:G4}) m is outside the scene (cell size {cell * 100:0.##} cm).";
                    return false;
                }
            }
            else if (place.Problem != null) { error = place.Problem; return false; }
            var (vx, vy) = EventGeometry.ProjectileVelocity(ps);
            var outline = EventGeometry.WorldOutline(ps, place.StartX, place.StartY);
            var f = _sim.Events.LaunchProjectile(outline, place.StartX, place.StartY, vx, vy, ps.Material, out error, ps.Name);
            if (f == null) return false;
            eventId = f.Id;
            _eventNames[f.Id] = string.IsNullOrEmpty(ps.Name) ? "projectile" : ps.Name;
            RefreshEvents();
            return true;
        }
        if (spec is LaserSpec ls)
        {
            if (!(ls.PowerW > 0)) { error = "A laser needs a positive PowerW."; return false; }
            double duration = ls.Continuous ? double.PositiveInfinity : Math.Max(ls.PulseDurationS, 1e-6);
            var f = _sim.Events.FireLaser(ls.OriginXM, ls.OriginYM, ls.DirectionDeg, ls.PowerW, ls.BeamWidthM, duration, ls.AbsorptivityHint, ls.RangeM ?? double.PositiveInfinity);
            eventId = f.Id;
            _eventNames[f.Id] = string.IsNullOrEmpty(ls.Name) ? "laser" : ls.Name;
            RefreshEvents();
            return true;
        }
        error = $"'{spec.Kind}' events are not supported by this sim.";
        return false;
    }

    /// <summary>
    /// The stored world state behind an event's first / last frame (5a). A merged event's last
    /// frame is its survivor's (the state the merged event handed off into).
    /// </summary>
    private SimState? StoredState(int eventId, EventFrameWhich which)
    {
        if (!_sim.Recordings.TryGetValue(eventId, out var r)) return null;
        if (which == EventFrameWhich.First) return r.FirstFrame;
        for (int guard = 0; r.MergedIntoId != 0 && guard < 64; guard++)
            if (!_sim.Recordings.TryGetValue(r.MergedIntoId, out r!)) return null;
        return r.LastFrame;
    }

    private readonly Dictionary<(int, EventFrameWhich), FrameSnapshot> _frameCache = new();

    /// <summary>§9 damage report of an event: the one written at handoff, or recomputed now if <paramref name="now"/>.</summary>
    public DamageReport? GetDamageReport(int eventId, bool now = false) =>
        now ? _sim.AssessDamage(eventId) : _sim.Recordings.GetValueOrDefault(eventId)?.Damage;

    /// <summary>The stored recording of an event (first / last frame, launches, steps), or null.</summary>
    public EventRecording? GetRecording(int eventId) => _sim.Recordings.GetValueOrDefault(eventId);

    public FrameSnapshot? GetEventFrame(int eventId, EventFrameWhich which)
    {
        var state = StoredState(eventId, which);
        if (state == null) return null;
        if (_frameCache.TryGetValue((eventId, which), out var cached) && cached.SimTime == state.SimTime) return cached;
        // Render the stored state through this harness's overlay code on a scratch copy of the scene.
        var live = _sim;
        var scratch = _library.CreateSimulation(CurrentSceneId!);
        try
        {
            scratch.RestoreState(state);
            _sim = scratch;
            var snap = FrameSnapshot.Capture(this);
            _frameCache[(eventId, which)] = snap;
            return snap;
        }
        finally
        {
            _sim = live;
            scratch.Dispose();
        }
    }

    public AuditTotals ReadAudit()
    {
        var w = World;
        var (mass, energy) = _sim.Totals();
        return new AuditTotals
        {
            SimTimeS = w.SimTime, MassKg = mass, EnergyJ = energy,
            InjectedMassKg = w.InjectedMassKg, InjectedEnergyJ = w.InjectedEnergyJ, EnergyLostJ = w.EnergyLostJ,
        };
    }

    public void ReadMetrics(IDictionary<string, double> dest)
    {
        var w = World;
        dest["awake_chunks"] = w.AwakeChunkCount();
        dest["ca_substeps"] = _sim.LastSubSteps;
        dest["ca_moves"] = _sim.Ca.LastMoves;
        dest["off_scene_mass_kg"] = w.OffSceneMassKg;
        dest["gas_nodes"] = _sim.Gas.NodeCount;
        dest["gas_substeps"] = _sim.Gas.LastSubSteps;
        dest["gas_mass_kg"] = _sim.Gas.TotalMass();
        for (int s = 0; s < _sim.Gas.SpeciesCount; s++)
        {
            double m = _sim.Gas.TotalSpeciesMass(s);
            if (m > 0) dest["gas_mass_" + _sim.Gas.Species[s].Name.Replace('-', '_') + "_kg"] = m;
        }
        dest["audit_violations"] = _sim.Audit.Violations;
        dest["bonds_intact"] = w.CountBonds();
        dest["rigid_bodies"] = _sim.Bodies.Bodies.Count;
        dest["event_frames"] = _sim.Frames.Count;
        int running = 0, owned = 0;
        foreach (var f in _sim.Frames) if (f.Status == EventFrameStatus.Running) { running++; owned += f.Chunks.Count; }
        dest["event_frames_running"] = running;
        dest["event_frame_chunks"] = owned;
        // §9: the latest damage report written at a handoff, one damage fraction per component tag.
        DamageReport? latest = null;
        foreach (var r in _sim.Recordings.Values) if (r.Damage != null && (latest == null || r.Damage.T >= latest.T)) latest = r.Damage;
        if (latest != null)
            foreach (var c in latest.Components)
            {
                string tag = string.IsNullOrEmpty(c.Tag) ? $"component_{c.ComponentId}" : c.Tag;
                dest[$"damage_fraction_{tag}"] = c.DamageFraction;
                dest[$"mass_lost_fraction_{tag}"] = c.FractionMassLost;
            }
        dest["structure_max_stress_ratio"] = _sim.Structure.MaxRatio;
        dest["structure_max_creep_damage"] = _sim.Structure.MaxCreepDamage;
        double vented = 0, ventRate = 0;
        foreach (var v in _sim.Gas.Vents) { vented += v.MassVentedKg; ventRate += v.LastRateKgS; }
        if (_sim.Gas.Vents.Count > 0)
        {
            dest["vent_mass_kg"] = vented;
            dest["vent_rate_kg_s"] = ventRate;
        }
        dest["thermal_active_chunks"] = _sim.Thermal.LastActiveChunks;
        dest["thermal_substeps"] = _sim.Thermal.LastSubSteps;
        dest["energy_radiated_j"] = w.EnergyLostJ;
        double maxT = 0;
        foreach (var c in w.Cells) if (c.Material != 0 && c.TemperatureK > maxT) maxT = c.TemperatureK;
        dest["max_cell_temperature_k"] = maxT;
    }

    public void Dispose()
    {
        _sim?.Bodies.Dispose();
    }
}
