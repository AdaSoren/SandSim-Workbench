using System;
using System.Collections.Generic;
using System.Diagnostics;
using SandSim.Core.Harness;
using SandSim.Core.Materials;

namespace SandSim.Core.Sim;

public sealed partial class Simulation
{
    /// <summary>A refinement corridor: a contact point and direction with the rung wanted along it.</summary>
    internal readonly record struct Corridor(double X, double Y, double Dx, double Dy, double Width, int Rung);
    private readonly Dictionary<int, List<Corridor>> _corridors = new();

    // ------------------------------------------------------------------ launch

    public bool TryLaunch(EventSpec spec, out int eventId, out string? error)
    {
        eventId = -1;
        error = null;
        switch (spec)
        {
            case ProjectileSpec p: return LaunchProjectile(p, out eventId, out error);
            case LaserSpec l: return LaunchLaser(l, out eventId, out error);
            case BlastSpec b: return LaunchBlast(b, out eventId, out error);
            default: error = $"unknown event kind '{spec.Kind}'"; return false;
        }
    }

    private SimEvent NewEvent(EventSpec spec)
    {
        var ev = new SimEvent { Id = NextEventId++, Spec = spec, State = EventState.Pending, T0 = Time, Clock = Time };
        ev.FrameMinInterval = Cfg.FrameMinIntervalS;
        ev.NextFrameTime = Time;
        Events.Add(ev);
        return ev;
    }

    /// <summary>Rung (refinement level) for a projectile of the given smallest extent.</summary>
    internal int RungForExtent(double extentM)
    {
        double want = extentM / Math.Max(1, Cfg.ParticlesAcrossProjectile);
        if (!(want > 0)) return Cfg.MaxRung;
        int k = (int)Math.Ceiling(Math.Log2(W.Cell / want) - 1e-9);
        return Math.Clamp(k, 0, Cfg.MaxRung);
    }

    /// <summary>Totals of all projectiles launched (for tests and reports).</summary>
    public double LaunchedMass, LaunchedMomentumX, LaunchedMomentumY;

    private bool LaunchProjectile(ProjectileSpec p, out int eventId, out string? error)
    {
        eventId = -1; error = null;
        int mat = Mats.IdOf(p.Material);
        if (mat <= 0 || Mats[mat].GasMixture != null) { error = $"unknown or non-condensed projectile material '{p.Material}'"; return false; }
        var outline = EventGeometry.LocalOutline(p);
        if (outline.Count < 3) { error = "projectile outline needs at least 3 vertices"; return false; }
        var md = Mats[mat];
        double massKg = EventGeometry.Mass(p, md.Density, Depth);
        if (!(massKg > 0)) { error = "projectile mass must be positive"; return false; }
        double extent = EventGeometry.MinExtentM(p);
        int rung = RungForExtent(extent);
        double s = W.Cell / (1 << rung);
        var (sx, sy) = EventGeometry.ProjectileStart(p);
        (sx, sy) = StartInsideGrid(p, outline, sx, sy);
        var world = EventGeometry.WorldOutline(p, sx, sy);
        // Lattice aligned with the grid axes, covering the outline.
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in world) { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
        int nx = Math.Max(1, (int)Math.Ceiling((maxX - minX) / s) + 1), ny = Math.Max(1, (int)Math.Ceiling((maxY - minY) / s) + 1);
        double x0 = sx - (nx * s) / 2, yTop = sy + (ny * s) / 2;
        var cells = new List<(int, int)>();
        for (int b = 0; b < ny; b++)
            for (int a = 0; a < nx; a++)
            {
                double cx = x0 + (a + 0.5) * s, cy = yTop - (b + 0.5) * s;
                if (EventGeometry.PointInPolygon(world, cx, cy)) cells.Add((a, b));
            }
        if (cells.Count == 0)
        {
            // Smaller than one cell at the finest rung: one cell carries it.
            int a = nx / 2, b = ny / 2;
            cells.Add((a, b));
        }
        var ev = NewEvent(p);
        ev.Rung = rung;
        ev.FinestRung = rung;
        ev.ProjWidth = extent;
        var body = new Body { Id = NextBodyId++, Kind = BodyKind.Projectile, EventId = ev.Id, CellSize = s, Clock = Time };
        body.Tag = body.Id;
        body.Allocate(cells.Count);
        double tK = md.DefaultPlacementK(AmbientK);
        double mCell = massKg / cells.Count;
        double eCell = mCell * md.CondensedEFromT(tK);
        var set = new HashSet<(int, int)>(cells);
        for (int k = 0; k < cells.Count; k++)
        {
            var (a, b) = cells[k];
            body.Ix[k] = a; body.Iy[k] = b;
            body.Mat[k] = (short)mat; body.M[k] = mCell; body.E[k] = eCell; body.PeakT[k] = (float)tK; body.BondScale[k] = 1;
            body.CKind[k] = tK >= md.MeltK ? CellKind.Liquid : CellKind.Solid;
            byte bonds = 0;
            if (body.CKind[k] == CellKind.Solid)
                for (int d = 0; d < 8; d++) if (set.Contains((a + World.DX[d], b + World.DY[d]))) bonds |= (byte)(1 << d);
            body.Bonds[k] = bonds;
        }
        // Lattice origin is the top-left corner (x0, yTop); COM placed from cell masses.
        double msum = 0, lx = 0, ly = 0;
        for (int k = 0; k < body.Count; k++) { msum += body.M[k]; lx += body.M[k] * (body.Ix[k] + 0.5) * s; ly += body.M[k] * -(body.Iy[k] + 0.5) * s; }
        lx /= msum; ly /= msum;
        for (int k = 0; k < body.Count; k++) { body.Lx[k] = (body.Ix[k] + 0.5) * s - lx; body.Ly[k] = -(body.Iy[k] + 0.5) * s - ly; }
        body.X = x0 + lx; body.Y = yTop + ly;
        body.RecomputeMassProperties();
        var (vx, vy) = EventGeometry.ProjectileVelocity(p);
        body.Vx = vx; body.Vy = vy; body.Omega = p.SpinRadS;
        // Book the input.
        InjMass += body.Mass;
        InjEnergy += body.InternalEnergy + body.KineticEnergy + (HasGravity ? body.Mass * PotentialAt(body.X, body.Y) : 0);
        InjPx += body.Mass * vx; InjPy += body.Mass * vy;
        LaunchedMass += body.Mass; LaunchedMomentumX += body.Mass * vx; LaunchedMomentumY += body.Mass * vy;
        InjL += body.Mass * (body.X * vy - body.Y * vx) + body.Inertia * body.Omega;
        // The background is the scene without this projectile; frames paste the event's crop over it.
        ev.Background = CaptureBackground();
        ev.Owned.Add(body);
        Bodies.Add(body);
        _projectileMass[body.Id] = body.Mass;
        StampBody(body);
        RecordFrame(ev, Time);
        TrimBackgrounds();
        eventId = ev.Id;
        Version++;
        return true;
    }

