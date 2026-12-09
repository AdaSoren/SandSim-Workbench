using System;
using System.Collections.Generic;
using SandSim.Core.Harness;
using SandSim.Core.Materials;

namespace SandSim.Core.Sim;

/// <summary>
/// Source events: lasers and blasts. Both are events with their own clock and frames; their work is done on the
/// slow layer's grid (a laser heats surfaces cell by cell with a resolved surface skin, a blast deposits heat and gas
/// that the gas solver turns into a pressure wave).
/// </summary>
public sealed partial class Simulation
{
    /// <summary>The thin heated layer of a surface cell under a beam: mass and internal energy (a part of the cell's).</summary>
    internal sealed class Skin { public double M, E; }

    private struct BeamHit
    {
        public int Kind;       // 0 none, 1 static cell, 2 body cell
        public int Cell;       // grid cell of the hit
        public int BodyId, BodyCell;
        public int GasCell;    // last free cell before the hit (where vapour goes), -1 if none
        public double X, Y;    // hit point (world)
        public double Dist;    // from the beam origin
    }

    // ------------------------------------------------------------------ laser

    private bool LaunchLaser(LaserSpec l, out int eventId, out string? error)
    {
        eventId = -1; error = null;
        if (!(l.PowerW > 0)) { error = "laser power must be positive"; return false; }
        if (!(l.BeamWidthM > 0)) { error = "laser beam width must be positive"; return false; }
        if (!l.Continuous && !(l.PulseDurationS > 0)) { error = "laser pulse duration must be positive"; return false; }
        if (l.AbsorptivityHint is double ah && (ah < 0 || ah > 1)) { error = "absorptivity hint must be within 0..1"; return false; }
        var ev = NewEvent(l);
        ev.SourceEndTime = l.Continuous ? double.PositiveInfinity : Time + l.PulseDurationS;
        ev.Skins = new Dictionary<long, Skin>();
        ev.Background = CaptureBackground();
        // The frame region: the beam from its origin (or the grid edge) to where it stops now.
        foreach (var hit in CastBeam(l, out _)) GrowBox(ev, hit.X, hit.Y);
        GrowBox(ev, l.OriginXM, l.OriginYM);
        RecordFrame(ev, Time);
        TrimBackgrounds();
        eventId = ev.Id;
        Version++;
        return true;
    }

    /// <summary>Unit beam direction and its rays across the width (one per quarter cell, at least 3).</summary>
    private List<BeamHit> CastBeam(LaserSpec l, out int rays)
    {
        double a = l.DirectionDeg * Math.PI / 180;
        double dx = Math.Cos(a), dy = Math.Sin(a);
        double px = -dy, py = dx;
        rays = Math.Max(3, (int)Math.Ceiling(l.BeamWidthM / (0.25 * W.Cell)));
        var hits = new List<BeamHit>(rays);
        double gx0 = W.Grid.OriginXM, gy0 = W.Grid.OriginYM, gx1 = gx0 + W.Grid.WidthM, gy1 = gy0 + W.Grid.HeightM;
        double far = Math.Sqrt(Math.Pow(Math.Max(Math.Abs(l.OriginXM - gx0), Math.Abs(l.OriginXM - gx1)), 2) +
                               Math.Pow(Math.Max(Math.Abs(l.OriginYM - gy0), Math.Abs(l.OriginYM - gy1)), 2));
        double range = l.RangeM is double r && r > 0 ? Math.Min(r, far) : far;
        double ds = 0.25 * W.Cell;
        for (int k = 0; k < rays; k++)
        {
            double off = -0.5 * l.BeamWidthM + (k + 0.5) * l.BeamWidthM / rays;
            double ox = l.OriginXM + px * off, oy = l.OriginYM + py * off;
            var hit = new BeamHit { Kind = 0, GasCell = -1, Cell = -1 };
            int last = -1;
            for (double s = 0; s <= range; s += ds)
            {
                double x = ox + dx * s, y = oy + dy * s;
                if (!W.CellAt(x, y, out int cx, out int cy)) { if (last >= 0) break; else continue; }
                int c = W.Idx(cx, cy);
                hit.X = x; hit.Y = y; hit.Dist = s;
                if (c == last) continue;
                if (W.Kind[c] != CellKind.Empty && Free(c)) { hit.Kind = 1; hit.Cell = c; break; }
                if (W.BodyAt[c] != 0 && FindBody(W.BodyAt[c]) is { } b)
                {
                    int bk = NearestCell(b, x, y);
                    if (bk >= 0) { hit.Kind = 2; hit.Cell = c; hit.BodyId = b.Id; hit.BodyCell = bk; break; }
                }
                // Particles of a running impact event are not hit (the beam passes their tiles: a shortcut).
                if (GasOpen(c)) hit.GasCell = c;
                last = c;
            }
            hits.Add(hit);
        }
        return hits;
    }

