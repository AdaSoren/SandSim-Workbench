using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>
/// Slow-layer heat: conduction between touching non-empty fine cells, heat
/// exchange between cells and the coarse gas at their faces, and radiation
/// from faces that touch vacuum.
///
/// - Conduction: each 4-neighbour face carries G·ΔT, G = k_harm · depth
///   (square cells: area dx·depth over distance dx). Explicit, sub-cycled under
///   the diffusion limit; each face's heat is taken from one cell and given to
///   the other, so it is exactly conservative. Empty cells never conduct.
/// - Gas exchange: h·A·(T_cell − T_gas) per face onto a gas node, limited so it
///   never overshoots the two temperatures.
/// - Radiation: q = εσT⁴ per face onto vacuum (no gas, or an open scene edge),
///   integrated exactly per sub-step (T ← (T⁻³ + 3kΔt)^(−1/3)) so it can never
///   undershoot. Space is at 0 K: radiation only removes energy, and the loss
///   is booked in <see cref="World.EnergyLostJ"/>. No surface-to-surface
///   exchange (FAQ Q3).
///
/// Only thermally active chunks are visited: those that changed temperature
/// last step, were touched by the CA, or touch gas or vacuum.
/// </summary>
public sealed class ThermalSolver
{
    public const double StefanBoltzmann = 5.670374419e-8;

    private double[] _dE = Array.Empty<double>();
    private bool[] _active = Array.Empty<bool>();
    private bool[] _nextActive = Array.Empty<bool>();
    private double[] _alpha = Array.Empty<double>();

    /// <summary>Heat transfer coefficient between a cell face and the coarse gas, W/(m^2 K).</summary>
    public double GasHeatTransferWm2K { get; set; } = 10.0;
    public bool RadiationEnabled { get; set; } = true;
    /// <summary>A chunk whose cells all changed by less than this (K) in a step goes to sleep.</summary>
    public double RestK { get; set; } = 1e-6;
    /// <summary>Safety factor on the explicit diffusion limit dx²/(4α).</summary>
    public double DiffusionSafety { get; set; } = 0.8;

    public int LastSubSteps { get; private set; }
    public int LastActiveChunks { get; private set; }
    /// <summary>Energy radiated in the last step, J.</summary>
    public double LastRadiatedJ { get; private set; }

    internal bool[] CaptureActive() => (bool[])_nextActive.Clone();

    internal void RestoreActive(World w, bool[] next)
    {
        Ensure(w);
        if (next.Length == _nextActive.Length) Array.Copy(next, _nextActive, next.Length);
        else Array.Fill(_nextActive, true);
    }

    private void Ensure(World w)
    {
        if (_dE.Length != w.Cells.Length) _dE = new double[w.Cells.Length];
        if (_active.Length != w.Chunks.Length)
        {
            _active = new bool[w.Chunks.Length];
            _nextActive = new bool[w.Chunks.Length];
            Array.Fill(_nextActive, true);
        }
        if (_alpha.Length != w.Materials.Count)
        {
            _alpha = new double[w.Materials.Count];
            for (int i = 1; i < _alpha.Length; i++)
            {
                ref readonly Material m = ref w.Materials[i];
                _alpha[i] = m.ConductivityWmK / (m.DensityKgM3 * m.SpecificHeatJKgK);
            }
        }
    }

    /// <summary>Wake every chunk (after a load, a paint or a source).</summary>
    public void WakeAll()
    {
        if (_nextActive.Length > 0) Array.Fill(_nextActive, true);
    }

    public void WakeChunk(int c)
    {
        if (c >= 0 && c < _nextActive.Length) _nextActive[c] = true;
    }