    // ------------------------------------------------------------------ advancing

    private int[] _pOcc = Array.Empty<int>();
    private int _pOccGen;

    /// <summary>Mark the base cells that hold live event particles (bodies meet an event region only where matter is).</summary>
    internal void BuildParticleOccupancy()
    {
        if (_pOcc.Length != W.N) { _pOcc = new int[W.N]; _pOccGen = 0; }
        if (++_pOccGen == int.MaxValue) { Array.Clear(_pOcc); _pOccGen = 1; }
        for (int i = 0; i < P.Count; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            if (W.CellAt(P.X[i], P.Y[i], out int x, out int y)) _pOcc[W.Idx(x, y)] = _pOccGen;
        }
    }

    internal bool ParticlesIn(int g) => g < _pOcc.Length && _pOcc[g] == _pOccGen;

    private (int SubSteps, double MinDt) AdvanceEvents(double tEnd)
    {
        CompactParticles();
        BuildParticleOccupancy();
        int n = 0;
        double minDt = double.PositiveInfinity;
        for (int e = 0; e < Events.Count; e++)
        {
            var ev = Events[e];
            if (!ev.Active) continue;
            long t0 = Stopwatch.GetTimestamp();
            AdvanceSources(ev, tEnd);
            ev.WallTicks += Stopwatch.GetTimestamp() - t0;
        }
        // Event-owned bodies: while the event solver has particles, bodies move in step with them (to the particle
        // clock after each particle sub-step), so the order of work does not depend on the caller's outer step.
        if (!AnyParticles())
        {
            var (bn, bd) = AdvanceOwnedBodies(tEnd, stopAtParticles: true);
            n += bn; minDt = Math.Min(minDt, bd);
        }
        if (AnyParticles())
        {
            long t0 = Stopwatch.GetTimestamp();
            var (pn, pd) = AdvanceParticles(tEnd);
            n += pn; minDt = Math.Min(minDt, pd);
            long dtk = Stopwatch.GetTimestamp() - t0;
            foreach (var ev in Events) if (ev.Active && ev.Contacted) ev.WallTicks += dtk;
        }
        else PClock = tEnd;
        var (cn, cd) = AdvanceOwnedBodies(tEnd, stopAtParticles: false);
        n += cn; minDt = Math.Min(minDt, cd);
        return (n, minDt);
    }

    /// <summary>Advance every event-owned body to time t (each by its own sub-steps). With stopAtParticles, stop as
    /// soon as a contact has started the event solver (the rest then follow the particle clock).</summary>
    private (int, double) AdvanceOwnedBodies(double t, bool stopAtParticles)
    {
        int n = 0;
        double minDt = double.PositiveInfinity;
        for (int e = 0; e < Events.Count; e++)
        {
            var ev = Events[e];
            if (!ev.Active || ev.Owned.Count == 0) continue;
            long t0 = Stopwatch.GetTimestamp();
            for (int k = 0; k < ev.Owned.Count; k++)
            {
                var b = ev.Owned[k];
                if (b.Clock >= t) continue;
                var (sn, sd) = AdvanceOwnedBody(ev, b, t);
                n += sn; minDt = Math.Min(minDt, sd);
                if (!ev.Owned.Contains(b)) k--; // removed (left the grid, turned into particles)
                if (stopAtParticles && AnyParticles()) break;
            }
            ev.WallTicks += Stopwatch.GetTimestamp() - t0;
            if (stopAtParticles && AnyParticles()) break;
        }
        return (n, minDt);
    }

    /// <summary>
    /// Move an event-owned body on the event clock in sub-steps of at most half a base cell of motion, until the next
    /// sub-step would pass tEnd. On contact: a rigid impulse below the materials' yield velocity, else the event
    /// solver takes over around the contact.
    /// </summary>
    private (int, double) AdvanceOwnedBody(SimEvent ev, Body b, double tEnd)
    {
        int n = 0;
        double minDt = double.PositiveInfinity;
        int guard = 0;
        while (true)
        {
            var (gx, gy) = GravityAt(b.X, b.Y);
            double g = Math.Sqrt(gx * gx + gy * gy);
            double vmax = b.MaxPointSpeed;
            double remaining = tEnd - b.Clock;
            if (remaining <= 1e-15) break;
            // The sub-step depends on the body's own state only (half a cell of motion), never on the target time:
            // the body lags the target by less than one of its sub-steps instead, so where it meets things does not
            // depend on the caller's outer step.
            double limit = 0.5 * W.Cell;
            double h = double.PositiveInfinity;
            if (vmax > 1e-12) h = limit / vmax;
            if (g > 0) h = Math.Min(h, Math.Sqrt(2 * limit / g));
            if (double.IsPositiveInfinity(h)) h = remaining; // at rest in zero G: nothing to resolve
            if (b.Clock + h > tEnd + 1e-15) break;
            n++; minDt = Math.Min(minDt, h);
            if (++guard > Cfg.MaxEventSubSteps) throw new SimAbortException($"event {ev.Id}: body {b.Id} took more than {Cfg.MaxEventSubSteps} sub-steps");
            bool alive = StepBodyOnce(b, h, ev);
            Trace($"body {b.Id} step");
            b.Clock += h;
            ev.SubSteps++; ev.MinDt = Math.Min(ev.MinDt, h);
            if (!alive) return (n, minDt);
            if (b.EventId != ev.Id || !ev.Owned.Contains(b)) return (n, minDt);
            ev.Clock = Math.Max(ev.Clock, b.Clock);
            MaybeRecordFrame(ev, b.Clock);
        }
        return (n, minDt);
    }

