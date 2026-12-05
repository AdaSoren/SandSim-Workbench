using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>A laser source (§4): heat along a ray, mostly at the first surface.</summary>
public sealed class LaserSource
{
    public double OriginX { get; init; }
    public double OriginY { get; init; }
    /// <summary>Unit beam direction (world, +y up).</summary>
    public double DirX { get; init; }
    public double DirY { get; init; }
    public double PowerW { get; init; }
    public double BeamWidthM { get; init; }
    public double StartS { get; init; }
    /// <summary>Pulse length, s (+inf = continuous).</summary>
    public double DurationS { get; init; }
    /// <summary>Fraction absorbed at the first surface; null = the material's emissivity (Kirchhoff).</summary>
    public double? Absorptivity { get; init; }
    public double RangeM { get; init; } = double.PositiveInfinity;

    public double AbsorbedJ { get; set; }
    public int CellsMelted { get; set; }
    public int CellsVaporised { get; set; }
    public double VaporisedKg { get; set; }
    /// <summary>Recoil impulse delivered by vapour leaving into vacuum, N·s (along the beam).</summary>
    public double RecoilNs { get; set; }
    /// <summary>Kinetic energy that recoil gave the struck bodies (taken from the vapour), J.</summary>
    public double RecoilKineticJ { get; set; }
    public bool Finished(double t) => t >= StartS + DurationS;
}

public enum ProjectileState { Flying, Contact, Landed }

/// <summary>A projectile participant (§4): a rigid body that deposits momentum where it meets the world.</summary>
public sealed class ProjectileSource
{
    public string Name { get; init; } = "projectile";
    public int Material { get; init; }
    /// <summary>Cell-centre offsets from the reference point, m (grid-aligned).</summary>
    public List<(double X, double Y)> Offsets { get; } = new();
    public double MassKg { get; init; }
    public double TemperatureK { get; set; }
    /// <summary>Reference point (world, m) and velocity (m/s).</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double Vx { get; set; }
    public double Vy { get; set; }
    public ProjectileState State { get; set; } = ProjectileState.Flying;

    // Contact.
    internal FractureSolver? Contact;
    /// <summary>The lattice it is in contact with, if any (diagnostics).</summary>
    public FractureSolver? ContactLattice => Contact;
    internal double ContactX, ContactY, DirX, DirY, Speed0;
    internal FractureSolver? IgnoreLattice;
    public int Contacts { get; set; }
    public double ImpactSpeedMs { get; set; }
    /// <summary>Speed along the original direction when it left contact (negative = rebound).</summary>
    public double ExitSpeedMs { get; set; } = double.NaN;
    public bool Perforated { get; set; }
    public double PeakForceN { get; set; }
    public RigidBody? Body { get; set; }
    public string Outcome { get; set; } = "";

    public double Speed => Math.Sqrt(Vx * Vx + Vy * Vy);
    /// <summary>Radius of a projectile smaller than a cell (6b: it meets a sub-cell lattice), else 0.</summary>
    public double SubCellRadiusM { get; init; }
    /// <summary>Sub-cell lattice division used at its impact (1 = ordinary cells).</summary>
    public int SubDivision { get; set; } = 1;
}

/// <summary>
/// A piece below the grid's resolution that came to rest in the scene (a sub-cell projectile,
/// 6b). It is kept as mass, heat and position (counted by the audit), not simulated further.
/// </summary>
public sealed record LooseParticle(int Material, double MassKg, double TemperatureK, double X, double Y, int EventId);

public sealed partial class EventSolver
{
    /// <summary>Largest event step while a laser is on, s.</summary>
    public double LaserMaxDtS { get; set; } = 1e-3;
    /// <summary>Courant number for projectile flight (cells per step).</summary>
    public double ProjectileCourant { get; set; } = 0.5;
    /// <summary>Radius of the target lattice built at a projectile impact, as a multiple of the projectile's extent (min 10 cm).</summary>
    public double ImpactLatticeScale { get; set; } = 8;
    /// <summary>Finest sub-cell division of a cell at a sub-cell impact (6b).</summary>
    public int MaxSubDivision { get; set; } = 64;
    /// <summary>Ambient pressure below which departing vapour counts as leaving into vacuum (recoil), Pa.</summary>
    public double RecoilVacuumPa { get; set; } = 100;

    private double SourceDtLimit()
    {
        double h = double.PositiveInfinity;
        foreach (var f in _sim.Frames)
        {
            if (f.Status != EventFrameStatus.Running) continue;
            foreach (var p in f.Projectiles)
                if (p.State == ProjectileState.Flying && p.Speed > 0)
                    h = Math.Min(h, ProjectileCourant * W.BaseCellSizeM / p.Speed);
            foreach (var l in f.Lasers)
                if (!l.Finished(W.SimTime)) h = Math.Min(h, LaserMaxDtS);
        }
        return h;
    }

    /// <summary>Mass and energy held by participants that are not in the grid (projectiles in flight).</summary>
    /// <summary>Sub-cell pieces at rest in the scene (6b).</summary>
    public List<LooseParticle> LooseParticles { get; } = new();

    public (double MassKg, double EnergyJ) ParticipantTotals()
    {
        double m = 0, e = 0;
        foreach (var lp in LooseParticles)
        {
            m += lp.MassKg;
            e += lp.MassKg * (W.Materials[lp.Material].SpecificHeatJKgK * lp.TemperatureK + W.Gravity.Potential(lp.X, lp.Y));
        }
        foreach (var f in _sim.Frames)
        {
            foreach (var p in f.Projectiles)
            {
                if (p.State == ProjectileState.Landed) continue;
                if (f.Status != EventFrameStatus.Running && p.State != ProjectileState.Flying) continue;
                m += p.MassKg;
                e += p.MassKg * W.Materials[p.Material].SpecificHeatJKgK * p.TemperatureK + p.MassKg * W.Gravity.Potential(p.X, p.Y);
                if (p.State == ProjectileState.Flying) e += 0.5 * p.MassKg * (p.Vx * p.Vx + p.Vy * p.Vy);
                // In contact its kinetic energy is part of the lattice's pending energy.
            }
        }
        return (m, e);
    }

