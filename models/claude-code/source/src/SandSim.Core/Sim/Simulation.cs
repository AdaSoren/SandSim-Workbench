using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>
/// Orchestrates the solvers over one shared <see cref="World"/> on one sim-time axis:
/// the CA (CFL-limited sub-steps) and the slow layer (coarse gas field, fixed large dt),
/// with a conservation audit after every slow step and every outer step.
/// </summary>
public sealed class Simulation : IDisposable
{
    /// <summary>Releases the Box2D world (a slot in Box2D's static world pool).</summary>
    public void Dispose() => Bodies.Dispose();

    /// <summary>Default slow-layer step, s (§3: 0.1–1 s).</summary>
    public const double DefaultSlowDt = 0.1;

    private double _slowAccum;

    public Simulation(World world, uint seed = 12345, int gasBlockSize = 8)
    {
        World = world;
        Ca = new CaSolver(seed);
        Gas = new GasField(world, gasBlockSize);
        Thermal = new ThermalSolver();
        Audit = new ConservationAudit();
        Bodies = new RigidBodies(world);
        world.BodyTotals = Bodies.Totals;
        Structure = new SlowStructure(world);
        Events = new EventSolver(this);
    }

    /// <summary>The event solver (Phase 4): local frames stepped at an adaptive CFL step.</summary>
    public EventSolver Events { get; }

    internal void RaiseFrameEvent(EventFrame f) => FrameRaised?.Invoke(f);

    public World World { get; }
    public CaSolver Ca { get; }
    public GasField Gas { get; }
    public ThermalSolver Thermal { get; }
    public ConservationAudit Audit { get; }
    /// <summary>Rigid shards (Box2D), 3b.</summary>
    public RigidBodies Bodies { get; }
    /// <summary>Slow-layer bond-stress and creep check (3c).</summary>
    public SlowStructure Structure { get; }
    /// <summary>Event frames raised so far (Phase 3c: stub frames for slow-layer failures).</summary>
    public List<EventFrame> Frames { get; } = new();
    /// <summary>Cap on quasi-static cascade rounds in one stub frame (the rest continues next slow step).</summary>
    public int MaxCascadeRounds { get; set; } = 100;
    /// <summary>Raised when a new event frame opens.</summary>
    public event Action<EventFrame>? FrameRaised;

    /// <summary>
    /// A slow-layer failure opens a small event frame around the failing bonds (stub until
    /// Phase 4). Inside it: break the bonds, re-solve the static load and break whatever is now
    /// overloaded until nothing more fails, then hand detached pieces to the rigid-body layer.
    /// </summary>
    private void RaiseDelayedFailure(List<BondFailure> failures)
    {
        const int halo = 4;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var f0 = failures[0];
        var frame = new EventFrame
        {
            Id = Frames.Count + 1, Cause = "delayed-failure", RaisedAtS = World.SimTime,
            X0 = f0.X, Y0 = f0.Y, X1 = f0.X, Y1 = f0.Y,
        };
        BeginRecording(frame, CaptureState(), null, replayable: false);
        Frames.Add(frame);
        FrameRaised?.Invoke(frame);
        int broken = 0, rounds = 0;
        double firstRatio = 0;
        foreach (var f in failures) firstRatio = Math.Max(firstRatio, f.Ratio);
        var round = failures;
        var crack = new HashSet<(int X, int Y)>();
        while (round.Count > 0 && rounds < MaxCascadeRounds)
        {
            foreach (var f in round)
            {
                if (World.BreakBond(f.X, f.Y, f.Dx, f.Dy)) broken++;
                crack.Add((f.X, f.Y));
                crack.Add((f.X + f.Dx, f.Y + f.Dy));
                frame.Include(f.X, f.Y, halo);
                frame.Include(f.X + f.Dx, f.Y + f.Dy, halo);
            }
            rounds++;
            round = Structure.FailingNow(crack);
        }
        frame.X0 = Math.Max(0, frame.X0); frame.Y0 = Math.Max(0, frame.Y0);
        frame.X1 = Math.Min(World.WidthCells - 1, frame.X1); frame.Y1 = Math.Min(World.HeightCells - 1, frame.Y1);
        var bodies = DetachShards(frame.X0, frame.Y0, frame.X1, frame.Y1, frame.Id);
        frame.BondsBroken = broken;
        frame.BodiesCreated = bodies.Count;
        frame.Status = EventFrameStatus.Settled;
        frame.SettledAtS = World.SimTime;
        frame.Detail = $"stub frame: quasi-static cascade, {rounds} rounds in {clock.ElapsedMilliseconds} ms; trigger ratio {firstRatio:F3}"
            + (round.Count > 0 ? $"; {round.Count} bonds still overloaded, left to the next slow step" : "");
        // Handed off inside the slow step: the last frame is the world right after the cascade.
        var last = CaptureState();
        frame.Recording!.LastFrame = last;
        frame.Recording.TEnd = last.SimTime;
        frame.Recording.EndReason = "Settled";
        frame.Recording.Damage = DamageAssessment.Report(this, frame.Id, frame.Recording.FirstScan, frame.Recording.PeakK, DamageWeights);
    }
    // ------------------------------------------------------------ first / last frames (5a), re-sim (5b)

