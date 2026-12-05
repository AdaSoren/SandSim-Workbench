using System;
using System.Collections.Generic;
using Box2D.NET;
using static Box2D.NET.B2Bodies;
using static Box2D.NET.B2Geometries;
using static Box2D.NET.B2MathFunction;
using static Box2D.NET.B2Shapes;
using static Box2D.NET.B2Types;
using static Box2D.NET.B2Worlds;

namespace SandSim.Core.Sim;

/// <summary>One cell carried by a rigid body (local grid coordinates, y down like the world grid).</summary>
public struct BodyCell
{
    public int Lx;
    public int Ly;
    public ushort Material;
    public CellFlags Flags;
    public int ComponentId;
    public double TemperatureK;
    public float Damage;
    /// <summary>Owned bond bits inside the shard (same layout as <see cref="World.Bonds"/>).</summary>
    public byte Bonds;
    /// <summary>Temperature written into this cell's shadows at the last stamp / sync.</summary>
    public double ShadowK;
}

/// <summary>A detached shard moving as a Box2D rigid body (§2.5).</summary>
public sealed class RigidBody
{
    public int Id;
    public B2BodyId Handle;
    public BodyCell[] Cells = Array.Empty<BodyCell>();
    /// <summary>Local grid extent (cells).</summary>
    public int LocalW, LocalH;
    /// <summary>Local index -> cell index in <see cref="Cells"/>, -1 = empty.</summary>
    public int[] LocalMap = Array.Empty<int>();
    /// <summary>Centre of mass in local grid cell units (cell centres at +0.5).</summary>
    public double ComLx, ComLy;
    public double MassKg;
    /// <summary>Outline from marching squares, local metres relative to the centre of mass (+y up).</summary>
    public List<(double X, double Y)> Outline = new();
    /// <summary>Grid indices currently stamped with this body's shadow cells.</summary>
    internal readonly List<int> Stamped = new();
    /// <summary>Body cell index behind each stamped grid cell.</summary>
    internal readonly List<int> StampedK = new();
    public int CreatedFromEvent;

    public int InternalBondCount()
    {
        int n = 0;
        foreach (var c in Cells) n += System.Numerics.BitOperations.PopCount(c.Bonds);
        return n;
    }
}

/// <summary>
/// Rigid shards on Box2D (Box2D.NET 3.1, a C# port of Box2D v3.1).
///
/// - A shard is created from a bond-connected group of structural cells: the
///   cells leave the grid and move into a <see cref="RigidBody"/> (authoritative
///   mass, temperature, component ids, internal bonds). Its Box2D collision
///   shape is an exact rectangle decomposition of its cells (Box2D polygons are
///   convex, ≤ 8 vertices); its outline is traced by marching squares.
/// - Static structure (all non-body solid cells) is mirrored into Box2D as merged
///   static boxes, rebuilt when the solid layout changes. Powder and liquid stay
///   CA and are not Box2D colliders.
/// - Each step: unstamp, step Box2D, enforce "no energy created" over all bodies
///   (any excess is removed from their velocities; any loss becomes heat in the
///   bodies' cells), then stamp each body back into the grid as shadow cells
///   (material + body_id) so the CA and the gas see it as solid. Powder or
///   liquid under a stamp is pushed to the nearest free cell; lifting it is paid
///   from the bodies' kinetic energy (then their heat), never created.
/// - The audit counts bodies from their cell lists, not from the shadows.
/// </summary>
public sealed class RigidBodies : IDisposable
{
    private readonly World _w;
    private B2WorldId _world;
    private readonly List<RigidBody> _bodies = new();
    private readonly List<B2BodyId> _statics = new();
    private long _staticVersion = -1;
    private int _nextId = 1;

    /// <summary>Groups smaller than this become debris (powder) instead of a rigid body.</summary>
    public int MinShardCells { get; set; } = 4;
    /// <summary>Largest Box2D step, s.</summary>
    public double MaxStepS { get; set; } = 1.0 / 120.0;
    public int Box2DSubSteps { get; set; } = 4;
    public float Friction { get; set; } = 0.6f;
    /// <summary>Energy that had to be taken from heat to lift displaced powder (diagnostic), J.</summary>
    public double WorkFromHeatJ { get; private set; }

    /// <summary>Box2D keeps its worlds in a fixed static pool; creation and destruction are serialised.</summary>
    private static readonly object WorldPoolLock = new();
    private bool _hasWorld;

    public RigidBodies(World w)
    {
        _w = w;
    }

    /// <summary>The Box2D world is created with the first body, so scenes without shards hold no pool slot.</summary>
    private void EnsureWorld()
    {
        if (_hasWorld) return;
        var def = b2DefaultWorldDef();
        def.gravity = new B2Vec2(0, 0);
        def.restitutionThreshold = 1e9f; // no bounce: contacts only lose energy
        lock (WorldPoolLock) _world = b2CreateWorld(ref def);
        _hasWorld = true;
    }