    private void GrowBox(SimEvent ev, double x, double y)
    {
        double cx = Math.Clamp(x, W.Grid.OriginXM, W.Grid.OriginXM + W.Grid.WidthM - 1e-9);
        double cy = Math.Clamp(y, W.Grid.OriginYM, W.Grid.OriginYM + W.Grid.HeightM - 1e-9);
        if (!W.CellAt(cx, cy, out int gx, out int gy)) return;
        if (ev.BoxX1 < 0) { ev.BoxX0 = ev.BoxX1 = gx; ev.BoxY0 = ev.BoxY1 = gy; return; }
        ev.BoxX0 = Math.Min(ev.BoxX0, gx); ev.BoxX1 = Math.Max(ev.BoxX1, gx);
        ev.BoxY0 = Math.Min(ev.BoxY0, gy); ev.BoxY1 = Math.Max(ev.BoxY1, gy);
    }

    private void AdvanceLaser(SimEvent ev, LaserSpec l, double tEnd)
    {
        double stop = Math.Min(tEnd, ev.SourceEndTime);
        while (ev.Clock < stop - 1e-12)
        {
            double h = Math.Min(Cfg.LaserStepS, stop - ev.Clock);
            LaserSubstep(ev, l, h);
            ev.Clock += h;
            ev.SubSteps++;
            ev.MinDt = Math.Min(ev.MinDt, h);
        }
        if (ev.Clock < tEnd) ev.Clock = tEnd;
        if (ev.Clock >= ev.SourceEndTime - 1e-12) ev.Skins?.Clear(); // the beam is off: the skins merge into their cells
    }

    private void LaserSubstep(SimEvent ev, LaserSpec l, double h)
    {
        var hits = CastBeam(l, out int rays);
        double absorb = l.AbsorptivityHint ?? 1.0;
        double pRay = l.PowerW * absorb / rays;
        double a = l.DirectionDeg * Math.PI / 180;
        double dx = Math.Cos(a), dy = Math.Sin(a);
        // Rays on the same surface element share its skin.
        var targets = new Dictionary<long, (BeamHit Hit, double Q, int N)>();
        foreach (var hit in hits)
        {
            GrowBox(ev, hit.X, hit.Y);
            if (hit.Kind == 0) continue;
            long key = hit.Kind == 1 ? hit.Cell : (1L << 40) | ((long)hit.BodyId << 20) | (uint)hit.BodyCell;
            targets[key] = targets.TryGetValue(key, out var t) ? (t.Hit, t.Q + pRay, t.N + 1) : (hit, pRay, 1);
            if (!ev.Contacted)
            {
                ev.FirstSurfaceTime = ev.Clock + hit.Dist / 299792458.0;
                MarkContact(ev);
            }
        }
        double spacing = l.BeamWidthM / rays;
        foreach (var (key, (hit, q, nr)) in targets)
        {
            // The skin covers the lit part of the face only (a beam edge lighting a quarter of a cell heats a quarter).
            double lit = Math.Clamp(nr * spacing / W.Cell, 0.05, 1);
            if (hit.Kind == 1) LaserOnCell(ev, key, hit, q, h, dx, dy, lit);
            else LaserOnBody(ev, key, hit, q, h, dx, dy, lit);
        }
    }

    /// <summary>
    /// The surface skin of a hit cell: a layer one finest-rung cell thick (Cell / 2^MaxRung) that takes the beam's
    /// energy and passes heat on to the rest of the cell by conduction over half a cell. Once the skin is past its
    /// boiling plateau the excess leaves as vapour at the boiling point, sonic, back along the beam (recoil), and the
    /// skin is refilled from the cell beneath. Returns the vaporised mass; eOut is the energy that left with it
    /// (internal plus the vapour's kinetic energy relative to the surface).
    /// </summary>
    private double SkinStep(MaterialDef md, Skin sk, ref double m, ref double e, double fullMass, double q, double h,
                            double halfU2, double lit, out double eOut, out double tSkin)
    {
        eOut = 0;
        double mt = Math.Min(m, fullMass / (1 << Cfg.MaxRung) * lit);
        if (sk.M > m) sk.M = m;
        if (sk.E > e) sk.E = e;
        if (sk.M < mt)
        {
            double mb = m - sk.M;
            double eb = mb > 0 ? (e - sk.E) / mb : 0;
            sk.E += (mt - sk.M) * eb; sk.M = mt;
        }
        double dq = q * h;
        e += dq; sk.E += dq;
        double mbulk = m - sk.M;
        if (mbulk > 1e-9 * m && sk.M > 0)
        {
            double ts = md.TemperatureFromE(sk.E / sk.M), tb = md.TemperatureFromE((e - sk.E) / mbulk);
            if (ts > tb)
            {
                double k = ts >= md.MeltK ? md.LiquidConductivity : md.Conductivity;
                double qc = 2 * k * Depth * lit * (ts - tb) * h;
                double cap = 0.5 * Math.Max(0, sk.E - sk.M * md.CondensedEFromT(tb));
                sk.E -= Math.Min(qc, cap);
            }
        }
        tSkin = sk.M > 0 ? md.TemperatureFromE(sk.E / sk.M) : 0;
        if (md.LatentVapour <= 0 || sk.M <= 0 || sk.E <= sk.M * md.EBoilStart) return 0;
        double dm = (sk.E - sk.M * md.EBoilStart) / (md.LatentVapour + halfU2);
        if (dm >= sk.M) { dm = sk.M; eOut = sk.E; }
        else eOut = dm * (md.EBoilEnd + halfU2);
        sk.M -= dm; sk.E -= eOut; m -= dm; e -= eOut;
        return dm;
    }

