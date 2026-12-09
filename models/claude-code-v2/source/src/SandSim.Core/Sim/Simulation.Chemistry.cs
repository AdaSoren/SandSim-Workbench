using System;
using System.Collections.Generic;
using System.Text.Json;

namespace SandSim.Core.Sim;

/// <summary>A gas-phase reaction from reactions.json, resolved to material ids.</summary>
public sealed class ReactionDef
{
    public string Name = "";
    public int Fuel, Oxidiser;
    public double OxPerFuel;
    public (int Mat, double KgPerKgFuel)[] Products = Array.Empty<(int, double)>();
    public double HeatJPerKgFuel, IgnitionK, Rate, FlameSpeedMs;
}

/// <summary>
/// Chemistry: gas-phase combustion in the gas field. Species are consumed and produced in place (cell mass is unchanged),
/// and the heat of reaction is added to the cell's gas energy. Stored chemical energy is not part of the audited energy,
/// so each conversion is booked as chemical-to-thermal (InjectedEnergyJ and the chem_energy_released_j metric).
/// </summary>
public sealed partial class Simulation
{
    private ReactionDef[] _reactions = Array.Empty<ReactionDef>();
    public IReadOnlyList<ReactionDef> Reactions => _reactions;
    /// <summary>Fuel burned per reaction (kg) and heat released per reaction (J) since load.</summary>
    public double[] ChemFuelBurned = Array.Empty<double>();
    public double[] ChemHeat = Array.Empty<double>();
    /// <summary>Booked chemical-to-thermal conversion, J (included in InjEnergy): the heat of reaction plus the shift
    /// between the species' own energy reference states at 298 K. With it, the sensible energy (relative to 298 K) of the
    /// cell rises by exactly the heat of reaction.</summary>
    public double ChemBooked;
    /// <summary>Reference temperature of the heats of reaction (K).</summary>
    public const double ChemRefK = 298.15;
    private float[] _flame = Array.Empty<float>();
    private byte[] _hot = Array.Empty<byte>();