    /// <summary>Outer steps taken so far.</summary>
    public long StepIndex { get; private set; }

    /// <summary>Recordings of every event (§7), by event id.</summary>
    public Dictionary<int, EventRecording> Recordings { get; } = new();

    /// <summary>Copy the whole shared world (§7 world stamp).</summary>
    public SimState CaptureState()
    {
        var w = World;
        var s = new SimState
        {
            SimTime = w.SimTime, StepIndex = StepIndex,
            Cells = (Cell[])w.Cells.Clone(), ComponentIds = (int[])w.ComponentIds.Clone(), Bonds = (byte[])w.Bonds.Clone(),
            Chunks = (Chunk[])w.Chunks.Clone(), Gravity = w.Gravity, Edge = w.Edge,
            OffSceneMassKg = w.OffSceneMassKg, OffSceneEnergyJ = w.OffSceneEnergyJ, InjectedMassKg = w.InjectedMassKg,
            InjectedEnergyJ = w.InjectedEnergyJ, EnergyLostJ = w.EnergyLostJ,
            ThermalNextActive = Thermal.CaptureActive(), Creep = Structure.CaptureCreep(),
            SlowAccum = _slowAccum, SlowTime = SlowTime, SlowSteps = SlowSteps, MaterialsVersion = w.Materials.Version,
        };
        (s.CaRandom, s.CaStamp) = Ca.CaptureRandom();
        s.Loose.AddRange(Events.LooseParticles);
        Gas.Capture(s);
        Bodies.Capture(s);
        s.StateHash = StateHasher.Hash(s);
        return s;
    }

    /// <summary>
    /// Make the world exactly the stored state (same scene; the material table must have the
    /// version the state was baked with). Event frames still running are not part of a state:
    /// restore only when none is running. The audit restarts from the restored books.
    /// </summary>
    public void RestoreState(SimState s)
    {
        var w = World;
        if (Events.AnyRunning) throw new InvalidOperationException("cannot restore a state while an event frame is running");
        if (s.Cells.Length != w.Cells.Length) throw new InvalidOperationException("state is from a different scene size");
        if (s.MaterialsVersion != w.Materials.Version)
            throw new InvalidOperationException($"state was baked with materials v{s.MaterialsVersion}, this table is v{w.Materials.Version}");
        Array.Copy(s.Cells, w.Cells, s.Cells.Length);
        Array.Copy(s.ComponentIds, w.ComponentIds, s.ComponentIds.Length);
        Array.Copy(s.Bonds, w.Bonds, s.Bonds.Length);
        Array.Copy(s.Chunks, w.Chunks, s.Chunks.Length);
        w.Gravity = s.Gravity; w.Edge = s.Edge;
        w.SimTime = s.SimTime;
        w.OffSceneMassKg = s.OffSceneMassKg; w.OffSceneEnergyJ = s.OffSceneEnergyJ;
        w.InjectedMassKg = s.InjectedMassKg; w.InjectedEnergyJ = s.InjectedEnergyJ; w.EnergyLostJ = s.EnergyLostJ;
        w.LayoutVersion++; w.SolidVersion++; w.BondVersion++;
        Ca.RestoreRandom(s.CaRandom, s.CaStamp);
        Gas.Restore(s);
        Thermal.RestoreActive(w, s.ThermalNextActive);
        Bodies.Restore(s);
        Structure.RestoreCreep(s.Creep);
        Events.LooseParticles.Clear();
        Events.LooseParticles.AddRange(s.Loose);
        _slowAccum = s.SlowAccum; SlowTime = s.SlowTime; SlowSteps = s.SlowSteps;
        StepIndex = s.StepIndex;
        Audit.Reset();
        CheckAudit("restore");
    }

