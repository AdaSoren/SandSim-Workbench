using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SandSim.Core.Sim;

/// <summary>Weights and thresholds of the damage fraction (data, <c>data/damage.json</c>).</summary>
public sealed class DamageWeights
{
    public int Version { get; set; } = 1;
    public double MassLost { get; set; } = 1.0;
    public double BondsBroken { get; set; } = 0.5;
    public double OverTemperature { get; set; } = 0.3;
    public double VacuumExposure { get; set; } = 0.2;
    public double PressureLoss { get; set; } = 0.5;
    /// <summary>A face on gas below this pressure counts as on vacuum, Pa.</summary>
    public double VacuumPressurePa { get; set; } = 100;
    /// <summary>A component encloses a volume if it touches gas at least this pressure at the first frame, Pa.</summary>
    public double EnclosedPressurePa { get; set; } = 1000;

    public static DamageWeights LoadDefault()
    {
        try { return Parse(File.ReadAllText(DataPaths.Find("damage.json"))); }
        catch (FileNotFoundException) { return new DamageWeights(); }
    }

    public static DamageWeights Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        var d = new DamageWeights();
        if (root.TryGetProperty("version", out var v)) d.Version = v.GetInt32();
        if (root.TryGetProperty("weights", out var w))
        {
            double Get(string n, double def) => w.TryGetProperty(n, out var e) ? e.GetDouble() : def;
            d.MassLost = Get("massLost", d.MassLost);
            d.BondsBroken = Get("bondsBroken", d.BondsBroken);
            d.OverTemperature = Get("overTemperature", d.OverTemperature);
            d.VacuumExposure = Get("vacuumExposure", d.VacuumExposure);
            d.PressureLoss = Get("pressureLoss", d.PressureLoss);
        }
        if (root.TryGetProperty("vacuumPressurePa", out var vp)) d.VacuumPressurePa = vp.GetDouble();
        if (root.TryGetProperty("enclosedPressurePa", out var ep)) d.EnclosedPressurePa = ep.GetDouble();
        return d;
    }
}

/// <summary>Raw state of one component at one time (base-cell footprints, so any rung counts alike).</summary>
public sealed class ComponentScan
{
    public int ComponentId, ObjectId;
    public string Tag = "";
    public int Cells;
    public double MassKg;
    /// <summary>Of which in detached rigid bodies.</summary>
    public double DetachedMassKg;
    public int Bonds;
    public double MaxK, MeanK;
    public int VacuumExposedCells;
    /// <summary>Highest gas pressure the component touches, and one empty base cell where it was read.</summary>
    public double PressurePa;
    public int PressureX = -1, PressureY = -1;
    /// <summary>Mass-weighted melting point of the component's materials, K.</summary>
    public double MeltK;
    public double FractionVacuumExposed => Cells > 0 ? (double)VacuumExposedCells / Cells : 0;
    /// <summary>True if the gas at (PressureX, PressureY) is sealed in by this component alone (first-frame scans only).</summary>
    public bool Encloses;
}

/// <summary>§9 per-component damage row.</summary>
public sealed class ComponentDamage
{
    public int ComponentId, ObjectId;
    public string Tag = "";
    public int CellsInitial, CellsRemaining;
    public double FractionCellsLost;
    public double MassInitialKg, MassRemainingKg, MassDetachedKg, FractionMassLost;
    public int BondsInitial, BondsBroken;
    public double FractionBondsBroken;
    public double TemperaturePeakK, TemperatureCurrentMaxK, TemperatureCurrentMeanK;
    public double FractionVacuumExposed, FractionVacuumExposedInitial;
    /// <summary>NaN if the component did not enclose a pressurised volume at the first frame.</summary>
    public double PressureInitialPa = double.NaN, PressureCurrentPa = double.NaN;
    /// <summary>0..1 configurable aggregate; not a verdict.</summary>
    public double DamageFraction;

    public override string ToString() =>
        $"{Tag} (#{ComponentId}): damage {DamageFraction:F2}; mass {MassRemainingKg:G4}/{MassInitialKg:G4} kg ({FractionMassLost:P1} lost), cells {CellsRemaining}/{CellsInitial}, " +
        $"bonds broken {BondsBroken}/{BondsInitial} ({FractionBondsBroken:P1}), T peak {TemperaturePeakK:F0} K now max {TemperatureCurrentMaxK:F0} / mean {TemperatureCurrentMeanK:F1} K, " +
        $"vacuum-exposed {FractionVacuumExposedInitial:P0} -> {FractionVacuumExposed:P0}" +
        (double.IsNaN(PressureInitialPa) ? "" : $", pressure {PressureInitialPa / 1000:F1} -> {PressureCurrentPa / 1000:F1} kPa");
}