    private void InitReactions()
    {
        var list = new List<ReactionDef>();
        using var doc = JsonDocument.Parse(Data.ReactionsJson, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (doc.RootElement.TryGetProperty("reactions", out var arr))
            foreach (var r in arr.EnumerateArray())
            {
                string name = r.TryGetProperty("name", out var nm) ? nm.GetString() ?? "?" : "?";
                int Mat(string key)
                {
                    string s = r.GetProperty(key).GetString() ?? "";
                    int id = Mats.IdOf(s);
                    if (id <= 0) throw new JsonException($"reaction '{name}': unknown material '{s}' in '{key}'");
                    return id;
                }
                var d = new ReactionDef
                {
                    Name = name, Fuel = Mat("fuel"), Oxidiser = Mat("oxidiser"),
                    OxPerFuel = r.GetProperty("oxidiserPerFuel").GetDouble(),
                    HeatJPerKgFuel = r.GetProperty("heatOfReactionJPerKgFuel").GetDouble(),
                    IgnitionK = r.GetProperty("ignitionK").GetDouble(),
                    Rate = r.GetProperty("rate").GetDouble(),
                    FlameSpeedMs = r.TryGetProperty("flameSpeedMs", out var fs) ? fs.GetDouble() : 0,
                };
                var prods = new List<(int, double)>();
                double sum = 0;
                foreach (var p in r.GetProperty("products").EnumerateObject())
                {
                    int id = Mats.IdOf(p.Name);
                    if (id <= 0) throw new JsonException($"reaction '{name}': unknown product '{p.Name}'");
                    prods.Add((id, p.Value.GetDouble())); sum += p.Value.GetDouble();
                }
                double want = 1 + d.OxPerFuel;
                if (Math.Abs(sum - want) > 1e-3 * want)
                    throw new JsonException($"reaction '{name}': products sum to {sum} kg per kg fuel, reactants to {want}");
                // Scale away the rounding so mass is conserved exactly.
                for (int i = 0; i < prods.Count; i++) prods[i] = (prods[i].Item1, prods[i].Item2 * want / sum);
                d.Products = prods.ToArray();
                if (Mats[d.Fuel].GasMixture != null || Mats[d.Oxidiser].GasMixture != null)
                    throw new JsonException($"reaction '{name}': reactants must be pure species, not mixtures");
                list.Add(d);
            }
        _reactions = list.ToArray();
        ChemFuelBurned = new double[_reactions.Length];
        ChemHeat = new double[_reactions.Length];
    }

    private void ChemReset()
    {
        Array.Clear(ChemFuelBurned); Array.Clear(ChemHeat); ChemBooked = 0;
        _flame = Array.Empty<float>(); _hot = Array.Empty<byte>();
    }

    private void HotMark(int j, double ign)
    {
        if (_hot[j] != 0) return;
        if (W.Mass[j] > 0) _hot[j] = (byte)(CellT(j) >= ign ? 3 : 1);
        else if (Gas.Total[j] > 0) _hot[j] = (byte)(GasTemperature(j) >= ign ? 2 : 1);
        else _hot[j] = 1;
    }

    /// <summary>One chemistry step of length h over the whole grid (after the gas step).</summary>
    private void StepChemistry(double h)
    {
        if (_reactions.Length == 0 || h <= 0) return;
        int n = W.N;
        for (int ri = 0; ri < _reactions.Length; ri++)
        {
            var r = _reactions[ri];
            int sf = Gas.SpeciesIndex[r.Fuel], so = Gas.SpeciesIndex[r.Oxidiser];
            if (sf < 0 || so < 0) continue;
            var F = Gas.Rho[sf]; var O = Gas.Rho[so];
            if (_flame.Length != n * _reactions.Length) { _flame = new float[n * _reactions.Length]; _hot = new byte[n]; }
            int off = ri * n;
            bool anyMix = false;
            for (int i = 0; i < n && !anyMix; i++) if (F[i] > 0 && O[i] > 0) anyMix = true;
            if (!anyMix) { Array.Clear(_flame, off, n); continue; }
            // Pass 1 (read only): which cells around the mixture are hot enough to light it: 0 unknown, 1 cold,
            // 2 hot gas, 3 hot condensed surface.
            Array.Clear(_hot);
            for (int i = 0; i < n; i++)
            {
                if (F[i] <= 0 || O[i] <= 0) continue;
                int x = i % W.W, y = i / W.W;
                HotMark(i, r.IgnitionK);
                if (x > 0) HotMark(i - 1, r.IgnitionK);
                if (x < W.W - 1) HotMark(i + 1, r.IgnitionK);
                if (y > 0) HotMark(i - W.W, r.IgnitionK);
                if (y < W.H - 1) HotMark(i + W.W, r.IgnitionK);
            }
            double kh = r.Rate * h; double frac = kh < 1e-6 ? kh : 1 - Math.Exp(-kh);
            double front = r.FlameSpeedMs * h / W.Cell;
            // Pass 2: burn in lit cells.
            for (int i = 0; i < n; i++)
            {
                double mf = F[i], mo = O[i];
                if (mf <= 0 || mo <= 0) { _flame[off + i] = 0; continue; }
                if (!GasOpen(i)) continue;
                bool lit = _hot[i] >= 2;
                if (!lit)
                {
                    int x = i % W.W, y = i / W.W;
                    int nb = Math.Max(Math.Max(x > 0 ? _hot[i - 1] : 0, x < W.W - 1 ? _hot[i + 1] : 0),
                                      Math.Max(y > 0 ? _hot[i - W.W] : 0, y < W.H - 1 ? _hot[i + W.W] : 0));
                    if (nb >= 2)
                    {
                        // A touching hot condensed surface lights the gas at once; hot gas spreads at the flame speed.
                        _flame[off + i] += (float)front;
                        lit = nb == 3 || _flame[off + i] >= 1f;
                    }
                    else _flame[off + i] = 0;
                }
                if (!lit) continue;
                double lim = Math.Min(mf, mo / r.OxPerFuel);
                double dmf = lim * frac;
                if (dmf <= 0) continue;
                double dmo = dmf * r.OxPerFuel;
                if (dmf > mf) dmf = mf;
                if (dmo > mo) dmo = mo;
                double t0 = ChemRefK; // Hess: the heat of reaction is given at 298 K, so species swap at that reference
                var mdF = Mats[r.Fuel]; var mdO = Mats[r.Oxidiser];
                double dRef = -dmf * mdF.GasEFromT(t0) - dmo * mdO.GasEFromT(t0);
                double made = 0;
                F[i] = mf - dmf; O[i] = mo - dmo;
                for (int k = 0; k < r.Products.Length; k++)
                {
                    var (pm, kg) = r.Products[k];
                    double dm = kg * dmf;
                    if (k == r.Products.Length - 1) dm = dmf + dmo - made; // exact mass balance
                    made += dm;
                    int slot = Gas.Slot(pm);
                    Gas.Rho[slot][i] += dm;
                    dRef += dm * Mats[pm].GasEFromT(t0);
                }
                double q = dmf * r.HeatJPerKgFuel;
                double de = q + dRef;
                Gas.En[i] += de;
                InjEnergy += de;
                ChemBooked += de;
                ChemReleased += q;
                ChemHeat[ri] += q;
                ChemFuelBurned[ri] += dmf;
                WakeGas(i);
            }
        }
    }
}
