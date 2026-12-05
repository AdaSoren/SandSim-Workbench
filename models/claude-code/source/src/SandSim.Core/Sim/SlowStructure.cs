using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

public enum EventFrameStatus { Raised, Running, Settled, Merged }

/// <summary>
/// A local event frame (§3). Phase 3c raises a stub frame when the slow layer finds a failure;
/// the full event solver (pre-roll, growth, settle) arrives in Phase 4.
/// </summary>
public sealed class EventFrame
{
    public int Id { get; init; }
    /// <summary>What raised it, e.g. "delayed-failure".</summary>
    public string Cause { get; init; } = "";
    public double RaisedAtS { get; init; }
    /// <summary>Grid rectangle covered (inclusive).</summary>
    public int X0 { get; set; }
    public int Y0 { get; set; }
    public int X1 { get; set; }
    public int Y1 { get; set; }
    public EventFrameStatus Status { get; set; } = EventFrameStatus.Raised;
    public double SettledAtS { get; set; }
    public int BondsBroken { get; set; }
    public int BodiesCreated { get; set; }
    public string Detail { get; set; } = "";

    // ---- Phase 4: frames run by the event solver.
    /// <summary>Chunks the event solver owns for this frame.</summary>
    public HashSet<int> Chunks { get; } = new();
    /// <summary>Chunk count over time (sim time, chunks), one entry per growth.</summary>
    public List<(double T, int Chunks)> Growth { get; } = new();
    public List<ExplosionSource> Sources { get; } = new();
    public List<LaserSource> Lasers { get; } = new();
    public List<ProjectileSource> Projectiles { get; } = new();
    /// <summary>Vent sources handed to the slow layer at handoff.</summary>
    public List<VentSource> HandedOffVents { get; } = new();
    /// <summary>§7 recording: first and last frames, launches, steps, merge log (5a).</summary>
    public EventRecording? Recording { get; set; }
    /// <summary>Chunks refined for this frame (6b), with the rung each had before.</summary>
    public Dictionary<int, int> Refined { get; } = new();
    public int ChunksCoarsened { get; set; }
    /// <summary>Refined chunks left fine at handoff, with the reason.</summary>
    public Dictionary<int, string> KeptFine { get; } = new();
    /// <summary>Potential-energy differences of re-centred mass, balanced against heat, J (≥ 0 overall means heat gained).</summary>
    public double ResampleHeatJ { get; set; }
    public int EventSteps { get; set; }
    public double MinDtS { get; set; } = double.PositiveInfinity;
    public double MaxDtS { get; set; }
    public double LastActivityS { get; set; }
    /// <summary>Peak gas pressure seen inside the frame, Pa.</summary>
    public double PeakPressurePa { get; set; }
    /// <summary>Wall lattices driven by the frame (one per source; empty once settled).</summary>
    public List<FractureSolver> Lattices { get; } = new();
    /// <summary>Id of the frame this one merged into (0 if none).</summary>
    public int MergedIntoId { get; set; }
    /// <summary>Merge records written by this frame as the survivor: (time, the two ids, combined chunk count).</summary>
    public List<(double T, int SurvivorId, int OtherId, int Chunks)> Merges { get; } = new();
    /// <summary>Ids of every frame merged into this one (directly or through earlier merges).</summary>
    public List<int> MergedIds { get; } = new();
    /// <summary>Energy moved from the gas into the wall lattice (work done by blast pressure), J.</summary>
    public double WallWorkJ { get; set; }
    /// <summary>Kinetic energy handed from the wall lattice to pieces that broke free (as rigid bodies), J.</summary>
    public double BodyKineticJ { get; set; }

    internal void Include(int x, int y, int halo)
    {
        X0 = Math.Min(X0, x - halo); Y0 = Math.Min(Y0, y - halo);
        X1 = Math.Max(X1, x + halo); Y1 = Math.Max(Y1, y + halo);
    }

    public override string ToString() =>
        $"frame {Id} [{Cause}] t={RaisedAtS:F1}s cells ({X0},{Y0})-({X1},{Y1}) {Status}: {BondsBroken} bonds, {BodiesCreated} bodies. {Detail}";
}

/// <summary>A bond that failed in the slow layer.</summary>
public readonly record struct BondFailure(int X, int Y, int Dx, int Dy, double Ratio);

