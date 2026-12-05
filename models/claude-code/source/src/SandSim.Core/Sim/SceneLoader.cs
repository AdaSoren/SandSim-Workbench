using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SandSim.Core.Sim;

/// <summary>
/// Authored scene description, loaded from <c>data/scenes/*.json</c>.
/// Shape coordinates are world metres (+y up, origin bottom-left).
/// </summary>
public sealed class SceneDef
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
    public double CellSizeM { get; set; } = 0.05;
    public int WidthCells { get; set; } = 256;
    public int HeightCells { get; set; } = 192;
    public double SlabDepthM { get; set; } = 1.0;
    public double AmbientK { get; set; } = 293.15;
    public string Edge { get; set; } = "closed";
    public GravityDef Gravity { get; set; } = new();
    public List<ComponentDef> Components { get; set; } = new();
    /// <summary>Rung of every chunk not listed in <see cref="ChunkRungs"/> (6b: scenes that start coarse).</summary>
    public int DefaultRung { get; set; } = 1;
    /// <summary>Optional chunk rungs, set before any shape is drawn.</summary>
    public List<ChunkRungDef> ChunkRungs { get; set; } = new();
    /// <summary>Drawn in order; later shapes overwrite earlier ones.</summary>
    public List<ShapeDef> Shapes { get; set; } = new();
    /// <summary>Same scene with other settings (e.g. gravity), listed as separate scene ids.</summary>
    public List<SceneVariantDef> Variants { get; set; } = new();
    /// <summary>Coarse gas block size in base cells (divides 64).</summary>
    public int GasBlockSize { get; set; } = 8;
    /// <summary>Initial gas: fills the open cells inside each rectangle.</summary>
    public List<GasFillDef> Gas { get; set; } = new();
    /// <summary>Steady vent sources (small leaks).</summary>
    public List<VentDef> Vents { get; set; } = new();
}

public sealed class VentDef
{
    public string Name { get; set; } = "vent";
    /// <summary>A point inside the vented volume, world metres.</summary>
    public double X { get; set; }
    public double Y { get; set; }
    /// <summary>Optional target point (world metres); null = off-scene vacuum.</summary>
    public double? TargetX { get; set; }
    public double? TargetY { get; set; }
    public double AreaM2 { get; set; } = 1e-4;
    public double DischargeCoefficient { get; set; } = 0.6;
}

public sealed class GasFillDef
{
    public string Species { get; set; } = "air";
    /// <summary>Rectangle: left, bottom, width, height (m).</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
    public double PressurePa { get; set; } = 101325;
    /// <summary>Default: scene ambient.</summary>
    public double? TemperatureK { get; set; }
}

public sealed class GravityDef
{
    /// <summary>none | down | uniform | point</summary>
    public string Mode { get; set; } = "none";
    /// <summary>down: magnitude; point: acceleration at ReferenceRadiusM. m/s^2.</summary>
    public double StrengthMs2 { get; set; } = 9.81;
    /// <summary>uniform: acceleration vector, m/s^2.</summary>
    public double Ax { get; set; }
    public double Ay { get; set; }
    /// <summary>point: attractor position, world metres.</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double ReferenceRadiusM { get; set; } = 1.0;
    public double SofteningM { get; set; } = 0.25;

    public GravityField ToField() => Mode.ToLowerInvariant() switch
    {
        "none" or "off" or "zero" => GravityField.None,
        "down" => GravityField.Down(StrengthMs2),
        "uniform" => GravityField.Uniform(Ax, Ay),
        "point" => GravityField.Point(X, Y, StrengthMs2, ReferenceRadiusM, SofteningM),
        _ => throw new JsonException($"Unknown gravity mode '{Mode}'"),
    };
}

public sealed class ComponentDef
{
    public int Id { get; set; }
    public int ObjectId { get; set; }
    public string Tag { get; set; } = "";
    /// <summary>Start this component as a free rigid body (Box2D) rather than grid structure.</summary>
    public bool RigidBody { get; set; }
    /// <summary>Initial velocity of a rigid-body component, m/s (world frame).</summary>
    public double Vx { get; set; }
    public double Vy { get; set; }
}

public sealed class ChunkRungDef
{
    public int Cx { get; set; }
    public int Cy { get; set; }
    public int Rung { get; set; } = 1;
}

public sealed class ShapeDef
{
    /// <summary>rect | shell | circle</summary>
    public string Op { get; set; } = "rect";
    public string Material { get; set; } = "vacuum";
    public int Component { get; set; }
    /// <summary>rect / shell: left, bottom, width, height (m).</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
    /// <summary>shell: wall thickness (m). The inside is left untouched.</summary>
    public double ThicknessM { get; set; }
    /// <summary>circle: centre (Cx, Cy) and radius (m).</summary>
    public double Cx { get; set; }
    public double Cy { get; set; }
    public double R { get; set; }
    /// <summary>Optional temperature, K (default: scene ambient).</summary>
    public double? TemperatureK { get; set; }
    /// <summary>Cells are held fixed (bolted to the ground / a support).</summary>
    public bool Anchored { get; set; }
}