    /// <summary>Advance heat by dt seconds.</summary>
    public void Step(World w, GasField gas, double dt)
    {
        Ensure(w);
        gas.EnsureTopology();
        int nch = w.Chunks.Length;
        int awake = 0;
        double alphaMax = 0;
        for (int c = 0; c < nch; c++)
        {
            ref Chunk ch = ref w.Chunks[c];
            _active[c] = _nextActive[c] || ch.Awake != 0 || ch.HasNext;
            _nextActive[c] = false;
            if (_active[c]) awake++;
        }
        LastActiveChunks = awake;
        LastRadiatedJ = 0;
        LastSubSteps = 0;
        if (awake == 0) return;

        for (int c = 0; c < nch; c++)
        {
            if (!_active[c]) continue;
            ForChunkCells(w, c, (x, y, i) =>
            {
                int mat = w.Cells[i].Material;
                if (mat != 0 && _alpha[mat] > alphaMax) alphaMax = _alpha[mat];
            });
        }
        double dx = w.BaseCellSizeM;
        double subMax = alphaMax > 0 ? DiffusionSafety * dx * dx / (4 * alphaMax) : dt;
        int steps = Math.Max(1, (int)Math.Ceiling(dt / subMax - 1e-9));
        double sub = dt / steps;

        // Remember start temperatures of active chunks to decide who sleeps.
        var startT = new Dictionary<int, double[]>();
        for (int c = 0; c < nch; c++)
        {
            if (!_active[c]) continue;
            var arr = new double[World.CellsPerChunkSlot];
            int b = c * World.CellsPerChunkSlot;
            for (int k = 0; k < arr.Length; k++) arr[k] = w.Cells[b + k].TemperatureK;
            startT[c] = arr;
        }

        for (int s = 0; s < steps; s++)
        {
            SubStep(w, gas, sub);
            LastSubSteps++;
        }

        // Activity for the next step.
        foreach (var (c, arr) in startT)
        {
            int b = c * World.CellsPerChunkSlot;
            bool changed = false;
            for (int k = 0; k < arr.Length && !changed; k++)
                if (Math.Abs(w.Cells[b + k].TemperatureK - arr[k]) > RestK) changed = true;
            if (changed)
            {
                // Wake the chunk and its neighbours: heat may cross into them next step.
                var ch = w.Chunks[c];
                for (int dy = -1; dy <= 1; dy++)
                    for (int dxc = -1; dxc <= 1; dxc++)
                    {
                        int cx = ch.Cx + dxc, cy = ch.Cy + dy;
                        if (cx >= 0 && cy >= 0 && cx < w.ChunksX && cy < w.ChunksY) _nextActive[cy * w.ChunksX + cx] = true;
                    }
            }
        }
    }

    /// <summary>Visit every stored cell of a chunk (any rung) as (anchor base x, anchor base y, cell index).</summary>
    private static void ForChunkCells(World w, int c, Action<int, int, int> visit)
    {
        ref Chunk ch = ref w.Chunks[c];
        int r = ch.Rung, n = ch.CellsPerSide;
        int bx = ch.Cx * World.ChunkSize, by = ch.Cy * World.ChunkSize;
        for (int ly = 0; ly < n; ly++)
            for (int lx = 0; lx < n; lx++)
            {
                int x = bx + lx * r, y = by + ly * r;
                if (!w.InBounds(x, y)) continue;
                visit(x, y, c * World.CellsPerChunkSlot + ly * World.ChunkSize + lx);
            }
    }

    private int[] _vac = Array.Empty<int>();