    /// <summary>Sonic speed of a material's vapour at its boiling point: the speed the ablation vapour leaves with.</summary>
    private static double VapourSpeed(MaterialDef md) => Math.Sqrt(Math.Max(1, md.Gamma * md.GasR * md.BoilK));

    private void LaserOnCell(SimEvent ev, long key, BeamHit hit, double q, double h, double dx, double dy, double lit)
    {
        int i = hit.Cell;
        var md = Mats[W.Mat[i]];
        if (!ev.Skins!.TryGetValue(key, out var sk)) { sk = new Skin(); ev.Skins[key] = sk; }
        double full = (W.Kind[i] == CellKind.Liquid ? md.LiquidDensity : md.Density) * W.CellVolume;
        double u = VapourSpeed(md);
        double m = W.Mass[i], e = W.Energy[i];
        InjEnergy += q * h; ev.DepositedJ += q * h;
        double dm = SkinStep(md, sk, ref m, ref e, full, q, h, 0.5 * u * u, lit, out double eOut, out double tSkin);
        W.Mass[i] = m; W.Energy[i] = e;
        if (tSkin > W.PeakT[i]) W.PeakT[i] = (float)tSkin;
        if (tSkin >= md.MeltK) ev.SkinMoltenJ += q * h;
        ev.PeakSkinT = Math.Max(ev.PeakSkinT, tSkin);
        if (dm > 0)
        {
            // Vapour back along the beam; the surface takes the opposite momentum (anchored: the anchor ledger).
            double pvx = -dm * u * dx, pvy = -dm * u * dy;
            EmitVapour(hit, W.Mat[i], dm, eOut, pvx, pvy);
            AnchorPx -= pvx; AnchorPy -= pvy; AnchorL -= hit.X * pvy - hit.Y * pvx;
            ev.VapourMass += dm; VaporisedMass += dm;
            Version++;
        }
        if (W.Mass[i] <= 1e-9 * full)
        {
            // The cell is gone: what little is left leaves with the vapour.
            if (W.Mass[i] > 0) EmitVapour(hit, W.Mat[i], W.Mass[i], W.Energy[i], 0, 0);
            int x = i % W.W, y = i / W.W;
            for (int d = 0; d < 8; d++)
            {
                if ((W.Bonds[i] & (1 << d)) == 0) continue;
                int j = W.Idx(x + World.DX[d], y + World.DY[d]);
                AddBrokenWeight(W.Comp[i], 1); AddBrokenWeight(W.Comp[j], 1);
                BondsBroken++;
            }
            W.ClearCell(i);
            ev.Skins.Remove(key);
            _topologyVersion++; Version++;
        }
    }

