using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;

namespace SandSim.Workbench;

/// <summary>
/// How a loaded model turns a projectile into mass. None of the current
/// adapters expose the mass they will actually book, so the workbench
/// estimates it from the same convention the adapter uses.
/// </summary>
public enum ProjectileMassOverrideKind
{
    /// <summary>The adapter honours MassKg / DensityKgM3 / ThicknessM on the spec (stub).</summary>
    Honour,
    /// <summary>The adapter ignores those fields and always uses material × shape (Claude).</summary>
    Ignore,
    /// <summary>The adapter refuses to launch if those fields are set (Grok Build).</summary>
    Refuse,
}

/// <summary>Density table and out-of-plane depth for one loaded model / scene.</summary>
public sealed class ProjectileMassTables
{
    public required string ModelName { get; init; }
    public required double DepthM { get; init; }
    /// <summary>Short description of where DepthM comes from.</summary>
    public required string DepthConvention { get; init; }
    public ProjectileMassOverrideKind MassOverride { get; init; }
    /// <summary>When true, mass is rasterised cells × cell area × depth × density when the outline covers at least two cells.</summary>
    public bool PrefersCellCount { get; init; }
    /// <summary>When true, a projectile smaller than about two cells uses geometric area × depth × density (sub-cell / refined path).</summary>
    public bool GeometricWhenSmall { get; init; } = true;
    public string? DensityFile { get; init; }
    /// <summary>Why density may not match a named material, or null if densities were read normally.</summary>
    public string? DensityNote { get; init; }
    public bool DensitiesReadable => _density.Count > 0 || FixedDensityKgM3 is > 0;

    /// <summary>Stub (and similar) constant used for every material, if set.</summary>
    public double? FixedDensityKgM3 { get; init; }

    private readonly Dictionary<string, double> _density = new(StringComparer.OrdinalIgnoreCase);
    private bool SteelIsWall { get; init; }