    /// <summary>Open a recording for a new frame (first frame captured before its source acted).</summary>
    internal void BeginRecording(EventFrame f, SimState first, SourceLaunch? launch, bool replayable = true)
    {
        var r = new EventRecording { EventId = f.Id, T0 = first.SimTime, FirstFrame = first, Replayable = replayable };
        r.FirstScan = _firstScanOverride ?? DamageAssessment.Scan(this, DamageWeights, enclosure: true);
        _firstScanOverride = null;
        DamageAssessment.UpdatePeaks(r.PeakK, r.FirstScan);
        if (launch != null) r.Launches.Add(launch);
        Recordings[f.Id] = r;
        f.Recording = r;
    }

    /// <summary>Frame <paramref name="absorbed"/> merged into <paramref name="survivor"/>: its launches carry on in the survivor's recording.</summary>
    internal void MergeRecordings(EventFrame survivor, EventFrame absorbed, double t)
    {
        var rs = survivor.Recording; var ra = absorbed.Recording;
        if (rs == null || ra == null) return;
        rs.Launches.AddRange(ra.Launches);
        rs.Launches.Sort((a, b) => a.StepIndex.CompareTo(b.StepIndex));
        rs.MergeLog.Add((t, absorbed.Id, survivor.Id));
        rs.MergedFrom.Add(absorbed.Id);
        rs.MergedFrom.AddRange(ra.MergedFrom);
        ra.MergedIntoId = survivor.Id;
        ra.EndReason = "MergedInto";
        ra.TEnd = t;
    }

    /// <summary>Damage-assessment weights (§9, <c>data/damage.json</c>).</summary>
    public DamageWeights DamageWeights { get; set; } = DamageWeights.LoadDefault();
    private Dictionary<int, ComponentScan>? _firstScanOverride;

    /// <summary>Scan taken before a launch acts, used as the first-frame scan of the frame it opens.</summary>
    internal void PrepareFirstScan() => _firstScanOverride = DamageAssessment.Scan(this, DamageWeights, enclosure: true);
    internal void DiscardFirstScan() => _firstScanOverride = null;

    /// <summary>
    /// Damage report for an event (§9), recomputed now: first-frame state vs the world now, with
    /// the peak temperatures seen while it ran. Use after a long soak; the one written at handoff
    /// is in <see cref="EventRecording.Damage"/>.
    /// </summary>
    public DamageReport? AssessDamage(int eventId)
    {
        if (!Recordings.TryGetValue(eventId, out var r)) return null;
        while (r.MergedIntoId != 0 && Recordings.TryGetValue(r.MergedIntoId, out var s)) r = s;
        return DamageAssessment.Report(this, eventId, r.FirstScan, r.PeakK, DamageWeights);
    }

