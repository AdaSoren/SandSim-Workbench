using System;

namespace SandSim.Core;

/// <summary>Slow-layer heat transfer settings (SI).</summary>
public sealed class ThermalSettings
{
    /// <summary>Background temperature of space, K. Radiation is emission-only above this.</summary>
    public double SpaceTemperatureK { get; set; } = 2.7;
    /// <summary>Solid–gas film coefficient h, W/(m²·K), at faces between matter and gas-filled empty cells.</summary>
    public double GasFilmCoefficient { get; set; } = 10.0;
    /// <summary>Gas below this pressure counts as vacuum: faces facing it radiate and do not film-exchange.</summary>
    public double VacuumPressurePa { get; set; } = 1.0;
    /// <summary>Upper bound on G·dt/C per pair exchange in one sub-step; sets the sub-step count.</summary>
    public double MaxPairFraction { get; set; } = 0.25;
}

/// <summary>
/// Slow-layer heat transfer (architecture §3): conduction between neighbouring matter cells, solid–gas
/// exchange with the coarse field, and Stefan–Boltzmann radiation from faces that touch vacuum.
/// Empty cells never conduct. Every pair exchange is the exact two-body relaxation
/// Q = ΔT·(1 − e^(−G·dt·(1/Cₐ + 1/C_b))) / (1/Cₐ + 1/C_b), so it is conservative and can never
/// overshoot; pairs are visited Gauss–Seidel style, sub-cycled so G·dt/C stays small.
/// Radiation only removes energy (no absorption from the background), and never cools a cell below
/// the space temperature.
/// </summary>
public static class HeatTransfer
{
    public const double StefanBoltzmann = 5.670374419e-8;

    /// <summary>Advances heat transfer by dt. Returns the energy radiated away (J).</summary>
    public static double Step(World world, double dt, ThermalSettings settings)
    {
        int subSteps = SubStepCount(world, dt, settings);
        double h = dt / subSteps;
        double radiated = 0;
        for (int k = 0; k < subSteps; k++)
            radiated += SubStep(world, h, settings, (k & 1) == 1);
        // Gas temperatures / pressures follow the energy exchanged.
        foreach (var b in world.Gas.Blocks)
            for (int i = 0; i < CoarseBlock.CellCount; i++)
                world.Gas.UpdateDerived(b, i);
        return radiated;
    }

    /// <summary>Sub-steps needed so that, for the most conductive material present, 4·G·h/C ≤ the bound.</summary>
    public static int SubStepCount(World world, double dt, ThermalSettings settings)
    {
        double worst = 0;
        var mats = world.Materials;
        for (int id = 1; id < mats.Count; id++)
        {
            ref readonly Material m = ref mats[id];
            if (m.Density <= 0 || m.HeatCapacity <= 0) continue;
            double s = world.BaseCellSize;
            double c = m.Density * s * s * m.HeatCapacity; // J/K per cell (unit depth)
            worst = Math.Max(worst, 4 * m.ThermalConductivity * dt / c);
        }
        return Math.Max(1, (int)Math.Ceiling(worst / settings.MaxPairFraction));
    }