/// <summary>
/// Slow-layer structural check (3c). For every anchored, bond-connected structure it solves the
/// quasi-static lattice equilibrium under gravity (only when bonds, solid layout or gravity
/// change), then each slow step:
///
/// - a bond's effective strength is σ·(1−D)·f(T): D is creep damage, f(T) falls linearly
///   from 1 at 293 K to 0 at the melting point;
/// - a bond with stress ratio r = strain/(effective failure strain) above the material's
///   creep threshold r0 accumulates damage at dD/dt = (1/τ)·((r−r0)/(1−r0))^n
///   (a creep-rupture law; r0, τ and n are material data);
/// - a bond whose ratio reaches 1 fails. Failures are returned to the caller, which raises an
///   event frame.
///
/// The solve does not move cells and books no energy: the elastic energy of a statically loaded
/// lattice is not part of the audited total, so a slow-layer break neither creates nor removes
/// audited energy (any shard that then falls draws on its own potential energy).
/// </summary>
public sealed class SlowStructure
{
    private readonly World _w;
    private readonly Dictionary<long, double> _creep = new();
    private readonly List<(FractureSolver Lattice, double[] Ratios)> _groups = new();
    private long _bondVersion = -1, _solidVersion = -1;
    private GravityField _gravity;
    private bool _solved;

    public SlowStructure(World w) => _w = w;

    public bool Enabled { get; set; } = true;
    /// <summary>
    /// CG iteration cap per solve. A structure close to a mechanism (hanging by a bond or two)
    /// converges slowly; its unconverged strains are still large, which is all the cascade needs.
    /// </summary>
    public int MaxSolveIterations { get; set; } = 4000;
    /// <summary>Static solves performed (each one is a CG solve per anchored structure).</summary>
    public int Solves { get; private set; }
    /// <summary>CG iterations / relative residual of the hardest structure at the last solve.</summary>
    public int LastSolveIterations { get; private set; }
    public double LastSolveResidual { get; private set; }
    /// <summary>Largest effective stress ratio seen at the last step.</summary>
    public double MaxRatio { get; private set; }
    /// <summary>Grid cells of the bond with <see cref="MaxRatio"/>.</summary>
    public (int X, int Y, int Dx, int Dy) MaxRatioBond { get; private set; }
    /// <summary>Largest creep damage held by any bond.</summary>
    public double MaxCreepDamage { get; private set; }

    private static long Key(int ownerIndex, byte bit) => (long)ownerIndex * 16 + bit;

    /// <summary>Creep damage (0..1) of the bond between (x, y) and (x+dx, y+dy).</summary>
    public double CreepDamage(int x, int y, int dx, int dy)
    {
        if (!World.BondSlot(x, y, dx, dy, out int ox, out int oy, out byte bit) || !_w.InBounds(ox, oy)) return 0;
        return _creep.TryGetValue(Key(_w.Index(ox, oy), bit), out double d) ? d : 0;
    }

    /// <summary>Force a re-solve at the next step.</summary>
    public void Invalidate() => _solved = false;

    internal Dictionary<long, double> CaptureCreep() => new(_creep);

    internal void RestoreCreep(Dictionary<long, double> creep)
    {
        _creep.Clear();
        foreach (var (k, v) in creep) _creep[k] = v;
        _solved = false;
    }

    private void Resolve()
    {
        _groups.Clear();
        LastSolveIterations = 0;
        LastSolveResidual = 0;
        foreach (var g in FractureSolver.BondedGroups(_w, 0, 0, _w.WidthCells - 1, _w.HeightCells - 1))
        {
            bool anchored = false;
            foreach (var (x, y) in g)
                if ((_w.CellAt(x, y).Flags & CellFlags.Anchored) != 0) { anchored = true; break; }
            if (!anchored || g.Count < 2) continue;
            var lattice = new FractureSolver(_w, g);
            var ratios = lattice.SolveStaticRatios(1e-8, MaxSolveIterations);
            if (ratios == null) continue;
            if (lattice.LastStaticIterations > LastSolveIterations || _groups.Count == 0)
            {
                LastSolveIterations = lattice.LastStaticIterations;
                LastSolveResidual = lattice.LastStaticResidual;
            }
            _groups.Add((lattice, ratios));
        }
        Solves++;
        _bondVersion = _w.BondVersion;
        _solidVersion = _w.SolidVersion;
        _gravity = _w.Gravity;
        _solved = true;
    }

    private double StrengthFactor(in Cell c)
    {
        ref readonly Material m = ref _w.Materials[c.Material];
        if (c.TemperatureK <= 293.15 || double.IsInfinity(m.MeltK)) return 1;
        return Math.Clamp((m.MeltK - c.TemperatureK) / (m.MeltK - 293.15), 0, 1);
    }