    private EventFrame OpenFrame(string cause, IEnumerable<(double X, double Y)> points)
    {
        var frame = new EventFrame { Id = _sim.Frames.Count + 1, Cause = cause, RaisedAtS = W.SimTime, Status = EventFrameStatus.Running };
        frame.LastActivityS = W.SimTime;
        if (_refP.Length != W.WidthCells * W.HeightCells) _refP = new float[W.WidthCells * W.HeightCells];
        foreach (var (x, y) in points)
        {
            var (cx, cy) = W.WorldToCell(x, y);
            if (!W.InBounds(cx, cy)) continue;
            Claim(frame, W.ChunkIndexOf(cx, cy));
        }
        frame.Growth.Add((W.SimTime, frame.Chunks.Count));
        _sim.Frames.Add(frame);
        _sim.RaiseFrameEvent(frame);
        return frame;
    }

    private void ClaimAt(EventFrame f, double x, double y)
    {
        var (cx, cy) = W.WorldToCell(x, y);
        if (!W.InBounds(cx, cy)) return;
        int c = W.ChunkIndexOf(cx, cy);
        if (f.Chunks.Contains(c)) return;
        Claim(f, c);
        f.Growth.Add((W.SimTime, f.Chunks.Count));
    }

    // ================================================================ laser

    /// <summary>Open a frame for a laser beam.</summary>
    public EventFrame FireLaser(double ox, double oy, double directionDeg, double powerW, double beamWidthM, double durationS, double? absorptivity = null, double rangeM = double.PositiveInfinity)
    {
        var first = BeforeLaunch(out bool replayable);
        var f = FireLaserCore(ox, oy, directionDeg, powerW, beamWidthM, durationS, absorptivity, rangeM);
        AfterLaunch(f, first, replayable, "laser", $"{powerW:G3} W for {durationS:G3} s from ({ox:F2}, {oy:F2}) m at {directionDeg:F0} deg",
            e => e.FireLaser(ox, oy, directionDeg, powerW, beamWidthM, durationS, absorptivity, rangeM));
        return f;
    }

    private EventFrame FireLaserCore(double ox, double oy, double directionDeg, double powerW, double beamWidthM, double durationS, double? absorptivity, double rangeM)
    {
        double a = directionDeg * Math.PI / 180;
        var l = new LaserSource
        {
            OriginX = ox, OriginY = oy, DirX = Math.Cos(a), DirY = Math.Sin(a), PowerW = powerW,
            BeamWidthM = Math.Max(beamWidthM, W.BaseCellSizeM), StartS = W.SimTime, DurationS = durationS,
            Absorptivity = absorptivity, RangeM = rangeM,
        };
        var pts = new List<(double, double)> { (ox, oy) };
        foreach (var (x, y, _) in Rays(l)) pts.Add(W.CellCentre(x, y));
        var f = OpenFrame("laser", pts);
        f.Lasers.Add(l);
        MergeTouching(W.SimTime);
        PublishOwnership();
        return f;
    }

    /// <summary>First non-empty cell along each of the beam's parallel rays (cell, ray share of the power).</summary>
    private IEnumerable<(int X, int Y, double Share)> Rays(LaserSource l)
    {
        double dx = W.BaseCellSizeM;
        int n = Math.Max(1, (int)Math.Round(l.BeamWidthM / dx));
        double px = -l.DirY, py = l.DirX;
        double range = Math.Min(l.RangeM, Math.Sqrt(Math.Pow(W.WidthCells * dx, 2) + Math.Pow(W.HeightCells * dx, 2)) + 1);
        var seen = new HashSet<(int, int)>();
        for (int i = 0; i < n; i++)
        {
            double off = (i + 0.5 - 0.5 * n) * (l.BeamWidthM / n);
            double sx = l.OriginX + px * off, sy = l.OriginY + py * off;
            for (double t = 0; t <= range; t += 0.25 * dx)
            {
                var (cx, cy) = W.WorldToCell(sx + l.DirX * t, sy + l.DirY * t);
                if (!W.InBounds(cx, cy))
                {
                    if (t > 0 && seen.Count == 0 && !InGridAt(sx, sy)) continue; // origin outside the scene: keep marching in
                    if (InGridAt(sx + l.DirX * (t - 0.25 * dx), sy + l.DirY * (t - 0.25 * dx))) break;
                    continue;
                }
                if (W.MaterialAt(cx, cy) == 0) continue;
                seen.Add((cx, cy));
                yield return (cx, cy, 1.0 / n);
                break;
            }
        }
    }

    private bool InGridAt(double x, double y)
    {
        var (cx, cy) = W.WorldToCell(x, y);
        return W.InBounds(cx, cy);
    }

    private void Fire(EventFrame f, LaserSource l, double now, double h)
    {
        double a0 = Math.Max(now, l.StartS), a1 = Math.Min(now + h, l.StartS + l.DurationS);
        if (a1 <= a0) return;
        double on = a1 - a0;
        var hits = new List<(int X, int Y)>();
        foreach (var (x, y, share) in Rays(l))
        {
            int i = W.Index(x, y);
            ref Cell c = ref W.Cells[i];
            ref readonly Material m = ref W.Materials[c.Material];
            double absorb = Math.Clamp(l.Absorptivity ?? m.Emissivity, 0, 1);
            double e = l.PowerW * share * on * absorb;
            if (e <= 0) continue;
            // The absorbed part enters the world (booked as injected); the reflected part never does.
            if (c.BodyId != 0) { if (!_sim.Bodies.AddHeatAtGrid(i, e)) continue; }
            else c.TemperatureK += e / (W.CellMass(c.Material) * m.SpecificHeatJKgK);
            W.InjectedEnergyJ += e;
            l.AbsorbedJ += e;
            hits.Add((x, y));
            ClaimAt(f, W.CellCentre(x, y).X, W.CellCentre(x, y).Y);
        }
        PhaseChanges(f, l, hits);
    }