public sealed class SceneVariantDef
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
    public GravityDef? Gravity { get; set; }
    public string? Edge { get; set; }
    /// <summary>Replaces the scene's gas fills if set (e.g. an empty list for a vacuum variant).</summary>
    public List<GasFillDef>? Gas { get; set; }
    /// <summary>Extra shapes drawn after the scene's own (e.g. a hole in the hull).</summary>
    public List<ShapeDef> ExtraShapes { get; set; } = new();
    /// <summary>Replaces the scene's vents if set.</summary>
    public List<VentDef>? Vents { get; set; }
}

/// <summary>Loads authored scenes (and their variants) and builds worlds from them.</summary>
public sealed class SceneLibrary
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly List<(string Id, string Description, SceneDef Def, SceneVariantDef? Variant)> _entries = new();

    public SceneLibrary(MaterialTable materials)
    {
        Materials = materials;
    }

    public MaterialTable Materials { get; }

    public IReadOnlyList<(string Id, string Description, SceneDef Def, SceneVariantDef? Variant)> Entries => _entries;

    /// <summary>Load every scene file in data/scenes.</summary>
    public static SceneLibrary LoadDefault(MaterialTable materials)
    {
        var lib = new SceneLibrary(materials);
        var files = Directory.GetFiles(DataPaths.FindDirectory("scenes"), "*.json");
        Array.Sort(files, StringComparer.Ordinal);
        foreach (string f in files)
            lib.Add(Parse(File.ReadAllText(f)));
        return lib;
    }

    public static SceneDef Parse(string json) =>
        JsonSerializer.Deserialize<SceneDef>(json, JsonOptions) ?? throw new JsonException("Empty scene file.");

    public void Add(SceneDef def)
    {
        if (string.IsNullOrWhiteSpace(def.Id)) throw new JsonException("Scene without an id.");
        AddEntry(def.Id, def.Description, def, null);
        foreach (var v in def.Variants)
            AddEntry(v.Id, string.IsNullOrEmpty(v.Description) ? def.Description : v.Description, def, v);
    }

    private void AddEntry(string id, string description, SceneDef def, SceneVariantDef? v)
    {
        if (_entries.Exists(e => e.Id == id)) throw new JsonException($"Duplicate scene id '{id}'.");
        _entries.Add((id, description, def, v));
    }

    public World Build(string id) => CreateSimulation(id).World;

    /// <summary>Build the world and its slow layer (initial gas) for a scene id.</summary>
    public Simulation CreateSimulation(string id)
    {
        var e = _entries.Find(x => x.Id == id);
        if (e.Def == null) throw new ArgumentException($"Unknown scene '{id}'.", nameof(id));
        var world = Build(e.Def, e.Variant, Materials);
        var sim = new Simulation(world, gasBlockSize: e.Def.GasBlockSize);
        foreach (var c in e.Def.Components)
        {
            if (!c.RigidBody) continue;
            var cells = new List<(int X, int Y)>();
            for (int y = 0; y < world.HeightCells; y++)
                for (int x = 0; x < world.WidthCells; x++)
                    if (world.MaterialAt(x, y) != 0 && world.ComponentIds[world.Index(x, y)] == c.Id) cells.Add((x, y));
            if (cells.Count == 0) continue;
            // Authored state, not an input: the body's kinetic energy is part of the baseline.
            sim.Bodies.CreateFromCells(cells, c.Vx, c.Vy);
        }
        var gasFills = e.Variant?.Gas ?? e.Def.Gas;
        foreach (var g in gasFills)
        {
            int sp = Materials.SpeciesIndex(g.Species);
            if (sp < 0) throw new JsonException($"{id}: unknown gas species '{g.Species}'");
            sim.Gas.Fill(sp, g.X, g.Y, g.W, g.H, g.PressurePa, g.TemperatureK ?? e.Def.AmbientK);
        }
        foreach (var v in e.Variant?.Vents ?? e.Def.Vents)
        {
            var (vx, vy) = world.WorldToCell(v.X, v.Y);
            var vent = new VentSource { Name = v.Name, X = vx, Y = vy, AreaM2 = v.AreaM2, DischargeCoefficient = v.DischargeCoefficient };
            if (v.TargetX is double tx && v.TargetY is double ty)
            {
                vent.ToOffScene = false;
                (vent.TargetX, vent.TargetY) = world.WorldToCell(tx, ty);
            }
            sim.Gas.Vents.Add(vent);
        }
        return sim;
    }

    /// <summary>Rasterise a scene definition into a new world.</summary>
    public static World Build(SceneDef def, SceneVariantDef? variant, MaterialTable materials)
    {
        if (!(def.CellSizeM > 0)) throw new JsonException($"{def.Id}: cellSizeM must be positive");
        var w = new World(materials, def.WidthCells, def.HeightCells, def.CellSizeM, def.SlabDepthM, def.AmbientK);
        w.Gravity = (variant?.Gravity ?? def.Gravity).ToField();
        string edge = variant?.Edge ?? def.Edge;
        w.Edge = edge.ToLowerInvariant() switch
        {
            "closed" => EdgeMode.Closed,
            "open" => EdgeMode.Open,
            _ => throw new JsonException($"{def.Id}: unknown edge '{edge}'"),
        };
        if (def.DefaultRung != 1)
            for (int cy = 0; cy < w.ChunksY; cy++)
                for (int cx = 0; cx < w.ChunksX; cx++)
                    w.SetChunkRung(cx, cy, def.DefaultRung);
        foreach (var r in def.ChunkRungs)
            w.SetChunkRung(r.Cx, r.Cy, r.Rung);
        foreach (var c in def.Components)
        {
            if (c.Id <= 0) throw new JsonException($"{def.Id}: component ids start at 1 (0 = unassigned)");
            w.Components.Add(new ComponentInfo { Id = c.Id, ObjectId = c.ObjectId, Tag = c.Tag });
        }
        foreach (var s in def.Shapes)
            Draw(w, s, def.Id);
        if (variant != null)
            foreach (var s in variant.ExtraShapes)
                Draw(w, s, variant.Id);
        w.InitBonds();
        FinishComponents(w);
        w.MarkAllDirty();
        return w;
    }

    private static void Draw(World w, ShapeDef s, string sceneId)
    {
        int mat = w.Materials.IdOf(s.Material);
        if (mat < 0) throw new JsonException($"{sceneId}: unknown material '{s.Material}'");
        if (s.Component != 0 && !w.Components.Exists(c => c.Id == s.Component))
            throw new JsonException($"{sceneId}: shape uses undeclared component {s.Component}");
        void Set(int x, int y)
        {
            w.SetCell(x, y, mat, s.Component, s.TemperatureK);
            if (s.Anchored && mat != 0) w.CellAt(x, y).Flags |= CellFlags.Anchored;
        }
        switch (s.Op.ToLowerInvariant())
        {
            case "rect":
                ForCellsInRect(w, s.X, s.Y, s.W, s.H, Set);
                break;
            case "shell":
            {
                if (!(s.ThicknessM > 0)) throw new JsonException($"{sceneId}: shell needs thicknessM > 0");
                double t = s.ThicknessM;
                ForCellsInRect(w, s.X, s.Y, s.W, s.H, (x, y) =>
                {
                    var (cx, cy) = w.CellCentre(x, y);
                    bool inside = cx > s.X + t && cx < s.X + s.W - t && cy > s.Y + t && cy < s.Y + s.H - t;
                    if (!inside) Set(x, y);
                });
                break;
            }
            case "circle":
                ForCellsInRect(w, s.Cx - s.R, s.Cy - s.R, 2 * s.R, 2 * s.R, (x, y) =>
                {
                    var (cx, cy) = w.CellCentre(x, y);
                    double dx = cx - s.Cx, dy = cy - s.Cy;
                    if (dx * dx + dy * dy <= s.R * s.R) Set(x, y);
                });
                break;
            default:
                throw new JsonException($"{sceneId}: unknown shape op '{s.Op}'");
        }
    }

    /// <summary>Visit every base cell whose centre lies inside the world-space rectangle.</summary>
    private static void ForCellsInRect(World w, double x, double y, double width, double height, Action<int, int> visit)
    {
        double cs = w.BaseCellSizeM;
        int x0 = Math.Max(0, (int)Math.Floor(x / cs));
        int x1 = Math.Min(w.WidthCells - 1, (int)Math.Ceiling((x + width) / cs));
        int yTop = Math.Max(0, (int)Math.Floor(w.HeightCells - (y + height) / cs));
        int yBot = Math.Min(w.HeightCells - 1, (int)Math.Ceiling(w.HeightCells - y / cs));
        for (int gy = yTop; gy <= yBot; gy++)
        {
            for (int gx = x0; gx <= x1; gx++)
            {
                var (cx, cy) = w.CellCentre(gx, gy);
                if (cx >= x && cx < x + width && cy >= y && cy < y + height)
                    visit(gx, gy);
            }
        }
    }

    /// <summary>Record each component's initial cell count and mass.</summary>
    public static void FinishComponents(World w)
    {
        var byId = new Dictionary<int, ComponentInfo>();
        foreach (var c in w.Components)
        {
            c.InitialCellCount = 0;
            c.InitialMassKg = 0;
            c.InitialBondCount = 0;
            byId[c.Id] = c;
        }
        for (int y = 0; y < w.HeightCells; y++)
        {
            for (int x = 0; x < w.WidthCells; x++)
            {
                int i = w.Index(x, y);
                int id = w.ComponentIds[i];
                if (id == 0 || !byId.TryGetValue(id, out var info)) continue;
                info.InitialCellCount++;
                info.InitialMassKg += w.CellMass(w.Cells[i].Material);
                info.InitialBondCount += System.Numerics.BitOperations.PopCount(w.Bonds[i]);
            }
        }
    }
}