    /// <summary>One sub-step of rigid motion with contact handling. Returns false if the body no longer exists.</summary>
    internal bool StepBodyOnce(Body b, double h, SimEvent? ev)
    {
        UnstampBody(b);
        double ox = b.X, oy = b.Y, oa = b.Angle, ovx = b.Vx, ovy = b.Vy;
        var (gx, gy) = GravityAt(b.X, b.Y);
        // Semi-implicit Euler: never gains energy under uniform gravity (the small loss is booked).
        double pe0 = HasGravity ? b.Mass * PotentialAt(b.X, b.Y) : 0;
        double ke0 = 0.5 * b.Mass * (b.Vx * b.Vx + b.Vy * b.Vy);
        b.Vx += gx * h; b.Vy += gy * h;
        b.X += b.Vx * h; b.Y += b.Vy * h; b.Angle += b.Omega * h;
        b.InContact = false;
        if (BodyOutsideGrid(b))
        {
            // Left the scene: book as outflow.
            if (b.X >= W.Grid.OriginXM + W.Grid.WidthM) OutflowRightMass += b.Mass;
            double e = b.InternalEnergy + b.KineticEnergy + (HasGravity ? b.Mass * PotentialAt(b.X, b.Y) : 0);
            InjMass -= b.Mass; InjEnergy -= e;
            InjPx -= b.Mass * b.Vx; InjPy -= b.Mass * b.Vy; InjL -= b.Mass * (b.X * b.Vy - b.Y * b.Vx) + b.Inertia * b.Omega;
            RemoveBody(b);
            return false;
        }
        if (!ClipBodyToGrid(b)) return false;
        var c = FindOverlap(b);
        if (c.Count > 0)
        {
            b.X = ox; b.Y = oy; b.Angle = oa;
            b.Vx = ovx; b.Vy = ovy; // gravity of this sub-step is undone with the move (the contact holds the body)
            b.InContact = true;
            _contactSeparating = false;
            bool keep = ResolveBodyContact(b, c, ev);
            if (!keep) return false;
            if (_contactSeparating)
            {
                // Already separating at the contact point, yet the rotated lattice still overlaps (a corner cell
                // swept into the partner by the spin): move without the rotation. The spin's energy becomes heat
                // (rolling friction at the corner); its angular momentum goes to the partner / anchor.
                double vx1 = ovx + gx * h, vy1 = ovy + gy * h;
                b.X = ox + vx1 * h; b.Y = oy + vy1 * h;
                bool free = FindOverlap(b).Count == 0;
                if (!free)
                {
                    // Still jammed (two bodies left interpenetrating by a handoff, or a corner on a cell edge):
                    // separate by position only along the contact normal, at most two cells; velocities unchanged.
                    double sx = c.Sx / c.Count, sy = c.Sy / c.Count;
                    double nx = b.X - sx, ny = b.Y - sy, nl = Math.Sqrt(nx * nx + ny * ny);
                    if (nl > 1e-12) { nx /= nl; ny /= nl; }
                    for (int k = 1; k <= 4 && !free && nl > 1e-12; k++)
                    {
                        b.X = ox + nx * 0.5 * k * W.Cell; b.Y = oy + ny * 0.5 * k * W.Cell;
                        free = FindOverlap(b).Count == 0;
                        if (free) { vx1 = ovx; vy1 = ovy; }
                    }
                }
                if (free)
                {
                    double ke = 0.5 * b.Inertia * b.Omega * b.Omega;
                    AnchorL += b.Inertia * b.Omega;
                    b.Omega = 0; b.Vx = vx1; b.Vy = vy1;
                    if (b.Count > 0) b.E[0] += ke;
                    if (HasGravity)
                    {
                        double pe1 = b.Mass * PotentialAt(b.X, b.Y), ke1 = 0.5 * b.Mass * (vx1 * vx1 + vy1 * vy1);
                        double gain = (ke1 + pe1) - (ke0 + pe0);
                        if (gain > 0) { double kk = Math.Max(0, ke1 - gain), f = ke1 > 0 ? Math.Sqrt(kk / ke1) : 0; b.Vx *= f; b.Vy *= f; }
                        else LostEnergy += -gain;
                    }
                }
                else { b.X = ox; b.Y = oy; }
            }
        }
        else if (HasGravity)
        {
            double pe1 = b.Mass * PotentialAt(b.X, b.Y);
            double ke1 = 0.5 * b.Mass * (b.Vx * b.Vx + b.Vy * b.Vy);
            double gain = (ke1 + pe1) - (ke0 + pe0);
            if (gain > 0)
            {
                // Uniform fields give a loss; point fields can give a tiny gain from curvature: take it from the speed.
                double ke = Math.Max(0, ke1 - gain), f = ke1 > 0 ? Math.Sqrt(ke / ke1) : 0;
                b.Vx *= f; b.Vy *= f;
            }
            else LostEnergy += -gain;
        }
        StampBody(b);
        return true;
    }

