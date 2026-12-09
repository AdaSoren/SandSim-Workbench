using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SandSim.Core.Sim;

/// <summary>
/// Compressible multi-species gas on the base grid: finite-volume HLLE (first order, unsplit), positivity-preserving
/// wave speeds (vacuum fronts use the escape speed), reflecting walls at condensed cells, bodies and live event
/// particles, open (vacuum) grid edges with booked outflow, gravity with an energy-exact potential term, and sleeping
/// 4x4 tiles so gas at rest costs nothing.
/// </summary>
public sealed partial class Simulation
{
    private bool[] _gasActive = Array.Empty<bool>();
    private int[] _gasQuiet = Array.Empty<int>();
    [NoDeepCopy] private double[] _gRho = Array.Empty<double>(), _gU = Array.Empty<double>(), _gV = Array.Empty<double>(), _gP = Array.Empty<double>(),
        _gC = Array.Empty<double>(), _gH = Array.Empty<double>(), _gT = Array.Empty<double>(), _gT0 = Array.Empty<double>(), _gPhi = Array.Empty<double>(), _gS = Array.Empty<double>();
    [NoDeepCopy] private int[] _gPrimStamp = Array.Empty<int>();
    [NoDeepCopy] private byte[] _inflow = Array.Empty<byte>(); // per cell: bit f set if mass came in through face f (E,S,W,N) this sub-step
    private int _gPrimGen;
    [NoDeepCopy] private double[] _dMx = Array.Empty<double>(), _dMy = Array.Empty<double>(), _dEn = Array.Empty<double>();
    private readonly List<double[]> _dRho = new();
    [NoDeepCopy] private int[] _dStamp = Array.Empty<int>();
    private int _dGen;
    private readonly List<int> _activeTiles = new();
    public double GasClock;
    public long GasCellUpdates;
    public int ActiveGasTileCount { get { int n = 0; foreach (bool a in _gasActive) if (a) n++; return n; } }
    public bool GasTileActive(int t) => t < _gasActive.Length && _gasActive[t];

    private void EnsureGasArrays()
    {
        int n = W.N;
        if (_gRho.Length != n)
        {
            _gRho = new double[n]; _gU = new double[n]; _gV = new double[n]; _gP = new double[n]; _gC = new double[n]; _gH = new double[n]; _gT = new double[n]; _gT0 = new double[n]; _gPhi = new double[n]; _gS = new double[n];
            _gPrimStamp = new int[n]; _inflow = new byte[n]; _dMx = new double[n]; _dMy = new double[n]; _dEn = new double[n]; _dStamp = new int[n];
            _dRho.Clear();
        }
        while (_dRho.Count < Gas.Species.Count) _dRho.Add(new double[n]);
        int nt = W.TilesX * W.TilesY;
        if (_gasActive.Length != nt) { _gasActive = new bool[nt]; _gasQuiet = new int[nt]; }
    }

