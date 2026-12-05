using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SandSim.Core.Sim;

/// <summary>Default phase of a material. Solvers branch on this, never on a material name.</summary>
public enum MaterialPhase : byte
{
    /// <summary>Empty cell (vacuum). Only material id 0 has this phase.</summary>
    Empty = 0,
    /// <summary>Fixed in place (bonded lattice if structural). Not moved by the CA.</summary>
    Solid = 1,
    /// <summary>Granular CA material: falls, piles at the angle of repose.</summary>
    Powder = 2,
    /// <summary>Liquid CA material: falls and spreads sideways.</summary>
    Liquid = 3,
}

/// <summary>
/// One row of the material table. Blittable; the hot loops read these by id
/// from a flat array. All units SI.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct Material
{
    public int Id;
    public MaterialPhase Phase;
    /// <summary>1 if the material takes part in the bond lattice (§2.5).</summary>
    public byte Structural;
    /// <summary>Display colour, 0xRRGGBBAA.</summary>
    public uint ColorRgba;
    public double DensityKgM3;
    public double SpecificHeatJKgK;
    public double ConductivityWmK;
    public double Emissivity;
    public double MeltK;
    public double BoilK;
    public double LatentFusionJKg;
    public double LatentVaporJKg;
    /// <summary>Bond strength (tensile), Pa. 0 for non-structural materials.</summary>
    public double BondStrengthPa;
    /// <summary>Young's modulus, Pa (bond stiffness of the lattice).</summary>
    public double YoungsModulusPa;
    /// <summary>Creep-rupture threshold: bonds loaded above this fraction of their strength slowly lose strength (slow layer, 3c).</summary>
    public double CreepThreshold;
    /// <summary>Creep-rupture time scale, s: damage rate is (1/τ)·((r−r0)/(1−r0))^n at stress ratio r.</summary>
    public double CreepTimeS;
    /// <summary>Creep-rupture exponent n.</summary>
    public double CreepExponent;
    /// <summary>Molar mass of the vapour species, kg/mol (used when the material is vaporised).</summary>
    public double MolarMassKgMol;
    /// <summary>Gas species index of this material's vapour (see <see cref="MaterialTable.Species"/>), -1 for vacuum.</summary>
    public int VaporSpecies;

    public readonly bool IsEmpty => Phase == MaterialPhase.Empty;
    public readonly bool IsMovable => Phase is MaterialPhase.Powder or MaterialPhase.Liquid;
}

/// <summary>
/// Data-driven material table loaded from <c>data/materials.json</c>.
/// Index = material id; id 0 is vacuum.
/// </summary>
public sealed class MaterialTable
{
    public const string DefaultFileName = "materials.json";

    private readonly Material[] _materials;
    private readonly string[] _names;
    private readonly Dictionary<string, int> _byName = new(StringComparer.OrdinalIgnoreCase);

    private MaterialTable(Material[] materials, string[] names, int version, GasSpecies[] species)
    {
        _materials = materials;
        _names = names;
        Version = version;
        Species = species;
        for (int i = 0; i < names.Length; i++)
            _byName[names[i]] = i;
    }

    /// <summary>Version number from the file; a recording should be replayed with the same version (§7).</summary>
    public int Version { get; }
    public int Count => _materials.Length;

    /// <summary>
    /// Gas species of the coarse field: the "gases" list from the file, then one vapour
    /// species per non-empty material ("&lt;name&gt;-vapour").
    /// </summary>
    public GasSpecies[] Species { get; }

