using System.Linq;
using System;
using System.Collections.Generic;
using System.Numerics;
using Box2D.NET;
using static Box2D.NET.B2Bodies;
using static Box2D.NET.B2Geometries;
using static Box2D.NET.B2MathFunction;
using static Box2D.NET.B2Shapes;
using static Box2D.NET.B2Types;
using static Box2D.NET.B2Worlds;

namespace SandSim.Core;

/// <summary>
/// A rigid shard: structural cells lifted out of the grid into body-local storage (architecture §2.5).
/// The cells keep their material, temperature, damage and component id and carry the shard's body_id;
/// the Box2D body holds pose, velocity and spin.
/// </summary>
public sealed class Shard
{
    public ushort Id { get; }
    internal B2BodyId Body { get; }
    /// <summary>The shard's cells (BodyId = <see cref="Id"/>).</summary>
    public Cell[] Cells { get; }
    public ushort[] ComponentIds { get; }
    /// <summary>Cell-centre offsets from the body origin (its centre of mass at creation), metres.</summary>
    public Vector2[] LocalCentres { get; }
    /// <summary>Marching-squares outline loops in body-local metres.</summary>
    public List<List<Vector2>> Outline { get; }
    /// <summary>Sum of cell masses, kg (per metre of depth).</summary>
    public double Mass { get; }
    public double CellSize { get; }

    internal Shard(ushort id, B2BodyId body, Cell[] cells, ushort[] componentIds, Vector2[] local,
        List<List<Vector2>> outline, double mass, double cellSize)
    {
        Id = id; Body = body; Cells = cells; ComponentIds = componentIds; LocalCentres = local;
        Outline = outline; Mass = mass; CellSize = cellSize;
    }

    public Vector2 Position { get { var p = b2Body_GetPosition(Body); return new Vector2(p.X, p.Y); } }
    public float Angle { get { var r = b2Body_GetRotation(Body); return b2Rot_GetAngle(in r); } }
    /// <summary>Exact body rotation as (cos, sin) (Box2D's angle round trip is approximate).</summary>
    public (float c, float s) Rotation { get { var r = b2Body_GetRotation(Body); return (r.c, r.s); } }
    public Vector2 Velocity { get { var v = b2Body_GetLinearVelocity(Body); return new Vector2(v.X, v.Y); } }
    public float AngularVelocity => b2Body_GetAngularVelocity(Body);
    /// <summary>Mass Box2D computed from the shard's shapes, kg per metre of depth.</summary>
    public float BodyMass => b2Body_GetMass(Body);

    /// <summary>World position (m) of a body-local point.</summary>
    public Vector2 ToWorld(Vector2 local)
    {
        var p = b2Body_GetWorldPoint(Body, new B2Vec2(local.X, local.Y));
        return new Vector2(p.X, p.Y);
    }
}

/// <summary>
/// Box2D (Box2D.NET, MIT) rigid-body world for detached shards. Static colliders are rebuilt from the grid's
/// solid cells; powders stay in the CA and do not collide with shards in this pass. Gravity: uniform fields
/// map to Box2D world gravity; point fields apply a per-body force each step.
/// </summary>
public sealed class RigidBodySystem : IDisposable
{
    private readonly World _world;
    private B2WorldId _b2;
    private B2BodyId _static;
    private bool _hasStatic;
    private readonly List<Shard> _shards = new();

    public IReadOnlyList<Shard> Shards => _shards;
    public double Time { get; private set; }

    public RigidBodySystem(World world)
    {
        _world = world;
        var def = b2DefaultWorldDef();
        def.gravity = new B2Vec2(0, 0);
        _b2 = b2CreateWorld(in def);
    }

    public void Dispose() => b2DestroyWorld(_b2);

    /// <summary>Rebuilds the static collider from every solid grid cell (rectangle cover).</summary>
    public void RebuildStaticColliders()
    {
        if (_hasStatic) b2DestroyBody(_static);
        var bd = b2DefaultBodyDef();
        bd.type = B2BodyType.b2_staticBody;
        _static = b2CreateBody(_b2, in bd);
        _hasStatic = true;
        int w = _world.WidthInCells, h = _world.HeightInCells;
        var mask = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                mask[y * w + x] = _world.Materials[_world.GetMaterial(x, y)].Phase == MaterialPhase.Solid;
        double s = _world.BaseCellSize;
        var sd = b2DefaultShapeDef();
        foreach (var (x0, y0, x1, y1) in Shapes.RectangleCover(mask, w, h))
        {
            var box = b2MakeOffsetBox((float)((x1 - x0) * s / 2), (float)((y1 - y0) * s / 2),
                new B2Vec2((float)((x0 + x1) * s / 2), (float)((y0 + y1) * s / 2)), b2Rot_identity);
            b2CreatePolygonShape(_static, in sd, in box);
        }
    }

    /// <summary>
    /// Lifts a group of structural cells out of the grid into a new rigid shard with the given linear and
    /// angular velocity. The grid cells become empty. Shapes are an exact rectangle cover of the cells, so
    /// the body's mass equals the cells' mass; the marching-squares outline is kept for drawing.
    /// </summary>
    public Shard Detach(IReadOnlyList<(int x, int y)> cells, Vector2 velocity, float angularVelocity)
        => Detach(cells, velocity, angularVelocity, Vector2.Zero);