    public ProjectileMassTables WithDensities(IReadOnlyDictionary<string, double> densities)
    {
        foreach (var kv in densities)
            if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value > 0)
                _density[kv.Key.Trim()] = kv.Value;
        return this;
    }

    public bool TryDensity(string? material, out double kgM3)
    {
        kgM3 = 0;
        if (FixedDensityKgM3 is double fixedRho && fixedRho > 0)
        {
            kgM3 = fixedRho;
            return true;
        }
        if (string.IsNullOrWhiteSpace(material)) return false;
        if (_density.TryGetValue(material.Trim(), out kgM3)) return true;
        if (SteelIsWall && string.Equals(material.Trim(), "steel", StringComparison.OrdinalIgnoreCase)
            && _density.TryGetValue("wall", out kgM3))
            return true;
        return false;
    }

    /// <summary>Build tables for the loaded model. Density comes from the plugin's materials.json when present; depth from the model's convention (and the scene's slabDepthM, if any).</summary>
    public static ProjectileMassTables For(ModelEntry? model, string? sceneId)
    {
        if (model == null || model.IsBuiltIn || model.Matches("stub"))
            return Stub();

        bool grok = model.Matches("grok-build");
        bool claude = model.Matches("claude-code") || model.Matches("sandsim");
        string pluginDir = model.PluginPath != null
            ? Path.GetDirectoryName(Path.GetFullPath(model.PluginPath)) ?? ""
            : "";
        string? matFile = FirstExisting(
            Path.Combine(pluginDir, "data", "materials.json"),
            Path.Combine(pluginDir, "..", "..", "..", "..", "source", "data", "materials.json"));

        double depth = 1.0;
        string depthConvention;
        if (grok)
            depthConvention = "1 m implicit (CellMass = density × cell area; no slab field)";
        else if (claude)
        {
            string? sceneFile = FindSceneFile(pluginDir, sceneId, model.CanvasScene);
            if (sceneFile != null && TryReadSlabDepth(sceneFile, out double slab) && slab > 0)
            {
                depth = slab;
                depthConvention = $"World.SlabDepthM = {FormatDepth(depth)} m (from {Path.GetFileName(sceneFile)})";
            }
            else
                depthConvention = "World.SlabDepthM, default 1 m (every shipped scene uses 1 m)";
        }
        else
            depthConvention = "assumed 1 m (this model has no known slab / depth field the workbench can read)";

        var tables = new ProjectileMassTables
        {
            ModelName = model.Name,
            DepthM = depth,
            DepthConvention = depthConvention,
            MassOverride = grok ? ProjectileMassOverrideKind.Refuse
                : claude ? ProjectileMassOverrideKind.Ignore
                : ProjectileMassOverrideKind.Ignore,
            PrefersCellCount = grok || claude,
            GeometricWhenSmall = true,
            DensityFile = matFile,
            SteelIsWall = grok,
        };
        if (matFile != null)
        {
            try { tables.WithDensities(ReadDensities(matFile)); }
            catch (Exception e)
            {
                return new ProjectileMassTables
                {
                    ModelName = tables.ModelName,
                    DepthM = tables.DepthM,
                    DepthConvention = tables.DepthConvention,
                    MassOverride = tables.MassOverride,
                    PrefersCellCount = tables.PrefersCellCount,
                    GeometricWhenSmall = tables.GeometricWhenSmall,
                    DensityFile = matFile,
                    DensityNote = $"Couldn't parse {matFile}: {e.Message}",
                    SteelIsWall = grok,
                };
            }
            if (!tables.DensitiesReadable)
                tables = tables.WithNote($"No density fields found in {matFile}; the workbench can't read this model's material density.");
        }
        else
        {
            tables = tables.WithNote("No materials.json next to the plugin; the workbench can't read this model's material density (ISimHarness.Materials has name and colour only).");
        }
        return tables;
    }

    /// <summary>Build tables with an explicit convention (tests, or a host that already knows the numbers).</summary>
    public static ProjectileMassTables Create(
        string modelName,
        double depthM,
        string depthConvention,
        bool prefersCellCount,
        IReadOnlyDictionary<string, double>? densities = null,
        bool geometricWhenSmall = true,
        double? fixedDensityKgM3 = null,
        ProjectileMassOverrideKind massOverride = ProjectileMassOverrideKind.Ignore,
        bool steelIsWall = false,
        string? densityNote = null)
    {
        var tables = new ProjectileMassTables
        {
            ModelName = modelName,
            DepthM = depthM,
            DepthConvention = depthConvention,
            MassOverride = massOverride,
            PrefersCellCount = prefersCellCount,
            GeometricWhenSmall = geometricWhenSmall,
            FixedDensityKgM3 = fixedDensityKgM3,
            DensityNote = densityNote,
            SteelIsWall = steelIsWall,
        };
        if (densities != null) tables.WithDensities(densities);
        return tables;
    }

    public static ProjectileMassTables Stub() => new()
    {
        ModelName = "stub",
        DepthM = StubHarness.SlabDepthM,
        DepthConvention = "StubHarness.SlabDepthM = 1 m",
        MassOverride = ProjectileMassOverrideKind.Honour,
        PrefersCellCount = false,
        GeometricWhenSmall = false,
        FixedDensityKgM3 = StubHarness.StubDensityKgM3,
        DensityNote = "The stub uses a fixed 1000 kg/m³ for every material (its materials JSON has names and colours only).",
        SteelIsWall = false,
    };

    internal ProjectileMassTables WithNote(string note)
    {
        // Can't mutate init-only DensityNote after construction; copy.
        var copy = new ProjectileMassTables
        {
            ModelName = ModelName,
            DepthM = DepthM,
            DepthConvention = DepthConvention,
            MassOverride = MassOverride,
            PrefersCellCount = PrefersCellCount,
            GeometricWhenSmall = GeometricWhenSmall,
            DensityFile = DensityFile,
            DensityNote = note,
            FixedDensityKgM3 = FixedDensityKgM3,
            SteelIsWall = SteelIsWall,
        };
        foreach (var kv in _density) copy._density[kv.Key] = kv.Value;
        return copy;
    }

    private ProjectileMassTables() { }

    static string? FirstExisting(params string[] paths)
    {
        foreach (var p in paths)
        {
            try { if (File.Exists(p)) return Path.GetFullPath(p); }
            catch { }
        }
        return null;
    }

    static string? FindSceneFile(string pluginDir, string? sceneId, string? canvasScene)
    {
        foreach (var id in new[] { sceneId, canvasScene })
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            string bare = id.StartsWith(SceneEntry.NeutralPrefix, StringComparison.Ordinal) ? canvasScene ?? "" : id;
            if (string.IsNullOrWhiteSpace(bare)) continue;
            string path = Path.Combine(pluginDir, "data", "scenes", bare + ".json");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    internal static bool TryReadSlabDepth(string scenePath, out double depth)
    {
        depth = 0;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(scenePath), JsonOpts);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("slabDepthM", out var p)
                && p.TryGetDouble(out depth) && depth > 0)
                return true;
        }
        catch { }
        return false;
    }

    internal static Dictionary<string, double> ReadDensities(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path), JsonOpts);
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        Walk(doc.RootElement, map);
        return map;
    }

    static void Walk(JsonElement e, Dictionary<string, double> map)
    {
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in e.EnumerateArray()) Walk(c, map);
            return;
        }
        if (e.ValueKind != JsonValueKind.Object) return;
        string? name = null;
        double? rho = null;
        foreach (var p in e.EnumerateObject())
        {
            if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                Walk(p.Value, map);
            else if (p.NameEquals("name") && p.Value.ValueKind == JsonValueKind.String)
                name = p.Value.GetString();
            else if ((p.NameEquals("densityKgM3") || p.NameEquals("density") || p.NameEquals("DensityKgM3"))
                     && TryNumber(p.Value, out double d) && d > 0)
                rho = d;
        }
        if (!string.IsNullOrWhiteSpace(name) && rho is double kg) map[name.Trim()] = kg;
    }

    static bool TryNumber(JsonElement e, out double v)
    {
        v = 0;
        if (e.ValueKind == JsonValueKind.Number) return e.TryGetDouble(out v);
        return e.ValueKind == JsonValueKind.String && double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
    }

    static string FormatDepth(double d) => d.ToString("G4", CultureInfo.InvariantCulture);

    static readonly JsonDocumentOptions JsonOpts = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}