    /// <summary>Cells of a body that have left the grid leave the scene (booked as outflow). False if nothing is left.</summary>
    private bool ClipBodyToGrid(Body b)
    {
        double x0 = W.Grid.OriginXM, x1 = x0 + W.Grid.WidthM, y0 = W.Grid.OriginYM, y1 = y0 + W.Grid.HeightM;
        if (b.X - b.Radius >= x0 && b.X + b.Radius <= x1 && b.Y - b.Radius >= y0 && b.Y + b.Radius <= y1) return true;
        // Approaching from outside (moving toward the grid centre): not clipped, it is still on its way in.
        double gx = 0.5 * (x0 + x1) - b.X, gy = 0.5 * (y0 + y1) - b.Y;
        if (gx * b.Vx + gy * b.Vy > 0 && _projectileMass.ContainsKey(b.Id) && b.Mass >= _projectileMass[b.Id] * (1 - 1e-12)) return true;
        var keep = new List<int>();
        double c = Math.Cos(b.Angle), s = Math.Sin(b.Angle);
        double self = b.CellSize * b.CellSize / 6.0;
        for (int k = 0; k < b.Count; k++)
        {
            double wx = b.X + c * b.Lx[k] - s * b.Ly[k], wy = b.Y + s * b.Lx[k] + c * b.Ly[k];
            if (wx >= x0 && wx < x1 && wy >= y0 && wy < y1) { keep.Add(k); continue; }
            double vx = b.Vx - b.Omega * (wy - b.Y), vy = b.Vy + b.Omega * (wx - b.X);
            double m = b.M[k];
            double e = b.E[k] + 0.5 * m * (vx * vx + vy * vy) + 0.5 * m * self * b.Omega * b.Omega + (HasGravity ? m * PotentialAt(wx, wy) : 0);
            BookOutflow(m, e, vx, vy, wx, wy);
            InjL -= m * self * b.Omega; // the cell's own spin
        }
        if (keep.Count == b.Count) return true;
        if (keep.Count == 0) { RemoveBody(b); return false; }
        UnstampBody(b);
        // Remaining cells keep their velocities: new COM velocity from the old rigid motion.
        double ox = b.X, oy = b.Y;
        b.Compact(keep);
        b.RecomputeMassProperties();
        b.Vx -= b.Omega * (b.Y - oy); b.Vy += b.Omega * (b.X - ox);
        return true;
    }

    /// <summary>Nothing with mass lives outside the grid (brief §1.2): a projectile whose requested start lies (partly)
    /// outside the grid starts instead where its straight path is first fully inside, half a cell in from the edge,
    /// with the same velocity. If the path never enters the grid the start is left as asked.</summary>
    private (double, double) StartInsideGrid(ProjectileSpec p, List<(double X, double Y)> localOutline, double sx, double sy)
    {
        double r = 0;
        foreach (var (x, y) in localOutline) r = Math.Max(r, Math.Sqrt(x * x + y * y));
        double m = r + 0.5 * W.Cell;
        double x0 = W.Grid.OriginXM + m, x1 = W.Grid.OriginXM + W.Grid.WidthM - m;
        double y0 = W.Grid.OriginYM + m, y1 = W.Grid.OriginYM + W.Grid.HeightM - m;
        if (sx >= x0 && sx <= x1 && sy >= y0 && sy <= y1) return (sx, sy);
        var (vx, vy) = EventGeometry.ProjectileVelocity(p);
        double v = Math.Sqrt(vx * vx + vy * vy);
        if (v <= 0 || x0 > x1 || y0 > y1) return (sx, sy);
        double dx = vx / v, dy = vy / v;
        // Slab intersection of the ray with the shrunk grid box.
        double tIn = 0, tOut = double.PositiveInfinity;
        void Slab(double s, double d, double lo, double hi)
        {
            if (Math.Abs(d) < 1e-15) { if (s < lo || s > hi) tIn = double.PositiveInfinity; return; }
            double a = (lo - s) / d, b = (hi - s) / d;
            tIn = Math.Max(tIn, Math.Min(a, b)); tOut = Math.Min(tOut, Math.Max(a, b));
        }
        Slab(sx, dx, x0, x1); Slab(sy, dy, y0, y1);
        if (!(tIn <= tOut) || double.IsInfinity(tIn)) return (sx, sy);
        return (sx + dx * tIn, sy + dy * tIn);
    }

    private bool _contactSeparating;

    private bool BodyOutsideGrid(Body b)
    {
        double x0 = W.Grid.OriginXM, x1 = x0 + W.Grid.WidthM, y0 = W.Grid.OriginYM, y1 = y0 + W.Grid.HeightM;
        double r = b.Radius;
        return b.X + r < x0 || b.X - r > x1 || b.Y + r < y0 || b.Y - r > y1;
    }

    internal void RemoveBody(Body b)
    {
        UnstampBody(b);
        Bodies.Remove(b);
        foreach (var ev in Events) ev.Owned.Remove(b);
    }

    // ------------------------------------------------------------------ stamping and overlap

    internal void StampBody(Body b)
    {
        b.Stamped.Clear();
        double c = Math.Cos(b.Angle), s = Math.Sin(b.Angle);
        for (int k = 0; k < b.Count; k++)
        {
            double wx = b.X + c * b.Lx[k] - s * b.Ly[k], wy = b.Y + s * b.Lx[k] + c * b.Ly[k];
            if (!W.CellAt(wx, wy, out int x, out int y)) continue;
            int g = W.Idx(x, y);
            if (W.BodyAt[g] == 0) { W.BodyAt[g] = b.Id; b.Stamped.Add(g); }
            else if (W.BodyAt[g] == b.Id) { }
            else b.Stamped.Add(~g); // shares the cell with another body (overlay shows the heavier)
        }
    }

    internal void UnstampBody(Body b)
    {
        foreach (int g in b.Stamped)
            if (g >= 0 && W.BodyAt[g] == b.Id) W.BodyAt[g] = 0;
        b.Stamped.Clear();
    }

    internal struct OverlapInfo
    {
        public int Count;
        public double Sx, Sy;          // sum of overlapping body-cell positions
        public int StaticCount, FirstStatic, FirstStaticBodyCell;
        public int OtherBody, OtherBodyCount, FirstOtherCell, FirstBodyCellForOther;
        public int RegionEvent, RegionCount;
        public bool LooseStatic;       // touched static matter that is granular, liquid or not anchored
    }

