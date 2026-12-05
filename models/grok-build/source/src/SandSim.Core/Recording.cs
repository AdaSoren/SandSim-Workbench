using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SandSim.Core;

/// <summary>
/// Binary world snapshots (§7): full snapshots (an event's first frame) and stamps of a set of chunks plus the
/// global gas books, vents and bodies (an event's last frame, the authority for the world after the event).
/// Chunks and blocks are written in slot order so equal states give equal bytes.
/// </summary>
public static class WorldSnapshot
{
    public const int FormatVersion = 2; // 2: material vapour / air gas data (round 2, materials from JSON)

    public static byte[] Full(World w) => Write(w, null);

    public static byte[] Stamp(World w, IEnumerable<(int cx, int cy)> chunks) => Write(w, chunks.ToHashSet());

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] Write(World w, HashSet<(int, int)>? only)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(only == null ? "SANDSIM-FULL" : "SANDSIM-STAMP");
        bw.Write(FormatVersion);
        if (only == null)
        {
            bw.Write(w.WidthInChunks); bw.Write(w.HeightInChunks); bw.Write(w.BaseCellSize);
            bw.Write((byte)w.Edge);
            var g = w.Gravity;
            bw.Write((byte)g.Kind); bw.Write(g.Acceleration.X); bw.Write(g.Acceleration.Y);
            bw.Write(g.Point.X); bw.Write(g.Point.Y); bw.Write(g.Mu);
            bw.Write(w.Materials.Version); bw.Write(w.Materials.Count);
            bw.Write(MemoryMarshal.AsBytes(w.Materials.AsSpan()));
            for (int i = 0; i < w.Materials.Count; i++) bw.Write(w.Materials.NameOf(i));
            WriteGas(bw, w.Materials.Air);
            for (int i = 0; i < w.Materials.Count; i++) WriteGas(bw, i < w.Materials.Vapours.Length ? w.Materials.Vapours[i] : default);
            bw.Write(w.Components.All.Count);
            foreach (var c in w.Components.All)
            {
                bw.Write(c.ObjectId); bw.Write(c.Tag); bw.Write(c.InitialCellCount); bw.Write(c.InitialMass); bw.Write(c.InitialBondCount);
            }
        }
        else
        {
            bw.Write(only.Count);
            foreach (var (cx, cy) in only.OrderBy(c => c.Item2).ThenBy(c => c.Item1)) { bw.Write(cx); bw.Write(cy); }
        }
        // Fine cells.
        var chunks = w.Chunks.Where(c => only == null || only.Contains((c.ChunkX, c.ChunkY)))
            .OrderBy(c => c.ChunkY).ThenBy(c => c.ChunkX).ToList();
        bw.Write(chunks.Count);
        foreach (var c in chunks)
        {
            bw.Write(c.ChunkX); bw.Write(c.ChunkY); bw.Write(c.Rung);
            bw.Write(MemoryMarshal.AsBytes(c.Cells.AsSpan()));
            bw.Write(MemoryMarshal.AsBytes(c.ComponentIds.AsSpan()));
            bw.Write(c.Bonds);
        }
        // Coarse gas.
        var gas = w.Gas;
        if (gas.FlowKineticEnergy != 0) throw new InvalidOperationException("Thermalise event flows before a snapshot.");
        var blocks = gas.Blocks.Where(b => (only == null || only.Contains((b.ChunkX, b.ChunkY)))
                                           && (b.SpeciesMass.Any(m => m != 0) || b.Energy.Any(e => e != 0)))
            .OrderBy(b => b.ChunkY).ThenBy(b => b.ChunkX).ToList();
        bw.Write(blocks.Count);
        foreach (var b in blocks)
        {
            bw.Write(b.ChunkX); bw.Write(b.ChunkY);
            bw.Write(MemoryMarshal.AsBytes(b.SpeciesMass.AsSpan()));
            bw.Write(MemoryMarshal.AsBytes(b.Energy.AsSpan()));
        }
        bw.Write(gas.OffSceneMass); bw.Write(gas.OffSceneEnergy); bw.Write(gas.VentedMass);
        bw.Write(gas.Vents.Count);
        foreach (var v in gas.Vents)
        {
            bw.Write(v.FromX); bw.Write(v.FromY); bw.Write(v.ToX); bw.Write(v.ToY);
            bw.Write(v.OrificeWidth); bw.Write(v.DischargeCoefficient); bw.Write(v.BackPressure);
        }
        var sealedFaces = gas.SealedFaces.OrderBy(f => f).ToList();
        bw.Write(sealedFaces.Count);
        foreach (var (ax, ay, bx, by) in sealedFaces) { bw.Write(ax); bw.Write(ay); bw.Write(bx); bw.Write(by); }
        // Bodies (all shards: an event may create debris anywhere).
        var shards = w.HasBodies ? w.Bodies.Shards : (IReadOnlyList<Shard>)Array.Empty<Shard>();
        bw.Write(shards.Count);
        foreach (var s in shards)
        {
            bw.Write(s.Cells.Length);
            bw.Write(MemoryMarshal.AsBytes(s.Cells.AsSpan()));
            bw.Write(MemoryMarshal.AsBytes(s.ComponentIds.AsSpan()));
            bw.Write(MemoryMarshal.AsBytes(s.LocalCentres.AsSpan()));
            bw.Write(s.Outline.Count);
            foreach (var loop in s.Outline) { bw.Write(loop.Count); foreach (var p in loop) { bw.Write(p.X); bw.Write(p.Y); } }
            var pos = s.Position; var vel = s.Velocity;
            var rot = s.Rotation;
            bw.Write(pos.X); bw.Write(pos.Y); bw.Write(rot.c); bw.Write(rot.s); bw.Write(vel.X); bw.Write(vel.Y); bw.Write(s.AngularVelocity);
        }
        bw.Flush();
        return ms.ToArray();
    }

    private static void WriteGas(BinaryWriter bw, VapourData g) { bw.Write(g.Name ?? ""); bw.Write(g.MolarMass); bw.Write(g.Cv); }
    private static VapourData ReadGas(BinaryReader br) => new(br.ReadString(), br.ReadDouble(), br.ReadDouble());

    /// <summary>Builds a world from a full snapshot.</summary>
    public static World Read(byte[] full)
    {
        using var br = new BinaryReader(new MemoryStream(full));
        if (br.ReadString() != "SANDSIM-FULL") throw new InvalidDataException("Not a full world snapshot.");
        if (br.ReadInt32() != FormatVersion) throw new InvalidDataException("Unknown snapshot format version.");
        int wc = br.ReadInt32(), hc = br.ReadInt32();
        double cell = br.ReadDouble();
        var edge = (SceneEdge)br.ReadByte();
        var kind = (GravityKind)br.ReadByte();
        var acc = new Vector2(br.ReadSingle(), br.ReadSingle());
        var point = new Vector2(br.ReadSingle(), br.ReadSingle());
        float mu = br.ReadSingle();
        int version = br.ReadInt32(), count = br.ReadInt32();
        var mats = new Material[count];
        br.Read(MemoryMarshal.AsBytes(mats.AsSpan()));
        var names = new string[count];
        for (int i = 0; i < count; i++) names[i] = br.ReadString();
        var air = ReadGas(br);
        var vapours = new VapourData[count];
        for (int i = 0; i < count; i++) vapours[i] = ReadGas(br);
        var w = new World(wc, hc, cell, new MaterialTable(version, mats, names) { Air = air, Vapours = vapours })
        {
            Edge = edge,
            Gravity = kind switch
            {
                GravityKind.None => GravityField.None,
                GravityKind.Uniform => GravityField.Uniform(acc),
                _ => GravityField.TowardPoint(point, mu),
            },
        };
        int nComp = br.ReadInt32();
        for (int i = 0; i < nComp; i++)
        {
            int obj = br.ReadInt32(); string tag = br.ReadString();
            var c = i == 0 ? w.Components[0] : w.Components.Add(obj, tag);
            c.InitialCellCount = br.ReadInt32(); c.InitialMass = br.ReadDouble(); c.InitialBondCount = br.ReadInt32();
        }
        ReadBody(w, br, null);
        return w;
    }

    /// <summary>Applies a last-frame stamp to the world: its chunks, their gas, the gas books, vents and bodies.</summary>
    public static void Apply(World w, byte[] stamp)
    {
        using var br = new BinaryReader(new MemoryStream(stamp));
        if (br.ReadString() != "SANDSIM-STAMP") throw new InvalidDataException("Not a stamp.");
        if (br.ReadInt32() != FormatVersion) throw new InvalidDataException("Unknown snapshot format version.");
        int n = br.ReadInt32();
        var set = new HashSet<(int, int)>();
        for (int i = 0; i < n; i++) set.Add((br.ReadInt32(), br.ReadInt32()));
        ReadBody(w, br, set);
    }

    private static void ReadBody(World w, BinaryReader br, HashSet<(int, int)>? only)
    {
        int nChunks = br.ReadInt32();
        for (int i = 0; i < nChunks; i++)
        {
            int cx = br.ReadInt32(), cy = br.ReadInt32();
            byte rung = br.ReadByte();
            var c = w.GetOrCreateChunkAt(cx * Chunk.Size, cy * Chunk.Size, rung);
            br.Read(MemoryMarshal.AsBytes(c.Cells.AsSpan()));
            br.Read(MemoryMarshal.AsBytes(c.ComponentIds.AsSpan()));
            br.Read(c.Bonds);
        }
        w.GeometryVersion++;
        var gas = w.Gas;
        // Gas in the stamped chunks is replaced wholesale.
        if (only != null)
            foreach (var b in gas.Blocks.Where(b => only.Contains((b.ChunkX, b.ChunkY))))
            {
                Array.Clear(b.SpeciesMass); Array.Clear(b.Energy);
                for (int i = 0; i < CoarseBlock.CellCount; i++) gas.UpdateDerived(b, i);
            }
        int nBlocks = br.ReadInt32();
        for (int i = 0; i < nBlocks; i++)
        {
            int kx = br.ReadInt32(), ky = br.ReadInt32();
            var b = gas.GetOrCreateBlockAt(kx * CoarseBlock.CellsPerSide, ky * CoarseBlock.CellsPerSide);
            br.Read(MemoryMarshal.AsBytes(b.SpeciesMass.AsSpan()));
            br.Read(MemoryMarshal.AsBytes(b.Energy.AsSpan()));
        }
        foreach (var b in gas.Blocks) gas.RefreshVolumes(b);
        gas.OffSceneMass = br.ReadDouble(); gas.OffSceneEnergy = br.ReadDouble(); gas.VentedMass = br.ReadDouble();
        gas.Vents.Clear();
        int nVents = br.ReadInt32();
        for (int i = 0; i < nVents; i++)
        {
            int fx = br.ReadInt32(), fy = br.ReadInt32(), tx = br.ReadInt32(), ty = br.ReadInt32();
            double width = br.ReadDouble(), cd = br.ReadDouble(), back = br.ReadDouble();
            gas.Vents.Add(new VentSource(fx, fy, tx, ty, width, cd) { BackPressure = back });
        }
        gas.SealedFaces.Clear();
        int nSealed = br.ReadInt32();
        for (int i = 0; i < nSealed; i++) gas.SealFace(br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
        int nShards = br.ReadInt32();
        if (w.HasBodies) w.Bodies.ClearShards();
        for (int i = 0; i < nShards; i++)
        {
            int nc = br.ReadInt32();
            var cells = new Cell[nc]; var comps = new ushort[nc]; var local = new Vector2[nc];
            br.Read(MemoryMarshal.AsBytes(cells.AsSpan()));
            br.Read(MemoryMarshal.AsBytes(comps.AsSpan()));
            br.Read(MemoryMarshal.AsBytes(local.AsSpan()));
            int nl = br.ReadInt32();
            var outline = new List<List<Vector2>>();
            for (int l = 0; l < nl; l++)
            {
                int np = br.ReadInt32();
                var loop = new List<Vector2>(np);
                for (int p = 0; p < np; p++) loop.Add(new Vector2(br.ReadSingle(), br.ReadSingle()));
                outline.Add(loop);
            }
            var pos = new Vector2(br.ReadSingle(), br.ReadSingle());
            var rot = (br.ReadSingle(), br.ReadSingle());
            var vel = new Vector2(br.ReadSingle(), br.ReadSingle());
            float omega = br.ReadSingle();
            w.Bodies.Restore(cells, comps, local, outline, pos, rot, vel, omega);
        }
        if (nShards > 0) w.Bodies.RebuildStaticColliders();
    }
}

