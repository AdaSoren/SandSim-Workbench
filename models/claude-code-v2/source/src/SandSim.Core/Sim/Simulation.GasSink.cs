using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>
/// Space as a sink (zero G). Gas that leaves a ship expands into vacuum; resolving that thin, fast plume across the whole
/// grid cost most of a hit's gas time and changes nothing on the ship: the outflow through a breach is choked (sonic) at
/// the opening, so what happens downstream cannot reach back. At scene load, open cells outside the intact ship, more
/// than <see cref="SimConfig.GasSinkDistanceM"/> from any matter and connected to the grid edge, are marked as exterior.
/// The gas solver treats a face into an exterior cell like the grid's open edge: what crosses it leaves the grid, booked
/// as outflow. The mask is fixed at load (from the intact ship): a breached or opened compartment stays interior and is
/// resolved as before; only the space around the ship is a sink.
///
/// Near-vacuum floor (zero G). After each gas step, gas thinner than <see cref="SimConfig.GasFloorDensity"/> (a vented
/// compartment's remnant, a plume's fringe) is removed and booked as outflow (mass, energy, momentum and angular
/// momentum, as at the grid edge), so it no longer sets the time step or keeps tiles awake.
/// </summary>
public sealed partial class Simulation
{
    private bool[] _gasSink = Array.Empty<bool>();
    /// <summary>Gas removed by the exterior sink (cells that got gas some other way, e.g. vapour from an event outside the
    /// hull) and by the near-vacuum floor (kg), for reports. Gas leaving through a sink face is ordinary outflow.</summary>
    public double GasSinkSwept, GasFloorRemoved;
    public int GasSinkCells;

    private bool IsSink(int c) => _gasSink.Length > 0 && _gasSink[c];

    /// <summary>Developer aid: switch the exterior sink off after load (for A/B runs).</summary>
    /// <summary>Developer aid: is cell c exterior (sink)?</summary>
    public bool IsExterior(int c) => IsSink(c);

    public void DisableGasSink() { _gasSink = Array.Empty<bool>(); GasSinkCells = 0; }

    /// <summary>Exterior cells: open, farther than the sink distance from any matter, connected to the grid edge.</summary>
    internal void BuildGasSink()
    {
        GasSinkCells = 0;
        double dM = Cfg.GasSinkDistanceM;
        if (dM <= 0 || HasGravity || !Cfg.GasLumping) { _gasSink = Array.Empty<bool>(); return; }
        int n = W.N, dCells = (int)Math.Ceiling(dM / W.Cell);
        var dist = new int[n];
        Array.Fill(dist, int.MaxValue);
        var q = new Queue<int>();
        for (int i = 0; i < n; i++)
            if (W.Kind[i] != CellKind.Empty || W.BodyAt[i] != 0) { dist[i] = 0; q.Enqueue(i); }
        // chessboard distance to matter, out to the sink distance
        while (q.Count > 0)
        {
            int i = q.Dequeue();
            if (dist[i] > dCells) continue;
            int x = i % W.W, y = i / W.W;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int ax = x + dx, ay = y + dy;
                    if (!W.InGrid(ax, ay)) continue;
                    int j = W.Idx(ax, ay);
                    if (dist[j] <= dist[i] + 1) continue;
                    dist[j] = dist[i] + 1; q.Enqueue(j);
                }
        }
        var sink = new bool[n];
        for (int x = 0; x < W.W; x++) { Seed(x, 0); Seed(x, W.H - 1); }
        for (int y = 0; y < W.H; y++) { Seed(0, y); Seed(W.W - 1, y); }
        while (q.Count > 0)
        {
            int i = q.Dequeue();
            int x = i % W.W, y = i / W.W;
            for (int d = 0; d < 8; d += 2)
            {
                int ax = x + World.DX[d], ay = y + World.DY[d];
                if (W.InGrid(ax, ay)) Seed(ax, ay);
            }
        }
        _gasSink = sink;
        foreach (bool b in sink) if (b) GasSinkCells++;