    private void LaserOnBody(SimEvent ev, long key, BeamHit hit, double q, double h, double dx, double dy, double lit)
    {
        var b = FindBody(hit.BodyId);
        if (b == null || hit.BodyCell >= b.Count) return;
        int k = hit.BodyCell;
        var md = Mats[b.Mat[k]];
        if (!ev.Skins!.TryGetValue(key, out var sk)) { sk = new Skin(); ev.Skins[key] = sk; }
        double full = md.Density * b.CellSize * b.CellSize * Depth;
        double u = VapourSpeed(md);
        double ke0 = b.KineticEnergy;
        double m = b.M[k], e = b.E[k];
        InjEnergy += q * h; ev.DepositedJ += q * h;
        double dm = SkinStep(md, sk, ref m, ref e, full, q, h, 0.5 * u * u, lit, out double eOut, out double tSkin);
        b.M[k] = m; b.E[k] = e;
        if (tSkin > b.PeakT[k]) b.PeakT[k] = (float)tSkin;
        if (tSkin >= md.MeltK) ev.SkinMoltenJ += q * h;
        ev.PeakSkinT = Math.Max(ev.PeakSkinT, tSkin);
        if (dm <= 0) return;
        // Vapour leaves at the body's velocity minus u along the beam; the body keeps the rest of the momentum.
        double vvx = b.Vx - u * dx, vvy = b.Vy - u * dy;
        double rx = hit.X - b.X, ry = hit.Y - b.Y;
        bool gone = b.M[k] <= 1e-9 * full;
        double mLeft = b.Mass - dm - (gone ? b.M[k] : 0);
        double eGone = gone ? b.E[k] : 0, mGone = gone ? b.M[k] : 0;
        if (mLeft <= 0)
        {
            EmitVapour(hit, b.Mat[k], dm + mGone, eOut + eGone + 0.5 * (dm + mGone) * (b.Vx * b.Vx + b.Vy * b.Vy),
                       (dm + mGone) * b.Vx - dm * u * dx, (dm + mGone) * b.Vy - dm * u * dy);
            RemoveBody(b);
            ev.VapourMass += dm; VaporisedMass += dm;
            return;
        }
        double kev = 0.5 * dm * (vvx * vvx + vvy * vvy);
        double v0x = b.Vx, v0y = b.Vy;
        EmitVapour(hit, b.Mat[k], dm, eOut - 0.5 * dm * u * u + kev, dm * vvx, dm * vvy);
        double keGone = 0;
        UnstampBody(b);
        if (gone)
        {
            // A cell ablated away: what is left of it goes with the vapour, at the body's velocity.
            keGone = 0.5 * mGone * (v0x * v0x + v0y * v0y);
            EmitVapour(hit, b.Mat[k], mGone, eGone + keGone, mGone * v0x, mGone * v0y);
            var keep = new List<int>(b.Count);
            for (int c = 0; c < b.Count; c++) if (c != k) keep.Add(c);
            b.Compact(keep);
            foreach (var kk in new List<long>(ev.Skins.Keys)) if ((kk >> 40) == 1 && (int)((kk >> 20) & 0xFFFFF) == b.Id) ev.Skins.Remove(kk);
        }
        b.RecomputeMassProperties();
        b.Vx = v0x + dm * u * dx / mLeft; b.Vy = v0y + dm * u * dy / mLeft;
        if (b.Inertia > 0) b.Omega += (rx * dm * u * dy - ry * dm * u * dx) / b.Inertia;
        // Energy: whatever the recoil added to the body's motion beyond the vapour's share comes from its heat.
        double resid = b.KineticEnergy + kev + keGone - ke0 - 0.5 * dm * u * u;
        if (b.Count > 0) b.E[Math.Min(k, b.Count - 1)] -= resid;
        StampBody(b);
        b.Sleeping = false;
        ev.VapourMass += dm; VaporisedMass += dm;
        Version++;
    }

    /// <summary>Vapour into the free cell in front of a beam hit (or the hit's own cell if none), else out of the grid.</summary>
    private void EmitVapour(BeamHit hit, int mat, double m, double eTot, double px, double py)
    {
        if (m <= 0) return;
        int g = hit.GasCell;
        if (g >= 0 && GasOpen(g))
        {
            int slot = Gas.Slot(mat);
            Gas.Rho[slot][g] += m; Gas.Total[g] += m; Gas.En[g] += eTot; Gas.Mx[g] += px; Gas.My[g] += py;
            WakeGas(g);
            return;
        }
        // No free cell in front inside the grid: the vapour leaves the scene at once.
        BookOutflow(m, eTot, px / m, py / m, hit.X, hit.Y);
    }

    // ------------------------------------------------------------------ source plumbing

    private void AdvanceSources(SimEvent ev, double tEnd)
    {
        switch (ev.Spec)
        {
            case LaserSpec l: AdvanceLaser(ev, l, tEnd); break;
            case BlastSpec b: AdvanceBlast(ev, b, tEnd); break;
        }
    }

    private bool SourceActive(SimEvent ev) => ev.Spec switch
    {
        LaserSpec => Time < ev.SourceEndTime - 1e-12,
        BlastSpec => Time < ev.SourceEndTime - 1e-12,
        _ => false,
    };

    /// <summary>Frames of source events: at a fixed interval while they run.</summary>
    private void MaybeRecordSourceFrame(SimEvent ev)
    {
        if (ev.Spec is not (LaserSpec or BlastSpec)) return;
        if (Time - ev.NextFrameTime >= Cfg.SourceFrameIntervalS - 1e-12) RecordFrame(ev, Time);
    }
}