/// <summary>Which structural cells hold fixed during an event, as data (so a setup can be replayed).</summary>
public sealed record AnchorSpec(ushort[] Materials, (int x0, int y0, int x1, int y1)[] Rects, ushort RectMaterial = 0)
{
    /// <summary>Round 2: structural cells within this many cells of the world edge are held (a refined window's
    /// border, where the fine lattice meets the coarse rest of the structure). 0 = off.</summary>
    public int BorderWidth { get; init; }

    public static AnchorSpec ByMaterial(params ushort[] materials) => new(materials, Array.Empty<(int, int, int, int)>());

    /// <summary>Cells of <paramref name="material"/> inside any of the rectangles.</summary>
    public static AnchorSpec ByRects(ushort material, params (int, int, int, int)[] rects) => new(Array.Empty<ushort>(), rects, material);

    public Func<int, int, bool> Predicate(World w) => (x, y) =>
    {
        ushort m = w.GetMaterial(x, y);
        if (BorderWidth > 0 && w.Materials[m].IsStructural
            && (x < BorderWidth || y < BorderWidth || x >= w.WidthInCells - BorderWidth || y >= w.HeightInCells - BorderWidth)) return true;
        if (Materials.Contains(m)) return true;
        if (RectMaterial != 0 && m != RectMaterial) return false;
        foreach (var (x0, y0, x1, y1) in Rects) if (x >= x0 && x < x1 && y >= y0 && y < y1) return true;
        return false;
    };
}