    /// <summary>
    /// One explicit sub-step. Faces are visited per base-cell edge, so cells of any rung meet
    /// correctly: a face segment of length dx between cells of a and b base cells carries
    /// G = depth / (a/(2k1) + b/(2k2)) (series half-cells; a = b = 1 is the harmonic mean).
    /// A coarse cell's r edge segments add up to its full face. Edges inside one coarse cell
    /// are skipped.
    /// </summary>
    private void SubStep(World w, GasField gas, double dt)
    {
        int nch = w.Chunks.Length;
        var mats = w.Materials;
        double depth = w.SlabDepthM, dx = w.BaseCellSizeM;
        double faceArea = dx * depth;
        double sigmaA = StefanBoltzmann * faceArea;
        bool openEdge = w.Edge == EdgeMode.Open;
        if (_vac.Length != w.Cells.Length) _vac = new int[w.Cells.Length];

        for (int c = 0; c < nch; c++)
        {
            if (!_active[c]) continue;
            ref Chunk ch = ref w.Chunks[c];
            int r = ch.Rung;
            int bx = ch.Cx * World.ChunkSize, by = ch.Cy * World.ChunkSize;
            int x1 = Math.Min(bx + World.ChunkSize, w.WidthCells), y1 = Math.Min(by + World.ChunkSize, w.HeightCells);
            for (int y = by; y < y1; y++)
            {
                for (int x = bx; x < x1; x++)
                {
                    int i = w.Index(x, y);
                    ref Cell cell = ref w.Cells[i];
                    if (cell.Material == 0) continue;
                    ref readonly Material m = ref mats[cell.Material];
                    double t = cell.TemperatureK;
                    double cap = w.CellMass(cell.Material, r) * m.SpecificHeatJKgK;
                    for (int k = 0; k < 4; k++)
                    {
                        int nx = x + (k == 0 ? 1 : k == 1 ? -1 : 0), ny = y + (k == 2 ? 1 : k == 3 ? -1 : 0);
                        if (!w.InBounds(nx, ny))
                        {
                            if (openEdge) _vac[i]++;
                            continue;
                        }
                        int j = w.Index(nx, ny);
                        if (j == i) continue; // inside one coarse cell
                        int nc = w.ChunkIndexOf(nx, ny);
                        ref Cell nb = ref w.Cells[j];
                        if (nb.Material != 0)
                        {
                            // Conduction: each face once (right / down), or from this side if the other chunk is asleep.
                            bool owner = k == 0 || k == 2 || !_active[nc];
                            if (!owner) continue;
                            ref readonly Material nm = ref mats[nb.Material];
                            double k1 = m.ConductivityWmK, k2 = nm.ConductivityWmK;
                            if (k1 <= 0 || k2 <= 0) continue;
                            int rb = w.Chunks[nc].Rung;
                            double g = depth / (r / (2 * k1) + rb / (2 * k2));
                            double q = g * (t - nb.TemperatureK) * dt;
                            _dE[i] -= q;
                            _dE[j] += q;
                            if (!_active[nc] && q != 0) _nextActive[nc] = true;
                            continue;
                        }
                        int node = gas.NodeAt(nx, ny);
                        if (node < 0 || gas.IsVacuum(node))
                        {
                            _vac[i]++;
                            continue;
                        }
                        // Exchange with the gas node, limited to a quarter of the smaller capacity's gap.
                        double tg = gas.NodeTemperature(node);
                        double cg = gas.NodeSpecificHeat(node);
                        double qg = GasHeatTransferWm2K * faceArea * (t - tg) * dt;
                        double lim = 0.25 * Math.Abs(t - tg) * Math.Min(cap, cg);
                        if (Math.Abs(qg) > lim) qg = Math.Sign(qg) * lim;
                        _dE[i] -= qg;
                        gas.AddHeat(node, qg);
                    }
                }
            }
        }

        // Radiation per cell from its vacuum faces, then apply.
        for (int c = 0; c < nch; c++)
        {
            ref Chunk ch = ref w.Chunks[c];
            bool any = _active[c] || _nextActive[c];
            if (!any) continue;
            int r = ch.Rung, n = ch.CellsPerSide;
            int b = c * World.CellsPerChunkSlot;
            for (int ly = 0; ly < n; ly++)
            {
                for (int lx = 0; lx < n; lx++)
                {
                    int i = b + ly * World.ChunkSize + lx;
                    double d = _dE[i];
                    int vac = _vac[i];
                    if (d == 0 && vac == 0) continue;
                    _dE[i] = 0; _vac[i] = 0;
                    ref Cell cell = ref w.Cells[i];
                    if (cell.Material == 0) continue;
                    ref readonly Material m = ref mats[cell.Material];
                    double cap = w.CellMass(cell.Material, r) * m.SpecificHeatJKgK;
                    double t = cell.TemperatureK;
                    if (RadiationEnabled && vac > 0 && m.Emissivity > 0 && t > 0)
                    {
                        // Exact integration of C dT/dt = -k' T^4 over the sub-step, at the cell's current T.
                        double kk = m.Emissivity * sigmaA * vac / cap;
                        double t1 = Math.Pow(Math.Pow(t, -3) + 3 * kk * dt, -1.0 / 3.0);
                        double lost = cap * (t - t1);
                        d -= lost;
                        w.EnergyLostJ += lost;
                        LastRadiatedJ += lost;
                    }
                    cell.TemperatureK += d / cap;
                }
            }
        }
    }
}