    internal OverlapInfo FindOverlap(Body b)
    {
        var o = new OverlapInfo { FirstStatic = -1, FirstOtherCell = -1 };
        double c = Math.Cos(b.Angle), s = Math.Sin(b.Angle);
        for (int k = 0; k < b.Count; k++)
        {
            double wx = b.X + c * b.Lx[k] - s * b.Ly[k], wy = b.Y + s * b.Lx[k] + c * b.Ly[k];
            if (!W.CellAt(wx, wy, out int x, out int y)) continue;
            int g = W.Idx(x, y);
            int owner = W.TileOwner[W.TileOf(x, y)];
            bool hit = false;
            if (owner != 0 && ParticlesIn(g))
            {
                o.RegionEvent = owner; o.RegionCount++; hit = true;
            }
            else if (owner != 0) { }
            else if (W.Kind[g] != CellKind.Empty)
            {
                if (o.StaticCount == 0) { o.FirstStatic = g; o.FirstStaticBodyCell = k; }
                o.StaticCount++; hit = true;
                if (W.Kind[g] != CellKind.Solid || (W.Flags[g] & CellFlags.Anchored) == 0) o.LooseStatic = true;
            }
            else if (W.BodyAt[g] != 0 && W.BodyAt[g] != b.Id)
            {
                if (o.OtherBodyCount == 0) { o.OtherBody = W.BodyAt[g]; o.FirstOtherCell = g; o.FirstBodyCellForOther = k; }
                if (W.BodyAt[g] == o.OtherBody) o.OtherBodyCount++;
                hit = true;
            }
            if (hit) { o.Count++; o.Sx += wx; o.Sy += wy; }
        }
        return o;
    }

    // ------------------------------------------------------------------ contacts

    /// <summary>Velocity below which two materials meet elastically: yield stress over the contact impedance.</summary>
    internal double YieldVelocity(int ma, int mb, bool liquidA = false, bool liquidB = false)
    {
        if (liquidA && liquidB) return double.PositiveInfinity;
        var a = Mats[ma]; var b = Mats[mb];
        double za = liquidA ? a.LiquidDensity * a.LiquidSoundSpeed : a.Impedance, zb = liquidB ? b.LiquidDensity * b.LiquidSoundSpeed : b.Impedance;
        if (za <= 0 || zb <= 0) return 0;
        double zeff = za * zb / (za + zb);
        double y = liquidA ? b.YieldPa : liquidB ? a.YieldPa : Math.Min(a.YieldPa, b.YieldPa);
        return y / zeff;
    }

    /// <summary>
    /// Liquid body a joins liquid body b: its mass and heat go into b's nearest cell of the same material; momentum and
    /// angular momentum are kept; the kinetic energy lost in the merge becomes heat. False (nothing done) if b has no
    /// cell of a's material or the merge would need energy.
    /// </summary>
    private bool MergeLiquidInto(Body a, Body b)
    {
        int mat = a.DominantMaterial();
        for (int k = 0; k < a.Count; k++) if (a.Mat[k] != mat) return false;
        int best = -1; double bd = double.MaxValue;
        for (int k = 0; k < b.Count; k++)
        {
            if (b.Mat[k] != mat) continue;
            var (wx, wy) = b.CellWorld(k);
            double d = (wx - a.X) * (wx - a.X) + (wy - a.Y) * (wy - a.Y);
            if (d < bd) { bd = d; best = k; }
        }
        if (best < 0) return false;
        double ma = a.Mass, mb = b.Mass, m = ma + mb;
        if (ma <= 0 || mb <= 0) return false;
        double ke0 = a.KineticEnergy + b.KineticEnergy;
        double px = ma * a.Vx + mb * b.Vx, py = ma * a.Vy + mb * b.Vy;
        double l = a.Inertia * a.Omega + ma * (a.X * a.Vy - a.Y * a.Vx) + b.Inertia * b.Omega + mb * (b.X * b.Vy - b.Y * b.Vx);
        // trial: the merged body
        double bx = b.X, by = b.Y, bvx = b.Vx, bvy = b.Vy, bom = b.Omega, bm = b.M[best];
        UnstampBody(b);
        b.M[best] += ma;
        b.RecomputeMassProperties();
        double vx = px / m, vy = py / m;
        double om = b.Inertia > 0 ? (l - m * (b.X * vy - b.Y * vx)) / b.Inertia : 0;
        double ke1 = 0.5 * m * (vx * vx + vy * vy) + 0.5 * b.Inertia * om * om;
        if (ke1 > ke0 + 1e-12 * Math.Max(1, ke0))
        {
            b.M[best] = bm; b.RecomputeMassProperties(); b.X = bx; b.Y = by; b.Vx = bvx; b.Vy = bvy; b.Omega = bom;
            StampBody(b);
            return false;
        }
        b.Vx = vx; b.Vy = vy; b.Omega = om;
        b.E[best] += a.InternalEnergy + (ke0 - ke1);
        for (int k = 0; k < a.Count; k++) b.PeakT[best] = Math.Max(b.PeakT[best], a.PeakT[k]);
        b.Sleeping = false;
        RemoveBody(a);
        StampBody(b);
        LiquidMerges++;
        Version++;
        return true;
    }

    public int LiquidMerges;

    private static bool AllLiquidBody(Body b)
    {
        if (b.Count == 0) return false;
        for (int k = 0; k < b.Count; k++) if (b.CKind[k] != CellKind.Liquid) return false;
        return true;
    }