public sealed record ProjectileSpec(ushort Material, int X0, int Y0, int W, int H, Vector2 Velocity, ushort ComponentId);
public sealed record ExplosionSpec(int Cx, int Cy, int Radius, double Energy, double Duration);
public sealed record LaserSpec(Vector2 Origin, Vector2 Direction, double Power, double Duration);

/// <summary>§7 EventSetup: the first frame.</summary>
public sealed class EventSetup
{
    public int EventId { get; init; }
    public double T0 { get; init; }
    public (int x, int y) Seed { get; init; }
    public string Reason { get; init; } = "";
    public AnchorSpec Anchors { get; init; } = AnchorSpec.ByMaterial();
    public int MaterialTableVersion { get; init; }
    /// <summary>Full world snapshot at t0 (pre-roll), before participants are ingested.</summary>
    public byte[] World { get; init; } = Array.Empty<byte>();
    public List<ProjectileSpec> Projectiles { get; } = new();
    public List<ExplosionSpec> Explosions { get; } = new();
    public List<LaserSpec> Lasers { get; } = new();
    /// <summary>Timestep policy and settle settings.</summary>
    public EventSettings Settings { get; set; } = new();
    public int DetachAfterFreeSteps { get; set; } = 5;
}

/// <summary>§7 EventHandoff: the last frame, authority for the world after the event.</summary>
public sealed class EventHandoff
{
    public double TEnd { get; init; }
    public string EndReason { get; init; } = "";
    public byte[] Stamp { get; init; } = Array.Empty<byte>();
    public string StateHash { get; init; } = "";
    public List<int> MergedFrom { get; } = new();
}