    public IReadOnlyList<RigidBody> Bodies => _bodies;

    public RigidBody? Find(int id) => _bodies.Find(b => b.Id == id);

    // ------------------------------------------------------------ creation

    /// <summary>
    /// Turn a group of structural grid cells into a rigid body (or debris if tiny), with an
    /// initial velocity (m/s, world frame). Returns the body or null if it became debris.
    /// </summary>
    public RigidBody? CreateFromCells(IReadOnlyList<(int X, int Y)> cells, double vx = 0, double vy = 0, int eventId = 0)
    {
        if (cells.Count == 0) return null;
        if (cells.Count < MinShardCells)
        {
            // Pulverised: falls back to the CA as debris (same material, powder behaviour).
            foreach (var (x, y) in cells)
            {
                ref Cell c = ref _w.CellAt(x, y);
                ClearBondsAround(x, y);
                c.Flags = (c.Flags & ~(CellFlags.Structural | CellFlags.Anchored)) | CellFlags.Debris;
                _w.MarkDirtyAround(x, y);
            }
            _w.SolidVersion++;
            return null;
        }
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (var (x, y) in cells)
        {
            minX = Math.Min(minX, x); minY = Math.Min(minY, y); maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
        }
        var body = new RigidBody { Id = _nextId++, LocalW = maxX - minX + 1, LocalH = maxY - minY + 1, CreatedFromEvent = eventId };
        body.LocalMap = new int[body.LocalW * body.LocalH];
        Array.Fill(body.LocalMap, -1);
        var list = new BodyCell[cells.Count];
        double mass = 0, mx = 0, my = 0;
        var inSet = new HashSet<(int, int)>(cells);
        for (int k = 0; k < cells.Count; k++)
        {
            var (x, y) = cells[k];
            int i = _w.Index(x, y);
            ref Cell c = ref _w.Cells[i];
            // Keep only bonds to other cells of the shard.
            byte bonds = 0;
            foreach (var (dx, dy, bit) in World.OwnedBonds)
                if ((_w.Bonds[i] & bit) != 0 && inSet.Contains((x + dx, y + dy))) bonds |= bit;
            list[k] = new BodyCell
            {
                Lx = x - minX, Ly = y - minY, Material = c.Material, Flags = c.Flags & ~CellFlags.Anchored,
                ComponentId = _w.ComponentIds[i], TemperatureK = c.TemperatureK, Damage = c.Damage, Bonds = bonds,
            };
            body.LocalMap[(y - minY) * body.LocalW + (x - minX)] = k;
            double m = _w.CellMass(c.Material);
            mass += m; mx += m * (x - minX + 0.5); my += m * (y - minY + 0.5);
        }
        body.Cells = list;
        body.MassKg = mass;
        body.ComLx = mx / mass;
        body.ComLy = my / mass;
        // Remove the cells from the grid (bonds to the rest of the structure are cut).
        foreach (var (x, y) in cells)
        {
            ClearBondsAround(x, y);
            int i = _w.Index(x, y);
            _w.Cells[i] = default;
            _w.ComponentIds[i] = 0;
            _w.MarkDirtyAround(x, y);
        }
        _w.LayoutVersion++;
        _w.SolidVersion++;

        // Box2D body at the centre of mass, unrotated.
        double cs = _w.BaseCellSizeM;
        double comWx = (minX + body.ComLx) * cs, comWy = (_w.HeightCells - (minY + body.ComLy)) * cs;
        CreateHandle(body, comWx, comWy, 0, vx, vy, 0);
        body.Outline = MarchingSquares(body);
        _bodies.Add(body);
        Stamp(body);
        return body;
    }

    /// <summary>Create the Box2D body for a RigidBody at a pose (centre of mass, angle) and velocity.</summary>
    private void CreateHandle(RigidBody body, double comWx, double comWy, double angle, double vx, double vy, double w)
    {
        EnsureWorld();
        double cs = _w.BaseCellSizeM;
        var bd = b2DefaultBodyDef();
        bd.type = B2BodyType.b2_dynamicBody;
        bd.position = new B2Vec2((float)comWx, (float)comWy);
        bd.rotation = b2MakeRot((float)angle);
        bd.linearVelocity = new B2Vec2((float)vx, (float)vy);
        bd.angularVelocity = (float)w;
        bd.isBullet = false;
        body.Handle = b2CreateBody(_world, ref bd);
        foreach (var (rx0, ry0, rx1, ry1, mat) in Rectangles(body))
        {
            var sd = b2DefaultShapeDef();
            sd.density = (float)(_w.Materials[mat].DensityKgM3 * _w.SlabDepthM);
            sd.material.friction = Friction;
            sd.material.restitution = 0;
            double hw = (rx1 - rx0 + 1) * 0.5 * cs, hh = (ry1 - ry0 + 1) * 0.5 * cs;
            double cxl = ((rx0 + rx1 + 1) * 0.5 - body.ComLx) * cs;
            double cyl = -((ry0 + ry1 + 1) * 0.5 - body.ComLy) * cs;
            var poly = b2MakeOffsetBox((float)hw, (float)hh, new B2Vec2((float)cxl, (float)cyl), b2MakeRot(0));
            b2CreatePolygonShape(body.Handle, ref sd, ref poly);
        }
    }