    private static double SubStep(World world, double dt, ThermalSettings settings, bool reverse)
    {
        var mats = world.Materials;
        var gas = world.Gas;
        double radiated = 0;
        var chunks = world.Chunks;
        for (int ci = 0; ci < chunks.Count; ci++)
        {
            var chunk = chunks[reverse ? chunks.Count - 1 - ci : ci];
            double s = world.CellSize(chunk.Rung);
            double area = s * s;
            int baseX = chunk.ChunkX << Chunk.Shift, baseY = chunk.ChunkY << Chunk.Shift;
            for (int n = 0; n < Chunk.CellCount; n++)
            {
                int i = reverse ? Chunk.CellCount - 1 - n : n;
                ref Cell a = ref chunk.Cells[i];
                if (a.IsEmpty) continue;
                ref readonly Material ma = ref mats[a.MaterialId];
                double ca = ma.Density * area * ma.HeatCapacity;
                if (ca <= 0) continue;
                int x = baseX + (i & Chunk.Mask), y = baseY + (i >> Chunk.Shift);

                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = x + (dir == 0 ? 1 : dir == 2 ? -1 : 0);
                    int ny = y + (dir == 1 ? 1 : dir == 3 ? -1 : 0);
                    if (!world.InBounds(nx, ny)) continue;
                    if (world.IsForeign != null && world.IsForeign(nx, ny)) continue; // owned by another layer: insulated
                    var nChunk = world.ChunkAt(nx, ny);
                    if (nChunk != null && !nChunk.Cells[Chunk.Index(nx & Chunk.Mask, ny & Chunk.Mask)].IsEmpty)
                    {
                        ref Cell b = ref nChunk.Cells[Chunk.Index(nx & Chunk.Mask, ny & Chunk.Mask)];
                        if (dir >= 2) continue; // each matter–matter pair once, from its -x / -y side
                        ref readonly Material mb = ref mats[b.MaterialId];
                        double cb = mb.Density * area * mb.HeatCapacity;
                        if (cb <= 0) continue;
                        // Face area s·1 m over centre distance s: G = k_harmonic (W/K).
                        double ka = ma.ThermalConductivity, kb = mb.ThermalConductivity;
                        double g = ka + kb > 0 ? 2 * ka * kb / (ka + kb) : 0;
                        if (g <= 0) continue;
                        double q = PairExchange(a.Temperature, b.Temperature, ca, cb, g * dt);
                        a.Temperature -= q / ca;
                        b.Temperature += q / cb;
                        continue;
                    }

                    int gx = nx / CoarseField.Factor, gy = ny / CoarseField.Factor;
                    var block = gas.BlockAt(gx, gy);
                    double gasCap = 0;
                    int gi = 0;
                    if (block != null)
                    {
                        gi = CoarseField.LocalIndex(gx, gy);
                        int o = gi * gas.Species.Count;
                        for (int sp = 0; sp < gas.Species.Count; sp++)
                            gasCap += block.SpeciesMass[o + sp] * gas.Species[sp].Cv;
                    }
                    if (gasCap > 0 && block!.Pressure[gi] >= settings.VacuumPressurePa)
                    {
                        // Solid–gas film exchange with the coarse cell holding that empty fine cell.
                        double tg = block!.Energy[gi] / gasCap;
                        double q = PairExchange(a.Temperature, tg, ca, gasCap, settings.GasFilmCoefficient * s * dt);
                        a.Temperature -= q / ca;
                        block.Energy[gi] += q;
                    }
                    else
                    {
                        // Face on vacuum: emission only, q = εσ(T⁴ − T_space⁴)·A, A = s·1 m.
                        double ts = settings.SpaceTemperatureK;
                        if (a.Temperature <= ts || ma.Emissivity <= 0) continue;
                        double t2 = a.Temperature * a.Temperature, ts2 = ts * ts;
                        double q = ma.Emissivity * StefanBoltzmann * (t2 * t2 - ts2 * ts2) * s * dt;
                        q = Math.Min(q, ca * (a.Temperature - ts));
                        a.Temperature -= q / ca;
                        radiated += q;
                    }
                }
            }
        }
        return radiated;
    }

    /// <summary>Exact heat moved from body 1 to body 2 in time dt through conductance G (gdt = G·dt).</summary>
    public static double PairExchange(double t1, double t2, double c1, double c2, double gdt)
    {
        double inv = 1 / c1 + 1 / c2;
        double x = -gdt * inv;
        double expm1 = Math.Abs(x) < 1e-5 ? x + 0.5 * x * x + x * x * x / 6 : Math.Exp(x) - 1;
        return (t1 - t2) * -expm1 / inv;
    }
}
