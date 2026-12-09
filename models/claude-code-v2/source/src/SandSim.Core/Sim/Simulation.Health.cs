using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>
/// Per-component damage report (brief 2.8). health = massFrac^a * bondFrac^b * contentsFrac^c * (1 - wH heat) * (1 - wD damage),
/// clamped to [0, 1] and kept as a running minimum. Weights in Data/health.json. See NOTES.md.
/// </summary>
public sealed partial class Simulation
{
    internal sealed class CompAgg
    {
        public double[] Mass, HalfBonds, Contents, MaxT, SumMT, SolidM, HeatM, DmgM;
        public int[] Cells, BaseCells, Exposed;
        public double[] CellsF;
        public CompAgg(int n)
        {
            Mass = new double[n]; HalfBonds = new double[n]; Contents = new double[n]; MaxT = new double[n]; SumMT = new double[n];
            SolidM = new double[n]; HeatM = new double[n]; DmgM = new double[n];
            Cells = new int[n]; BaseCells = new int[n]; Exposed = new int[n]; CellsF = new double[n];
        }
    }

    internal double[] CompBaseHeat = Array.Empty<double>();

    /// <summary>Heat damage of one solid piece: 0 below the material's softening start, 1 at melting.</summary>
    private double HeatFraction(int mat, double peakT)
    {
        var md = Mats[mat];
        double t0 = md.SoftenStartK, t1 = md.MeltK;
        if (!(t1 > t0)) return peakT >= t1 ? 1 : 0;
        return Math.Clamp((peakT - t0) / (t1 - t0), 0, 1);
    }

    internal CompAgg AggregateComponents()
    {
        int nc = Math.Max(CompInitMass.Length, (Spec?.Components.Count ?? 0) + 1);
        nc = Math.Max(nc, MaxCompId() + 1);
        var a = new CompAgg(nc);
        double h0 = W.Cell;
        for (int i = 0; i < W.N; i++)
        {
            int c = W.Comp[i];
            if (Gas.Total[i] > 0 && Gas.HomeComp[i] > 0 && Gas.HomeComp[i] < nc) a.Contents[Gas.HomeComp[i]] += Gas.Total[i];
            if (c <= 0 || c >= nc) continue;
            double m = W.Mass[i];
            if (m <= 0) continue;
            var md = Mats[W.Mat[i]];
            double t = md.TemperatureFromE(W.Energy[i] / m);
            a.Mass[c] += m; a.SumMT[c] += m * t; a.MaxT[c] = Math.Max(a.MaxT[c], t);
            a.Cells[c]++; a.BaseCells[c]++; a.CellsF[c] += 1;
            a.HalfBonds[c] += System.Numerics.BitOperations.PopCount(W.Bonds[i]);
            a.DmgM[c] += m * W.Damage[i];
            if (W.Kind[i] == CellKind.Liquid) a.Contents[c] += m;
            else if (W.Kind[i] == CellKind.Solid) { a.SolidM[c] += m; a.HeatM[c] += m * HeatFraction(W.Mat[i], Math.Max(W.PeakT[i], t)); }
            // Exposure: a face on vacuum (no matter, no gas, no body).
            int x = i % W.W, y = i / W.W;
            for (int d = 0; d < 8; d += 2)
            {
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (W.Kind[j] == CellKind.Empty && Gas.Total[j] <= 0 && W.BodyAt[j] == 0 && W.TileOwner[W.TileOf(nx, ny)] == 0) { a.Exposed[c]++; break; }
            }
        }
        foreach (var b in Bodies)
        {
            double f = (b.CellSize / h0) * (b.CellSize / h0);
            for (int k = 0; k < b.Count; k++)
            {
                int c = b.Comp[k];
                if (c <= 0 || c >= nc) continue;
                double m = b.M[k];
                if (m <= 0) continue;
                double t = Mats[b.Mat[k]].TemperatureFromE(b.E[k] / m);
                a.Mass[c] += m; a.SumMT[c] += m * t; a.MaxT[c] = Math.Max(a.MaxT[c], t);
                a.CellsF[c] += f;
                a.HalfBonds[c] += System.Numerics.BitOperations.PopCount(b.Bonds[k]) * f;
                a.DmgM[c] += m * b.Damage[k];
                if (b.CKind[k] == CellKind.Liquid) a.Contents[c] += m;
                else if (b.CKind[k] == CellKind.Solid) { a.SolidM[c] += m; a.HeatM[c] += m * HeatFraction(b.Mat[k], Math.Max(b.PeakT[k], t)); }
            }
        }
        for (int i = 0; i < P.Count; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            int c = P.Comp[i];
            if (c <= 0 || c >= nc) continue;
            double m = P.M[i];
            if (m <= 0) continue;
            double f = (P.S[i] / h0) * (P.S[i] / h0);
            double t = Mats[P.Mat[i]].TemperatureFromE(P.E[i] / m);
            a.Mass[c] += m; a.SumMT[c] += m * t; a.MaxT[c] = Math.Max(a.MaxT[c], t);
            a.CellsF[c] += f;
            a.HalfBonds[c] += P.NBond[i] * f;
            a.DmgM[c] += m * P.Dmg[i];
            if ((P.Flags[i] & PFlags.Liquid) != 0) a.Contents[c] += m;
            else { a.SolidM[c] += m; a.HeatM[c] += m * HeatFraction(P.Mat[i], Math.Max(P.PeakT[i], t)); }
        }
        for (int c = 0; c < nc; c++) a.Cells[c] = Math.Max(a.Cells[c], (int)Math.Round(a.CellsF[c]));
        return a;
    }