    /// <summary>Handle a body that would overlap something. Returns false if the body was consumed (became particles).</summary>
    private bool ResolveBodyContact(Body b, OverlapInfo o, SimEvent? ev)
    {
        double cx = o.Sx / o.Count, cy = o.Sy / o.Count;
        // Joining an active event region: the body becomes particles of that event.
        if (o.RegionCount > 0)
        {
            var target = FindEvent(o.RegionEvent);
            if (target != null)
            {
                if (AuditTrace) TraceLog.Add($"JOIN t={Time:E4} pc={PClock:E4} body {b.Id} {b.Kind} m={b.Mass:E3} v=({b.Vx:F1},{b.Vy:F1}) at ({b.X:F3},{b.Y:F3}) clock {b.Clock:E4} cells {o.RegionCount}/{b.Count} ev {b.EventId}->{target.Id}");
                if (ev != null && ev != target && ev.Active) MergeEvents(target, ev);
                StartParticleMode(target, b, cx, cy);
                return false;
            }
        }
        Body? other = null;
        bool staticPartner = o.StaticCount >= o.OtherBodyCount;
        // Spilled liquid rejoins the static matter it touches (a pool, a wall it wets) instead of bouncing or raising
        // an event: in zero G a cloud of slow droplets would otherwise keep the event solver busy for ever.
        if (ev == null && b.EventId == 0 && staticPartner && LiquidBodyRejoins(b)) return false;
        if (!staticPartner) other = FindBody(o.OtherBody);
        // Two drops of the same liquid that touch coalesce (the moving one joins the other).
        if (other != null && ev == null && b.EventId == 0 && other.EventId == 0 && AllLiquidBody(b) && AllLiquidBody(other) && MergeLiquidInto(b, other))
            return false;
        if (staticPartner && o.LooseStatic)
        {
            // Unanchored solids become a body first; granular matter goes to the event solver. A static liquid is met like
            // any partner below: the event solver only if the impact pressure beats the solid side's yield.
            int g = o.FirstStatic;
            if (W.Kind[g] == CellKind.Solid && (W.Flags[g] & CellFlags.Anchored) == 0)
            {
                other = FreeStaticClusterToBody(g);
                staticPartner = other == null;
            }
            else if (W.Kind[g] != CellKind.Liquid)
            {
                var evp = ev ?? NewContactEvent(b, $"into loose {W.Kind[g]} {Mats[W.Mat[g]].Name}");
                StartParticleMode(evp, b, cx, cy);
                return false;
            }
        }
        // Contact normal from the partner's occupancy around the contact point.
        var (nx, ny) = ContactNormal(cx, cy, b, other);
        double rax = cx - b.X, ray = cy - b.Y;
        double vax = b.Vx - b.Omega * ray, vay = b.Vy + b.Omega * rax;
        double vbx = 0, vby = 0, rbx = 0, rby = 0;
        if (other != null)
        {
            rbx = cx - other.X; rby = cy - other.Y;
            vbx = other.Vx - other.Omega * rby; vby = other.Vy + other.Omega * rbx;
        }
        double vrx = vax - vbx, vry = vay - vby;
        if (nx == 0 && ny == 0)
        {
            double vr = Math.Sqrt(vrx * vrx + vry * vry);
            if (vr < 1e-12) return true;
            nx = -vrx / vr; ny = -vry / vr;
        }
        double vn = vrx * nx + vry * ny; // < 0 approaching
        if (vn >= 0) { _contactSeparating = true; return true; }
        int matA = o.FirstStatic >= 0 && staticPartner ? b.Mat[o.FirstStaticBodyCell] : b.DominantMaterial();
        int matB = staticPartner ? W.Mat[o.FirstStatic] : other!.DominantMaterial();
        if (!staticPartner && other != null && o.FirstBodyCellForOther >= 0) matA = b.Mat[o.FirstBodyCellForOther];
        // A liquid has no strength of its own: against a liquid the event solver is needed only when the impact
        // pressure z_eff v exceeds the solid partner's yield (liquid on liquid: never; the drops merge or rejoin).
        bool liqA = AllLiquidBody(b), liqB = staticPartner ? o.FirstStatic >= 0 && W.Kind[o.FirstStatic] == CellKind.Liquid : other != null && AllLiquidBody(other);
        double vy = YieldVelocity(matA, matB, liqA, liqB);
        if (-vn > vy)
        {
            // Beyond the elastic limit: the event solver resolves the contact cell by cell.
            var evp = ev ?? (other?.EventId > 0 ? FindEvent(other.EventId) : null) ?? NewContactEvent(b, $"{Mats[matA].Name} on {Mats[matB].Name} at {-vn:F0} m/s (yield {vy:F1})");
            if (other != null)
            {
                if (other.EventId != 0 && other.EventId != evp.Id && FindEvent(other.EventId) is { } oe && oe.Active) MergeEvents(evp, oe);
                StartParticleMode(evp, other, cx, cy, corridor: false);
            }
            StartParticleMode(evp, b, cx, cy);
            return false;
        }
        // Rigid impulse with restitution and Coulomb friction (both from the material data).
        if (ev != null) MarkContact(ev);
        double e = liqA || liqB ? 0 : Math.Sqrt(Math.Max(0, Mats[matA].Restitution) * Math.Max(0, Mats[matB].Restitution)); // a liquid does not bounce
        // Resting contact: an approach slower than what one cell of free fall gives does not bounce (otherwise a
        // body on the floor micro-bounces forever at the sub-step scale and never sleeps).
        {
            var (gx0, gy0) = GravityAt(cx, cy);
            double g0 = Math.Sqrt(gx0 * gx0 + gy0 * gy0);
            if (g0 > 0 && -vn < Math.Sqrt(2 * g0 * W.Cell)) e = 0;
        }
        double mu = Math.Sqrt(Mats[matA].Friction * Mats[matB].Friction);
        double ima = b.Mass > 0 ? 1 / b.Mass : 0, iia = b.Inertia > 0 ? 1 / b.Inertia : 0;
        double imb = 0, iib = 0;
        if (other != null) { imb = other.Mass > 0 ? 1 / other.Mass : 0; iib = other.Inertia > 0 ? 1 / other.Inertia : 0; }
        double ran = rax * ny - ray * nx, rbn = rbx * ny - rby * nx;
        double kn = ima + imb + ran * ran * iia + rbn * rbn * iib;
        double jn = -(1 + e) * vn / kn;
        double keBefore = b.KineticEnergy + (other?.KineticEnergy ?? 0);
        // Normal impulse first, then friction on the updated velocities: each one alone can only remove energy.
        ApplyBodyImpulse(b, other, jn * nx, jn * ny, rax, ray, rbx, rby, ima, iia, imb, iib, cx, cy);
        vax = b.Vx - b.Omega * ray; vay = b.Vy + b.Omega * rax;
        if (other != null) { vbx = other.Vx - other.Omega * rby; vby = other.Vy + other.Omega * rbx; }
        vrx = vax - vbx; vry = vay - vby;
        double tx = -ny, ty = nx;
        double vt = vrx * tx + vry * ty;
        double rat = rax * ty - ray * tx, rbt = rbx * ty - rby * tx;
        double kt = ima + imb + rat * rat * iia + rbt * rbt * iib;
        double jt = kt > 0 ? Math.Clamp(-vt / kt, -mu * jn, mu * jn) : 0;
        if (jt != 0) ApplyBodyImpulse(b, other, jt * tx, jt * ty, rax, ray, rbx, rby, ima, iia, imb, iib, cx, cy);
        if (other != null) { other.Sleeping = false; other.QuietSteps = 0; }
        double keAfter = b.KineticEnergy + (other?.KineticEnergy ?? 0);
        double loss = Math.Max(0, keBefore - keAfter);
        // Heat goes to the touching cells of both sides.
        int kb = o.FirstStatic >= 0 && staticPartner ? o.FirstStaticBodyCell : Math.Max(0, o.FirstBodyCellForOther);
        b.E[kb] += 0.5 * loss;
        if (staticPartner) W.Energy[o.FirstStatic] += 0.5 * loss;
        else if (other != null) other.E[NearestCell(other, cx, cy)] += 0.5 * loss;
        return true;
    }