        void Seed(int x, int y)
        {
            int i = W.Idx(x, y);
            if (sink[i] || dist[i] <= dCells || W.Kind[i] != CellKind.Empty) return;
            sink[i] = true; q.Enqueue(i);
        }
    }

    /// <summary>End of a gas step: gas in exterior cells and gas below the floor leaves the grid (booked as outflow).</summary>
    private void SweepThinGas()
    {
        bool sink = _gasSink.Length == W.N, floor = Cfg.GasFloorDensity > 0 && GasLumpingOn;
        if (!sink && !floor) return;
        double mFloor = Cfg.GasFloorDensity * W.CellVolume;
        int ns = Gas.Species.Count;
        for (int c = 0; c < W.N; c++)
        {
            double m = Gas.Total[c];
            if (m <= 0) continue;
            bool inSink = sink && _gasSink[c];
            if (!inSink && !(floor && m < mFloor && W.TileOwner[W.TileOfIndex(c)] == 0)) continue;
            var (x, y) = W.Centre(c % W.W, c / W.W);
            BookOutflow(m, Gas.En[c], Gas.Mx[c] / m, Gas.My[c] / m, x, y);
            if (inSink) GasSinkSwept += m; else GasFloorRemoved += m;
            for (int s = 0; s < ns; s++) Gas.Rho[s][c] = 0;
            Gas.Total[c] = 0; Gas.En[c] = 0; Gas.Mx[c] = 0; Gas.My[c] = 0;
        }
    }

    /// <summary>
    /// A free slow-layer body slower than <see cref="SimConfig.GasLumpBodySpeedMs"/> (zero G, lumping on) does not keep the
    /// gas around it resolved, so some of its faces sit in tiles that are not stepped (a node or a sleeping tile) and
    /// the per-face wall flux would push it on one side only: an idle crate in ship-spaced was thrown at 17 m/s into the
    /// hull. Such a body is a fixed wall for the face fluxes (their impulse goes to the anchor) and takes instead, once
    /// per gas step, the pressure integral over all its faces with open gas: F = sum p A n over the step. The impulse
    /// is moved from the anchor to the body (momentum and angular momentum stay booked) and the body's kinetic energy
    /// change is paid by the gas cells that pushed. The change of velocity per step is capped at the speed threshold
    /// (the rest stays on the anchor, as for a fixed wall), so a light body in a steep gradient becomes a fast body
    /// next step and is pushed face by face.
    /// </summary>
    private bool SlowGasBody(Body b) => GasLumpingOn && b.MaxPointSpeed < Cfg.GasLumpBodySpeedMs;

    private readonly List<(int g, double jx, double jy, double fx, double fy)> _slowFaces = new();

    private void PushSlowBodies(double dt)
    {
        if (dt <= 0 || !GasLumpingOn) return;
        double area = W.Cell * Depth;
        foreach (var b in Bodies)
        {
            if (b.EventId != 0 || b.Sleeping || b.Mass <= 0 || !SlowGasBody(b)) continue;
            _slowFaces.Clear();
            double jx = 0, jy = 0, jl = 0;
            foreach (int c in b.Stamped)
            {
                if (c < 0 || c >= W.N || W.BodyAt[c] != b.Id) continue;
                int x = c % W.W, y = c / W.W;
                for (int d = 0; d < 8; d += 2)
                {
                    int ax = x + World.DX[d], ay = y + World.DY[d];
                    if (!W.InGrid(ax, ay)) continue;
                    int g = W.Idx(ax, ay);
                    if (W.BodyAt[g] != 0 || !GasOpen(g) || Gas.Total[g] <= 0) continue;
                    double p = GasPressure(g);
                    if (!(p > 0)) continue;
                    // normal from the gas cell into the body, world frame (grid y grows downward)
                    double nx = -World.DX[d], ny = World.DY[d];
                    var (gx, gy) = W.Centre(ax, ay);
                    double fx = gx + 0.5 * W.Cell * nx, fy = gy + 0.5 * W.Cell * ny;
                    double ix = p * area * dt * nx, iy = p * area * dt * ny;
                    _slowFaces.Add((g, ix, iy, fx, fy));
                    jx += ix; jy += iy; jl += fx * iy - fy * ix;
                }
            }
            if (_slowFaces.Count == 0) continue;
            double dv = Math.Sqrt(jx * jx + jy * jy) / b.Mass;
            double keep = dv > Cfg.GasLumpBodySpeedMs ? Cfg.GasLumpBodySpeedMs / dv : 1;
            double ke0 = b.KineticEnergy;
            foreach (var (g, ix0, iy0, fx, fy) in _slowFaces)
            {
                double ix = ix0 * keep, iy = iy0 * keep;
                b.Vx += ix / b.Mass; b.Vy += iy / b.Mass;
                b.Omega += ((fx - b.X) * iy - (fy - b.Y) * ix) / Math.Max(b.Inertia, 1e-30);
                AnchorPx -= ix; AnchorPy -= iy; AnchorL -= fx * iy - fy * ix;
            }
            // the kinetic energy change is paid by the pushing cells, in proportion to their impulse
            double dKe = b.KineticEnergy - ke0, wsum = 0;
            foreach (var f in _slowFaces) wsum += Math.Sqrt(f.jx * f.jx + f.jy * f.jy);
            if (wsum > 0 && dKe != 0)
                foreach (var f in _slowFaces) Gas.En[f.g] -= dKe * Math.Sqrt(f.jx * f.jx + f.jy * f.jy) / wsum;
            SlowBodyPushes++;
        }
    }

    public long SlowBodyPushes;
}