    private int MaxCompId()
    {
        int m = 0;
        for (int i = 0; i < W.N; i++) if (W.Comp[i] > m) m = W.Comp[i];
        foreach (var b in Bodies) for (int k = 0; k < b.Count; k++) if (b.Comp[k] > m) m = b.Comp[k];
        return m;
    }

    /// <summary>Grow the per-component arrays to hold id c (components created by Paint).</summary>
    internal void EnsureComponent(int c)
    {
        if (c < CompInitMass.Length) return;
        int n = c + 1;
        Array.Resize(ref CompInitMass, n); Array.Resize(ref CompInitBonds, n); Array.Resize(ref CompInitContents, n);
        Array.Resize(ref CompBrokenBondWeight, n); Array.Resize(ref CompPeakT, n); Array.Resize(ref CompHasContents, n);
        Array.Resize(ref CompBaseHeat, n);
        int old = CompHealth.Length;
        Array.Resize(ref CompHealth, n);
        for (int i = old; i < n; i++) CompHealth[i] = 1;
    }

    /// <summary>(Re)take the baseline of the given components from the current state (load, or a Paint that authors them).</summary>
    internal void Rebaseline(IEnumerable<int> comps)
    {
        var agg = AggregateComponents();
        foreach (int c in comps)
        {
            if (c <= 0) continue;
            EnsureComponent(c);
            CompInitMass[c] = c < agg.Mass.Length ? agg.Mass[c] : 0;
            CompInitBonds[c] = c < agg.Mass.Length ? agg.HalfBonds[c] : 0;
            CompInitContents[c] = c < agg.Mass.Length ? agg.Contents[c] : 0;
            CompHasContents[c] = CompInitContents[c] > 0;
            CompPeakT[c] = c < agg.Mass.Length ? agg.MaxT[c] : 0;
            CompBaseHeat[c] = c < agg.Mass.Length && agg.SolidM[c] > 0 ? agg.HeatM[c] / agg.SolidM[c] : 0;
            CompBrokenBondWeight[c] = 0;
            CompHealth[c] = 1;
            int idx = Components.FindIndex(ci => ci.Id == c);
            string tag = idx >= 0 ? Components[idx].Tag : $"painted-{c}";
            var info = new ComponentInfo(c, tag, c < agg.Cells.Length ? agg.Cells[c] : 0, CompInitMass[c], (int)Math.Round(CompInitBonds[c] / 2));
            if (idx >= 0) Components[idx] = info; else { Components.Add(info); Components.Sort((p, q) => p.Id.CompareTo(q.Id)); }
        }
    }

    /// <summary>Health of every component right now (updates the running minimum).</summary>
    internal void ReadHealth(List<ComponentHealth> dest)
    {
        if (Components.Count == 0) return;
        var agg = AggregateComponents();
        var hc = Data.Health;
        foreach (var info in Components)
        {
            int c = info.Id;
            EnsureComponent(c);
            double m = c < agg.Mass.Length ? agg.Mass[c] : 0;
            double m0 = CompInitMass[c];
            double massFrac = m0 > 0 ? m / m0 : 0;
            if (massFrac > 1 - 1e-9) massFrac = 1; // splitting a cell into particles and back is exact only to rounding
            double b0 = CompInitBonds[c];
            double bondFrac = b0 > 0 ? Math.Clamp(1 - CompBrokenBondWeight[c] / b0, 0, 1) : 1;
            double contents = c < agg.Contents.Length ? agg.Contents[c] : 0;
            double contFrac = CompHasContents[c] && CompInitContents[c] > 0 ? Math.Clamp(contents / CompInitContents[c], 0, 1) : 1;
            if (contFrac > 1 - 1e-9) contFrac = 1;
            double heat = agg.SolidM[c] > 0 ? agg.HeatM[c] / agg.SolidM[c] : 0;
            double hb = CompBaseHeat.Length > c ? CompBaseHeat[c] : 0;
            double heatFrac = hb < 1 ? Math.Clamp((heat - hb) / (1 - hb), 0, 1) : 0;
            if (heatFrac < 1e-12) heatFrac = 0;
            double dmg = m > 0 ? Math.Clamp(agg.DmgM[c] / m, 0, 1) : 0;
            if (dmg < 1e-12) dmg = 0;
            double health = m <= 0 ? 0 :
                Math.Pow(massFrac, hc.MassExponent) * Math.Pow(bondFrac, hc.BondExponent) * Math.Pow(contFrac, hc.ContentsExponent)
                * (1 - hc.HeatWeight * heatFrac) * (1 - hc.DamageWeight * dmg);
            health = Math.Clamp(health, 0, 1);
            if (double.IsNaN(health)) health = 0;
            health = Math.Min(health, CompHealth[c]);
            CompHealth[c] = health;
            double maxT = c < agg.MaxT.Length ? agg.MaxT[c] : 0;
            CompPeakT[c] = Math.Max(CompPeakT[c], maxT);
            int baseCells = c < agg.BaseCells.Length ? agg.BaseCells[c] : 0;
            dest.Add(new ComponentHealth
            {
                ComponentId = c,
                Health = health,
                CellsRemaining = c < agg.Cells.Length ? agg.Cells[c] : 0,
                MassRemainingKg = m,
                BondsIntact = (int)Math.Round((c < agg.HalfBonds.Length ? agg.HalfBonds[c] : 0) / 2),
                PeakTemperatureK = CompPeakT[c],
                MeanTemperatureK = m > 0 ? agg.SumMT[c] / m : double.NaN,
                MaxTemperatureK = m > 0 ? maxT : double.NaN,
                VacuumExposedFraction = baseCells > 0 ? (double)agg.Exposed[c] / baseCells : 0,
                ContentsRetainedFraction = CompHasContents[c] ? contFrac : double.NaN,
            });
        }
    }
}