    /// <summary>
    /// Melting breaks a cell's bonds (it can no longer hold the structure: a cut). Past boiling
    /// plus both latent heats, the cell vaporises: it becomes empty and its mass and energy go
    /// into the coarse field as the material's vapour species. Into vacuum the departing vapour
    /// pushes the struck body (recoil), paid from the vapour's energy.
    /// </summary>
    private void PhaseChanges(EventFrame f, LaserSource l, List<(int X, int Y)> hits)
    {
        var vapour = new List<(int X, int Y, int Material, double Mass, double EnergyJ, RigidBody? Body, double Wx, double Wy)>();
        var bodyCells = new Dictionary<RigidBody, List<int>>();
        foreach (var (x, y) in hits)
        {
            int i = W.Index(x, y);
            ref Cell c = ref W.Cells[i];
            if (c.Material == 0) continue;
            ref readonly Material m = ref W.Materials[c.Material];
            double T = c.BodyId != 0 ? BodyTemperature(i) : c.TemperatureK;
            if (T >= m.MeltK && c.BodyId == 0 && (c.Flags & CellFlags.Structural) != 0 && W.CountBondsAt(x, y) > 0)
            {
                W.ClearBondsAt(x, y);
                c.Damage = 1;
                l.CellsMelted++;
                f.LastActivityS = W.SimTime;
            }
            double vapT = m.BoilK + (m.LatentFusionJKg + m.LatentVaporJKg) / m.SpecificHeatJKgK;
            if (T < vapT) continue;
            double mass = W.CellMass(c.Material);
            var (wx, wy) = W.CellCentre(x, y);
            if (c.BodyId != 0)
            {
                var b = _sim.Bodies.BodyAtGrid(i, out int k);
                if (b == null) continue;
                if (!bodyCells.TryGetValue(b, out var list)) bodyCells[b] = list = new List<int>();
                if (list.Contains(k)) continue;
                list.Add(k);
                vapour.Add((x, y, c.Material, mass, mass * m.SpecificHeatJKgK * T, b, wx, wy));
            }
            else
            {
                double e = W.CellEnergy(x, y, c, mass);
                vapour.Add((x, y, c.Material, mass, e, null, wx, wy));
                W.SetCell(x, y, 0);
            }
        }
        if (vapour.Count == 0) return;
        // Body cells leave their bodies (rebuilt); the kinetic / potential energy they carried goes with the vapour.
        var extra = new Dictionary<RigidBody, double>();
        foreach (var (b, ks) in bodyCells) extra[b] = _sim.Bodies.RemoveCells(b, ks);
        Gas.EnsureTopology();
        f.LastActivityS = W.SimTime;
        foreach (var v in vapour)
        {
            double e = v.EnergyJ;
            if (v.Body != null && extra.TryGetValue(v.Body, out double ex))
            {
                // Share the removed cells' mechanical energy by count.
                e += ex / bodyCells[v.Body].Count;
            }
            int node = Gas.NodeAt(v.X, v.Y);
            if (node < 0)
            {
                // No gas node at the vacated cell (e.g. a body moved over it): use the nearest empty cell's node.
                node = NearestNode(v.X, v.Y);
                if (node < 0) throw new InvalidOperationException("Vaporised cell has no gas node to go to.");
            }
            int sp = W.Materials[v.Material].VaporSpecies;
            double ambient = Gas.NodePressure(node);
            double u = e - v.Mass * Gas.NodePotential(node);
            if (u <= 0) throw new InvalidOperationException("Vapour would have no internal energy.");
            Gas.AddToNode(node, sp, v.Mass, u);
            l.CellsVaporised++;
            l.VaporisedKg += v.Mass;
            // Recoil: into vacuum the vapour leaves at about its sound speed, pushing the surface along the beam.
            if (ambient < RecoilVacuumPa && v.Body != null && _sim.Bodies.Find(v.Body.Id) != null)
            {
                var spc = W.Materials.Species[sp];
                double tv = u / (v.Mass * spc.CvJKgK);
                double ve = Math.Sqrt(GasField.Gamma * spc.SpecificR * tv);
                double j = v.Mass * ve;
                double de = _sim.Bodies.ApplyImpulseAt(v.Body, v.Wx, v.Wy, j * l.DirX, j * l.DirY);
                // The body's kinetic energy is paid from the vapour (never created).
                if (de > 0.5 * Gas.NodeEnergy(node))
                    throw new InvalidOperationException("Recoil would take more energy than the vapour holds.");
                if (de > 0) Gas.RemoveEnergy(node, de); else Gas.AddHeat(node, -de);
                l.RecoilNs += j;
                l.RecoilKineticJ += de;
            }
        }
    }

    private int NearestNode(int x, int y)
    {
        for (int r = 1; r < 8; r++)
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                {
                    int n = Gas.NodeAt(x + dx, y + dy);
                    if (n >= 0) return n;
                }
        return -1;
    }

    private double BodyTemperature(int gridIndex)
    {
        var b = _sim.Bodies.BodyAtGrid(gridIndex, out int k);
        return b == null ? W.Cells[gridIndex].TemperatureK : b.Cells[k].TemperatureK;
    }

    // ================================================================ projectile