public sealed class EventRecording
{
    public const int Format = 1;
    public EventSetup FirstFrame { get; init; } = new();
    public EventHandoff? LastFrame { get; internal set; }
    public List<FrameMerge> MergeLog { get; } = new();

    /// <summary>
    /// §5b: replays the event by re-simulating from the first frame on a fresh world built from it. The
    /// observer sees the solver after every step (detailed motion). Returns the re-simmed solver; its own
    /// recording's last-frame hash can be compared with this one (best effort).
    /// </summary>
    public EventSolver Resim(out World world, Action<EventSolver>? observer = null)
    {
        var f = FirstFrame;
        world = WorldSnapshot.Read(f.World);
        if (world.Materials.Version != f.MaterialTableVersion)
            throw new InvalidOperationException("Re-sim must use the material table the setup was baked with.");
        var ev = EventSolver.Open(world, f.T0, f.Seed.x, f.Seed.y, f.Anchors, f.Reason, record: true);
        CopySettings(f.Settings, ev.Settings);
        ev.DetachAfterFreeSteps = f.DetachAfterFreeSteps;
        foreach (var p in f.Projectiles) ev.AddProjectile(p.Material, p.X0, p.Y0, p.W, p.H, p.Velocity, p.ComponentId);
        foreach (var e in f.Explosions) ev.Sources.Add(new ExplosionSource { Cx = e.Cx, Cy = e.Cy, Radius = e.Radius, Energy = e.Energy, Duration = e.Duration });
        foreach (var l in f.Lasers) ev.Lasers.Add(new LaserSource { Origin = l.Origin, Direction = l.Direction, Power = l.Power, Duration = l.Duration });
        while (!ev.Settled && ev.Steps < ev.Settings.MaxSteps) { ev.Step(); observer?.Invoke(ev); }
        ev.Handoff();
        return ev;
    }

    internal static void CopySettings(EventSettings from, EventSettings to)
    {
        to.SettleSteps = from.SettleSteps; to.SettleTime = from.SettleTime; to.GrowthPressurePa = from.GrowthPressurePa;
        to.Cfl = from.Cfl; to.FlowDampingTime = from.FlowDampingTime; to.MaxDt = from.MaxDt; to.MaxSteps = from.MaxSteps;
        to.QuietSpeed = from.QuietSpeed; to.LeakPressurePa = from.LeakPressurePa;
    }
}
