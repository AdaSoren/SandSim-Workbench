using System;

namespace SandSim.Core.Sim;

public sealed partial class Simulation
{
    private void GasReset() { }

    /// <summary>Fill cell i with gas of material m (a pure gas or a mixture such as air) at p, T. Booked as part of the
    /// initial state when called during load; callers that add gas later book it as injected.</summary>
    internal (double Mass, double Energy) AddGasAt(int i, int m, double pPa, double tK)
    {
        var md = Mats[m];
        double v = W.CellVolume;
        double mass = 0, energy = 0;
        if (md.GasMixture != null)
        {
            // p = rho * R_mix * T with R_mix = sum f_s R_s
            double rmix = 0;
            foreach (var (s, f) in md.GasMixture) rmix += f * Mats[s].GasR;
            double rho = pPa / (rmix * tK);
            foreach (var (s, f) in md.GasMixture)
            {
                double ms = f * rho * v;
                int slot = Gas.Slot(s);
                Gas.Rho[slot][i] += ms;
                double es = ms * Mats[s].GasEFromT(tK);
                Gas.En[i] += es;
                Gas.Total[i] += ms;
                mass += ms; energy += es;
            }
        }
        else
        {
            double rho = pPa / (md.GasR * tK);
            double ms = rho * v;
            int slot = Gas.Slot(m);
            Gas.Rho[slot][i] += ms;
            double es = ms * md.GasEFromT(tK);
            Gas.En[i] += es;
            Gas.Total[i] += ms;
            mass = ms; energy = es;
        }
        WakeGas(i);
        return (mass, energy);
    }

    /// <summary>Add gas of material m at partial pressure p and temperature T to every empty cell whose centre is in the
    /// rectangle (metres), on top of what is there (scenes hold one gas per cell; this makes mixtures such as fuel in
    /// air). Booked as injected mass and energy. Returns the mass added.</summary>
    public double AddGasRect(double xM, double yM, double wM, double hM, int m, double pPa, double tK)
    {
        double added = 0;
        for (int i = 0; i < W.N; i++)
        {
            if (W.Kind[i] != CellKind.Empty || W.BodyAt[i] != 0) continue;
            var (cx, cy) = W.Centre(i % W.W, i / W.W);
            if (cx < xM || cx > xM + wM || cy < yM || cy > yM + hM) continue;
            var (dm, de) = AddGasAt(i, m, pPa, tK);
            InjMass += dm; InjEnergy += de; added += dm;
        }
        Version++;
        return added;
    }

    /// <summary>Add vapour (mass m of material mat, total energy e incl. kinetic, momentum) to the gas cell under (x, y).
    /// Returns false if the point is outside the grid.</summary>
    internal bool AddVapour(double x, double y, int mat, double m, double eTotal, double px, double py)
    {
        if (!W.CellAt(x, y, out int cx, out int cy)) return false;
        int i = W.Idx(cx, cy);
        int slot = Gas.Slot(mat);
        Gas.Rho[slot][i] += m;
        Gas.Total[i] += m;
        Gas.En[i] += eTotal;
        Gas.Mx[i] += px; Gas.My[i] += py;
        WakeGas(i);
        return true;
    }

    /// <summary>Gas temperature of cell i (K), NaN if no gas.</summary>
    public double GasTemperature(int i)
    {
        double tot = Gas.Total[i];
        if (tot <= 0) return double.NaN;
        double ke = 0.5 * (Gas.Mx[i] * Gas.Mx[i] + Gas.My[i] * Gas.My[i]) / tot;
        double ein = Gas.En[i] - ke;
        double h0 = 0, cv = 0;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            double ms = Gas.Rho[s][i];
            if (ms <= 0) continue;
            var md = Mats[Gas.Species[s]];
            h0 += ms * md.GasH0; cv += ms * md.CvGas;
        }
        return cv > 0 ? Math.Max(0, (ein - h0) / cv) : double.NaN;
    }

    /// <summary>Gas pressure of cell i (Pa), 0 if no gas.</summary>
    public double GasPressure(int i)
    {
        double tot = Gas.Total[i];
        if (tot <= 0) return 0;
        double t = GasTemperature(i);
        double mr = 0;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            double ms = Gas.Rho[s][i];
            if (ms > 0) mr += ms * Mats[Gas.Species[s]].GasR;
        }
        return mr * t / W.CellVolume;
    }

    internal void WakeGas(int i) { GasWakeCell(i); }
}