    /// <summary>
    /// Launch a projectile: cells of the given outline (local metres, +x along travel) at a start
    /// point, moving at a speed. Its mass and energy are booked as injected. Returns the frame,
    /// or null with a reason if the projectile is smaller than a cell.
    /// </summary>
    public EventFrame? LaunchProjectile(IReadOnlyList<(double X, double Y)> worldOutline, double startX, double startY,
        double vx, double vy, string material, out string? error, string name = "projectile")
    {
        var first = BeforeLaunch(out bool replayable);
        var outline = new List<(double X, double Y)>(worldOutline);
        var f = LaunchProjectileCore(outline, startX, startY, vx, vy, material, out error, name);
        AfterLaunch(f, first, replayable, "projectile", $"{material} {name} from ({startX:F2}, {startY:F2}) m at ({vx:F0}, {vy:F0}) m/s",
            e => e.LaunchProjectile(outline, startX, startY, vx, vy, material, out _, name));
        return f;
    }

    private EventFrame? LaunchProjectileCore(IReadOnlyList<(double X, double Y)> worldOutline, double startX, double startY,
        double vx, double vy, string material, out string? error, string name)
    {
        error = null;
        int mat = W.Materials.IdOf(material);
        if (mat <= 0 || W.Materials[mat].IsEmpty) { error = $"Unknown projectile material '{material}'."; return null; }
        var p = new ProjectileSource { Name = name, Material = mat, X = startX, Y = startY, Vx = vx, Vy = vy, TemperatureK = W.AmbientK };
        // Rasterise on the grid: cell centres inside the outline, as offsets from the start point.
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in worldOutline) { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
        double dx = W.BaseCellSizeM;
        var (sx, sy) = W.WorldToCell(startX, startY);
        var (scx, scy) = W.CellCentre(sx, sy);
        for (double y = Math.Floor(minY / dx) * dx + 0.5 * dx; y <= maxY; y += dx)
            for (double x = Math.Floor(minX / dx) * dx + 0.5 * dx; x <= maxX; x += dx)
                if (Harness.EventGeometry.PointInPolygon(worldOutline, x, y))
                    p.Offsets.Add((Math.Round((x - scx) / dx) * dx, Math.Round((y - scy) / dx) * dx));
        double area = Math.Abs(PolygonArea(worldOutline));
        if (p.Offsets.Count < 2 || area < 2 * dx * dx)
        {
            // 6b: smaller than about two cells across. It flies as a point of its true mass and,
            // where it hits, meets a sub-cell lattice fine enough to be ~3 nodes across it.
            if (!(area > 0)) { error = "The projectile outline has no area."; return null; }
            double rad = Math.Sqrt(area / Math.PI);
            double mSub = area * W.SlabDepthM * W.Materials[mat].DensityKgM3;
            var ps = new ProjectileSource { Name = name, Material = mat, X = startX, Y = startY, Vx = vx, Vy = vy, TemperatureK = W.AmbientK, MassKg = mSub, SubCellRadiusM = rad }
                .WithOffsets(new List<(double X, double Y)> { (0, 0) });
            if (Overlaps(ps, ps.X, ps.Y, null)) { error = "The projectile starts inside something; start it further back."; return null; }
            var refinedSub = RefineAlongPath(ps);
            W.InjectedMassKg += mSub;
            W.InjectedEnergyJ += mSub * W.Materials[mat].SpecificHeatJKgK * ps.TemperatureK + 0.5 * mSub * (vx * vx + vy * vy) + mSub * W.Gravity.Potential(ps.X, ps.Y);
            var fs = OpenFrame("projectile", new[] { (ps.X, ps.Y) });
            foreach (var (c, r) in refinedSub) fs.Refined[c] = r;
            fs.Projectiles.Add(ps);
            MergeTouching(W.SimTime);
            PublishOwnership();
            return fs;
        }
        // Reference point snapped to the cell centre so the offsets stay grid-aligned.
        p.X = scx; p.Y = scy;
        double mass = p.Offsets.Count * W.CellMass(mat);
        p = new ProjectileSource { Name = name, Material = mat, X = scx, Y = scy, Vx = vx, Vy = vy, TemperatureK = W.AmbientK, MassKg = mass }
            .WithOffsets(p.Offsets);
        if (Overlaps(p, p.X, p.Y, null)) { error = "The projectile starts inside something; start it further back."; return null; }
        // 6b: refine every coarse chunk along the path and around the hit to the base rung, so the
        // projectile meets cells no larger than itself; the rest of the scene stays coarse.
        var refined = RefineAlongPath(p);
        // An incoming body is an external input: its mass and all of its energy are booked.
        W.InjectedMassKg += mass;
        W.InjectedEnergyJ += mass * W.Materials[mat].SpecificHeatJKgK * p.TemperatureK + 0.5 * mass * (vx * vx + vy * vy) + mass * W.Gravity.Potential(p.X, p.Y);
        var f = OpenFrame("projectile", new[] { (p.X, p.Y) });
        foreach (var (c, r) in refined) f.Refined[c] = r;
        f.Projectiles.Add(p);
        MergeTouching(W.SimTime);
        PublishOwnership();
        return f;
    }