    private void GasWakeCell(int i)
    {
        if (W == null) return;
        EnsureGasArrays();
        int x = i % W.W, y = i / W.W;
        int tx = x / W.TileSize, ty = y / W.TileSize;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int ax = tx + dx, ay = ty + dy;
                if (ax < 0 || ay < 0 || ax >= W.TilesX || ay >= W.TilesY) continue;
                int t = ay * W.TilesX + ax;
                _gasActive[t] = true; _gasQuiet[t] = 0;
            }
    }

    /// <summary>Wake every tile with gas (after load, paint or anything that changes the walls broadly).</summary>
    internal void WakeAllGas()
    {
        EnsureGasArrays();
        for (int i = 0; i < W.N; i++) if (Gas.Total[i] > 0) GasWakeCell(i);
    }

    /// <summary>Can gas be in / flow through cell c right now?</summary>
    private bool GasOpen(int c)
    {
        if (W.Kind[c] != CellKind.Empty || W.BodyAt[c] != 0) return false;
        if (W.TileOwner[W.TileOfIndex(c)] != 0 && ParticlesIn(c)) return false;
        return true;
    }

    private void GasPrim(int c)
    {
        if (_gPrimStamp[c] == _gPrimGen) return;
        _gPrimStamp[c] = _gPrimGen;
        double m = Gas.Total[c];
        if (m <= 0 || !GasOpen(c)) { _gRho[c] = 0; _gU[c] = 0; _gV[c] = 0; _gP[c] = 0; _gC[c] = 0; _gH[c] = 0; _gT[c] = 0; _gS[c] = 0; _gT0[c] = double.NegativeInfinity; return; }
        double v = W.CellVolume;
        double u = Gas.Mx[c] / m, w = Gas.My[c] / m;
        double cv = 0, r = 0, h0 = 0;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            double ms = Gas.Rho[s][c];
            if (ms <= 0) continue;
            var md = Mats[Gas.Species[s]];
            cv += ms * md.CvGas; r += ms * md.GasR; h0 += ms * md.GasH0;
        }
        double ein = Gas.En[c] - 0.5 * m * (u * u + w * w) - h0;
        double t = cv > 0 ? Math.Max(ein / cv, 1.0) : 1.0; // floor for the wave speed only; energy is not changed
        double rho = m / v;
        double p = r / v * t;
        double gamma = (cv + r) / cv;
        _gRho[c] = rho; _gU[c] = u; _gV[c] = w; _gP[c] = p; _gT[c] = t;
        double phi = 0;
        if (HasGravity) { var (wx, wy) = W.Centre(c % W.W, c / W.W); phi = PotentialAt(wx, wy); }
        _gPhi[c] = phi;
        // Bernoulli constant per kg (cp T + v^2/2 + phi): constant along steady adiabatic flow, never raised by it
        _gT0[c] = ((cv + r) * t + 0.5 * m * (u * u + w * w)) / m + phi;
        _gC[c] = Math.Sqrt(gamma * p / rho);
        _gH[c] = (cv + r) / cv; // store gamma
        _gS[c] = t * Math.Pow(rho, 1 - _gH[c]); // entropy function T rho^(1-gamma), for FrontClamp
    }

    /// <summary>Per-tile accumulators (summed in tile order afterwards, so results do not depend on threading).</summary>
    private sealed class GasAcc
    {
        public double InjMass, InjEnergy, InjPx, InjPy, InjL, AnchorPx, AnchorPy, AnchorL, Lost;
        public int Updates;
        public readonly List<(int Body, int Cell, double Jx, double Jy, double Fx, double Fy)> Pushes = new();
        public void Clear() { InjMass = InjEnergy = InjPx = InjPy = InjL = AnchorPx = AnchorPy = AnchorL = Lost = 0; Updates = 0; Pushes.Clear(); }
    }
    private GasAcc[] _tileAcc = Array.Empty<GasAcc>();
    [NoDeepCopy] private List<(int Cell, int Species, double Deficit)>[] _tileClips = Array.Empty<List<(int, int, double)>>();
    /// <summary>Gas mass that zeroing over-drained cells would have created, repaid from neighbours / left unpaid (kg).</summary>
    /// <summary>Gas pushes on light free bodies that were limited (see the push loop in StepGas).</summary>
    public int GasPushesCapped;
    public bool LogCaps;
    public readonly List<string> CapLog = new();
    private readonly HashSet<int> _capLogged = new();
    public double GasClipRepaid, GasClipUnpaid;

    /// <summary>
    /// A cell driven below zero is set to zero, which creates mass; that mass is taken back from the same species in
    /// the nearest cells that hold it (ring by ring out to 3 cells, at most half of what each holds), so mass is
    /// conserved. Each donor gives a parcel: its share of the donor's energy and momentum goes too (booked as lost
    /// energy and on the anchor), so the donor's temperature and velocity do not change. (Leaving the energy behind
    /// heated the donors, which drained faster, which made more deficits: it ran away in k2-1.)
    /// </summary>
    private void RepayGasClips()
    {
        foreach (int t in _primTiles)
        {
            var list = _tileClips[t];
            foreach (var (c, sp, d) in list)
            {
                if (!double.IsFinite(d) || d <= 0) continue;
                double rem = d;
                int x = c % W.W, y = c / W.W;
                for (int r = 1; r <= 3 && rem > 0; r++)
                {
                    double avail = 0;
                    for (int dy = -r; dy <= r; dy++)
                        for (int dx = -r; dx <= r; dx++)
                        {
                            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r || !W.InGrid(x + dx, y + dy)) continue;
                            int j = W.Idx(x + dx, y + dy);
                            if (!GasOpen(j) || (_gNode.Length > 0 && _gNode[j] >= 0)) continue;
                            if (Gas.Rho[sp][j] > 0) avail += 0.5 * Gas.Rho[sp][j];
                        }
                    if (avail <= 0) continue;
                    double take = Math.Min(rem, avail), f = take / avail;
                    for (int dy = -r; dy <= r; dy++)
                        for (int dx = -r; dx <= r; dx++)
                        {
                            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r || !W.InGrid(x + dx, y + dy)) continue;
                            int j = W.Idx(x + dx, y + dy);
                            if (!GasOpen(j) || (_gNode.Length > 0 && _gNode[j] >= 0) || Gas.Rho[sp][j] <= 0) continue;
                            double q = f * 0.5 * Gas.Rho[sp][j];
                            // A parcel: its share of the donor's energy and momentum goes with it (the donor keeps its
                            // temperature and velocity), booked as lost energy and onto the anchor.
                            double fr = Gas.Total[j] > 0 ? q / Gas.Total[j] : 0;
                            double pe = Math.Max(0, Gas.En[j] * fr), px = Gas.Mx[j] * fr, py = Gas.My[j] * fr;
                            Gas.Rho[sp][j] -= q; Gas.Total[j] -= q;
                            Gas.En[j] -= pe; Gas.Mx[j] -= px; Gas.My[j] -= py;
                            LostEnergy += pe;
                            var (pcx, pcy) = W.Centre(j % W.W, j / W.W);
                            AnchorPx += px; AnchorPy += py; AnchorL += pcx * py - pcy * px;
                            WakeGas(j);
                        }
                    rem -= take;
                }
                GasClipRepaid += d - rem;
                GasClipUnpaid += rem;
            }
            list.Clear();
        }
    }
    private readonly List<int> _primTiles = new();
    private int[] _primTileStamp = Array.Empty<int>();
    private int _primTileGen;
    private readonly List<int>[] _colourTiles = { new(), new(), new(), new() };
    private double[] _tileSmax = Array.Empty<double>();

    /// <summary>Worker cap from SANDSIM_THREADS (default 6), read at load.</summary>
    public int Workers = 6;
    private ParallelOptions _par = new() { MaxDegreeOfParallelism = 6 };
    internal void ReadWorkerCap()
    {
        var env = Environment.GetEnvironmentVariable("SANDSIM_THREADS");
        Workers = int.TryParse(env, out int t) && t > 0 ? t : 6;
        _par = new ParallelOptions { MaxDegreeOfParallelism = Workers };
    }

    private void ForTiles(List<int> tiles, Action<int> body)
    {
        if (Workers <= 1 || tiles.Count < 8) { foreach (int t in tiles) body(t); return; }
        Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, tiles.Count, Math.Max(4, tiles.Count / (Workers * 4))), _par,
            range => { for (int k = range.Item1; k < range.Item2; k++) body(tiles[k]); });
    }

    private (int x0, int y0, int x1, int y1) TileRect(int t)
    {
        int tx = t % W.TilesX, ty = t / W.TilesX;
        int x0 = tx * W.TileSize, y0 = ty * W.TileSize;
        return (x0, y0, Math.Min(W.W, x0 + W.TileSize), Math.Min(W.H, y0 + W.TileSize));
    }

    /// <summary>Advance the gas field from GasClock to tEnd.</summary>
    private (int, double) StepGas(double tEnd)
    {
        EnsureGasArrays();
        int nt = _gasActive.Length;
        if (_tileAcc.Length != nt)
        {
            _tileAcc = new GasAcc[nt]; for (int t = 0; t < nt; t++) _tileAcc[t] = new GasAcc();
            _tileClips = new List<(int, int, double)>[nt]; for (int t = 0; t < nt; t++) _tileClips[t] = new();
            _primTileStamp = new int[nt]; _tileSmax = new double[nt];
        }
        int n = 0;
        double minDt = double.PositiveInfinity;
        int guard = 0;
        double gt0 = GasClock;
        long q0 = System.Diagnostics.Stopwatch.GetTimestamp();
        BuildGasNodes();
        GasPhaseTicks[0] += System.Diagnostics.Stopwatch.GetTimestamp() - q0;
        try { return StepGasInner(tEnd, nt, ref n, ref minDt, ref guard); }
        finally { FinishGasNodes(gt0, tEnd); PushSlowBodies(tEnd - gt0); SweepThinGas(); }
    }

    private (int, double) StepGasInner(double tEnd, int nt, ref int n, ref double minDt, ref int guard)
    {
        // Event regions open and close cells to gas as particles move (GasOpen), so gas there may have been held while
        // its tile slept: wake every event tile that holds gas (the sleeping-face balance assumes gas at rest).
        for (int t = 0; t < nt; t++)
        {
            if (_gasActive[t] || W.TileOwner[t] == 0) continue;
            var (x0, y0, x1, y1) = TileRect(t);
            bool any = false;
            for (int y = y0; y < y1 && !any; y++)
                for (int x = x0; x < x1; x++) if (Gas.Total[y * W.W + x] > 0) { any = true; break; }
            if (any) { _gasActive[t] = true; _gasQuiet[t] = 0; }
        }
        while (GasClock < tEnd - 1e-15)
        {
            _activeTiles.Clear();
            for (int t = 0; t < nt; t++) if (_gasActive[t]) _activeTiles.Add(t);
            if (_activeTiles.Count == 0) { GasClock = tEnd; break; }
            // One cycle. Local time stepping: every active tile gets a level L (it steps H / 2^L) from its own CFL
            // limit, so thin fast gas at a vacuum front or hot vapour next to an impact does not set the step of the
            // whole field. Levels of neighbouring tiles differ by at most one.
            long q1 = System.Diagnostics.Stopwatch.GetTimestamp();
            PrepareSubstep(nt, all: true);
            GasPhaseTicks[1] += System.Diagnostics.Stopwatch.GetTimestamp() - q1;
            q1 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_tileLevel.Length != nt) _tileLevel = new int[nt];
            double hRem = tEnd - GasClock;
            int lMax = Cfg.GasRk2 ? 0 : Math.Max(0, Cfg.GasLtsLevels);
            double hMin = double.PositiveInfinity, hMaxT = 0;
            foreach (int t in _activeTiles)
            {
                double sm = _tileSmax[t];
                int tx = t % W.TilesX, ty = t / W.TilesX;
                for (int k2 = 1; k2 < 5; k2++)
                {
                    int ax = tx + (k2 == 1 ? 1 : k2 == 2 ? -1 : 0), ay = ty + (k2 == 3 ? 1 : k2 == 4 ? -1 : 0);
                    if (ax < 0 || ay < 0 || ax >= W.TilesX || ay >= W.TilesY) continue;
                    int a = ay * W.TilesX + ax;
                    if (_gasActive[a] || (_tileCore.Length > 0 && _tileCore[a])) sm = Math.Max(sm, _tileSmax[a]);
                }
                double ht = sm > 0 ? Cfg.GasCfl * W.Cell / sm : double.PositiveInfinity;
                _tileH[t] = ht;
                hMin = Math.Min(hMin, ht); if (!double.IsPositiveInfinity(ht)) hMaxT = Math.Max(hMaxT, ht);
            }
            // Coarseness m: a tile steps hMin * 2^m (the finest tiles step exactly the global CFL step hMin);
            // neighbours differ by at most one; the cycle is as long as the coarsest tile's step (or what is left).
            int mFit = lMax;
            if (double.IsPositiveInfinity(hMin)) mFit = 0;
            else while (mFit > 0 && hMin * (1 << mFit) > hRem * (1 + 1e-12)) mFit--;
            foreach (int t in _activeTiles)
            {
                int m = 0;
                if (!double.IsPositiveInfinity(hMin)) while (m < mFit && hMin * (2 << m) <= _tileH[t]) m++;
                _tileLevel[t] = m; // coarseness for now
            }
            for (int pass = 0; pass < lMax; pass++)
            {
                bool ch = false;
                foreach (int t in _activeTiles)
                {
                    int tx = t % W.TilesX, ty = t / W.TilesX, m = _tileLevel[t];
                    for (int k2 = 1; k2 < 5; k2++)
                    {
                        int ax = tx + (k2 == 1 ? 1 : k2 == 2 ? -1 : 0), ay = ty + (k2 == 3 ? 1 : k2 == 4 ? -1 : 0);
                        if (ax < 0 || ay < 0 || ax >= W.TilesX || ay >= W.TilesY) continue;
                        int a = ay * W.TilesX + ax;
                        if (_gasActive[a] && _tileLevel[a] + 1 < m) m = _tileLevel[a] + 1;
                    }
                    if (m != _tileLevel[t]) { _tileLevel[t] = m; ch = true; }
                }
                if (!ch) break;
            }
            int mCyc = 0;
            foreach (int t in _activeTiles) mCyc = Math.Max(mCyc, _tileLevel[t]);
            double H = double.IsPositiveInfinity(hMin) ? hRem : Math.Min(hRem, hMin * (1 << mCyc));
            foreach (int t in _activeTiles) _tileLevel[t] = mCyc - _tileLevel[t]; // level: 0 coarsest, mCyc finest
            int lCyc = mCyc;
            _ltsCycle = lCyc;
            int nf = 1 << lCyc;
            GasCycles++; GasLevelHist[lCyc]++;
            double hf = H / nf;
            GasPhaseTicks[3] += System.Diagnostics.Stopwatch.GetTimestamp() - q1;
            if (++guard > 2_000_000) throw new SimAbortException("gas solver runaway");
            for (int k = 0; k < nf; k++)
            {
                _ltsK = k;
                if (k > 0)
                {
                    _activeTiles.Clear();
                    for (int t = 0; t < nt; t++) if (_gasActive[t]) _activeTiles.Add(t);
                    if (_activeTiles.Count == 0) break;
                    long q2 = System.Diagnostics.Stopwatch.GetTimestamp();
                    PrepareSubstep(nt, all: false);
                    GasPhaseTicks[2] += System.Diagnostics.Stopwatch.GetTimestamp() - q2;
                }
                GasSubstep(hf);
                GasTileSteps += _dueTiles.Count;
                n++; minDt = Math.Min(minDt, hf);
            }
            GasClock += H;
        }
        return (n, minDt);
    }

    [NoDeepCopy] private int[] _tileLevel = Array.Empty<int>();
    [NoDeepCopy] private double[] _tileH = Array.Empty<double>();
    private int _ltsCycle, _ltsK;
    /// <summary>Diagnostics: gas cycles, tile steps (tiles computing faces, summed over fine sub-steps), cycles by depth.</summary>
    public long GasCycles, GasTileSteps;
    /// <summary>Profile: node build, cycle prep, sub-step prep, levels, faces, apply, pushes+node absorb, finish (ticks).</summary>
    public readonly long[] GasPhaseTicks = new long[8];
    public readonly long[] GasLevelHist = new long[8];
    private readonly List<int> _dueTiles = new();

    /// <summary>Steps of a tile's interval at the finest level of this cycle.</summary>
    private int TileSpan(int t) => 1 << (_ltsCycle - Math.Min(_tileLevel[t], _ltsCycle));
    private bool TileDue(int t) => _ltsK % TileSpan(t) == 0;
    private bool TileEnds(int t) => (_ltsK + 1) % TileSpan(t) == 0;

    /// <summary>Tiles that compute faces this fine sub-step (all active at the start of a cycle), the tiles whose cells
    /// can be read or written (those, tiles ending their interval, and their 4 neighbours), node refresh, primitives
    /// and per-tile wave speeds.</summary>
    private void PrepareSubstep(int nt, bool all)
    {
        if (_tileH.Length != nt) { _tileH = new double[nt]; }
        if (_tileLevel.Length != nt) _tileLevel = new int[nt];
        _dueTiles.Clear();
        _primTileGen++;
        _primTiles.Clear();
        foreach (int t in _activeTiles)
        {
            bool due = all || TileDue(t);
            if (due) _dueTiles.Add(t);
            else if (TileEnds(t) && _primTileStamp[t] != _primTileGen) { _primTileStamp[t] = _primTileGen; _primTiles.Add(t); }
            if (!due) continue;
            int tx = t % W.TilesX, ty = t / W.TilesX;
            for (int k = 0; k < 5; k++)
            {
                int ax = tx + (k == 1 ? 1 : k == 2 ? -1 : 0), ay = ty + (k == 3 ? 1 : k == 4 ? -1 : 0);
                if (ax < 0 || ay < 0 || ax >= W.TilesX || ay >= W.TilesY) continue;
                int a = ay * W.TilesX + ax;
                if (_primTileStamp[a] == _primTileGen) continue;
                _primTileStamp[a] = _primTileGen; _primTiles.Add(a);
            }
        }
        RefreshNodeCells();
        _gPrimGen++;
        double rhoVac = Cfg.GasMinDensity;
        // Primitive variables for every cell that can be read, and the wave speeds (cycle start: the levels).
        ForTiles(_primTiles, t =>
        {
            var (x0, y0, x1, y1) = TileRect(t);
            double smax = 0;
            bool act = _gasActive[t] || (_tileCore.Length > 0 && _tileCore[t]); // node cells next to resolved gas set the step too
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int c = y * W.W + x;
                    GasPrim(c);
                    _inflow[c] = 0;
                    if (!all || !act || _gRho[c] < rhoVac) continue; // trace gas does not flow on its own (see Riemann)
                    double sp = Math.Abs(_gU[c]) + Math.Abs(_gV[c]) + _gC[c] * 1.5;
                    // a vacuum neighbour can be reached at the escape speed 2c/(gamma-1)
                    double g = _gH[c];
                    if (g > 1 && NextToVacuum(c, x, y)) sp = Math.Max(sp, Math.Abs(_gU[c]) + Math.Abs(_gV[c]) + _gC[c] / (g - 1));
                    if (sp > smax) smax = sp;
                }
            if (all) _tileSmax[t] = smax;
        });
    }

    // Stage storage for the two-stage (SSP-RK2, Heun) update: the state and the primitive variables at the start.
    [NoDeepCopy] private double[] _u0Mx = Array.Empty<double>(), _u0My = Array.Empty<double>(), _u0En = Array.Empty<double>();
    private readonly List<double[]> _u0Rho = new();
    [NoDeepCopy] private double[] _p0T = Array.Empty<double>(), _p0Rho = Array.Empty<double>(), _p0H = Array.Empty<double>(), _p0S = Array.Empty<double>();
    [NoDeepCopy] private int[] _anyStamp = Array.Empty<int>();
    private int _anyGen;
    private GasAcc[] _tileAccFinal = Array.Empty<GasAcc>();

    /// <summary>
    /// One gas sub-step: two forward-Euler stages blended (SSP-RK2): U1 = U0 + h L(U0), U = (U0 + U1 + h L(U1)) / 2.
    /// The second stage lets the low-Mach HLLC run with little dissipation without the explicit-Euler instability.
    /// </summary>
    private void GasSubstep(double h)
    {
        int ns = Gas.Species.Count, n = W.N;
        while (_dRho.Count < ns) _dRho.Add(new double[n]);
        while (_u0Rho.Count < ns) _u0Rho.Add(new double[n]);
        if (_u0Mx.Length != n)
        {
            _u0Mx = new double[n]; _u0My = new double[n]; _u0En = new double[n];
            _p0T = new double[n]; _p0Rho = new double[n]; _p0H = new double[n]; _p0S = new double[n]; _anyStamp = new int[n];
        }
        if (_tileAccFinal.Length != _tileAcc.Length) { _tileAccFinal = new GasAcc[_tileAcc.Length]; for (int t = 0; t < _tileAccFinal.Length; t++) _tileAccFinal[t] = new GasAcc(); }
        if (++_anyGen == int.MaxValue) { Array.Clear(_anyStamp); _anyGen = 1; }
        double area = W.Cell * Depth;
        foreach (int t in _primTiles) { _tileAcc[t].Clear(); _tileAccFinal[t].Clear(); }
        // Save the start state and its primitives (cells that can be touched: the prim tiles).
        ForTiles(_primTiles, t =>
        {
            var (x0, y0, x1, y1) = TileRect(t);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int c = y * W.W + x;
                    for (int sp = 0; sp < ns; sp++) _u0Rho[sp][c] = Gas.Rho[sp][c];
                    _u0Mx[c] = Gas.Mx[c]; _u0My[c] = Gas.My[c]; _u0En[c] = Gas.En[c];
                    _p0T[c] = _gT[c]; _p0Rho[c] = _gRho[c]; _p0H[c] = _gH[c]; _p0S[c] = _gS[c];
                }
        });
        foreach (var l in _colourTiles) l.Clear();
        foreach (int t in _dueTiles) _colourTiles[(t % W.TilesX & 1) + 2 * (t / W.TilesX & 1)].Add(t);
        if (_dDone.Length != n) _dDone = new int[n];
        if (_tileClips.Length != _tileAcc.Length) { _tileClips = new List<(int, int, double)>[_tileAcc.Length]; for (int t = 0; t < _tileClips.Length; t++) _tileClips[t] = new(); }
        int nStages = Cfg.GasRk2 ? 2 : 1;
        double sw = 1.0 / nStages; // weight of each stage's fluxes in the result
        for (int stage = 0; stage < nStages; stage++)
        {
            if (stage == 1)
            {
                _gPrimGen++;
                ForTiles(_primTiles, t =>
                {
                    var (x0, y0, x1, y1) = TileRect(t);
                    for (int y = y0; y < y1; y++)
                        for (int x = x0; x < x1; x++) GasPrim(y * W.W + x);
                });
            }
            _dGen++;
            if (_dGen == int.MaxValue) { Array.Clear(_dStamp); Array.Clear(_dDone); _dGen = 1; }
            // Faces, in 4 colours of tiles: tiles of one colour are two apart, so no two write the same cell.
            long q4 = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var list in _colourTiles)
            {
                ForTiles(list, t =>
                {
                    var acc = _tileAcc[t];
                    var (x0, y0, x1, y1) = TileRect(t);
                    double ht = h * TileSpan(t); // this tile's own step (local time stepping)
                    for (int y = y0; y < y1; y++)
                        for (int x = x0; x < x1; x++)
                        {
                            int c = y * W.W + x;
                            // Each face once, by the finer of its two tiles (at its step; the coarser side is frozen
                            // until its own interval ends): east and south inside the tile and toward an equal or
                            // coarser or sleeping tile; west and north toward a coarser or sleeping tile.
                            if (x < x1 - 1 || x == W.W - 1 || FaceMine(t, W.TileOf(x + 1, y), true)) Face(c, x, y, 1, 0, ht, area, acc);
                            if (y < y1 - 1 || y == W.H - 1 || FaceMine(t, W.TileOf(x, y + 1), true)) Face(c, x, y, 0, 1, ht, area, acc);
                            if (x == x0 && (x == 0 || FaceMine(t, W.TileOf(x - 1, y), false))) Face(c, x, y, -1, 0, ht, area, acc);
                            if (y == y0 && (y == 0 || FaceMine(t, W.TileOf(x, y - 1), false))) Face(c, x, y, 0, -1, ht, area, acc);
                            // Gravity enters through the hydrostatic face terms in Riemann() / WallFlux() (well
                            // balanced); E + m*phi is kept exact by the face potential terms.
                        }
                });
            }
            GasPhaseTicks[4] += System.Diagnostics.Stopwatch.GetTimestamp() - q4; q4 = System.Diagnostics.Stopwatch.GetTimestamp();
            // Euler step of this stage (the second stage then blends with the start state).
            bool last = stage == 1;
            ForTiles(_primTiles, t =>
            {
                var (x0, y0, x1, y1) = TileRect(t);
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        int c = y * W.W + x;
                        bool now = _dStamp[c] > _dDone[c];
                        // a cell of an active tile takes its changes at the end of its tile's interval
                        if (now && _gasActive[t] && !TileEnds(t)) now = false;
                        if (!now && !(last && _anyStamp[c] == _anyGen)) continue;
                        if (now) _dDone[c] = _dGen;
                        _anyStamp[c] = _anyGen;
                        double tot = 0;
                        for (int sp = 0; sp < ns; sp++)
                        {
                            double v = Gas.Rho[sp][c] + (now ? _dRho[sp][c] : 0);
                            if (last) v = 0.5 * (_u0Rho[sp][c] + v);
                            if (v < 0 && !(_gNode.Length > 0 && _gNode[c] >= 0))
                            {
                                // Over-drained (a cell of a coarser tile frozen while a finer neighbour draws on it, thin
                                // fast gas): zero it and repay the mass this creates from its neighbours (below). A node
                                // cell's outflow is taken from its whole node, so it may go below zero here.
                                _tileClips[t].Add((c, sp, -v));
                                v = 0;
                            }
                            Gas.Rho[sp][c] = v; tot += v; _dRho[sp][c] = 0;
                        }
                        Gas.Total[c] = tot;
                        double mx = Gas.Mx[c] + (now ? _dMx[c] : 0), my = Gas.My[c] + (now ? _dMy[c] : 0), en = Gas.En[c] + (now ? _dEn[c] : 0);
                        if (last) { mx = 0.5 * (_u0Mx[c] + mx); my = 0.5 * (_u0My[c] + my); en = 0.5 * (_u0En[c] + en); }
                        Gas.Mx[c] = mx; Gas.My[c] = my; Gas.En[c] = en;
                        _dMx[c] = _dMy[c] = _dEn[c] = 0;
                    }
            });
            GasPhaseTicks[5] += System.Diagnostics.Stopwatch.GetTimestamp() - q4;
            RepayGasClips();
        }
        long q6 = System.Diagnostics.Stopwatch.GetTimestamp();
        // Pushes on free bodies (serial: several tiles may push one body); each stage's impulse counts half.
        foreach (int t in _primTiles)
            foreach (var (bid, g, jx, jy, fx, fy) in _tileAcc[t].Pushes)
            {
                if (FindBody(bid) is not { } b || b.EventId != 0) continue;
                double ke0 = b.KineticEnergy;
                double ix = sw * jx, iy = sw * jy;
                // Backstop for very light bodies (a sliver of boiled-off liquid; k2-1 once pushed 34 ug of LH2 to
                // 6000 km/s): the wall flux is explicit, so one sub-step's impulse could carry it past any speed the
                // gas can follow. It may be pushed up to the gas's own speed plus its escape speed into vacuum
                // (2c/(gamma-1), 5c for gamma 1.4); the rest of the impulse goes to the anchor, as for a fixed wall.
                double jn = Math.Sqrt(ix * ix + iy * iy);
                if (jn > 0 && Gas.Total[g] > 0)
                {
                    double tot = Gas.Total[g], nx = ix / jn, ny = iy / jn;
                    double ug = Math.Sqrt(Gas.Mx[g] * Gas.Mx[g] + Gas.My[g] * Gas.My[g]) / tot;
                    double cg = Math.Sqrt(Math.Max(0, 1.67 * GasPressure(g) * W.CellVolume / tot));
                    double room = Math.Max(0, ug + 5 * cg - (b.Vx * nx + b.Vy * ny)) * b.Mass;
                    if (jn > room)
                    {
                        double keep = room / jn, rx = ix * (1 - keep), ry = iy * (1 - keep);
                        AnchorPx += rx; AnchorPy += ry; AnchorL += fx * ry - fy * rx;
                        ix *= keep; iy *= keep;
                        GasPushesCapped++;
                        if (LogCaps && CapLog.Count < 300 && _capLogged.Add(b.Id))
                            CapLog.Add($"t={GasClock:E4} capped push on body {b.Id} {b.Kind} cells {b.Count} {(b.Count > 0 ? Mats[b.Mat[0]].Name : "")} {(b.Count > 0 ? b.CKind[0].ToString() : "")} m={b.Mass:E3} v=({b.Vx:E2},{b.Vy:E2}) vn={b.Vx * nx + b.Vy * ny:E2} jn={jn:E2} room={room:E2} gas tot={tot:E2} ug={ug:E2} cg={cg:E2} p={GasPressure(g):E2} T={GasTemperature(g):E2}");
                    }
                }
                b.Vx += ix / b.Mass; b.Vy += iy / b.Mass;
                b.Omega += ((fx - b.X) * iy - (fy - b.Y) * ix) / Math.Max(b.Inertia, 1e-30);
                Gas.En[g] -= b.KineticEnergy - ke0; // the body's kinetic energy is paid by the gas cell
            }
        // Node cells: what crossed their faces goes into their node (they are not clamped or woken).
        if (_gasNodes.Count > 0) AbsorbNodeFluxes();
        GasPhaseTicks[6] += System.Diagnostics.Stopwatch.GetTimestamp() - q6; q6 = System.Diagnostics.Stopwatch.GetTimestamp();
        // Finish, per tile: sleep bookkeeping and the bounds.
        double tol = Cfg.GasSleepRelTol;
        var qf = _quietFlag;
        ForTiles(_primTiles, t =>
        {
            var acc = _tileAccFinal[t];
            var (x0, y0, x1, y1) = TileRect(t);
            bool changed = false;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int c = y * W.W + x;
                    if (_anyStamp[c] != _anyGen) continue;
                    if (_gNode.Length > 0 && _gNode[c] >= 0) continue;
                    acc.Updates++;
                    double m0 = 0;
                    for (int sp = 0; sp < ns; sp++) m0 += _u0Rho[sp][c];
                    double tot = Gas.Total[c];
                    double dE = Gas.En[c] - _u0En[c];
                    double change = Math.Abs(tot - m0) / Math.Max(tot, 1e-30) + Math.Abs(dE) / Math.Max(Math.Abs(Gas.En[c]), 1e-30);
                    // velocity change per sub-step also keeps a tile awake (slow buoyant flow changes mass and energy
                    // only at second order)
                    if (Math.Abs(Gas.Mx[c] - _u0Mx[c]) + Math.Abs(Gas.My[c] - _u0My[c]) > Cfg.GasSleepSpeedTol * Math.Max(tot, 1e-30)) changed = true;
                    if (tot <= 0) { Gas.Mx[c] = Gas.My[c] = 0; if (Gas.En[c] != 0) { acc.Lost += Gas.En[c]; Gas.En[c] = 0; } continue; }
                    if (change > tol) changed = true;
                    FrontClamp(c, acc);
                }
            if (changed) { qf[t] = false; }
        });
        foreach (int t in _primTiles)
        {
            var a = _tileAcc[t];   // fluxes of all stages, each weighted
            InjMass += sw * a.InjMass; InjEnergy += sw * a.InjEnergy; InjPx += sw * a.InjPx; InjPy += sw * a.InjPy; InjL += sw * a.InjL;
            AnchorPx += sw * a.AnchorPx; AnchorPy += sw * a.AnchorPy; AnchorL += sw * a.AnchorL; LostEnergy += sw * a.Lost;
            var f = _tileAccFinal[t];
            AnchorPx += f.AnchorPx; AnchorPy += f.AnchorPy; AnchorL += f.AnchorL; LostEnergy += f.Lost;
            GasCellUpdates += f.Updates;
            if (!qf[t] && !_gasActive[t] && !(_tileCore.Length > 0 && _tileCore[t]))
            {
                _gasActive[t] = true; _gasQuiet[t] = 0;
                _tileLevel[t] = _ltsCycle; _wokeNow.Add(t); // joins at the finest level of this cycle
            }
        }
        // Sleep tiles that did not change (at the end of their interval only: a coarse tile mid-interval has changes pending).
        foreach (int t in _primTiles)
        {
            if (!_gasActive[t]) { qf[t] = true; continue; }
            if (_wokeNow.Contains(t)) continue;
            if (!TileEnds(t)) continue;
            if (qf[t]) { if (++_gasQuiet[t] > 8) _gasActive[t] = false; }
            else _gasQuiet[t] = 0;
            qf[t] = true;
        }
        _wokeNow.Clear();
        GasPhaseTicks[7] += System.Diagnostics.Stopwatch.GetTimestamp() - q6;
    }

    [NoDeepCopy] private int[] _dDone = Array.Empty<int>();
    private readonly HashSet<int> _wokeNow = new();

    /// <summary>Does tile t compute the face it shares with tile tn (each face once, by the finer side)?</summary>
    private bool FaceMine(int t, int tn, bool eastOrSouth)
        => !_gasActive[tn] || _tileLevel[t] > _tileLevel[tn] || (eastOrSouth && _tileLevel[t] == _tileLevel[tn]);

    private bool[] _quietFlagArr = Array.Empty<bool>();
    private bool[] _quietFlag
    {
        get
        {
            if (_quietFlagArr.Length != _gasActive.Length) { _quietFlagArr = new bool[_gasActive.Length]; Array.Fill(_quietFlagArr, true); }
            return _quietFlagArr;
        }
    }

    private bool NextToVacuum(int c, int x, int y)
    {
        for (int d = 0; d < 8; d += 2)
        {
            int nx = x + World.DX[d], ny = y + World.DY[d];
            if (!W.InGrid(nx, ny)) return true;
            int j = nx + ny * W.W;
            if ((Gas.Total[j] * (1 / W.CellVolume) < Cfg.GasMinDensity || IsSink(j)) && GasOpen(j)) return true;
        }
        return false;
    }

    private void Touch(int c) => _dStamp[c] = _dGen;

    /// <summary>No spurious heating at a front expanding into vacuum: a thin or front cell may not be hotter than the
    /// hottest static temperature around it before the step (expansion only cools); any excess is booked as lost
    /// energy. Elsewhere compression heating (sound, shocks) is physical and kept. Uses only pre-step neighbour data.</summary>
    private void FrontClamp(int c, GasAcc acc)
    {
        double m = Gas.Total[c];
        int x = c % W.W, y = c / W.W;
        double rhoMax = 0, tMax = 0, sMaxT = 0; // sMaxT: max of T rho^(1-gamma) (entropy function)
        bool front = false;
        for (int d = 0; d < 8; d += 2)
        {
            int nx = x + World.DX[d], ny = y + World.DY[d];
            if (!W.InGrid(nx, ny)) { front = true; continue; }
            int j = W.Idx(nx, ny);
            if (_gPrimStamp[j] == _gPrimGen)
            {
                if (!GasOpen(j)) continue;
                if (_p0Rho[j] <= 0) { front = true; continue; }
                rhoMax = Math.Max(rhoMax, _p0Rho[j]); tMax = Math.Max(tMax, _p0T[j]);
                // entropy bound from upwind neighbours only (entropy travels with the gas)
                if (_p0Rho[j] >= Cfg.GasMinDensity && (_inflow[c] & (1 << (d >> 1))) != 0) sMaxT = Math.Max(sMaxT, _p0S[j]);
            }
            else if (GasOpen(j) && Gas.Total[j] <= 0) front = true; // outside the sub-step's tiles: not written now
        }
        if (_gPrimStamp[c] == _gPrimGen) { tMax = Math.Max(tMax, _p0T[c]); if (_p0Rho[c] > 0) sMaxT = Math.Max(sMaxT, _p0S[c]); }
        double cv = 0, h0 = 0;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            double ms = Gas.Rho[s][c];
            if (ms <= 0) continue;
            var md = Mats[Gas.Species[s]];
            cv += ms * md.CvGas; h0 += ms * md.GasH0;
        }
        double ke = 0.5 * (Gas.Mx[c] * Gas.Mx[c] + Gas.My[c] * Gas.My[c]) / m;
        // Positivity of internal energy: a negative value is taken from the cell's own kinetic energy.
        double ein = Gas.En[c] - ke - h0;
        double floorE = cv * 1.0;
        if (ein < floorE && ke > 0)
        {
            double take = Math.Min(ke, floorE - ein);
            double f = Math.Sqrt((ke - take) / ke);
            acc.AnchorPx += Gas.Mx[c] * (1 - f); acc.AnchorPy += Gas.My[c] * (1 - f);
            Gas.Mx[c] *= f; Gas.My[c] *= f;
            ke -= take;
        }
        if (tMax <= 0) return;
        double rho = m / W.CellVolume;
        double tNow = (Gas.En[c] - ke - h0) / cv;
        double tCap = double.PositiveInfinity;
        // (1) No new temperature maximum without compression: the gas step may not make a cell hotter than the hottest
        // of itself and its neighbours before the step, times the isentropic factor (rho_new / rho_old)^(gamma - 1)
        // when the cell is being compressed. Sound, stagnation, shocks fed from hot gas and convected heat pass;
        // first-order heating at walls, corners and expansion fronts does not. (Heat sources act outside the gas
        // step and raise the cell's own value.)
        if (_gPrimStamp[c] == _gPrimGen && _p0Rho[c] > 0)
        {
            double f = rho / _p0Rho[c];
            double g1 = _p0H[c] - 1;
            tCap = f > 1 ? tMax * Math.Pow(f, g1) : tMax;
            // and not above the hottest neighbour state compressed isentropically to this density (no entropy
            // above the neighbourhood's: compression cycles cannot ratchet the temperature up)
            if (sMaxT > 0) tCap = Math.Min(tCap, sMaxT * Math.Pow(rho, g1));
        }
        // (2) A thin or front cell (expanding into vacuum) no hotter than the hottest static temperature around it.
        if (front || rho < 0.05 * rhoMax) tCap = Math.Min(tCap, tMax);
        if (double.IsPositiveInfinity(tCap)) return;
        tCap = Math.Max(tCap, Math.Min(tNow, 1.0));
        double eMax = h0 + cv * tCap + ke;
        if (Gas.En[c] > eMax) { acc.Lost += Gas.En[c] - eMax; Gas.En[c] = eMax; }
    }

    /// <summary>Flux through the face between cell c and its neighbour in direction (dx, dy).</summary>
    private void Face(int c, int x, int y, int dx, int dy, double h, double area, GasAcc acc)
    {
        int nx = x + dx, ny = y + dy;
        bool cOpen = GasOpen(c);
        bool inGrid = W.InGrid(nx, ny);
        int j = inGrid ? W.Idx(nx, ny) : -1;
        if (cOpen && IsSink(c))
        {
            // c is exterior (a sink): the face is an open edge for the gas cell on the other side.
            if (inGrid && GasOpen(j) && !IsSink(j) && Gas.Total[j] > 0)
            {
                GasPrim(j);
                Riemann(j, -1, -dx, dy, h, area, nx, ny, -dx, -dy, acc);
            }
            return;
        }
        bool edge = !inGrid || (GasOpen(j) && IsSink(j));
        if (edge) j = -1;
        bool jOpen = !edge && GasOpen(j);
        if (!cOpen && !jOpen) return;
        if (!cOpen && edge) return;
        double mc = cOpen ? Gas.Total[c] : 0, mj = jOpen ? Gas.Total[j] : 0;
        if (mc <= 0 && mj <= 0) return;
        // Orient so that L -> R is +normal; normal n = (dx, dy) in grid coordinates (grid y down, world y up).
        double nwx = dx, nwy = -dy; // world-frame normal
        if (cOpen && (edge || jOpen))
        {
            // Gas-gas or gas-exterior (vacuum) face.
            GasPrim(c);
            if (!edge) GasPrim(j);
            Riemann(c, edge ? -1 : j, nwx, nwy, h, area, x, y, dx, dy, acc);
        }
        else
        {
            // Wall on one side.
            int g = cOpen ? c : j;
            int wcell = cOpen ? j : c;
            double sx = cOpen ? nwx : -nwx, sy = cOpen ? nwy : -nwy; // normal from gas into the wall
            GasPrim(g);
            WallFlux(g, wcell, sx, sy, h, area, acc);
        }
        // A cell in a sleeping tile gets only this face (its other faces are not computed this sub-step). Give it
        // back its own outflow through this face, so a sleeping region that is uniform or at rest stays balanced.
        if (jOpen && !_gasActive[W.TileOfIndex(j)]) SleepingFaceBalance(j, -nwx, -nwy, h * area);
    }

    /// <summary>Add the physical flux of cell j's own state out through a face with outward normal n (times A h).</summary>
    private void SleepingFaceBalance(int j, double nx, double ny, double k)
    {
        double rho = _gRho[j];
        if (rho < Cfg.GasMinDensity) return;
        double V = W.CellVolume;
        double un = _gU[j] * nx + _gV[j] * ny, p = _gP[j];
        double fm = rho * un * k;
        Touch(j);
        _dMx[j] += (rho * un * _gU[j] + p * nx) * k;
        _dMy[j] += (rho * un * _gV[j] + p * ny) * k;
        _dEn[j] += (Gas.En[j] / V + p) * un * k;
        double tot = Gas.Total[j];
        for (int s = 0; s < Gas.Species.Count; s++) _dRho[s][j] += fm * Gas.Rho[s][j] / tot;
    }

    private void Riemann(int l, int r, double nx, double ny, double h, double area, int x, int y, int dx, int dy, GasAcc acc)
    {
        int ns = Gas.Species.Count;
        double rhoL = _gRho[l], uL = _gU[l] * nx + _gV[l] * ny, tL = -_gU[l] * ny + _gV[l] * nx, pL = _gP[l], cL = _gC[l], gL = _gH[l];
        double rhoR = 0, uR = 0, tR = 0, pR = 0, cR = 0, gR = gL;
        if (r >= 0) { rhoR = _gRho[r]; uR = _gU[r] * nx + _gV[r] * ny; tR = -_gU[r] * ny + _gV[r] * nx; pR = _gP[r]; cR = _gC[r]; gR = _gH[r]; }
        if (rhoL <= 0 && rhoR <= 0) return;
        // Hydrostatic reconstruction: both states are carried isothermally to the face height, the flux is taken
        // between those, and each cell gets back the difference between its own pressure and its face pressure.
        double phiL = 0, phiR = 0, phiF = 0;
        var (cxL, cyL) = W.Centre(x, y);
        double fx = cxL + 0.5 * W.Cell * nx, fy = cyL + 0.5 * W.Cell * ny;
        double sclL = 1, sclR = 1, pLc = pL, pRc = pR;
        if (HasGravity)
        {
            phiL = _gPhi[l]; phiF = PotentialAt(fx, fy);
            if (r >= 0) phiR = _gPhi[r];
            if (pL > 0) { double ps = Math.Max(pL + rhoL * (phiL - phiF), 0.01 * pL); sclL = ps / pL; pL = ps; rhoL *= sclL; }
            if (r >= 0 && pR > 0) { double ps = Math.Max(pR + rhoR * (phiR - phiF), 0.01 * pR); sclR = ps / pR; pR = ps; rhoR *= sclR; }
        }
        // Trace gas (below the vacuum density) is treated as vacuum: it does not expand on its own and two trace cells
        // exchange nothing. It still moves when denser gas pushes into it. Mass stays exact.
        double rv = Cfg.GasMinDensity;
        if (rhoL < rv && rhoR < rv) return;
        double V = W.CellVolume;
        double EL = Gas.En[l] / V * sclL, ER = r >= 0 ? Gas.En[r] / V * sclR : 0;
        if (r >= 0 && rhoL >= rv && rhoR >= rv && Cfg.GasLowMach)
        {
            // Low-Mach velocity reconstruction (Thornber et al. 2008): the jump of the normal velocity at the face is
            // scaled by z = min(1, Ma). Upwind schemes otherwise damp slow flow like a viscosity of ~c dx (buoyant
            // plumes cannot form); the pressure-jump dissipation that couples pressure and velocity is kept.
            double ma = Math.Max(Math.Sqrt(_gU[l] * _gU[l] + _gV[l] * _gV[l]) / Math.Max(cL, 1e-9),
                                 Math.Sqrt(_gU[r] * _gU[r] + _gV[r] * _gV[r]) / Math.Max(cR, 1e-9));
            double z = Math.Min(1.0, ma);
            // only in smooth low-speed flow (buoyancy, sound): not across shocks, vapour fronts or strong jumps
            bool smooth = ma < 0.3 && Math.Abs(pL - pR) < 0.05 * Math.Max(pL, pR) && Math.Abs(uL - uR) < 0.1 * Math.Min(cL, cR);
            if (z < 1 && smooth)
            {
                double um = 0.5 * (uL + uR), du = 0.5 * z * (uL - uR);
                double uLn = um + du, uRn = um - du;
                EL += 0.5 * rhoL * (uLn * uLn - uL * uL); ER += 0.5 * rhoR * (uRn * uRn - uR * uR);
                uL = uLn; uR = uRn;
            }
        }
        double sL, sR;
        // wave speeds: a trace side counts as vacuum (its own sound speed is not trusted and not in the time step)
        if (rhoR < rv) { sL = uL - cL; sR = uL + 2 * cL / (gL - 1); }
        else if (rhoL < rv) { sL = uR - 2 * cR / (gR - 1); sR = uR + cR; }
        else
        {
            // Davis / Einfeldt estimates.
            double sq = Math.Sqrt(rhoL), sqr = Math.Sqrt(rhoR);
            double ur = (sq * uL + sqr * uR) / (sq + sqr);
            double cr = Math.Sqrt((sq * cL * cL + sqr * cR * cR) / (sq + sqr) + 0.5 * sq * sqr / ((sq + sqr) * (sq + sqr)) * (uR - uL) * (uR - uL));
            sL = Math.Min(uL - cL, ur - cr); sR = Math.Max(uR + cR, ur + cr);
        }
        // Fluxes (per area per time) of mass, normal momentum, tangential momentum and energy. HLLC between two gas
        // states (keeps contact waves: heat and species are not smeared across a still interface, so buoyant plumes
        // can form); HLLE next to trace gas or vacuum, where it is positivity preserving.
        double fm, fn, ft, fe;
        double wL = 0, wR = 0, wD = 0; // HLLE weights: F = wL F_L + wR F_R + wD (U_R - U_L)
        int hllcSide = 0;              // HLLC: +1 left state upwind, -1 right state upwind (species follow it)
        double mL = rhoL * uL, mR = rhoR * uR;
        double ssc = 0;
        if (Cfg.GasHllc && r >= 0 && rhoL >= rv && rhoR >= rv && sL < sR)
        {
            double dl = rhoL * (sL - uL), dr = rhoR * (sR - uR), den = dl - dr;
            if (den != 0)
            {
                ssc = (pR - pL + uL * dl - uR * dr) / den;
                if (ssc > sL && ssc < sR) hllcSide = ssc >= 0 ? 1 : -1;
            }
        }
        if (hllcSide != 0)
        {
            bool left = hllcSide > 0;
            double rk = left ? rhoL : rhoR, uk = left ? uL : uR, pk = left ? pL : pR, ek = left ? EL : ER, tk = left ? tL : tR;
            double sk = left ? sL : sR;
            double mk = rk * uk;
            fm = mk; fn = mk * uk + pk; fe = uk * (ek + pk);
            if ((left && sL < 0) || (!left && sR > 0))
            {
                double rs = rk * (sk - uk) / (sk - ssc);
                double es = rs * (ek / rk + (ssc - uk) * (ssc + pk / (rk * (sk - uk))));
                double skl = sk;
                fm += skl * (rs - rk); fn += skl * (rs * ssc - mk); fe += skl * (es - ek);
            }
            ft = fm * tk;
        }
        else
        {
            if (sL >= 0) wL = 1;
            else if (sR <= 0) wR = 1;
            else { double inv = 1 / (sR - sL); wL = sR * inv; wR = -sL * inv; wD = sL * sR * inv; }
            fm = wL * mL + wR * mR + wD * (rhoR - rhoL);
            fn = wL * (mL * uL + pL) + wR * (mR * uR + pR) + wD * (rhoR * uR - rhoL * uL);
            ft = wL * mL * tL + wR * mR * tR + wD * (rhoR * tR - rhoL * tL);
            fe = wL * uL * (EL + pL) + wR * uR * (ER + pR) + wD * (ER - EL);
        }
        double k = h * area;
        double dm = fm * k, dpn = fn * k, dpt = ft * k, de = fe * k;
        if (r >= 0)
        {
            // face index from l: E(1,0)=0, S(0,1)=1, W(-1,0)=2, N(0,-1)=3
            int fl = dx == 1 ? 0 : dy == 1 ? 1 : dx == -1 ? 2 : 3;
            if (dm > 0) _inflow[r] |= (byte)(1 << ((fl + 2) & 3)); else if (dm < 0) _inflow[l] |= (byte)(1 << fl);
        }
        // Back to world frame.
        double dpx = dpn * nx - dpt * ny, dpy = dpn * ny + dpt * nx;
        // Potential: mass moving across the face changes potential energy (kept exact via the face potential).
        // Hydrostatic correction (the gravity force on each cell): (p_face - p_cell) n A h.
        double corrL = (pL - pLc) * k, corrR = r >= 0 ? (pR - pRc) * k : 0;
        _dMx[l] += corrL * nx; _dMy[l] += corrL * ny;   // outward normal of L is +n
        if (r >= 0) { _dMx[r] -= corrR * nx; _dMy[r] -= corrR * ny; } // outward normal of R is -n
        Touch(l);
        for (int s = 0; s < ns; s++)
        {
            var arr = Gas.Rho[s];
            double yl = Gas.Total[l] > 0 ? arr[l] / Gas.Total[l] : 0;
            double yr = r >= 0 && Gas.Total[r] > 0 ? arr[r] / Gas.Total[r] : 0;
            double fs = hllcSide > 0 ? fm * yl * k : hllcSide < 0 ? fm * yr * k
                : (wL * mL * yl + wR * mR * yr + wD * (rhoR * yr - rhoL * yl)) * k;
            _dRho[s][l] -= fs;
            if (r >= 0) _dRho[s][r] += fs;
        }
        _dMx[l] -= dpx; _dMy[l] -= dpy; _dEn[l] -= de + dm * (phiF - phiL);
        if (r >= 0)
        {
            Touch(r);
            _dMx[r] += dpx; _dMy[r] += dpy; _dEn[r] += de - dm * (phiR - phiF);
        }
        else
        {
            // Out of the grid into the exterior vacuum.
            acc.InjMass -= dm; acc.InjEnergy -= de + dm * phiF;
            acc.InjPx -= dpx; acc.InjPy -= dpy; acc.InjL -= fx * dpy - fy * dpx;
        }
    }

    /// <summary>Reflecting wall: only pressure (and the reflected momentum) crosses; the wall takes the impulse.</summary>
    private void WallFlux(int g, int wcell, double nx, double ny, double h, double area, GasAcc acc)
    {
        double rho = _gRho[g];
        if (rho <= 0) return;
        double un = _gU[g] * nx + _gV[g] * ny, p = _gP[g], c = _gC[g];
        var (cx, cy) = W.Centre(g % W.W, g / W.W);
        double fx = cx + 0.5 * W.Cell * nx, fy = cy + 0.5 * W.Cell * ny;
        double pc = p;
        if (HasGravity && p > 0)
        {
            // hydrostatic reconstruction to the wall face (see Riemann)
            double ps = Math.Max(p + rho * (_gPhi[g] - PotentialAt(fx, fy)), 0.01 * p);
            rho *= ps / p; p = ps;
        }
        int bid = wcell >= 0 && wcell < W.N ? W.BodyAt[wcell] : 0;
        // Only a free body in the slow layer moves under the push; a body that belongs to a running event is moved
        // by the event and is a fixed wall for the gas until it is released.
        Body? pushed = bid != 0 && FindBody(bid) is { } fb && !fb.Sleeping && fb.EventId == 0 && !SlowGasBody(fb) ? fb : null;
        // (A slow body is a fixed wall here; it takes the pressure integral over all its faces once per gas step,
        // PushSlowBodies.)
        // A receding wall: the mirror state is taken in the wall's frame, so a body moving away from the gas feels
        // less pressure, and none once it recedes faster than the gas can follow. (A body advancing into the gas keeps
        // the wall-at-rest flux: in its frame the flux scales with the body's speed, which the gas time step does not
        // see, and a 2 km/s fragment in thin cold gas made the explicit update overshoot to NaN in k2-1.)
        if (pushed != null)
        {
            double uw = (pushed.Vx - pushed.Omega * (fy - pushed.Y)) * nx + (pushed.Vy + pushed.Omega * (fx - pushed.X)) * ny;
            if (uw > 0) un -= uw;
        }
        double s = Math.Abs(un) + c;
        // HLLE between the state and its mirror: normal momentum flux p + rho un^2 + s rho un.
        double fn = p + rho * un * un + s * rho * un;
        if (fn < 0) fn = 0;
        double j = fn * h * area;
        double corr = (p - pc) * h * area;
        Touch(g);
        _dMx[g] -= j * nx - corr * nx; _dMy[g] -= j * ny - corr * ny;
        // The change of the gas kinetic energy from this impulse stays in the gas as heat (E unchanged) for a wall at
        // rest. A free body takes the impulse; the gas pays the body's kinetic energy change (in the push loop).
        if (pushed != null)
            acc.Pushes.Add((bid, g, j * nx, j * ny, fx, fy)); // a free body is pushed (applied after the face pass)
        else
        {
            acc.AnchorPx += j * nx; acc.AnchorPy += j * ny; acc.AnchorL += fx * j * ny - fy * j * nx;
        }
    }
}
