using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SandSim.Core;

/// <summary>Gas data for a vapour (or the background air): name, molar mass kg/mol, cv J/(kg·K).</summary>
public readonly record struct VapourData(string Name, double MolarMass, double Cv);

/// <summary>
/// Loads the material table from JSON (<c>data/materials.json</c>, schema "grok-build-materials/1", documented in
/// NOTES.md). Materials are data: solvers read the table, never a material name.
/// </summary>
public static class MaterialData
{
    public const string Schema = "grok-build-materials/1";
    public const string EnvironmentVariable = "SANDSIM_MATERIALS";
    public const string RelativePath = "data/materials.json";

    private static readonly object Gate = new();
    private static MaterialTable? _default;
    private static string? _defaultPath;

    /// <summary>Path the default table was loaded from (after the first <see cref="MaterialTable.CreateDefault"/>).</summary>
    public static string? DefaultPath => _defaultPath;

    /// <summary>
    /// The default table, loaded once per process from <c>$SANDSIM_MATERIALS</c>, else
    /// <c>&lt;app dir&gt;/data/materials.json</c> (copied there by the build), else the first
    /// <c>data/materials.json</c> found walking up from the app dir. No built-in fallback: a missing or invalid
    /// file is an error.
    /// </summary>
    public static MaterialTable LoadDefault()
    {
        lock (Gate)
        {
            if (_default != null) return _default;
            string path = ResolveDefaultPath();
            _default = Load(path);
            _defaultPath = path;
            return _default;
        }
    }

    public static string ResolveDefaultPath()
    {
        var env = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrEmpty(env))
            return File.Exists(env) ? env : throw new FileNotFoundException($"{EnvironmentVariable} points at a missing file", env);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, RelativePath);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"materials file not found: set {EnvironmentVariable} or place {RelativePath} next to the app");
    }

    public static MaterialTable Load(string path)
    {
        try { return Parse(File.ReadAllText(path)); }
        catch (FormatException e) { throw new FormatException($"{path}: {e.Message}", e); }
    }

    public static MaterialTable Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        string schema = Str(root, "schema", "file");
        if (schema != Schema) throw new FormatException($"schema '{schema}' is not '{Schema}'");
        int version = root.GetProperty("version").GetInt32();
        var air = Gas(root.TryGetProperty("air", out var a) ? a : throw new FormatException("missing 'air'"), "air", "Air");

        var rows = root.GetProperty("materials").EnumerateArray().ToList();
        var mats = new Material[rows.Count];
        var names = new string[rows.Count];
        var vapours = new VapourData[rows.Count];
        var seen = new HashSet<int>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            int id = r.GetProperty("id").GetInt32();
            if (id < 0 || id >= rows.Count || !seen.Add(id)) throw new FormatException($"material ids must be 0..{rows.Count - 1}, each once (bad id {id})");
            string name = Str(r, "name", $"material {id}");
            if (!seenNames.Add(name)) throw new FormatException($"duplicate material name '{name}'");
            string ctx = $"material '{name}'";
            var phase = Str(r, "phase", ctx) switch
            {
                "empty" => MaterialPhase.Empty, "solid" => MaterialPhase.Solid, "powder" => MaterialPhase.Powder,
                "liquid" => MaterialPhase.Liquid, "gas" => MaterialPhase.Gas,
                var p => throw new FormatException($"{ctx}: unknown phase '{p}' (empty|solid|powder|liquid|gas)"),
            };
            bool structural = r.TryGetProperty("structural", out var st) && st.GetBoolean();
            if (structural && phase != MaterialPhase.Solid) throw new FormatException($"{ctx}: only solids can be structural");
            var m = new Material { Phase = phase, Structural = (byte)(structural ? 1 : 0), ColorRgba = Color(Str(r, "color", ctx), ctx) };
            if (phase != MaterialPhase.Empty)
            {
                m.Density = Pos(r, "density", ctx);
                m.MeltingPointK = Pos(r, "meltingPoint", ctx);
                m.BoilingPointK = Pos(r, "boilingPoint", ctx);
                if (m.BoilingPointK < m.MeltingPointK) throw new FormatException($"{ctx}: boilingPoint below meltingPoint");
                m.HeatCapacity = Pos(r, "heatCapacity", ctx);
                m.ThermalConductivity = NonNeg(r, "thermalConductivity", ctx);
                m.Emissivity = NonNeg(r, "emissivity", ctx);
                if (m.Emissivity > 1) throw new FormatException($"{ctx}: emissivity above 1");
                if (structural)
                {
                    m.BondStrength = Pos(r, "bondStrength", ctx);
                    m.YoungsModulus = Pos(r, "youngsModulus", ctx);
                    double fs = r.TryGetProperty("failureStrain", out var f) ? f.GetDouble() : 0;
                    if (fs < 0 || fs > 65.535) throw new FormatException($"{ctx}: failureStrain out of range");
                    m.FailureStrainPermille = (ushort)Math.Round(fs * 1000);
                }
                vapours[id] = Gas(r.TryGetProperty("vapour", out var v) ? v : throw new FormatException($"{ctx}: missing 'vapour'"), ctx + " vapour", name + " vapour");
            }
            else if (id != 0) throw new FormatException($"{ctx}: only id 0 may be empty");
            mats[id] = m; names[id] = name;
        }
        if (rows.Count == 0 || mats[0].Phase != MaterialPhase.Empty) throw new FormatException("material 0 must be the empty / vacuum material");
        return new MaterialTable(version, mats, names) { Vapours = vapours, Air = air };
    }

    /// <summary>Gas: molarMass required; cv optional, default monatomic ideal gas 3/2 R / M.</summary>
    private static VapourData Gas(JsonElement e, string ctx, string defaultName)
    {
        double mm = e.GetProperty("molarMass").GetDouble();
        if (!(mm > 0)) throw new FormatException($"{ctx}: molarMass must be > 0");
        double cv = e.TryGetProperty("cv", out var c) ? c.GetDouble() : 1.5 * SpeciesTable.GasConstant / mm;
        if (!(cv > 0)) throw new FormatException($"{ctx}: cv must be > 0");
        string name = e.TryGetProperty("name", out var n) ? n.GetString()! : defaultName;
        return new VapourData(name, mm, cv);
    }

    private static string Str(JsonElement e, string key, string ctx)
        => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new FormatException($"{ctx}: missing string '{key}'");
    private static float Pos(JsonElement e, string key, string ctx)
    {
        float v = NonNeg(e, key, ctx);
        return v > 0 ? v : throw new FormatException($"{ctx}: '{key}' must be > 0");
    }
    private static float NonNeg(JsonElement e, string key, string ctx)
    {
        if (!e.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Number) throw new FormatException($"{ctx}: missing number '{key}'");
        double d = v.GetDouble();
        return d >= 0 && double.IsFinite(d) ? (float)d : throw new FormatException($"{ctx}: '{key}' must be ≥ 0");
    }
    private static uint Color(string hex, string ctx)
    {
        if (hex.Length is not (7 or 9) || hex[0] != '#') throw new FormatException($"{ctx}: color must be #RRGGBB or #RRGGBBAA");
        byte B(int i) => Convert.ToByte(hex.Substring(i, 2), 16);
        return Material.Rgba(B(1), B(3), B(5), hex.Length == 9 ? B(7) : (byte)255);
    }
}