    /// <summary>First contact of an event: it is Running from now on; frames before this one are the approach.</summary>
    internal void MarkContact(SimEvent ev)
    {
        if (ev.Contacted) return;
        ev.Contacted = true;
        ev.State = EventState.Running;
        ev.ContactFrame = ev.Frames.Count;
    }

    private void ApplyBodyImpulse(Body b, Body? other, double jx, double jy, double rax, double ray, double rbx, double rby,
        double ima, double iia, double imb, double iib, double cx, double cy)
    {
        b.Vx += jx * ima; b.Vy += jy * ima; b.Omega += (rax * jy - ray * jx) * iia;
        if (other != null) { other.Vx -= jx * imb; other.Vy -= jy * imb; other.Omega -= (rbx * jy - rby * jx) * iib; }
        else { AnchorPx -= jx; AnchorPy -= jy; AnchorL -= cx * jy - cy * jx; }
    }

    private SimEvent NewContactEvent(Body b, string why)
    {
        // A slow-layer body hit something hard enough to need the event solver: a new event (brief: delayed failures
        // and loose-body impacts raise events).
        var spec = new ProjectileSpec { Name = $"impact of body {b.Id} ({b.Kind}, {b.Count} cells): {why}", Material = Mats[b.DominantMaterial()].Name, SpeedMs = b.Speed };
        var ev = NewEvent(spec);
        ev.State = EventState.Running;
        ev.Rung = RungForCellSize(b.CellSize);
        ev.FinestRung = ev.Rung;
        ev.ProjWidth = Math.Sqrt(b.Count) * b.CellSize;
        ev.Background = CaptureBackground();
        RecordFrame(ev, Time);
        TrimBackgrounds();
        return ev;
    }

    internal int RungForCellSize(double s) => Math.Clamp((int)Math.Round(Math.Log2(W.Cell / s)), 0, Cfg.MaxRung);

    internal static int NearestCell(Body b, double x, double y)
    {
        double c = Math.Cos(b.Angle), s = Math.Sin(b.Angle);
        int best = 0; double bd = double.MaxValue;
        for (int k = 0; k < b.Count; k++)
        {
            double wx = b.X + c * b.Lx[k] - s * b.Ly[k] - x, wy = b.Y + s * b.Lx[k] + c * b.Ly[k] - y;
            double d = wx * wx + wy * wy;
            if (d < bd) { bd = d; best = k; }
        }
        return best;
    }

    /// <summary>Unit normal pointing from the partner (static matter or another body) towards the body, at a contact point.</summary>
    private (double, double) ContactNormal(double cx, double cy, Body self, Body? other)
    {
        if (!W.CellAt(cx, cy, out int x0, out int y0)) return (0, 0);
        double sx = 0, sy = 0;
        int r = 3;
        // Cells whose centres lie within 2.5 cells of the contact point (a disc centred on the point itself, so a
        // contact on a cell edge or corner does not tilt the normal of a flat face).
        double r2 = 2.5 * W.Cell * 2.5 * W.Cell;
        for (int y = y0 - r; y <= y0 + r; y++)
            for (int x = x0 - r; x <= x0 + r; x++)
            {
                if (!W.InGrid(x, y)) continue;
                int g = W.Idx(x, y);
                bool occ = other == null ? W.Kind[g] != CellKind.Empty : W.BodyAt[g] == other.Id;
                if (!occ) continue;
                var (wx, wy) = W.Centre(x, y);
                if ((wx - cx) * (wx - cx) + (wy - cy) * (wy - cy) > r2) continue;
                sx += wx - cx; sy += wy - cy;
            }
        double l = Math.Sqrt(sx * sx + sy * sy);
        if (l < 1e-9 * W.Cell) return (0, 0);
        return (-sx / l, -sy / l);
    }

