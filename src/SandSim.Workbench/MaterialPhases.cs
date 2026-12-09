using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>Phase of a view-grid cell as the Game and Phase views see it.</summary>
public enum CellPhase : byte
{
    /// <summary>Empty cell with no gas: vacuum.</summary>
    Vacuum = 0,
    Solid = 1,
    Liquid = 2,
    Gas = 3,
}

/// <summary>
/// Per-material phase for one loaded model, indexed by material id.
/// ISimHarness.Materials carries only id, name and colour, so this reads the "phase"
/// entries of the model's materials.json next to its plugin (the same file ProjectileMass uses for density).
/// Where that file has no entry, the phase is guessed from the fixed v2 material names (water, lox, lh2 =
/// liquid; air = gas; vacuum = empty; everything else = solid).
/// </summary>
public sealed class MaterialPhaseTable
{
    /// <summary>Empty cells whose gas pressure or density is above these are drawn as gas.</summary>
    public const double GasPressureFloorPa = 1.0;
    public const double GasDensityFloorKgM3 = 1e-4;

    private CellPhase[] _base = Array.Empty<CellPhase>();
    private bool[] _fromFile = Array.Empty<bool>();

    /// <summary>materials.json the phases were read from, or null (name guess only).</summary>
    public string? SourceFile { get; private set; }

    public static MaterialPhaseTable For(ModelEntry? model, IReadOnlyList<MaterialInfo> materials)
    {
        var t = new MaterialPhaseTable();
        Dictionary<string, string?> file = new(StringComparer.OrdinalIgnoreCase);
        if (model?.PluginPath != null)
        {
            string pluginDir = Path.GetDirectoryName(Path.GetFullPath(model.PluginPath)) ?? "";
            foreach (var p in new[]
                     {
                         Path.Combine(pluginDir, "data", "materials.json"),
                         Path.Combine(pluginDir, "..", "..", "..", "..", "source", "data", "materials.json"),
                     })
            {
                if (!File.Exists(p)) continue;
                try { file = ReadFile(p); t.SourceFile = Path.GetFullPath(p); break; }
                catch (Exception) { /* unreadable table: fall back to names */ }
            }
        }

        int n = 0;
        foreach (var m in materials) n = Math.Max(n, m.Id + 1);
        t._base = new CellPhase[n];
        t._fromFile = new bool[n];
        foreach (var m in materials)
        {
            if (m.Id < 0) continue;
            CellPhase phase = GuessFromName(m.Name, m.Id);
            if (file.TryGetValue(m.Name.Trim(), out var f))
            {
                if (ParsePhase(f) is { } p) { phase = p; t._fromFile[m.Id] = true; }
            }
            t._base[m.Id] = phase;
        }
        return t;
    }

    /// <summary>True if this material's phase came from materials.json rather than the name guess.</summary>
    public bool KnownFromFile(int materialId) => (uint)materialId < (uint)_fromFile.Length && _fromFile[materialId];

    public CellPhase BasePhase(int materialId) =>
        (uint)materialId < (uint)_base.Length ? _base[materialId] : CellPhase.Solid;

    /// <summary>
    /// Phase of one cell. <paramref name="material"/> is the Material overlay value, <paramref name="pressure"/> and
    /// <paramref name="gasDensity"/> the Pressure / Density overlay values (NaN allowed). Empty cells are gas when they
    /// hold gas above the floor. Occupied cells use their material's phase. Temperature is not used: both v1 models keep
    /// cryogenic lox / lh2 cells at 293 K, which would wrongly read as gas above their boiling points, and neither
    /// turns melted solids into liquid cells.
    /// </summary>
    public CellPhase PhaseOf(float material, float pressure, float gasDensity)
    {
        int id = float.IsNaN(material) || material <= 0 ? 0 : (int)material;
        CellPhase b = id == 0 ? CellPhase.Vacuum : BasePhase(id);
        if (b == CellPhase.Vacuum)
            return IsGas(pressure) || IsGasDensity(gasDensity) ? CellPhase.Gas : CellPhase.Vacuum;
        return b;
    }

    public static bool IsGas(float pressure) => float.IsFinite(pressure) && pressure > GasPressureFloorPa;
    private static bool IsGasDensity(float d) => float.IsFinite(d) && d > GasDensityFloorKgM3;

    private static CellPhase? ParsePhase(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "empty" or "vacuum" => CellPhase.Vacuum,
        "solid" or "powder" or "granular" => CellPhase.Solid,
        "liquid" => CellPhase.Liquid,
        "gas" or "vapour" or "vapor" => CellPhase.Gas,
        _ => null,
    };

    private static CellPhase GuessFromName(string name, int id)
    {
        string n = name.Trim().ToLowerInvariant();
        if (id == 0 || n is "vacuum" or "empty" or "space") return CellPhase.Vacuum;
        if (n is "air" or "gas" or "steam" or "vapour" or "vapor") return CellPhase.Gas;
        if (n is "water" or "lox" or "lh2" or "liquid_oxygen" or "liquid_hydrogen") return CellPhase.Liquid;
        return CellPhase.Solid;
    }

    private static Dictionary<string, string?> ReadFile(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Walk(doc.RootElement, map);
        return map;
    }

    private static void Walk(JsonElement e, Dictionary<string, string?> map)
    {
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in e.EnumerateArray()) Walk(c, map);
            return;
        }
        if (e.ValueKind != JsonValueKind.Object) return;
        string? name = null, phase = null;
        foreach (var p in e.EnumerateObject())
        {
            if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) { Walk(p.Value, map); continue; }
            if (p.NameEquals("name") && p.Value.ValueKind == JsonValueKind.String) name = p.Value.GetString();
            else if (p.NameEquals("phase") && p.Value.ValueKind == JsonValueKind.String) phase = p.Value.GetString();
        }
        // Only material entries carry a phase; skip gas-species blocks such as "air": { molarMass ... }.
        if (!string.IsNullOrWhiteSpace(name) && phase != null) map[name.Trim()] = phase;
    }
}