    /// <summary>Close the recordings of frames that settled during this outer step: their last frame is the world now.</summary>
    private void CloseRecordings(double dt)
    {
        SimState? now = null;
        Dictionary<int, ComponentScan>? scan = null;
        foreach (var f in Frames)
        {
            var r = f.Recording;
            if (r == null || !r.Open) continue;
            r.StepDts.Add(dt);
            scan ??= DamageAssessment.Scan(this, DamageWeights);
            DamageAssessment.UpdatePeaks(r.PeakK, scan);
            if (f.Status == EventFrameStatus.Settled)
            {
                now ??= CaptureState();
                r.LastFrame = now;
                r.TEnd = now.SimTime;
                r.EndReason = f.HandedOffVents.Count > 0 ? "VentHandoff" : "Settled";
                r.Damage = DamageAssessment.Report(this, f.Id, r.FirstScan, r.PeakK, DamageWeights);
            }
        }
    }

    /// <summary>
    /// Re-simulate an event from its first frame (§7) in a fresh simulation of the same scene
    /// (made by <paramref name="newSim"/>): restore the first frame, repeat each launch at its
    /// outer step and take the same outer steps. Optionally keep a state every
    /// <paramref name="keyframeEvery"/> steps for scrubbing. The final state hash is compared
    /// with the last frame's (best effort: a mismatch is reported, not an error).
    /// </summary>
    public static ReplayResult Resim(EventRecording rec, Func<Simulation> newSim, int keyframeEvery = 0, Action<Simulation, int>? onStep = null)
    {
        if (!rec.Replayable) throw new InvalidOperationException($"event {rec.EventId} has no in-between motion to re-sim (slow-layer stub frame)");
        if (rec.LastFrame == null) throw new InvalidOperationException($"event {rec.EventId} has no last frame yet");
        var sim = newSim();
        sim.RestoreState(rec.FirstFrame);
        var res = new ReplayResult { Sim = sim };
        int next = 0;
        for (int k = 0; k < rec.StepDts.Count; k++)
        {
            while (next < rec.Launches.Count && rec.Launches[next].StepIndex <= rec.FirstFrame.StepIndex + k)
            {
                if (rec.Launches[next].Repeat(sim.Events) == null) throw new InvalidOperationException($"re-sim: launch {rec.Launches[next].Description} refused");
                next++;
            }
            sim.Step(rec.StepDts[k]);
            onStep?.Invoke(sim, k);
            if (keyframeEvery > 0 && (k + 1) % keyframeEvery == 0) res.Keyframes.Add(sim.CaptureState());
        }
        var end = sim.CaptureState();
        res.FinalHash = end.StateHash;
        res.HashMatches = end.StateHash == rec.LastFrame.StateHash;
        res.TEnd = end.SimTime;
        return res;
    }

    public double SimTime => World.SimTime;
    /// <summary>Fixed slow-layer step, s.</summary>
    public double SlowDt { get; set; } = DefaultSlowDt;
    /// <summary>Sim time the slow layer has reached (lags SimTime by less than one SlowDt).</summary>
    public double SlowTime { get; private set; }
    public int SlowSteps { get; private set; }

    public int LastSubSteps { get; private set; }
    public double LastMinDt { get; private set; }

    /// <summary>Totals over fine cells, the gas field and the off-scene store.</summary>
    public (double MassKg, double EnergyJ) Totals()
    {
        var (m, e) = World.Totals();
        double pending = 0; // energy in flight in running frames' wall lattices (becomes heat at settle)
        foreach (var f in Frames) if (f.Status == EventFrameStatus.Running) foreach (var l in f.Lattices) pending += l.PendingEnergyJ;
        var (pm, pe) = Events.ParticipantTotals();
        return (m + Gas.TotalMass() + pm, e + Gas.TotalEnergy() + pending + pe);
    }

    /// <summary>Run the audit now (also done inside <see cref="Step"/>).</summary>
    public void CheckAudit(string where)
    {
        var (m, e) = Totals();
        Audit.Check(m, e, World.InjectedMassKg, World.InjectedEnergyJ, World.EnergyLostJ, World.SimTime, where);
    }