    /// <summary>Effective stress ratio of every loaded bond, with its creep key.</summary>
    private IEnumerable<(int X, int Y, int Dx, int Dy, long Key, double R, double R0, double Tau, double N)> Bonds()
    {
        foreach (var (lattice, ratios) in _groups)
        {
            for (int s = 0; s < ratios.Length; s++)
            {
                double raw = ratios[s];
                if (raw <= 0) continue;
                var (ax, ay, bx, by) = lattice.SpringCells(s);
                int dx = bx - ax, dy = by - ay;
                if (!_w.Bonded(ax, ay, dx, dy)) continue;
                World.BondSlot(ax, ay, dx, dy, out int ox, out int oy, out byte bit);
                long key = Key(_w.Index(ox, oy), bit);
                ref Cell a = ref _w.CellAt(ax, ay);
                ref Cell b = ref _w.CellAt(bx, by);
                double d = _creep.TryGetValue(key, out double dd) ? dd : 0;
                double f = Math.Min(StrengthFactor(a), StrengthFactor(b)) * (1 - d);
                double r = f > 0 ? raw / f : double.PositiveInfinity;
                ref readonly Material ma = ref _w.Materials[a.Material];
                ref readonly Material mb = ref _w.Materials[b.Material];
                // The weaker side governs: lower threshold, shorter time scale.
                double r0 = Math.Min(ma.CreepThreshold, mb.CreepThreshold);
                double tau = Math.Min(ma.CreepTimeS, mb.CreepTimeS);
                double n = Math.Max(ma.CreepExponent, mb.CreepExponent);
                yield return (ax, ay, dx, dy, key, r, r0, tau, n);
            }
        }
    }

    /// <summary>
    /// Advance creep by dt and return the bonds that fail now (not yet broken: the caller raises
    /// an event frame and breaks them there).
    /// </summary>
    public List<BondFailure> Step(double dt)
    {
        var failures = new List<BondFailure>();
        if (!Enabled) return failures;
        if (!_solved || _bondVersion != _w.BondVersion || _solidVersion != _w.SolidVersion || !_gravity.Equals(_w.Gravity))
            Resolve();
        double maxR = 0, maxD = 0;
        (int, int, int, int) maxBond = default;
        var updates = new List<(long Key, double D, int X, int Y, int Dx, int Dy)>();
        foreach (var (x, y, dx, dy, key, r, r0, tau, n) in Bonds())
        {
            if (r > maxR) { maxR = r; maxBond = (x, y, dx, dy); }
            if (r >= 1) { failures.Add(new BondFailure(x, y, dx, dy, r)); continue; }
            if (r <= r0 || double.IsInfinity(tau)) continue;
            double d0 = _creep.TryGetValue(key, out double dd) ? dd : 0;
            double rate = Math.Pow((r - r0) / (1 - r0), n) / tau;
            double d1 = Math.Min(1, d0 + rate * dt);
            updates.Add((key, d1, x, y, dx, dy));
        }
        foreach (var (key, d, x, y, dx, dy) in updates)
        {
            _creep[key] = d;
            maxD = Math.Max(maxD, d);
            // Show creep as damage on both cells (half weight: a broken bond shows as 1/8 per cell).
            ref Cell a = ref _w.CellAt(x, y);
            ref Cell b = ref _w.CellAt(x + dx, y + dy);
            a.Damage = Math.Max(a.Damage, (float)(0.5 * d));
            b.Damage = Math.Max(b.Damage, (float)(0.5 * d));
        }
        foreach (var v in _creep.Values) maxD = Math.Max(maxD, v);
        MaxRatio = maxR;
        MaxRatioBond = maxBond;
        MaxCreepDamage = maxD;
        return failures;
    }

    /// <summary>
    /// Re-solve now and return the bonds that fail next inside a frame (the cascade). A crack
    /// grows from its tip: only bonds touching a cell of the crack so far (or its 8 neighbours)
    /// are candidates, and of those only the ones within <see cref="CascadeBand"/> of the most
    /// overloaded candidate fail this round, because load redistributes after every break.
    /// (Breaking every bond over 1 everywhere at once would shatter a structure that is
    /// briefly close to a mechanism, where the static strains are not meaningful.)
    /// </summary>
    public List<BondFailure> FailingNow(HashSet<(int X, int Y)> crack)
    {
        Resolve();
        var cand = new List<BondFailure>();
        double maxR = 0;
        bool Near(int x, int y)
        {
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (crack.Contains((x + dx, y + dy))) return true;
            return false;
        }
        foreach (var (x, y, dx, dy, _, r, _, _, _) in Bonds())
        {
            if (r < 1 || !(Near(x, y) || Near(x + dx, y + dy))) continue;
            maxR = Math.Max(maxR, r);
            cand.Add(new BondFailure(x, y, dx, dy, r));
        }
        return cand.FindAll(f => f.Ratio >= CascadeBand * maxR);
    }

    /// <summary>Fraction of the peak ratio a bond needs to fail in the same cascade round.</summary>
    public double CascadeBand { get; set; } = 0.9;
}