    /// <summary>
    /// Chunks along a projectile's straight path (until it first meets something or leaves the
    /// scene), within its half-width plus a cell, and within the impact-lattice radius of the
    /// first hit, refined to rung 1. Returns chunk → previous rung.
    /// </summary>
    private Dictionary<int, int> RefineAlongPath(ProjectileSource p)
    {
        var res = new Dictionary<int, int>();
        double speed = p.Speed;
        if (!(speed > 0)) return res;
        double dirX = p.Vx / speed, dirY = p.Vy / speed;
        double dx = W.BaseCellSizeM;
        double ext = 0;
        foreach (var (ox, oy) in p.Offsets) ext = Math.Max(ext, Math.Sqrt(ox * ox + oy * oy) + dx);
        double half = ext + dx;
        double latR = Math.Max(0.1, ImpactLatticeScale * ext) + dx;
        var chunks = new HashSet<int>();
        void Cover(double x, double y, double radius)
        {
            var (ax, ay) = W.WorldToCell(x - radius, y + radius);
            var (bx, by) = W.WorldToCell(x + radius, y - radius);
            int cx0 = Math.Max(0, ax) >> World.ChunkShift, cx1 = Math.Min(W.WidthCells - 1, bx) >> World.ChunkShift;
            int cy0 = Math.Max(0, ay) >> World.ChunkShift, cy1 = Math.Min(W.HeightCells - 1, by) >> World.ChunkShift;
            if (bx < 0 || by < 0 || ax >= W.WidthCells || ay >= W.HeightCells) return;
            for (int cy = cy0; cy <= cy1; cy++)
                for (int cx = cx0; cx <= cx1; cx++) chunks.Add(cy * W.ChunksX + cx);
        }
        double len = Math.Sqrt(Math.Pow(W.WidthCells * dx, 2) + Math.Pow(W.HeightCells * dx, 2));
        double step = 0.5 * dx;
        bool entered = false;
        for (double t = 0; t <= 2 * len; t += step)
        {
            double x = p.X + dirX * t, y = p.Y + dirY * t;
            bool inside = InGridAt(x, y);
            if (!inside) { if (entered) break; else continue; }
            entered = true;
            Cover(x, y, half);
            if (Overlaps(p, x, y, null)) { Cover(x, y, latR); break; }
        }
        foreach (int c in chunks)
        {
            int r = W.Chunks[c].Rung;
            if (r == 1) continue;
            var rr = Resampling.Refine(W, c, 1);
            if (rr.Done) res[c] = r;
        }
        if (res.Count > 0) { Gas.EnsureTopology(); _sim.CheckAudit("refine along path"); }
        return res;
    }