    // ------------------------------------------------------------ sources acting on bodies (4c)

    /// <summary>The body and body-cell index behind a stamped grid cell, or null.</summary>
    public RigidBody? BodyAtGrid(int gridIndex, out int k)
    {
        k = -1;
        int id = _w.Cells[gridIndex].BodyId;
        if (id == 0) return null;
        var b = Find(id);
        if (b == null) return null;
        int n = b.Stamped.IndexOf(gridIndex);
        if (n < 0) return null;
        k = b.StampedK[n];
        return b;
    }

    /// <summary>Add heat to the body cell behind a shadow cell (and to its shadows), J.</summary>
    public bool AddHeatAtGrid(int gridIndex, double joules)
    {
        var b = BodyAtGrid(gridIndex, out int k);
        if (b == null) return false;
        double cap = _w.CellMass(b.Cells[k].Material) * _w.Materials[b.Cells[k].Material].SpecificHeatJKgK;
        double dT = joules / cap;
        b.Cells[k].TemperatureK += dT;
        b.Cells[k].ShadowK += dT;
        for (int n = 0; n < b.Stamped.Count; n++)
            if (b.StampedK[n] == k) _w.Cells[b.Stamped[n]].TemperatureK += dT;
        return true;
    }

    /// <summary>Spread heat (J) over the cells of some bodies in proportion to their heat capacity.</summary>
    public void AddHeatToBodies(IReadOnlyList<RigidBody> bodies, double joules)
    {
        double cap = 0;
        foreach (var b in bodies) foreach (var c in b.Cells) cap += _w.CellMass(c.Material) * _w.Materials[c.Material].SpecificHeatJKgK;
        if (cap <= 0) return;
        double dT = joules / cap;
        foreach (var b in bodies)
        {
            for (int k = 0; k < b.Cells.Length; k++) { b.Cells[k].TemperatureK += dT; b.Cells[k].ShadowK += dT; }
            foreach (int i in b.Stamped) _w.Cells[i].TemperatureK += dT;
        }
    }

    /// <summary>Apply an impulse (N·s, world) at a world point. Returns the kinetic energy it added, J.</summary>
    public double ApplyImpulseAt(RigidBody b, double px, double py, double jx, double jy)
    {
        double before = Kinetic(b);
        b2Body_ApplyLinearImpulse(b.Handle, new B2Vec2((float)jx, (float)jy), new B2Vec2((float)px, (float)py), true);
        return Kinetic(b) - before;
    }

    /// <summary>
    /// Remove cells from a body (e.g. vaporised). The body is rebuilt around its remaining cells
    /// at the same pose and velocity field. Returns the kinetic + potential energy the removed
    /// cells carried (the caller hands it to whatever the cells became). A body with no cells
    /// left is destroyed.
    /// </summary>
    public double RemoveCells(RigidBody b, ICollection<int> ks)
    {
        if (ks.Count == 0) return 0;
        Unstamp(b);
        double mech0 = Kinetic(b) + Potential(b);
        var xf = b2Body_GetTransform(b.Handle);
        var com = b2Body_GetWorldCenterOfMass(b.Handle);
        var v = b2Body_GetLinearVelocity(b.Handle);
        double w = b2Body_GetAngularVelocity(b.Handle);
        double angle = b2Rot_GetAngle(ref xf.q);
        double cs = _w.BaseCellSizeM;
        var keep = new List<BodyCell>();
        for (int k = 0; k < b.Cells.Length; k++) if (!ks.Contains(k)) keep.Add(b.Cells[k]);
        b2DestroyBody(b.Handle);
        if (keep.Count == 0)
        {
            _bodies.Remove(b);
            _w.LayoutVersion++;
            return mech0;
        }
        b.Cells = keep.ToArray();
        Array.Fill(b.LocalMap, -1);
        double mass = 0, mx = 0, my = 0;
        for (int k = 0; k < b.Cells.Length; k++)
        {
            b.LocalMap[b.Cells[k].Ly * b.LocalW + b.Cells[k].Lx] = k;
            double m = _w.CellMass(b.Cells[k].Material);
            mass += m; mx += m * (b.Cells[k].Lx + 0.5); my += m * (b.Cells[k].Ly + 0.5);
        }
        double oldLx = b.ComLx, oldLy = b.ComLy;
        b.MassKg = mass; b.ComLx = mx / mass; b.ComLy = my / mass;
        // New centre of mass in the world, and the rigid velocity there (v + w x r).
        double lx = (b.ComLx - oldLx) * cs, ly = -(b.ComLy - oldLy) * cs;
        double c = Math.Cos(angle), sn = Math.Sin(angle);
        double rx = c * lx - sn * ly, ry = sn * lx + c * ly;
        CreateHandle(b, com.X + rx, com.Y + ry, angle, v.X - w * ry, v.Y + w * rx, w);
        b.Outline = MarchingSquares(b);
        Stamp(b);
        double mech1 = Kinetic(b) + Potential(b);
        return mech0 - mech1;
    }