    /// <summary>A resting unanchored solid cluster (bonded group not connected to anchored structure) becomes a body.</summary>
    private Body? FreeStaticClusterToBody(int start)
    {
        var cells = new List<int>();
        var seen = new HashSet<int> { start };
        var stack = new Stack<int>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            int c = stack.Pop();
            if ((W.Flags[c] & CellFlags.Anchored) != 0) return null;
            cells.Add(c);
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                if ((W.Bonds[c] & (1 << d)) == 0) continue;
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (W.Kind[j] == CellKind.Solid && seen.Add(j)) stack.Push(j);
            }
            if (cells.Count > 20000) return null;
        }
        var b = BodyFromCells(cells, BodyKind.Fragment);
        foreach (int c in cells) W.ClearCell(c);
        AddBody(b);
        return b;
    }

    internal SimEvent? FindEvent(int id)
    {
        if (id <= 0) return null;
        foreach (var e in Events) if (e.Id == id) return e;
        return null;
    }

    /// <summary>Fold event 'from' into 'into' (their regions touched).</summary>
    internal void MergeEvents(SimEvent into, SimEvent from)
    {
        if (into == from || !from.Active) return;
        foreach (var b in from.Owned) { b.EventId = into.Id; into.Owned.Add(b); }
        from.Owned.Clear();
        foreach (int t in from.Tiles) { W.TileOwner[t] = into.Id; into.Tiles.Add(t); }
        from.Tiles.Clear();
        for (int i = 0; i < P.Count; i++) if (P.Ev[i] == from.Id) P.Ev[i] = into.Id;
        if (_corridors.TryGetValue(from.Id, out var cs))
        {
            if (!_corridors.TryGetValue(into.Id, out var ci)) _corridors[into.Id] = ci = new List<Corridor>();
            ci.AddRange(cs);
        }
        into.Contacted |= from.Contacted;
        into.FinestRung = Math.Max(into.FinestRung, from.FinestRung);
        from.State = EventState.MergedInto;
        from.MergedInto = into.Id;
        from.TEnd = Time;
        RecordFrame(from, Math.Max(from.Clock, Time));
    }

    // ------------------------------------------------------------------ settling

    private void UpdateEventStates()
    {
        foreach (var ev in Events)
        {
            if (!ev.Active) continue;
            int np = ParticleCountOf(ev.Id);
            if (ev.Contacted)
            {
                // Once the event's own particle work is done, its bodies (the projectile, fragments) belong to the slow
                // layer, which moves them with the same rigid-body rules; a later hard hit raises a new event.
                bool done = np == 0;
                for (int k = ev.Owned.Count - 1; k >= 0; k--)
                {
                    var b = ev.Owned[k];
                    if (done || b.MaxPointSpeed < Cfg.FastBodySpeedMs && !b.InContact)
                    {
                        b.EventId = 0; b.Clock = Time;
                        ev.Related.Add(b.Id);
                        ev.Owned.RemoveAt(k);
                    }
                }
            }
            bool sourceOn = SourceActive(ev);
            if (sourceOn) MaybeRecordSourceFrame(ev);
            if (np == 0 && ev.Owned.Count == 0 && !sourceOn)
            {
                ev.State = EventState.Settled;
                ev.TEnd = Time;
                RecordFrame(ev, Time);
            }
            else ev.State = ev.Contacted || sourceOn && ev.Spec is not ProjectileSpec ? EventState.Running : EventState.Pending;
        }
    }

    internal int ParticleCountOf(int evId)
    {
        int n = 0;
        for (int i = 0; i < P.Count; i++) if (P.Ev[i] == evId && (P.Flags[i] & PFlags.Dead) == 0) n++;
        return n;
    }

    internal bool AnyParticles()
    {
        for (int i = 0; i < P.Count; i++) if ((P.Flags[i] & PFlags.Dead) == 0) return true;
        return false;
    }

    /// <summary>An all-liquid slow-layer body touching static matter slower than LiquidRejoinSpeedMs becomes static liquid
    /// cells where it is (its kinetic energy becomes heat, its momentum goes to the structure). Returns true if it did.</summary>
    private bool LiquidBodyRejoins(Body b)
    {
        if (b.Count == 0 || b.MaxPointSpeed > Cfg.LiquidRejoinSpeedMs) return false;
        for (int k = 0; k < b.Count; k++) if (b.CKind[k] != CellKind.Liquid) return false;
        double ke = b.KineticEnergy, m = b.Mass;
        double c = Math.Cos(b.Angle), s = Math.Sin(b.Angle);
        // the body's momentum and angular momentum go to the anchor (as for a particle that settles)
        AnchorPx += m * b.Vx; AnchorPy += m * b.Vy; AnchorL += m * (b.X * b.Vy - b.Y * b.Vx) + b.Inertia * b.Omega;
        for (int k = 0; k < b.Count; k++)
        {
            double wx = b.X + b.Lx[k] * c - b.Ly[k] * s, wy = b.Y + b.Lx[k] * s + b.Ly[k] * c;
            double mk = b.M[k], ek = b.E[k] + (m > 0 ? ke * mk / m : 0);
            if (!W.CellAt(wx, wy, out int x, out int y)) { BookOutflow(mk, ek + (HasGravity ? mk * PotentialAt(wx, wy) : 0), 0, 0, wx, wy); continue; }
            int mat = b.Mat[k];
            double cap = 1.3 * Mats[mat].LiquidDensity * W.CellVolume;
            int target = -1;
            for (int r = 0; r <= 4 && target < 0; r++)
                for (int dy = -r; dy <= r && target < 0; dy++)
                    for (int dx = -r; dx <= r && target < 0; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        int nx = x + dx, ny = y + dy;
                        if (!W.InGrid(nx, ny)) continue;
                        int j = W.Idx(nx, ny);
                        if (W.TileOwner[W.TileOf(nx, ny)] != 0 || W.BodyAt[j] != 0) continue;
                        if (W.Kind[j] == CellKind.Empty) target = j;
                        else if (W.Mat[j] == mat && W.Kind[j] == CellKind.Liquid && W.Mass[j] + mk <= cap) target = j;
                    }
            if (target < 0) target = W.Idx(x, y);
            if (W.Kind[target] == CellKind.Empty)
            {
                W.Mat[target] = (short)mat; W.Kind[target] = CellKind.Liquid; W.Comp[target] = b.Comp[k];
                W.Mass[target] = 0; W.Energy[target] = 0; W.Damage[target] = 0; W.PeakT[target] = 0;
                W.BondScale[target] = 1; W.Flags[target] = CellFlags.None; W.Vx[target] = 0; W.Vy[target] = 0;
                if (Gas.Total[target] > 0) DisplaceGas(target);
            }
            W.Mass[target] += mk;
            W.Energy[target] += ek;
            W.PeakT[target] = Math.Max(W.PeakT[target], b.PeakT[k]);
            if (HasGravity)
            {
                var (ccx, ccy) = W.Centre(target % W.W, target / W.W);
                W.Energy[target] += mk * (PotentialAt(wx, wy) - PotentialAt(ccx, ccy));
            }
            WakeGas(target);
        }
        LiquidRejoins++;
        RemoveBody(b);
        return true;
    }

    /// <summary>Liquid bodies that rejoined the static matter (diagnostic).</summary>
    public int LiquidRejoins;
}