/// <summary>§9 report for one event (written at handoff; can be recomputed on demand).</summary>
public sealed class DamageReport
{
    public int EventId;
    public double T;
    public int WeightsVersion;
    public List<ComponentDamage> Components { get; } = new();
    public ComponentDamage? ByTag(string tag) => Components.Find(c => c.Tag == tag);
}

/// <summary>
/// Damage assessment (§9): a separate layer run at handoff and on demand. It aggregates per
/// component_id and emits a damage fraction from configurable weights. It never decides
/// whether a component works and never changes the world.
/// </summary>
public static class DamageAssessment
{
    /// <summary>Scan every labelled component (grid cells and rigid-body cells).</summary>
    public static Dictionary<int, ComponentScan> Scan(Simulation sim, DamageWeights wts, bool enclosure = false)
    {
        var w = sim.World;
        var gas = sim.Gas;
        gas.EnsureTopology();
        var res = new Dictionary<int, ComponentScan>();
        var tSum = new Dictionary<int, double>();
        var melt = new Dictionary<int, double>();
        foreach (var ci in w.Components)
            res[ci.Id] = new ComponentScan { ComponentId = ci.Id, ObjectId = ci.ObjectId, Tag = ci.Tag };
        ComponentScan? Get(int id) => id != 0 && res.TryGetValue(id, out var s) ? s : null;
        bool open = w.Edge == EdgeMode.Open;
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = 0; x < w.WidthCells; x++)
            {
                int i = w.Index(x, y);
                ref readonly Cell c = ref w.Cells[i];
                if (c.Material == 0 || c.BodyId != 0) continue;
                var s = Get(w.ComponentIds[i]);
                if (s == null) continue;
                double m = w.CellMass(c.Material); // a base-cell share of the (possibly coarse) cell
                s.Cells++;
                s.MassKg += m;
                tSum[s.ComponentId] = tSum.GetValueOrDefault(s.ComponentId) + m * c.TemperatureK;
                melt[s.ComponentId] = melt.GetValueOrDefault(s.ComponentId) + m * w.Materials[c.Material].MeltK;
                s.MaxK = Math.Max(s.MaxK, c.TemperatureK);
                if (w.RungAt(x, y) == 1) s.Bonds += System.Numerics.BitOperations.PopCount(w.Bonds[i]);
                bool exposed = false;
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + (k == 0 ? 1 : k == 1 ? -1 : 0), ny = y + (k == 2 ? 1 : k == 3 ? -1 : 0);
                    if (!w.InBounds(nx, ny)) { if (open) exposed = true; continue; }
                    if (w.MaterialAt(nx, ny) != 0) continue;
                    int node = gas.NodeAt(nx, ny);
                    double p = node < 0 ? 0 : gas.NodePressure(node);
                    if (p < wts.VacuumPressurePa) exposed = true;
                    if (p > s.PressurePa) { s.PressurePa = p; s.PressureX = nx; s.PressureY = ny; }
                }
                if (exposed) s.VacuumExposedCells++;
            }
        foreach (var b in sim.Bodies.Bodies)
            foreach (var bc in b.Cells)
            {
                var s = Get(bc.ComponentId);
                if (s == null) continue;
                double m = w.CellMass(bc.Material);
                s.Cells++;
                s.MassKg += m;
                s.DetachedMassKg += m;
                tSum[s.ComponentId] = tSum.GetValueOrDefault(s.ComponentId) + m * bc.TemperatureK;
                melt[s.ComponentId] = melt.GetValueOrDefault(s.ComponentId) + m * w.Materials[bc.Material].MeltK;
                s.MaxK = Math.Max(s.MaxK, bc.TemperatureK);
                s.Bonds += System.Numerics.BitOperations.PopCount(bc.Bonds);
            }
        foreach (var s in res.Values)
        {
            s.MeanK = s.MassKg > 0 ? tSum[s.ComponentId] / s.MassKg : 0;
            s.MeltK = s.MassKg > 0 ? melt[s.ComponentId] / s.MassKg : 0;
            if (enclosure && s.PressureX >= 0 && s.PressurePa >= wts.EnclosedPressurePa) s.Encloses = Encloses(w, s.ComponentId, s.PressureX, s.PressureY);
        }
        return res;
    }

    /// <summary>
    /// Does this component alone seal in the gas at (x, y)? Flood from it with only the
    /// component's own cells as walls (everything else passable): if the flood cannot reach
    /// the scene edge, the component encloses that volume (a tank, a pressure hull), and a
    /// block merely standing in a cabin does not.
    /// </summary>
    private static bool Encloses(World w, int component, int x, int y)
    {
        int W = w.WidthCells, H = w.HeightCells;
        var seen = new bool[W * H];
        var st = new Stack<int>();
        st.Push(y * W + x); seen[y * W + x] = true;
        while (st.Count > 0)
        {
            int k = st.Pop();
            int cx = k % W, cy = k / W;
            if (cx == 0 || cy == 0 || cx == W - 1 || cy == H - 1) return false;
            for (int d = 0; d < 4; d++)
            {
                int nx = cx + (d == 0 ? 1 : d == 1 ? -1 : 0), ny = cy + (d == 2 ? 1 : d == 3 ? -1 : 0);
                int j = ny * W + nx;
                if (seen[j]) continue;
                seen[j] = true;
                int i = w.Index(nx, ny);
                if (w.Cells[i].Material != 0 && w.Cells[i].BodyId == 0 && w.ComponentIds[i] == component) continue;
                st.Push(j);
            }
        }
        return true;
    }

    /// <summary>Raise the running peak temperatures with the current state.</summary>
    public static void UpdatePeaks(Dictionary<int, double> peaks, Dictionary<int, ComponentScan> now)
    {
        foreach (var (id, s) in now) peaks[id] = Math.Max(peaks.GetValueOrDefault(id), s.MaxK);
    }

    /// <summary>Build the report: first-frame scan vs now, with the peak temperatures seen in between.</summary>
    public static DamageReport Report(Simulation sim, int eventId, Dictionary<int, ComponentScan> first, Dictionary<int, double> peaks, DamageWeights wts)
    {
        var now = Scan(sim, wts);
        var rep = new DamageReport { EventId = eventId, T = sim.SimTime, WeightsVersion = wts.Version };
        foreach (var (id, f) in first)
        {
            if (f.Cells == 0) continue; // did not exist at the first frame
            var n = now.GetValueOrDefault(id) ?? new ComponentScan { ComponentId = id, ObjectId = f.ObjectId, Tag = f.Tag };
            var d = new ComponentDamage
            {
                ComponentId = id, ObjectId = f.ObjectId, Tag = f.Tag,
                CellsInitial = f.Cells, CellsRemaining = n.Cells,
                FractionCellsLost = Math.Clamp(1 - (double)n.Cells / f.Cells, 0, 1),
                MassInitialKg = f.MassKg, MassRemainingKg = n.MassKg, MassDetachedKg = n.DetachedMassKg,
                FractionMassLost = Math.Clamp(1 - n.MassKg / f.MassKg, 0, 1),
                BondsInitial = f.Bonds, BondsBroken = Math.Max(0, f.Bonds - n.Bonds),
                TemperaturePeakK = Math.Max(Math.Max(peaks.GetValueOrDefault(id), f.MaxK), n.MaxK),
                TemperatureCurrentMaxK = n.MaxK, TemperatureCurrentMeanK = n.MeanK,
                FractionVacuumExposed = n.FractionVacuumExposed, FractionVacuumExposedInitial = f.FractionVacuumExposed,
            };
            d.FractionBondsBroken = f.Bonds > 0 ? (double)d.BondsBroken / f.Bonds : 0;
            double pressureLoss = 0;
            if (f.Encloses)
            {
                d.PressureInitialPa = f.PressurePa;
                int node = sim.World.MaterialAt(f.PressureX, f.PressureY) == 0 ? sim.Gas.NodeAt(f.PressureX, f.PressureY) : -1;
                // Where the enclosed gas was read is now solid: use the highest pressure the component touches now.
                d.PressureCurrentPa = node >= 0 ? sim.Gas.NodePressure(node) : n.PressurePa;
                pressureLoss = Math.Clamp(1 - d.PressureCurrentPa / d.PressureInitialPa, 0, 1);
            }
            double overT = f.MeltK > f.MaxK ? Math.Clamp((d.TemperaturePeakK - f.MaxK) / (f.MeltK - f.MaxK), 0, 1) : 0;
            double vac = Math.Clamp(d.FractionVacuumExposed - d.FractionVacuumExposedInitial, 0, 1);
            double sum = wts.MassLost * d.FractionMassLost + wts.BondsBroken * d.FractionBondsBroken
                + wts.OverTemperature * overT + wts.VacuumExposure * vac + wts.PressureLoss * pressureLoss;
            d.DamageFraction = n.Cells == 0 ? 1 : Math.Clamp(sum, 0, 1);
            rep.Components.Add(d);
        }
        return rep;
    }
}
