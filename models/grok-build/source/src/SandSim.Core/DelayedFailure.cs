using System;
using System.Collections.Generic;
using System.Linq;

namespace SandSim.Core;

/// <summary>
/// Effective bond limits. Strength falls with temperature (thermal softening, linear from full strength at
/// <see cref="SofteningStartK"/> to zero at the melting point) and with cell damage (linear, 65 535 = no
/// strength left). Stiffness is unchanged (simplification).
/// </summary>
public static class BondLimits
{
    public const double SofteningStartK = 293.15;
    /// <summary>Damage added to each cell of a bond that breaks (1/8 of full, one of a cell's 8 bonds).</summary>
    public const int DamagePerBrokenBond = 8192;

    public static double StrengthFactor(in Material m, in Cell c)
    {
        double fT = 1;
        if (c.Temperature > SofteningStartK)
            fT = Math.Clamp((m.MeltingPointK - c.Temperature) / (m.MeltingPointK - SofteningStartK), 0, 1);
        double fD = 1 - c.Damage / 65535.0;
        return fT * fD;
    }

    /// <summary>Allowable tensile strain of one cell's bonds: strength · factor / E.</summary>
    public static double CellAllowableStrain(World world, int x, int y)
    {
        var c = world.GetCell(x, y);
        ref readonly var m = ref world.Materials[c.MaterialId];
        if (m.YoungsModulus <= 0) return 0;
        return m.BondStrength * StrengthFactor(m, c) / m.YoungsModulus;
    }

    public static double BondAllowableStrain(World world, int ax, int ay, int bx, int by)
        => Math.Min(CellAllowableStrain(world, ax, ay), CellAllowableStrain(world, bx, by));
}

/// <summary>A structural region the slow layer watches, with its supports (scene-defined).</summary>
public sealed record StructuralRegion(int X0, int Y0, int X1, int Y1, Func<int, int, bool> Anchored, string Name = "");

public sealed class DelayedFailureSettings
{
    /// <summary>Sim time between bond-stress checks, s ("occasional", §3).</summary>
    public double CheckInterval { get; set; } = 5.0;
    /// <summary>Stress ratio (strain / allowable) below which a sustained load does no harm.</summary>
    public double CreepThreshold { get; set; } = 0.6;
    /// <summary>Time for a bond held at ratio 1 to lose all its strength by creep, s.</summary>
    public double CreepRuptureTime { get; set; } = 600.0;
    public double CreepExponent { get; set; } = 2.0;
}

public enum EventFrameState : byte { Triggered, Running, Settling, Handoff, Closed }

/// <summary>
/// An event frame (§4.1, §5): the chunks the event solver owns for one event. In 3c this is a stub: the
/// slow layer raises it (state Triggered) with its start time, reason and seed cells; Phase 4 runs it.
/// </summary>
public sealed class EventFrame
{
    public int Id { get; init; }
    public double T0 { get; init; }
    public string Reason { get; init; } = "";
    public EventFrameState State { get; set; } = EventFrameState.Triggered;
    /// <summary>Cells that triggered the frame (e.g. the two ends of a bond that would snap).</summary>
    public List<(int x, int y)> Seeds { get; } = new();
    /// <summary>Chunk slots owned by the frame (seed chunks plus a one-chunk halo).</summary>
    public HashSet<(int cx, int cy)> Chunks { get; } = new();
    public double StressRatio { get; init; }
    /// <summary>Chunk count at t0 (pre-roll window), and sim time the frame closed (handoff), s.</summary>
    public int InitialChunkCount { get; set; }
    /// <summary>Id of the frame this one merged into (§4.1), if any.</summary>
    public int? MergedInto { get; set; }
    public double TEnd { get; set; } = double.NaN;
}

/// <summary>Merge record (§4.1): time, the surviving and absorbed frame ids, and the combined window.</summary>
public sealed record FrameMerge(double Time, int SurvivorId, int AbsorbedId, IReadOnlyCollection<(int cx, int cy)> Window);

public sealed class EventFrames
{
    private readonly List<EventFrame> _frames = new();
    public List<FrameMerge> Merges { get; } = new();
    /// <summary>Total energy injected by event sources so far, J (sanctioned energy gain for the audit).</summary>
    public double InjectedEnergy { get; internal set; }
    public IReadOnlyList<EventFrame> All => _frames;
    public IEnumerable<EventFrame> Open => _frames.Where(f => f.State != EventFrameState.Closed);

    public EventFrame Raise(World world, double t0, string reason, IEnumerable<(int x, int y)> seeds, double ratio = 0)
    {
        var f = new EventFrame { Id = _frames.Count + 1, T0 = t0, Reason = reason, StressRatio = ratio };
        foreach (var (x, y) in seeds)
        {
            f.Seeds.Add((x, y));
            int cx = x >> Chunk.Shift, cy = y >> Chunk.Shift;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if (world.HasChunkSlot(cx + dx, cy + dy)) f.Chunks.Add((cx + dx, cy + dy));
        }
        _frames.Add(f);
        return f;
    }

