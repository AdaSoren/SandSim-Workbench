using System.Collections.Generic;
using System;

namespace SandSim.Core;

/// <summary>Thrown when a step changes total mass or gains energy beyond tolerance.</summary>
public sealed class ConservationViolationException : Exception
{
    public ConservationViolationException(string message) : base(message) { }
}

/// <summary>
/// Mass and energy audit over the whole world: fine cells (mass = ρ·A·1 m, thermal energy = m·c·T) plus
/// the coarse gas field (species masses, internal energy). It fails the step on any mass change or any net
/// energy gain beyond a tight relative tolerance; it never corrects the state (architecture §2, HANDOFF §7).
/// </summary>
public static class ConservationAudit
{
    public readonly record struct Totals(double Mass, double Energy);

    /// <summary>Relative tolerance for mass change and energy gain per audited step.</summary>
    public const double RelativeTolerance = 1e-9;

    public static Totals Measure(World world)
    {
        double mass = 0, energy = 0;
        var materials = world.Materials;
        foreach (var chunk in world.Chunks)
        {
            double s = world.CellSize(chunk.Rung);
            double area = s * s;
            foreach (ref readonly var c in chunk.Cells.AsSpan())
            {
                if (c.IsEmpty) continue;
                ref readonly Material m = ref materials[c.MaterialId];
                double cm = m.Density * area;
                mass += cm;
                energy += cm * m.HeatCapacity * c.Temperature;
            }
        }
        // Cells lifted into rigid shards still count.
        if (world.HasBodies)
        {
            double area = world.BaseCellSize * world.BaseCellSize;
            foreach (var shard in world.Bodies.Shards)
                foreach (ref readonly var c in shard.Cells.AsSpan())
                {
                    ref readonly Material m = ref materials[c.MaterialId];
                    double cm = m.Density * area;
                    mass += cm;
                    energy += cm * m.HeatCapacity * c.Temperature;
                }
        }
        // Gas in the field plus anything that left through an open scene edge (still on the books).
        mass += world.Gas.TotalMass() + world.Gas.OffSceneMass;
        energy += world.Gas.TotalEnergy() + world.Gas.OffSceneEnergy + world.Gas.FlowKineticEnergy;
        return new Totals(mass, energy);
    }

    /// <summary>Throws if mass changed or energy increased between two measurements.</summary>
    public static void Check(Totals before, Totals after, string context)
    {
        double massTol = RelativeTolerance * Math.Max(before.Mass, 1e-30);
        if (Math.Abs(after.Mass - before.Mass) > massTol)
            throw new ConservationViolationException(
                $"{context}: mass changed {before.Mass:R} -> {after.Mass:R} kg (Δ {after.Mass - before.Mass:R}).");
        double energyTol = RelativeTolerance * Math.Max(Math.Abs(before.Energy), 1e-30);
        if (after.Energy - before.Energy > energyTol)
            throw new ConservationViolationException(
                $"{context}: energy increased {before.Energy:R} -> {after.Energy:R} J (Δ +{after.Energy - before.Energy:R}).");
    }
}

/// <summary>
/// The always-on slow layer (architecture §3): a large fixed timestep (0.1–1 s) and an audit on every step.
/// </summary>
public sealed class SlowLayer
{
    private readonly World _world;

    /// <summary>Fixed slow-layer timestep, seconds.</summary>
    public double Dt { get; }
    /// <summary>Simulated time advanced by this layer, seconds.</summary>
    public double Time { get; private set; }
    public long Steps { get; private set; }
    public ConservationAudit.Totals LastTotals { get; private set; }
    public ThermalSettings Thermal { get; } = new();
    /// <summary>Total energy radiated to space so far, J (the only sanctioned energy loss).</summary>
    public double RadiatedEnergy { get; private set; }

    /// <summary>Structures watched for delayed failure (§3), and the check settings.</summary>
    public List<StructuralRegion> Structures { get; } = new();
    public DelayedFailureSettings DelayedFailure { get; } = new();
    /// <summary>Result of the most recent bond-stress check per structure (same order as Structures).</summary>
    public List<Core.DelayedFailure.CheckResult> LastChecks { get; } = new();
    private double _sinceCheck;

    public SlowLayer(World world, double dt = 0.5)
    {
        if (dt < 0.1 || dt > 1.0)
            throw new ArgumentOutOfRangeException(nameof(dt), "Slow-layer dt must be 0.1–1 s (architecture §3).");
        _world = world;
        Dt = dt;
        LastTotals = ConservationAudit.Measure(world);
    }

    /// <summary>
    /// Burst catch-up: runs whole slow steps until <see cref="Time"/> reaches the target sim time (e.g. after
    /// the viewer looked away or an event held the region). Returns the number of steps run.
    /// </summary>
    public int CatchUp(double targetTime, int maxSteps = int.MaxValue)
    {
        int n = 0;
        while (Time + 0.5 * Dt <= targetTime && n < maxSteps)
        {
            Step();
            n++;
        }
        return n;
    }

    /// <summary>One slow step. Throws <see cref="ConservationViolationException"/> if the audit fails.</summary>
    public void Step()
    {
        var before = ConservationAudit.Measure(_world);
        var ev = _world.Events;
        _world.Gas.Step(Dt, ev.AnyRunning ? (cx, cy) => ev.RunningOwnsChunk(cx >> 3, cy >> 3) : null);
        double radiated = HeatTransfer.Step(_world, Dt, Thermal);
        var after = ConservationAudit.Measure(_world);
        string context = $"slow step {Steps + 1} (t = {Time + Dt:F1} s)";
        ConservationAudit.Check(before, after, context);
        // Bookkeeping: the only energy that may leave is what radiation reports.
        ConservationAudit.Check(before with { Energy = before.Energy - radiated }, after, context + " (radiation-adjusted)");
        double unaccountedLoss = (before.Energy - radiated) - after.Energy;
        if (unaccountedLoss > ConservationAudit.RelativeTolerance * Math.Abs(before.Energy))
            throw new ConservationViolationException($"{context}: {unaccountedLoss:R} J lost without being radiated.");
        RadiatedEnergy += radiated;
        LastTotals = after;
        Time += Dt;
        Steps++;
        _sinceCheck += Dt;
        if (Structures.Count > 0 && _sinceCheck >= DelayedFailure.CheckInterval - 1e-9)
        {
            LastChecks.Clear();
            foreach (var r in Structures)
                LastChecks.Add(Core.DelayedFailure.Check(_world, r, _sinceCheck, Time, DelayedFailure));
            _sinceCheck = 0;
        }
    }
}