    /// <summary>As above, with the body placed <paramref name="offset"/> (m) from the cells' grid position (the
    /// lattice displacement the group had when it left the event).</summary>
    public Shard Detach(IReadOnlyList<(int x, int y)> cells, Vector2 velocity, float angularVelocity, Vector2 offset)
    {
        if (cells.Count == 0) throw new ArgumentException("Empty group.", nameof(cells));
        double s = _world.BaseCellSize;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        double mass = 0, mx = 0, my = 0;
        foreach (var (x, y) in cells)
        {
            minX = Math.Min(minX, x); minY = Math.Min(minY, y); maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
            double m = _world.CellMass(_world.GetMaterial(x, y), 0);
            mass += m; mx += m * (x + 0.5) * s; my += m * (y + 0.5) * s;
        }
        var com = new Vector2((float)(mx / mass), (float)(my / mass));
        int w = maxX - minX + 1, h = maxY - minY + 1;
        var mask = new bool[w * h];
        foreach (var (x, y) in cells) mask[(y - minY) * w + (x - minX)] = true;

        ushort id = (ushort)(_shards.Count + 1);
        var bd = b2DefaultBodyDef();
        bd.type = B2BodyType.b2_dynamicBody;
        bd.position = new B2Vec2(com.X + offset.X, com.Y + offset.Y);
        bd.linearVelocity = new B2Vec2(velocity.X, velocity.Y);
        bd.angularVelocity = angularVelocity;
        bd.isBullet = true; // fast debris: continuous collision against other bodies too
        var body = b2CreateBody(_b2, in bd);

        // One box per rectangle of same-material cells (density per material, kg/m² × 1 m depth).
        var byMaterial = new Dictionary<ushort, bool[]>();
        foreach (var (x, y) in cells)
        {
            ushort mat = _world.GetMaterial(x, y);
            if (!byMaterial.TryGetValue(mat, out var mm)) byMaterial[mat] = mm = new bool[w * h];
            mm[(y - minY) * w + (x - minX)] = true;
        }
        foreach (var (mat, mm) in byMaterial)
        {
            var sd = b2DefaultShapeDef();
            sd.density = _world.Materials[mat].Density;
            foreach (var (x0, y0, x1, y1) in Shapes.RectangleCover(mm, w, h))
            {
                var centre = new B2Vec2((float)((minX + (x0 + x1) / 2.0) * s - com.X), (float)((minY + (y0 + y1) / 2.0) * s - com.Y));
                var box = b2MakeOffsetBox((float)((x1 - x0) * s / 2), (float)((y1 - y0) * s / 2), centre, b2Rot_identity);
                b2CreatePolygonShape(body, in sd, in box);
            }
        }

        var shardCells = new Cell[cells.Count];
        var comps = new ushort[cells.Count];
        var local = new Vector2[cells.Count];
        for (int i = 0; i < cells.Count; i++)
        {
            var (x, y) = cells[i];
            var chunk = _world.ChunkAt(x, y)!;
            int ci = Chunk.Index(x & Chunk.Mask, y & Chunk.Mask);
            shardCells[i] = chunk.Cells[ci];
            shardCells[i].BodyId = id;
            comps[i] = chunk.ComponentIds[ci];
            local[i] = new Vector2((float)((x + 0.5) * s - com.X), (float)((y + 0.5) * s - com.Y));
        }
        // Remove from the grid (after copying; SetCell also clears the bonds touching each cell).
        foreach (var (x, y) in cells) _world.SetCell(x, y, MaterialIds.Vacuum);

        var outline = Shapes.MarchingSquares(mask, w, h);
        foreach (var loop in outline)
            for (int i = 0; i < loop.Count; i++)
                loop[i] = new Vector2((float)((minX + loop[i].X) * s - com.X), (float)((minY + loop[i].Y) * s - com.Y));

        var shard = new Shard(id, body, shardCells, comps, local, outline, mass, s);
        _shards.Add(shard);
        return shard;
    }

    /// <summary>Destroys every shard (used when a recorded stamp replaces the body set).</summary>
    public void ClearShards()
    {
        foreach (var sh in _shards) b2DestroyBody(sh.Body);
        _shards.Clear();
    }