    /// <summary>True if a running (or settling) frame owns chunk slot (cx, cy): the slow layer leaves it alone.</summary>
    public bool RunningOwnsChunk(int cx, int cy)
    {
        foreach (var f in _frames)
            if ((f.State == EventFrameState.Running || f.State == EventFrameState.Settling) && f.Chunks.Contains((cx, cy)))
                return true;
        return false;
    }

    public bool AnyRunning => _frames.Any(f => f.State == EventFrameState.Running || f.State == EventFrameState.Settling);

    /// <summary>True if any open frame owns a chunk the rectangle touches (the event owns that interior).</summary>
    public bool Owns(int x0, int y0, int x1, int y1)
    {
        foreach (var f in Open)
            foreach (var (cx, cy) in f.Chunks)
            {
                int ax = cx << Chunk.Shift, ay = cy << Chunk.Shift;
                if (ax < x1 && ax + Chunk.Size > x0 && ay < y1 && ay + Chunk.Size > y0) return true;
            }
        return false;
    }
}

/// <summary>
/// Slow-layer delayed failure (§3): an occasional quasi-static bond-stress check of each watched structure
/// under its lingering load (own weight plus resting powder / liquid columns). Sustained stress above the
/// creep threshold accumulates damage (creep rupture), which lowers strength. When a bond would snap
/// (ratio ≥ 1) the slow layer does <em>not</em> break it: it raises a new event frame around it.
/// </summary>
public static class DelayedFailure
{
    public readonly record struct CheckResult(double MaxRatio, int DamagedCells, EventFrame? Frame);

    public static CheckResult Check(World world, StructuralRegion r, double elapsed, double time, DelayedFailureSettings set)
    {
        if (world.Events.Owns(r.X0, r.Y0, r.X1, r.Y1)) return new CheckResult(0, 0, null);
        var solver = new FractureSolver(world, r.X0, r.Y0, r.X1, r.Y1, r.Anchored);
        var ratios = solver.StaticStrainRatios((x, y) => RestingMass(world, x, y));
        int worst = -1;
        double max = 0;
        for (int k = 0; k < ratios.Length; k++)
            if (ratios[k] > max) { max = ratios[k]; worst = k; }
        if (worst >= 0 && max >= 1)
        {
            var (ax, ay, bx, by) = solver.SpringCells(worst);
            var frame = world.Events.Raise(world, time, $"delayed bond failure in {r.Name}".TrimEnd(), new[] { (ax, ay), (bx, by) }, max);
            return new CheckResult(max, 0, frame);
        }
        // Creep: damage both cells of every bond held above the threshold.
        var dmg = new Dictionary<(int, int), double>();
        for (int k = 0; k < ratios.Length; k++)
        {
            double q = ratios[k];
            if (q <= set.CreepThreshold) continue;
            double d = 65535.0 * elapsed / set.CreepRuptureTime
                       * Math.Pow((q - set.CreepThreshold) / (1 - set.CreepThreshold), set.CreepExponent);
            var (ax, ay, bx, by) = solver.SpringCells(k);
            foreach (var key in new[] { (ax, ay), (bx, by) })
                dmg[key] = Math.Max(dmg.GetValueOrDefault(key), d);
        }
        int n = 0;
        foreach (var ((x, y), d) in dmg)
        {
            var chunk = world.ChunkAt(x, y)!;
            ref var c = ref chunk.Cells[Chunk.Index(x & Chunk.Mask, y & Chunk.Mask)];
            int add = (int)Math.Ceiling(d);
            if (add <= 0) continue;
            c.Damage = (ushort)Math.Min(ushort.MaxValue, c.Damage + add);
            n++;
        }
        return new CheckResult(max, n, null);
    }

    /// <summary>Mass of the powder / liquid column resting on a structural cell, against local gravity.</summary>
    public static double RestingMass(World world, int x, int y)
    {
        double s = world.BaseCellSize;
        var g = world.Gravity.Sample((x + 0.5) * s, (y + 0.5) * s);
        if (g.LengthSquared() == 0) return 0;
        int dir = GridDirections.Rotate(GridDirections.Quantize(g), 4);
        int dx = GridDirections.Dx[dir], dy = GridDirections.Dy[dir];
        double m = 0;
        for (int cx = x + dx, cy = y + dy; world.InBounds(cx, cy); cx += dx, cy += dy)
        {
            ref readonly var mat = ref world.Materials[world.GetMaterial(cx, cy)];
            if (mat.Phase != MaterialPhase.Powder && mat.Phase != MaterialPhase.Liquid) break;
            m += mat.Density * s * s;
        }
        return m;
    }
}