    private void ClearBondsAround(int x, int y)
    {
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                if (_w.InBounds(x + dx, y + dy)) _w.BreakBondSilently(x, y, dx, dy);
            }
    }

    /// <summary>Greedy rectangle decomposition of a body's cells (same material per rectangle).</summary>
    private static List<(int X0, int Y0, int X1, int Y1, int Material)> Rectangles(RigidBody b)
    {
        var used = new bool[b.LocalMap.Length];
        var rects = new List<(int, int, int, int, int)>();
        for (int y = 0; y < b.LocalH; y++)
        {
            for (int x = 0; x < b.LocalW; x++)
            {
                int k = b.LocalMap[y * b.LocalW + x];
                if (k < 0 || used[y * b.LocalW + x]) continue;
                int mat = b.Cells[k].Material;
                bool Free(int xx, int yy)
                {
                    if (xx >= b.LocalW || yy >= b.LocalH) return false;
                    int kk = b.LocalMap[yy * b.LocalW + xx];
                    return kk >= 0 && !used[yy * b.LocalW + xx] && b.Cells[kk].Material == mat;
                }
                int x1 = x;
                while (Free(x1 + 1, y)) x1++;
                int y1 = y;
                while (true)
                {
                    bool ok = true;
                    for (int xx = x; xx <= x1 && ok; xx++) ok = Free(xx, y1 + 1);
                    if (!ok) break;
                    y1++;
                }
                for (int yy = y; yy <= y1; yy++)
                    for (int xx = x; xx <= x1; xx++) used[yy * b.LocalW + xx] = true;
                rects.Add((x, y, x1, y1, mat));
            }
        }
        return rects;
    }

    /// <summary>Outer outline of the body's cells by marching squares, local metres about the centre of mass (+y up).</summary>
    public List<(double X, double Y)> MarchingSquares(RigidBody b)
    {
        double cs = _w.BaseCellSizeM;
        bool In(int x, int y) => x >= 0 && y >= 0 && x < b.LocalW && y < b.LocalH && b.LocalMap[y * b.LocalW + x] >= 0;
        // Corner lattice (LocalW+1) x (LocalH+1); trace the boundary between occupied and empty cells.
        int sx = -1, sy = -1;
        for (int y = 0; y < b.LocalH && sx < 0; y++)
            for (int x = 0; x < b.LocalW && sx < 0; x++)
                if (In(x, y)) { sx = x; sy = y; }
        var pts = new List<(double, double)>();
        if (sx < 0) return pts;
        // Start at the top-left corner of the first cell, walking with the shape on the right.
        int cx = sx, cy = sy, dir = 0; // 0 right, 1 down, 2 left, 3 up (grid y down)
        int[] ddx = { 1, 0, -1, 0 }, ddy = { 0, 1, 0, -1 };
        int guard = 4 * (b.LocalW + 2) * (b.LocalH + 2);
        do
        {
            pts.Add(((cx - b.ComLx) * cs, -(cy - b.ComLy) * cs));
            // Cells around corner (cx, cy): TL (cx-1, cy-1), TR (cx, cy-1), BL (cx-1, cy), BR (cx, cy).
            bool tl = In(cx - 1, cy - 1), tr = In(cx, cy - 1), bl = In(cx - 1, cy), br = In(cx, cy);
            int mask = (tl ? 1 : 0) | (tr ? 2 : 0) | (br ? 4 : 0) | (bl ? 8 : 0);
            dir = mask switch
            {
                1 => 3, 2 => 0, 3 => 0, 4 => 1, 5 => dir == 0 ? 1 : 3, 6 => 1, 7 => 1,
                8 => 2, 9 => 3, 10 => dir == 1 ? 2 : 0, 11 => 0, 12 => 2, 13 => 3, 14 => 2,
                _ => dir,
            };
            cx += ddx[dir]; cy += ddy[dir];
        } while ((cx != sx || cy != sy) && --guard > 0);
        // Drop collinear points.
        var outline = new List<(double X, double Y)>();
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[(i + pts.Count - 1) % pts.Count];
            var q = pts[i];
            var r = pts[(i + 1) % pts.Count];
            double cross = (q.Item1 - p.Item1) * (r.Item2 - q.Item2) - (q.Item2 - p.Item2) * (r.Item1 - q.Item1);
            if (Math.Abs(cross) > 1e-12) outline.Add(q);
        }
        return outline;
    }

    // ------------------------------------------------------------ statics

    private void RebuildStatics()
    {
        foreach (var s in _statics) b2DestroyBody(s);
        _statics.Clear();
        double cs = _w.BaseCellSizeM;
        int W = _w.WidthCells, H = _w.HeightCells;
        // Row runs of solid, non-body cells merged vertically into rectangles.
        var open = new Dictionary<(int, int), (int Y0, int Y1)>();
        var rects = new List<(int X0, int Y0, int X1, int Y1)>();
        for (int y = 0; y <= H; y++)
        {
            var runs = new HashSet<(int, int)>();
            if (y < H)
            {
                int x = 0;
                while (x < W)
                {
                    if (!IsStaticSolid(x, y)) { x++; continue; }
                    int x0 = x;
                    while (x < W && IsStaticSolid(x, y)) x++;
                    runs.Add((x0, x - 1));
                }
            }
            foreach (var key in new List<(int, int)>(open.Keys))
            {
                if (!runs.Contains(key))
                {
                    var v = open[key];
                    rects.Add((key.Item1, v.Y0, key.Item2, v.Y1));
                    open.Remove(key);
                }
            }
            foreach (var r in runs)
            {
                if (open.TryGetValue(r, out var v)) open[r] = (v.Y0, y);
                else open[r] = (y, y);
            }
        }
        if (rects.Count == 0) { _staticVersion = _w.SolidVersion; return; }
        var bd = b2DefaultBodyDef();
        bd.type = B2BodyType.b2_staticBody;
        var body = b2CreateBody(_world, ref bd);
        foreach (var (x0, y0, x1, y1) in rects)
        {
            var sd = b2DefaultShapeDef();
            sd.material.friction = Friction;
            double hw = (x1 - x0 + 1) * 0.5 * cs, hh = (y1 - y0 + 1) * 0.5 * cs;
            double cx = (x0 + x1 + 1) * 0.5 * cs, cy = (H - (y0 + y1 + 1) * 0.5) * cs;
            var poly = b2MakeOffsetBox((float)hw, (float)hh, new B2Vec2((float)cx, (float)cy), b2MakeRot(0));
            b2CreatePolygonShape(body, ref sd, ref poly);
        }
        _statics.Add(body);
        _staticVersion = _w.SolidVersion;
    }

    private bool IsStaticSolid(int x, int y)
    {
        ref Cell c = ref _w.CellAt(x, y);
        return c.Material != 0 && c.BodyId == 0 && (c.Flags & CellFlags.Debris) == 0
            && _w.Materials[c.Material].Phase == MaterialPhase.Solid;
    }

    // ------------------------------------------------------------ step

    /// <summary>Advance every body by dt (s).</summary>
    public void Step(double dt)
    {
        if (_bodies.Count == 0) return;
        foreach (var b in _bodies) Unstamp(b);
        if (_staticVersion != _w.SolidVersion) RebuildStatics();
        var g = _w.Gravity;
        b2World_SetGravity(_world, g.Mode == GravityMode.Uniform ? new B2Vec2((float)g.Ax, (float)g.Ay) : new B2Vec2(0, 0));
        int steps = Math.Max(1, (int)Math.Ceiling(dt / MaxStepS - 1e-9));
        double h = dt / steps;
        for (int s = 0; s < steps; s++)
        {
            double before = MechanicalEnergy();
            if (g.Mode == GravityMode.Point)
            {
                foreach (var b in _bodies)
                {
                    var p = b2Body_GetWorldCenterOfMass(b.Handle);
                    var (ax, ay) = g.Acceleration(p.X, p.Y);
                    b2Body_ApplyForceToCenter(b.Handle, new B2Vec2((float)(ax * b.MassKg), (float)(ay * b.MassKg)), true);
                }
            }
            b2World_Step(_world, (float)h, Box2DSubSteps);
            EnforceNoGain(before);
        }
        foreach (var b in _bodies) Stamp(b);
    }

    /// <summary>Kinetic (Box2D) + gravitational potential (per cell) energy of all bodies, J.</summary>
    public double MechanicalEnergy()
    {
        double e = 0;
        foreach (var b in _bodies) e += Kinetic(b) + Potential(b);
        return e;
    }

    private double Kinetic(RigidBody b)
    {
        var v = b2Body_GetLinearVelocity(b.Handle);
        double w = b2Body_GetAngularVelocity(b.Handle);
        double m = b2Body_GetMass(b.Handle), i = b2Body_GetRotationalInertia(b.Handle);
        return 0.5 * m * ((double)v.X * v.X + (double)v.Y * v.Y) + 0.5 * i * w * w;
    }

    private double Potential(RigidBody b)
    {
        if (_w.Gravity.Mode == GravityMode.None) return 0;
        double e = 0;
        foreach (var (wx, wy, k) in CellWorldPositions(b))
            e += _w.CellMass(b.Cells[k].Material) * _w.Gravity.Potential(wx, wy);
        return e;
    }

    /// <summary>World positions (metres) of every cell centre of a body at its current pose.</summary>
    public IEnumerable<(double X, double Y, int Index)> CellWorldPositions(RigidBody b)
    {
        var xf = b2Body_GetTransform(b.Handle);
        double cs = _w.BaseCellSizeM;
        double c = xf.q.c, s = xf.q.s;
        for (int k = 0; k < b.Cells.Length; k++)
        {
            double lx = (b.Cells[k].Lx + 0.5 - b.ComLx) * cs, ly = -(b.Cells[k].Ly + 0.5 - b.ComLy) * cs;
            // Body origin is the centre of mass.
            var com = b2Body_GetWorldCenterOfMass(b.Handle);
            yield return (com.X + c * lx - s * ly, com.Y + s * lx + c * ly, k);
        }
    }

    private void EnforceNoGain(double before)
    {
        double after = MechanicalEnergy();
        double excess = after - before;
        if (excess > 0)
        {
            double ke = 0;
            foreach (var b in _bodies) ke += Kinetic(b);
            double scale = ke > excess ? Math.Sqrt((ke - excess) / ke) * (1 - 1e-9) : 0;
            foreach (var b in _bodies)
            {
                var v = b2Body_GetLinearVelocity(b.Handle);
                b2Body_SetLinearVelocity(b.Handle, new B2Vec2((float)(v.X * scale), (float)(v.Y * scale)));
                b2Body_SetAngularVelocity(b.Handle, (float)(b2Body_GetAngularVelocity(b.Handle) * scale));
            }
            after = MechanicalEnergy();
            double left = after - before;
            if (left > 0) TakeHeat(left); // potential rose with no kinetic energy left: pay from heat
            after = MechanicalEnergy();
        }
        double loss = before - after;
        if (loss > 0) AddHeat(loss);
    }

    private void AddHeat(double joules)
    {
        double cap = 0;
        foreach (var b in _bodies) foreach (var c in b.Cells) cap += _w.CellMass(c.Material) * _w.Materials[c.Material].SpecificHeatJKgK;
        if (cap <= 0) return;
        double dT = joules / cap;
        foreach (var b in _bodies) for (int k = 0; k < b.Cells.Length; k++) b.Cells[k].TemperatureK += dT;
    }

    private void TakeHeat(double joules)
    {
        WorkFromHeatJ += joules;
        AddHeat(-joules);
    }

    // ------------------------------------------------------------ stamping

    private void Unstamp(RigidBody b)
    {
        foreach (int i in b.Stamped)
        {
            ref Cell c = ref _w.Cells[i];
            if (c.BodyId != b.Id) continue;
            c = default;
            _w.ComponentIds[i] = 0;
        }
        foreach (int i in b.Stamped) MarkDirtyIndex(i);
        if (b.Stamped.Count > 0) _w.LayoutVersion++;
        b.Stamped.Clear();
        b.StampedK.Clear();
    }

    /// <summary>
    /// Fold heat the slow layer put into shadow cells (conduction, gas exchange, radiation)
    /// back into the body's cells. Every shadow has the full capacity of its body cell, so
    /// summing their temperature changes is exact.
    /// </summary>
    public void SyncShadowHeat()
    {
        foreach (var b in _bodies)
        {
            for (int n = 0; n < b.Stamped.Count; n++)
            {
                int i = b.Stamped[n], k = b.StampedK[n];
                ref Cell c = ref _w.Cells[i];
                if (c.BodyId != b.Id) continue;
                double d = c.TemperatureK - b.Cells[k].ShadowK;
                if (d != 0) b.Cells[k].TemperatureK += d;
            }
            for (int n = 0; n < b.Stamped.Count; n++)
            {
                int i = b.Stamped[n], k = b.StampedK[n];
                ref Cell c = ref _w.Cells[i];
                if (c.BodyId != b.Id) continue;
                c.TemperatureK = b.Cells[k].TemperatureK;
            }
            for (int k = 0; k < b.Cells.Length; k++) b.Cells[k].ShadowK = b.Cells[k].TemperatureK;
        }
    }

    private void MarkDirtyIndex(int i)
    {
        int c = i / World.CellsPerChunkSlot, l = i % World.CellsPerChunkSlot;
        var ch = _w.Chunks[c];
        _w.MarkDirtyAround(ch.Cx * World.ChunkSize + (l & (World.ChunkSize - 1)), ch.Cy * World.ChunkSize + (l >> World.ChunkShift));
    }

    /// <summary>Write the body's shadow cells into the grid at its current pose.</summary>
    private void Stamp(RigidBody b)
    {
        var xf = b2Body_GetTransform(b.Handle);
        var com = b2Body_GetWorldCenterOfMass(b.Handle);
        var lv = b2Body_GetLinearVelocity(b.Handle);
        float av = b2Body_GetAngularVelocity(b.Handle);
        double cs = _w.BaseCellSizeM;
        double c = xf.q.c, s = xf.q.s;
        // Grid AABB of the rotated local box.
        double rad = 0.5 * Math.Sqrt((double)b.LocalW * b.LocalW + (double)b.LocalH * b.LocalH) * cs + cs;
        var (gx0, gy0) = _w.WorldToCell(com.X - rad, com.Y + rad);
        var (gx1, gy1) = _w.WorldToCell(com.X + rad, com.Y - rad);
        for (int gy = Math.Max(0, gy0); gy <= Math.Min(_w.HeightCells - 1, gy1); gy++)
        {
            for (int gx = Math.Max(0, gx0); gx <= Math.Min(_w.WidthCells - 1, gx1); gx++)
            {
                var (wx, wy) = _w.CellCentre(gx, gy);
                double dx = wx - com.X, dy = wy - com.Y;
                // Inverse rotate into body-local metres (+y up), then to local grid cells (y down).
                double lx = c * dx + s * dy, ly = -s * dx + c * dy;
                int cx = (int)Math.Floor(lx / cs + b.ComLx), cy = (int)Math.Floor(-ly / cs + b.ComLy);
                if (cx < 0 || cy < 0 || cx >= b.LocalW || cy >= b.LocalH) continue;
                int k = b.LocalMap[cy * b.LocalW + cx];
                if (k < 0) continue;
                int i = _w.Index(gx, gy);
                ref Cell t = ref _w.Cells[i];
                if (t.Material != 0)
                {
                    if (t.BodyId != 0) continue;
                    ref readonly Material tm = ref _w.Materials[t.Material];
                    bool movable = tm.IsMovable || (t.Flags & CellFlags.Debris) != 0;
                    if (!movable || !Displace(gx, gy)) continue; // static structure: leave the shadow out
                }
                ref readonly BodyCell bc = ref b.Cells[k];
                t = default;
                t.Material = bc.Material;
                t.Flags = bc.Flags;
                t.TemperatureK = bc.TemperatureK;
                t.Damage = bc.Damage;
                t.BodyId = b.Id;
                // Shadow velocity for overlays: v + w x r.
                t.VxMs = (float)(lv.X - av * dy);
                t.VyMs = (float)(lv.Y + av * dx);
                _w.ComponentIds[i] = bc.ComponentId;
                b.Stamped.Add(i);
                b.StampedK.Add(k);
                _w.MarkDirtyAround(gx, gy);
            }
        }
        for (int k = 0; k < b.Cells.Length; k++) b.Cells[k].ShadowK = b.Cells[k].TemperatureK;
        if (b.Stamped.Count > 0) _w.LayoutVersion++;
    }

    /// <summary>Push a powder / liquid cell out of the way to the nearest empty cell. Energy-safe.</summary>
    private bool Displace(int x, int y)
    {
        for (int r = 1; r <= 6; r++)
        {
            for (int dy = -r; dy <= r; dy++)
            {
                for (int dx = -r; dx <= r; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                    int nx = x + dx, ny = y + dy;
                    if (!_w.InBounds(nx, ny) || _w.MaterialAt(nx, ny) != 0) continue;
                    int i = _w.Index(x, y), j = _w.Index(nx, ny);
                    ref Cell c = ref _w.Cells[i];
                    double m = _w.CellMass(c.Material);
                    double e0 = _w.CellEnergy(x, y, c, m);
                    Cell moved = c;
                    moved.OffX = 0; moved.OffY = 0;
                    double e1 = _w.CellEnergy(nx, ny, moved, m);
                    _w.Cells[j] = moved;
                    _w.ComponentIds[j] = _w.ComponentIds[i];
                    c = default;
                    _w.ComponentIds[i] = 0;
                    double lift = e1 - e0;
                    if (lift > 0) PayFromBodies(lift);
                    else if (lift < 0) _w.Cells[j].TemperatureK += -lift / (m * _w.Materials[moved.Material].SpecificHeatJKgK);
                    _w.MarkDirtyAround(nx, ny);
                    _w.LayoutVersion++;
                    return true;
                }
            }
        }
        return false;
    }

    private void PayFromBodies(double joules)
    {
        double ke = 0;
        foreach (var b in _bodies) ke += Kinetic(b);
        double fromKe = Math.Min(joules, ke * 0.999);
        if (fromKe > 0)
        {
            double scale = Math.Sqrt((ke - fromKe) / ke);
            foreach (var b in _bodies)
            {
                var v = b2Body_GetLinearVelocity(b.Handle);
                b2Body_SetLinearVelocity(b.Handle, new B2Vec2((float)(v.X * scale), (float)(v.Y * scale)));
                b2Body_SetAngularVelocity(b.Handle, (float)(b2Body_GetAngularVelocity(b.Handle) * scale));
            }
            // Float rounding of the new velocities: count what was actually removed.
            double ke2 = 0;
            foreach (var b in _bodies) ke2 += Kinetic(b);
            fromKe = ke - ke2;
        }
        if (joules - fromKe > 0) TakeHeat(joules - fromKe);
        else if (fromKe - joules > 0) AddHeat(fromKe - joules);
    }

    // ------------------------------------------------------------ audit

    /// <summary>Mass (kg) and energy (heat + kinetic + potential, J) of all bodies.</summary>
    public (double MassKg, double EnergyJ) Totals()
    {
        double m = 0, e = 0;
        foreach (var b in _bodies)
        {
            foreach (var c in b.Cells)
            {
                double cm = _w.CellMass(c.Material);
                m += cm;
                e += cm * _w.Materials[c.Material].SpecificHeatJKgK * c.TemperatureK;
            }
            e += Kinetic(b) + Potential(b);
        }
        return (m, e);
    }

    public (double X, double Y) Velocity(RigidBody b)
    {
        var v = b2Body_GetLinearVelocity(b.Handle);
        return (v.X, v.Y);
    }

    public (double X, double Y) CentreOfMass(RigidBody b)
    {
        var p = b2Body_GetWorldCenterOfMass(b.Handle);
        return (p.X, p.Y);
    }

    public double Angle(RigidBody b)
    {
        var q = b2Body_GetRotation(b.Handle);
        return b2Rot_GetAngle(ref q);
    }

    public bool IsAwake(RigidBody b) => b2Body_IsAwake(b.Handle);

    // ------------------------------------------------------------ snapshots (5a)

    internal void Capture(SimState s)
    {
        s.NextBodyId = _nextId;
        foreach (var b in _bodies)
        {
            var p = b2Body_GetPosition(b.Handle);
            var q = b2Body_GetRotation(b.Handle);
            var v = b2Body_GetLinearVelocity(b.Handle);
            s.Bodies.Add(new BodyState
            {
                Id = b.Id, Cells = (BodyCell[])b.Cells.Clone(), LocalW = b.LocalW, LocalH = b.LocalH,
                LocalMap = (int[])b.LocalMap.Clone(), ComLx = b.ComLx, ComLy = b.ComLy, MassKg = b.MassKg,
                Outline = new List<(double X, double Y)>(b.Outline), Stamped = b.Stamped.ToArray(), StampedK = b.StampedK.ToArray(),
                CreatedFromEvent = b.CreatedFromEvent, X = p.X, Y = p.Y, Angle = b2Rot_GetAngle(ref q), Vx = v.X, Vy = v.Y,
                Omega = b2Body_GetAngularVelocity(b.Handle),
            });
        }
    }

    /// <summary>Replace every body by the stored ones (the grid, with their shadows, is restored by the caller).</summary>
    internal void Restore(SimState s)
    {
        if (_hasWorld)
        {
            foreach (var b in _bodies) if (b2Body_IsValid(b.Handle)) b2DestroyBody(b.Handle);
            foreach (var st in _statics) if (b2Body_IsValid(st)) b2DestroyBody(st);
        }
        _bodies.Clear();
        _statics.Clear();
        _staticVersion = -1;
        _nextId = s.NextBodyId;
        foreach (var bs in s.Bodies)
        {
            var b = new RigidBody
            {
                Id = bs.Id, Cells = (BodyCell[])bs.Cells.Clone(), LocalW = bs.LocalW, LocalH = bs.LocalH,
                LocalMap = (int[])bs.LocalMap.Clone(), ComLx = bs.ComLx, ComLy = bs.ComLy, MassKg = bs.MassKg,
                Outline = new List<(double X, double Y)>(bs.Outline), CreatedFromEvent = bs.CreatedFromEvent,
            };
            b.Stamped.AddRange(bs.Stamped);
            b.StampedK.AddRange(bs.StampedK);
            CreateHandle(b, bs.X, bs.Y, bs.Angle, bs.Vx, bs.Vy, bs.Omega);
            _bodies.Add(b);
        }
    }

    public void Dispose()
    {
        if (!_hasWorld) return;
        lock (WorldPoolLock)
        {
            if (b2World_IsValid(_world)) b2DestroyWorld(_world);
        }
        _hasWorld = false;
        _bodies.Clear();
    }
}