    /// <summary>Advance by dt seconds. Throws <see cref="ConservationViolationException"/> if the audit fails.</summary>
    public void Step(double dt)
    {
        if (!(dt > 0) || double.IsInfinity(dt)) throw new ArgumentOutOfRangeException(nameof(dt));
        if (Audit.Checks == 0) CheckAudit("load");
        Bodies.Step(dt);
        Ca.Step(World, dt);
        LastSubSteps = Ca.LastSubSteps;
        LastMinDt = Ca.LastMinDt;
        World.SimTime += dt;
        CheckAudit("CA step");
        if (Events.AnyRunning)
        {
            Events.Step(dt);
            CheckAudit("event step");
        }

        // Slow layer: fixed dt, catching up in a burst if the outer step was long.
        _slowAccum += dt;
        while (_slowAccum >= SlowDt - 1e-12)
        {
            _slowAccum -= SlowDt;
            SlowStep(SlowDt);
            LastSubSteps += Gas.LastSubSteps + Thermal.LastSubSteps;
            LastMinDt = Math.Min(LastMinDt, Gas.LastMinDt);
        }
        StepIndex++;
        CloseRecordings(dt);
    }

    private void SlowStep(double dt)
    {
        Gas.Step(dt);
        Thermal.Step(World, Gas, dt);
        Bodies.SyncShadowHeat();
        var failures = Structure.Step(dt);
        SlowTime += dt;
        SlowSteps++;
        CheckAudit("slow step");
        if (failures.Count > 0) RaiseDelayedFailure(failures);
    }

    /// <summary>
    /// After a fracture in a region, hand every bond-connected group that no longer holds an
    /// anchored cell to the rigid-body layer (§2.5). An object with no anchors at all keeps its
    /// largest group in the grid (it is free-standing structure as authored); its other groups
    /// detach. Groups smaller than <see cref="RigidBodies.MinShardCells"/> become CA debris.
    /// Returns the bodies created.
    /// </summary>
    public List<RigidBody> DetachShards(int x0, int y0, int x1, int y1, int eventId = 0, Func<List<(int X, int Y)>, (double Vx, double Vy)>? velocityOf = null)
    {
        var created = new List<RigidBody>();
        // Groups are found over the whole grid so a group is never judged by a clipped part of
        // itself; only groups with a cell inside the region may detach.
        var groups = FractureSolver.BondedGroups(World, 0, 0, World.WidthCells - 1, World.HeightCells - 1);
        var byObject = new Dictionary<int, List<(List<(int X, int Y)> Cells, bool Anchored, bool InRegion)>>();
        foreach (var g in groups)
        {
            bool anchored = false, inRegion = false;
            foreach (var (x, y) in g)
            {
                if ((World.CellAt(x, y).Flags & CellFlags.Anchored) != 0) anchored = true;
                if (x >= x0 && x <= x1 && y >= y0 && y <= y1) inRegion = true;
            }
            int obj = World.ObjectOf(World.ComponentIds[World.Index(g[0].X, g[0].Y)]);
            if (!byObject.TryGetValue(obj, out var list)) byObject[obj] = list = new();
            list.Add((g, anchored, inRegion));
        }
        foreach (var (_, list) in byObject)
        {
            bool anyAnchor = list.Exists(e => e.Anchored);
            int keep = -1;
            if (!anyAnchor)
            {
                keep = 0;
                for (int k = 1; k < list.Count; k++) if (list[k].Cells.Count > list[keep].Cells.Count) keep = k;
            }
            for (int k = 0; k < list.Count; k++)
            {
                if (list[k].Anchored || k == keep || !list[k].InRegion) continue;
                var (vx, vy) = velocityOf?.Invoke(list[k].Cells) ?? (0, 0);
                var b = Bodies.CreateFromCells(list[k].Cells, vx, vy, eventId);
                if (b != null) created.Add(b);
            }
        }
        CheckAudit("detach shards");
        return created;
    }

    /// <summary>
    /// Change the gravity field. The change in potential energy is an external
    /// input, so it is booked as injected energy.
    /// </summary>
    public void SetGravity(GravityField g)
    {
        double before = Totals().EnergyJ;
        World.Gravity = g;
        World.LayoutVersion++; // node potentials are recomputed on rebuild
        Gas.Rebuild();
        double after = Totals().EnergyJ;
        World.InjectedEnergyJ += after - before;
        World.MarkAllDirty();
    }
}