/// <summary>Estimated projectile mass matching the loaded model's convention.</summary>
public readonly record struct ProjectileMassEstimate(
    double? MassKg,
    double? KineticEnergyJ,
    double AreaM2,
    double DepthM,
    double? DensityKgM3,
    int? CellCount,
    bool UsedCellCount,
    bool Estimated,
    string? Note);

/// <summary>Estimate projectile mass without launching (none of the current models expose the booked mass).</summary>
public static class ProjectileMass
{
    /// <summary>
    /// Calculated mass: shape area (or rasterised cells, when that is the model's convention)
    /// × material density × the model's out-of-plane depth. Ignores MassKg / DensityKgM3 / ThicknessM
    /// on the spec — those are shown separately as overrides.
    /// </summary>
    public static ProjectileMassEstimate Estimate(ProjectileSpec p, GridInfo grid, ProjectileMassTables tables)
    {
        double area = EventGeometry.Area(p);
        double depth = tables.DepthM > 0 ? tables.DepthM : 1;
        if (!tables.TryDensity(p.Material, out double rho))
        {
            string reason = tables.DensityNote
                ?? $"No density for '{p.Material ?? "(none)"}' in a materials file the workbench can read (ISimHarness.Materials has name and colour only).";
            return new(null, null, area, depth, null, null, false, true, reason);
        }

        int? cells = null;
        bool usedCells = false;
        double mass;
        string? note = "estimated";
        double cs = grid.CellSizeM;
        if (tables.PrefersCellCount && cs > 0 && grid.Width > 0 && grid.Height > 0)
        {
            var placed = EventGeometry.Place(p, grid);
            int n = placed.Cells.Count;
            cells = n;
            bool small = tables.GeometricWhenSmall
                && (n < 2 || area < 2 * cs * cs || EventGeometry.MinExtentM(p) < 2 * cs);
            if (!small && n > 0)
            {
                mass = n * cs * cs * depth * rho;
                usedCells = true;
                note = "estimated (rasterised cells × cell area × density × depth)";
            }
            else
            {
                mass = area * depth * rho;
                note = small
                    ? "estimated (area × density × depth; sub-cell / refined path)"
                    : "estimated (area × density × depth; start not fully on the grid)";
            }
        }
        else
        {
            mass = area * depth * rho;
            note = "estimated (area × density × depth)";
        }

        if (tables.DensityNote != null)
            note = note + " — " + tables.DensityNote;

        double ke = 0.5 * mass * p.SpeedMs * p.SpeedMs;
        return new(mass, ke, area, depth, rho, cells, usedCells, Estimated: true, note);
    }
}