    private static double PolygonArea(IReadOnlyList<(double X, double Y)> pts)
    {
        double a = 0;
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++) a += pts[j].X * pts[i].Y - pts[i].X * pts[j].Y;
        return 0.5 * a;
    }

    /// <summary>True if any projectile cell at reference (x, y) lands on an occupied grid cell (ignoring one lattice's cells).</summary>
    private bool Overlaps(ProjectileSource p, double x, double y, FractureSolver? ignore, List<(int X, int Y)>? hits = null)
    {
        bool any = false;
        foreach (var (ox, oy) in p.Offsets)
        {
            var (cx, cy) = W.WorldToCell(x + ox, y + oy);
            if (!W.InBounds(cx, cy) || W.MaterialAt(cx, cy) == 0) continue;
            if (ignore != null && ignore.Contains(cx, cy)) continue;
            any = true;
            if (hits == null) return true;
            if (!hits.Contains((cx, cy))) hits.Add((cx, cy));
        }
        return any;
    }

    private void Fly(EventFrame f, ProjectileSource p, double h, double tEnd)
    {
        if (p.State != ProjectileState.Flying) return;
        if (!(p.Speed > 0)) return; // at rest (embedded): nothing to fly
        double e0 = 0.5 * (p.Vx * p.Vx + p.Vy * p.Vy) + W.Gravity.Potential(p.X, p.Y);
        var (ax, ay) = W.Gravity.Acceleration(p.X, p.Y);
        double nvx = p.Vx + ax * h, nvy = p.Vy + ay * h;
        double tx = p.X + 0.5 * (p.Vx + nvx) * h, ty = p.Y + 0.5 * (p.Vy + nvy) * h;
        // March in sub-steps of at most half a cell to find the first contact.
        double dist = Math.Sqrt((tx - p.X) * (tx - p.X) + (ty - p.Y) * (ty - p.Y));
        int n = Math.Max(1, (int)Math.Ceiling(dist / (0.5 * W.BaseCellSizeM)));
        double px = p.X, py = p.Y;
        for (int k = 1; k <= n; k++)
        {
            double qx = p.X + (tx - p.X) * k / n, qy = p.Y + (ty - p.Y) * k / n;
            var hits = new List<(int X, int Y)>();
            if (Overlaps(p, qx, qy, p.IgnoreLattice, hits))
            {
                p.X = px; p.Y = py;
                p.Vx = nvx; p.Vy = nvy;
                KeepEnergy(p, e0);
                StartContact(f, p, hits, tEnd);
                return;
            }
            px = qx; py = qy;
            if (!InGridAt(qx, qy)) break;
        }
        p.X = tx; p.Y = ty; p.Vx = nvx; p.Vy = nvy;
        KeepEnergy(p, e0);
        ClaimAt(f, p.X, p.Y);
    }

    /// <summary>Ballistic flight conserves kinetic + potential energy exactly: rescale the speed to the start value.</summary>
    private void KeepEnergy(ProjectileSource p, double e0)
    {
        double ke = e0 - W.Gravity.Potential(p.X, p.Y);
        double v2 = p.Vx * p.Vx + p.Vy * p.Vy;
        if (v2 <= 0 || ke <= 0) return;
        double k = Math.Sqrt(2 * ke / v2);
        p.Vx *= k; p.Vy *= k;
    }

    private void StartContact(EventFrame f, ProjectileSource p, List<(int X, int Y)> hits, double t)
    {
        double speed = p.Speed;
        double dirX = p.Vx / speed, dirY = p.Vy / speed;
        p.Contacts++;
        p.ImpactSpeedMs = speed;
        p.ContactX = p.X; p.ContactY = p.Y; p.DirX = dirX; p.DirY = dirY; p.Speed0 = speed;
        f.LastActivityS = t;
        ClaimAt(f, p.X, p.Y);
        // Target lattice: structural cells around the contact (edge held by the rest of the structure).
        double ext = 0;
        foreach (var (ox, oy) in p.Offsets) ext = Math.Max(ext, Math.Sqrt(ox * ox + oy * oy) + W.BaseCellSizeM);
        double r = Math.Max(0.1, ImpactLatticeScale * ext);
        var (hx, hy) = W.CellCentre(hits[0].X, hits[0].Y);
        var cells = new List<(int, int)>();
        var (x0, y0) = W.WorldToCell(hx - r, hy + r);
        var (x1, y1) = W.WorldToCell(hx + r, hy - r);
        for (int y = Math.Max(0, y0); y <= Math.Min(W.HeightCells - 1, y1); y++)
            for (int x = Math.Max(0, x0); x <= Math.Min(W.WidthCells - 1, x1); x++)
            {
                ref Cell c = ref W.CellAt(x, y);
                if (W.RungAt(x, y) != 1) continue; // lattices are built on base cells (refined around the path at launch)
                if ((c.Flags & CellFlags.Structural) == 0 || c.BodyId != 0 || InAnyLattice(x, y)) continue;
                var (wx, wy) = W.CellCentre(x, y);
                if ((wx - hx) * (wx - hx) + (wy - hy) * (wy - hy) > r * r) continue;
                cells.Add((x, y));
            }
        var contact = hits.FindAll(c => (W.CellAt(c.X, c.Y).Flags & CellFlags.Structural) != 0);
        if (cells.Count == 0 || contact.Count == 0)
        {
            // Not structure (powder, liquid, an existing body): a perfectly inelastic stop; the kinetic
            // energy becomes heat in the cells it hit (and in the projectile if there is nothing else).
            double ke = 0.5 * p.MassKg * speed * speed;
            var heat = hits.FindAll(c => W.CellAt(c.X, c.Y).BodyId == 0);
            if (heat.Count == 0) p.TemperatureK += ke / (p.MassKg * W.Materials[p.Material].SpecificHeatJKgK);
            foreach (var (x, y) in heat)
            {
                ref Cell c = ref W.CellAt(x, y);
                c.TemperatureK += ke / heat.Count / (W.CellMass(c.Material) * W.Materials[c.Material].SpecificHeatJKgK);
            }
            p.Vx = p.Vy = 0;
            p.ExitSpeedMs = 0;
            p.Outcome = "stopped (non-structural target)";
            return;
        }
        if (p.SubCellRadiusM > 0)
        {
            // 6b: refine below the cell. Node spacing so the projectile is ~3 nodes across.
            double dxw = W.BaseCellSizeM, rad = p.SubCellRadiusM;
            int sub = 1;
            while (dxw / sub > 2 * rad / 3 && sub < MaxSubDivision) sub *= 2;
            p.SubDivision = sub;
            double hsub = dxw / sub;
            // The patch covers the target's thickness (up to 4 cells) and ~8 radii around the hit.
            double depth = Math.Min(ThicknessAlong(p), 4 * dxw);
            double patch = Math.Max(Math.Max(ImpactLatticeScale * rad, 6 * hsub), 0.5 * depth + 2 * hsub);
            double fx = p.X + dirX * rad, fy = p.Y + dirY * rad;
            // Distance from the pellet's front to the target's face (contact is found per half cell).
            double toFace = 0;
            for (double tf = 0; tf < dxw; tf += 0.25 * hsub)
            {
                var (qx, qy) = W.WorldToCell(fx + dirX * tf, fy + dirY * tf);
                if (W.InBounds(qx, qy) && W.MaterialAt(qx, qy) != 0) { toFace = tf; break; }
            }
            double ahead = toFace + Math.Max(0.5 * patch - 2 * hsub, 0.5 * depth);
            var sl = new FractureSolver(W, fx + dirX * ahead, fy + dirY * ahead, patch, sub);
            if (sl.NodeCount > 0)
            {
                f.Lattices.Add(sl);
                sl.AttachIndenter(fx, fy, rad, p.MassKg, speed, dirX, dirY);
                p.Contact = sl;
                p.State = ProjectileState.Contact;
                p.Vx = p.Vy = 0;
                return;
            }
        }
        var lat = new FractureSolver(W, cells);
        f.Lattices.Add(lat);
        // Front face and half-width of the projectile across its direction.
        double front = 0, half = 0;
        foreach (var (ox, oy) in p.Offsets)
        {
            front = Math.Max(front, ox * dirX + oy * dirY);
            half = Math.Max(half, Math.Abs(ox * dirY - oy * dirX));
        }
        double dxc = W.BaseCellSizeM;
        front += 0.5 * dxc; half += 0.5 * dxc;
        lat.AttachIndenter(p.X + dirX * front, p.Y + dirY * front, half, p.MassKg, speed, dirX, dirY);
        p.Contact = lat;
        p.State = ProjectileState.Contact;
        p.Vx = p.Vy = 0; // its kinetic energy now lives in the lattice budget
    }

    /// <summary>After each event step: leave contact once the projectile has passed through, or bounced off, the target.</summary>
    private void CheckRelease(EventFrame f, ProjectileSource p, double t)
    {
        if (p.State != ProjectileState.Contact || p.Contact == null) return;
        p.PeakForceN = Math.Max(p.PeakForceN, p.Contact.IndenterPeakForceN);
        if (p.Contact.BrokenSoFar > 0) f.LastActivityS = t;
        double v = p.Contact.IndenterSpeed;
        double travelled = p.Contact.IndenterTravelM;
        bool through = v > 0 && travelled > ThicknessAlong(p) + 2 * W.BaseCellSizeM && p.Contact.IndenterForceN == 0;
        bool bounced = v < 0 && p.Contact.IndenterForceN == 0;
        if (p.SubCellRadiusM > 0 && !through && !bounced && Math.Abs(v) < 1e-3 * p.ImpactSpeedMs)
        {
            // Practically at rest inside the target: embedded where it is (its last motion becomes heat).
            var (rx, ry) = W.WorldToCell(p.ContactX + p.DirX * (travelled + p.SubCellRadiusM), p.ContactY + p.DirY * (travelled + p.SubCellRadiusM));
            if (!W.InBounds(rx, ry) || W.MaterialAt(rx, ry) == 0) (rx, ry) = W.WorldToCell(p.ContactX + p.DirX * travelled, p.ContactY + p.DirY * travelled);
            if (W.InBounds(rx, ry) && W.MaterialAt(rx, ry) != 0) { Release(f, p, embedAt: (rx, ry)); return; }
        }
        if (p.SubCellRadiusM > 0 && v > 0 && p.Contact.IndenterForceN == 0 && !through)
        {
            // Past the sub-cell patch but its front is still inside solid: it is embedded there.
            double fx = p.ContactX + p.DirX * (travelled + p.SubCellRadiusM), fy = p.ContactY + p.DirY * (travelled + p.SubCellRadiusM);
            var (cx, cy) = W.WorldToCell(fx, fy);
            if (W.InBounds(cx, cy) && W.MaterialAt(cx, cy) != 0 && !InsidePatch(p.Contact, fx, fy)) { Release(f, p, embedAt: (cx, cy)); return; }
        }
        if (through || bounced) Release(f, p);
    }

    /// <summary>Thickness of the target structure under the contact along the projectile's direction, m.</summary>
    private double ThicknessAlong(ProjectileSource p)
    {
        double dx = W.BaseCellSizeM, t = 0, run = 0;
        for (double s = 0; s < 2.0; s += 0.5 * dx)
        {
            var (cx, cy) = W.WorldToCell(p.ContactX + p.DirX * s, p.ContactY + p.DirY * s);
            if (!W.InBounds(cx, cy)) break;
            bool solid = W.MaterialAt(cx, cy) != 0;
            if (solid) { run += 0.5 * dx; t = Math.Max(t, run); }
            else if (t > 0) break;
        }
        return t;
    }

    /// <summary>Has the lattice a node at (or right next to) this world point?</summary>
    private bool InsidePatch(FractureSolver lat, double x, double y) => lat.HasNodeNear(x, y);

    private void Release(EventFrame f, ProjectileSource p, (int X, int Y)? embedAt = null)
    {
        var lat = p.Contact!;
        double v = lat.ReleaseIndenter();
        double travelled = lat.IndenterTravelLastM;
        if (lat.SubDivision > 1)
        {
            // A sub-cell lattice rings down into heat as soon as its projectile leaves: stepping
            // thousands of nodes at nanosecond steps until the frame settles would add nothing
            // the world can show (its cells only keep damage, bonds and heat).
            lat.Finish();
            lat.Done = true;
        }
        if (embedAt is (int ex, int ey))
        {
            // Stopped inside the material: its kinetic energy becomes heat in the cell it stopped in.
            ref Cell c = ref W.CellAt(ex, ey);
            c.TemperatureK += 0.5 * p.MassKg * v * v / (W.CellMass(c.Material, W.RungAt(ex, ey)) * W.Materials[c.Material].SpecificHeatJKgK);
            p.ExitSpeedMs = 0;
            p.State = ProjectileState.Flying;
            p.Contact = null;
            p.IgnoreLattice = lat;
            p.Vx = p.Vy = 0;
            p.X = p.ContactX + p.DirX * travelled; p.Y = p.ContactY + p.DirY * travelled;
            p.Outcome = $"embedded {travelled * 1000:F1} mm deep ({lat.SubBondsBroken} sub-cell springs broken at 1/{lat.SubDivision} cell)";
            return;
        }
        p.ExitSpeedMs = v;
        p.State = ProjectileState.Flying;
        p.Contact = null;
        p.IgnoreLattice = lat;
        p.Vx = v * p.DirX; p.Vy = v * p.DirY;
        // Through the whole thickness and still moving forward: perforated.
        if (v > 0 && travelled > ThicknessAlong(p))
        {
            p.Perforated = true;
            p.X = p.ContactX + p.DirX * travelled;
            p.Y = p.ContactY + p.DirY * travelled;
            p.Outcome = $"perforated: exit {v:F0} m/s";
            if (p.SubCellRadiusM > 0) SubCellHole(f, p, travelled);
        }
        else
        {
            p.X = p.ContactX; p.Y = p.ContactY;
            p.Outcome = lat.BrokenSoFar > 0 || lat.SubBondsBroken > 0
                ? $"pitted: {lat.BrokenSoFar} bonds broken" + (lat.SubDivision > 1 ? $" ({lat.SubBondsBroken} sub-cell springs at 1/{lat.SubDivision} cell)" : "") + $", exit {v:F0} m/s"
                : $"bounced: exit {v:F0} m/s";
        }
    }

    /// <summary>
    /// A sub-cell projectile went through a wall: the hole is smaller than a cell, so the wall
    /// keeps its cells and the hole becomes a vent (width = the projectile's, through the slab)
    /// between the gas on either side, from the higher pressure to the lower.
    /// </summary>
    private void SubCellHole(EventFrame f, ProjectileSource p, double travelled)
    {
        double dx = W.BaseCellSizeM;
        Gas.EnsureTopology();
        (int X, int Y, int Node) Side(double x, double y)
        {
            var (cx, cy) = W.WorldToCell(x, y);
            if (!W.InBounds(cx, cy) || W.MaterialAt(cx, cy) != 0) return (cx, cy, -2);
            return (cx, cy, Gas.NodeAt(cx, cy));
        }
        var a = Side(p.ContactX - p.DirX * dx, p.ContactY - p.DirY * dx);
        var b = Side(p.ContactX + p.DirX * (travelled + dx), p.ContactY + p.DirY * (travelled + dx));
        double area = 2 * p.SubCellRadiusM * W.SlabDepthM;
        double pa = a.Node >= 0 ? Gas.NodePressure(a.Node) : 0, pb = b.Node >= 0 ? Gas.NodePressure(b.Node) : 0;
        if (a.Node >= 0 && b.Node >= 0 && a.Node == b.Node) return;
        VentSource? vent = null;
        if (a.Node >= 0 && b.Node >= 0)
            vent = pa >= pb ? new VentSource { Name = $"hole-{f.Id}", X = a.X, Y = a.Y, ToOffScene = false, TargetX = b.X, TargetY = b.Y, AreaM2 = area }
                            : new VentSource { Name = $"hole-{f.Id}", X = b.X, Y = b.Y, ToOffScene = false, TargetX = a.X, TargetY = a.Y, AreaM2 = area };
        else if (a.Node >= 0 && !W.InBounds(b.X, b.Y) && W.Edge == EdgeMode.Open)
            vent = new VentSource { Name = $"hole-{f.Id}", X = a.X, Y = a.Y, ToOffScene = true, AreaM2 = area };
        else if (b.Node >= 0 && !W.InBounds(a.X, a.Y) && W.Edge == EdgeMode.Open)
            vent = new VentSource { Name = $"hole-{f.Id}", X = b.X, Y = b.Y, ToOffScene = true, AreaM2 = area };
        if (vent == null) return;
        Gas.Vents.Add(vent);
        f.HandedOffVents.Add(vent);
    }

    /// <summary>At settle: a projectile still flying becomes a rigid body in the grid (or coasts on as one).</summary>
    private void Land(EventFrame f, ProjectileSource p)
    {
        if (p.SubCellRadiusM > 0)
        {
            p.State = ProjectileState.Landed;
            var (cx, cy) = W.WorldToCell(p.X, p.Y);
            double keSub = 0.5 * p.MassKg * (p.Vx * p.Vx + p.Vy * p.Vy);
            if (!W.InBounds(cx, cy))
            {
                W.OffSceneMassKg += p.MassKg;
                W.OffSceneEnergyJ += p.MassKg * W.Materials[p.Material].SpecificHeatJKgK * p.TemperatureK + keSub + p.MassKg * W.Gravity.Potential(p.X, p.Y);
                p.Outcome += "; left the scene";
                return;
            }
            // Too small for the grid: it stays where it is as a loose particle; its motion becomes its heat.
            double t = p.TemperatureK + keSub / (p.MassKg * W.Materials[p.Material].SpecificHeatJKgK);
            LooseParticles.Add(new LooseParticle(p.Material, p.MassKg, t, p.X, p.Y, f.Id));
            p.Vx = p.Vy = 0;
            p.Outcome += "; at rest below the grid's resolution";
            return;
        }
        // Back off along -velocity (or try nearby) until every cell is free.
        double dx = W.BaseCellSizeM;
        double bx = p.X, by = p.Y;
        double sp = p.Speed;
        double ux = sp > 0 ? -p.Vx / sp : -p.DirX, uy = sp > 0 ? -p.Vy / sp : -p.DirY;
        bool placed = false;
        for (int k = 0; k < 200 && !placed; k++)
        {
            double qx = bx + ux * k * 0.5 * dx, qy = by + uy * k * 0.5 * dx;
            if (!AllInGrid(p, qx, qy)) break;
            if (!Overlaps(p, qx, qy, null)) { bx = qx; by = qy; placed = true; }
        }
        p.State = ProjectileState.Landed;
        if (!placed)
        {
            // Left the scene (or no room): it leaves the world through the edge, booked into the off-scene store.
            W.OffSceneMassKg += p.MassKg;
            W.OffSceneEnergyJ += p.MassKg * W.Materials[p.Material].SpecificHeatJKgK * p.TemperatureK
                + 0.5 * p.MassKg * (p.Vx * p.Vx + p.Vy * p.Vy) + p.MassKg * W.Gravity.Potential(p.X, p.Y);
            p.Outcome += "; left the scene";
            return;
        }
        // Potential energy differs between where it flew and where it is placed: settle it in its speed (or heat).
        double dPhi = W.Gravity.Potential(bx, by) - W.Gravity.Potential(p.X, p.Y);
        var cells = new List<(int X, int Y)>();
        foreach (var (ox, oy) in p.Offsets)
        {
            var (cx, cy) = W.WorldToCell(bx + ox, by + oy);
            W.SetCell(cx, cy, p.Material, 0, p.TemperatureK);
            cells.Add((cx, cy));
        }
        double mPhiCells = 0;
        foreach (var (cx, cy) in cells) mPhiCells += W.CellMass(p.Material) * W.Gravity.Potential(W.CellCentre(cx, cy).X, W.CellCentre(cx, cy).Y);
        double ke = 0.5 * p.MassKg * (p.Vx * p.Vx + p.Vy * p.Vy) + p.MassKg * W.Gravity.Potential(p.X, p.Y) - mPhiCells;
        double vScale = 1;
        if (ke < 0)
        {
            // Placing it higher than it flew: pay from its heat.
            foreach (var (cx, cy) in cells) W.CellAt(cx, cy).TemperatureK += ke / p.MassKg / W.Materials[p.Material].SpecificHeatJKgK;
            vScale = 0;
        }
        else
        {
            double ke0 = 0.5 * p.MassKg * (p.Vx * p.Vx + p.Vy * p.Vy);
            vScale = ke0 > 0 ? Math.Sqrt(ke / ke0) : 0;
            if (ke0 <= 0 && ke > 0) foreach (var (cx, cy) in cells) W.CellAt(cx, cy).TemperatureK += ke / p.MassKg / W.Materials[p.Material].SpecificHeatJKgK;
        }
        _ = dPhi;
        p.Body = _sim.Bodies.CreateFromCells(cells, p.Vx * vScale, p.Vy * vScale, f.Id);
        if (p.Body != null) f.BodiesCreated++;
    }

    private bool AllInGrid(ProjectileSource p, double x, double y)
    {
        foreach (var (ox, oy) in p.Offsets)
        {
            var (cx, cy) = W.WorldToCell(x + ox, y + oy);
            if (!W.InBounds(cx, cy)) return false;
        }
        return true;
    }
}

internal static class ProjectileSourceExtensions
{
    public static ProjectileSource WithOffsets(this ProjectileSource p, List<(double X, double Y)> offsets)
    {
        p.Offsets.AddRange(offsets);
        return p;
    }
}