    /// <summary>Recreates a shard from recorded data (cells, local centres, outline, pose and motion).</summary>
    public Shard Restore(Cell[] cells, ushort[] comps, Vector2[] local, List<List<Vector2>> outline,
        Vector2 position, (float c, float s) rotation, Vector2 velocity, float omega)
    {
        double s = _world.BaseCellSize;
        float minX = local.Min(v => v.X), minY = local.Min(v => v.Y);
        int[] gx = local.Select(v => (int)Math.Round((v.X - minX) / s)).ToArray();
        int[] gy = local.Select(v => (int)Math.Round((v.Y - minY) / s)).ToArray();
        int w = gx.Max() + 1, h = gy.Max() + 1;
        ushort id = (ushort)(_shards.Count + 1);
        var bd = b2DefaultBodyDef();
        bd.type = B2BodyType.b2_dynamicBody;
        bd.position = new B2Vec2(position.X, position.Y);
        bd.rotation = new B2Rot(rotation.c, rotation.s);
        bd.linearVelocity = new B2Vec2(velocity.X, velocity.Y);
        bd.angularVelocity = omega;
        bd.isBullet = true;
        var body = b2CreateBody(_b2, in bd);
        foreach (var mat in cells.Select(c => c.MaterialId).Distinct())
        {
            var mm = new bool[w * h];
            for (int i = 0; i < cells.Length; i++) if (cells[i].MaterialId == mat) mm[gy[i] * w + gx[i]] = true;
            var sd = b2DefaultShapeDef();
            sd.density = _world.Materials[mat].Density;
            foreach (var (x0, y0, x1, y1) in Shapes.RectangleCover(mm, w, h))
            {
                var centre = new B2Vec2((float)(minX + (x0 + x1 - 1) / 2.0 * s), (float)(minY + (y0 + y1 - 1) / 2.0 * s));
                var box = b2MakeOffsetBox((float)((x1 - x0) * s / 2), (float)((y1 - y0) * s / 2), centre, b2Rot_identity);
                b2CreatePolygonShape(body, in sd, in box);
            }
        }
        double mass = cells.Sum(c => _world.CellMass(c.MaterialId, 0));
        var copy = (Cell[])cells.Clone();
        for (int i = 0; i < copy.Length; i++) copy[i].BodyId = id;
        var shard = new Shard(id, body, copy, (ushort[])comps.Clone(), (Vector2[])local.Clone(), outline, mass, s);
        _shards.Add(shard);
        return shard;
    }

    /// <summary>
    /// After a fracture: every bonded group in the rectangle with no anchored cell becomes a shard, moving
    /// with the momentum and spin its cells had in the lattice. Returns the new shards.
    /// </summary>
    public List<Shard> DetachUnanchored(FractureSolver solver, int x0, int y0, int x1, int y1, Func<int, int, bool> anchored)
    {
        var result = new List<Shard>();
        foreach (var group in FractureSolver.BondedGroups(_world, x0, y0, x1, y1))
        {
            bool isAnchored = false;
            foreach (var (x, y) in group) if (anchored(x, y)) { isAnchored = true; break; }
            if (!isAnchored) result.Add(DetachGroup(solver, group, displaced: false));
        }
        return result;
    }

    /// <summary>
    /// Turns one lattice group into a shard with its lattice momentum (velocity) and angular momentum about
    /// the centroid (spin). With <paramref name="displaced"/>, the body starts at the group's mean lattice
    /// displacement from its grid cells (large-motion events: a projectile that has travelled).
    /// </summary>
    public Shard DetachGroup(FractureSolver solver, List<(int x, int y)> group, bool displaced)
    {
        double s = _world.BaseCellSize;
        double m = 0, px = 0, py = 0, cx = 0, cy = 0, ux = 0, uy = 0;
        foreach (var (x, y) in group)
        {
            double cm = _world.CellMass(_world.GetMaterial(x, y), 0);
            var v = solver.VelocityAt(x, y);
            var u = solver.DisplacementAt(x, y);
            m += cm; px += cm * v.X; py += cm * v.Y; cx += cm * (x + 0.5) * s; cy += cm * (y + 0.5) * s;
            ux += cm * u.X; uy += cm * u.Y;
        }
        cx /= m; cy /= m;
        double l = 0, inertia = 0;
        foreach (var (x, y) in group)
        {
            double cm = _world.CellMass(_world.GetMaterial(x, y), 0);
            var v = solver.VelocityAt(x, y);
            double rx = (x + 0.5) * s - cx, ry = (y + 0.5) * s - cy;
            l += cm * (rx * (v.Y - py / m) - ry * (v.X - px / m));
            inertia += cm * (rx * rx + ry * ry + s * s / 6);
        }
        var offset = displaced ? new Vector2((float)(ux / m), (float)(uy / m)) : Vector2.Zero;
        return Detach(group, new Vector2((float)(px / m), (float)(py / m)), (float)(l / inertia), offset);
    }

    /// <summary>Advances all shards by dt (Box2D, 4 sub-steps).</summary>
    public void Step(double dt)
    {
        var g = _world.Gravity;
        if (g.Kind == GravityKind.Point)
        {
            b2World_SetGravity(_b2, new B2Vec2(0, 0));
            foreach (var sh in _shards)
            {
                var p = sh.Position;
                var a = g.Sample(p.X, p.Y);
                b2Body_ApplyForceToCenter(sh.Body, new B2Vec2(a.X * sh.BodyMass, a.Y * sh.BodyMass), true);
            }
        }
        else
        {
            var a = g.Sample(0, 0);
            b2World_SetGravity(_b2, new B2Vec2(a.X, a.Y));
        }
        b2World_Step(_b2, (float)dt, 4);
        Time += dt;
    }
}