    public int SpeciesIndex(string name)
    {
        for (int i = 0; i < Species.Length; i++)
            if (string.Equals(Species[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>The flat table, indexed by id. Native code may borrow this array.</summary>
    public ReadOnlySpan<Material> All => _materials;

    public ref readonly Material this[int id] => ref _materials[id];

    public string Name(int id) => _names[id];

    public int IdOf(string name) => _byName.TryGetValue(name, out int id) ? id : -1;

    public int RequireId(string name) =>
        _byName.TryGetValue(name, out int id) ? id : throw new ArgumentException($"Unknown material '{name}'.", nameof(name));

    /// <summary>Load the default table from the data folder (see <see cref="DataPaths"/>).</summary>
    public static MaterialTable LoadDefault() => LoadFile(DataPaths.Find(DefaultFileName));

    public static MaterialTable LoadFile(string path) => Parse(File.ReadAllText(path), path);

    public static MaterialTable Parse(string json, string source = "<string>")
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        int version = root.TryGetProperty("version", out var v) ? v.GetInt32() : 0;
        var list = new List<Material>();
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vaporCv = new List<double>();
        var species = new List<GasSpecies>();
        if (root.TryGetProperty("gases", out var gases))
        {
            foreach (var g in gases.EnumerateArray())
            {
                string gname = g.GetProperty("name").GetString() ?? throw new JsonException($"{source}: gas without a name");
                double mm = Num(g, "molarMassKgMol");
                double cv = Num(g, "cvJKgK");
                if (mm <= 0 || cv <= 0) throw new JsonException($"{source}: gas '{gname}' needs positive molarMassKgMol and cvJKgK");
                species.Add(new GasSpecies(gname, mm, cv, Num(g, "conductivityWmK", 0.02), -1));
            }
        }
        foreach (var e in root.GetProperty("materials").EnumerateArray())
        {
            string name = e.GetProperty("name").GetString() ?? throw new JsonException($"{source}: material without a name");
            if (!seen.Add(name))
                throw new JsonException($"{source}: duplicate material '{name}'");
            var phase = ParsePhase(Str(e, "phase") ?? "solid", source, name);
            var m = new Material
            {
                Id = list.Count,
                Phase = phase,
                Structural = (byte)(Bool(e, "structural") ? 1 : 0),
                ColorRgba = ParseColor(Str(e, "color") ?? "#ff00ff"),
                DensityKgM3 = Num(e, "densityKgM3"),
                SpecificHeatJKgK = Num(e, "specificHeatJKgK"),
                ConductivityWmK = Num(e, "conductivityWmK"),
                Emissivity = Num(e, "emissivity"),
                MeltK = Num(e, "meltK", double.PositiveInfinity),
                BoilK = Num(e, "boilK", double.PositiveInfinity),
                LatentFusionJKg = Num(e, "latentFusionJKg"),
                LatentVaporJKg = Num(e, "latentVaporJKg"),
                BondStrengthPa = Num(e, "bondStrengthPa"),
                YoungsModulusPa = Num(e, "youngsModulusPa"),
                CreepThreshold = Num(e, "creepThreshold", 0.5),
                CreepTimeS = Num(e, "creepTimeS", double.PositiveInfinity),
                CreepExponent = Num(e, "creepExponent", 4),
                MolarMassKgMol = Num(e, "molarMassKgMol", 0.03),
                VaporSpecies = -1,
            };
            vaporCv.Add(Num(e, "vaporCvJKgK", 0));
            if (list.Count == 0 && phase != MaterialPhase.Empty)
                throw new JsonException($"{source}: material 0 must have phase 'empty' (vacuum)");
            if (list.Count > 0 && phase == MaterialPhase.Empty)
                throw new JsonException($"{source}: only material 0 may be empty ('{name}')");
            if (phase != MaterialPhase.Empty && (m.DensityKgM3 <= 0 || m.SpecificHeatJKgK <= 0))
                throw new JsonException($"{source}: '{name}' needs positive densityKgM3 and specificHeatJKgK");
            if (m.Structural != 0 && phase != MaterialPhase.Solid)
                throw new JsonException($"{source}: '{name}' is structural but not a solid");
            if (m.Structural != 0 && (m.BondStrengthPa <= 0 || m.YoungsModulusPa <= 0))
                throw new JsonException($"{source}: structural '{name}' needs positive bondStrengthPa and youngsModulusPa");
            list.Add(m);
            names.Add(name);
        }
        if (list.Count == 0)
            throw new JsonException($"{source}: no materials");
        if (list.Count > ushort.MaxValue)
            throw new JsonException($"{source}: too many materials");
        var mats = list.ToArray();
        for (int i = 1; i < mats.Length; i++)
        {
            double mm = mats[i].MolarMassKgMol;
            // Default vapour cv: monatomic ideal gas, 3/2 R / M.
            double cv = vaporCv[i] > 0 ? vaporCv[i] : 1.5 * GasSpecies.R / mm;
            mats[i].VaporSpecies = species.Count;
            species.Add(new GasSpecies(names[i] + "-vapour", mm, cv, 0.02, i));
        }
        return new MaterialTable(mats, names.ToArray(), version, species.ToArray());
    }

    private static MaterialPhase ParsePhase(string s, string source, string name) => s.ToLowerInvariant() switch
    {
        "empty" => MaterialPhase.Empty,
        "solid" => MaterialPhase.Solid,
        "powder" => MaterialPhase.Powder,
        "liquid" => MaterialPhase.Liquid,
        _ => throw new JsonException($"{source}: '{name}' has unknown phase '{s}'"),
    };

    private static uint ParseColor(string hex)
    {
        hex = hex.TrimStart('#');
        uint rgb = Convert.ToUInt32(hex, 16);
        return hex.Length == 8 ? rgb : (rgb << 8) | 0xFF;
    }

    private static string? Str(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.GetString() : null;
    private static bool Bool(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.GetBoolean();
    private static double Num(JsonElement e, string key, double fallback = 0) => e.TryGetProperty(key, out var v) ? v.GetDouble() : fallback;
}

/// <summary>A gas species of the coarse field (ideal gas). Blittable apart from the name.</summary>
public readonly record struct GasSpecies(string Name, double MolarMassKgMol, double CvJKgK, double ConductivityWmK, int SourceMaterial)
{
    /// <summary>Universal gas constant, J/(mol K).</summary>
    public const double R = 8.314462618;
    /// <summary>Specific gas constant, J/(kg K).</summary>
    public double SpecificR => R / MolarMassKgMol;
}

/// <summary>Finds files in the repository <c>data/</c> folder (copied next to the binaries at build time).</summary>
public static class DataPaths
{
    /// <summary>Path of a file under data/, searching next to the binaries and then upward from them.</summary>
    public static string Find(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string p = Path.Combine(dir.FullName, "data", relative);
            if (File.Exists(p))
                return p;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"data/{relative} not found next to or above {AppContext.BaseDirectory}");
    }

    public static string FindDirectory(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string p = Path.Combine(dir.FullName, "data", relative);
            if (Directory.Exists(p))
                return p;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"data/{relative} not found next to or above {AppContext.BaseDirectory}");
    }
}
