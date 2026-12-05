using System;
using System.Runtime.InteropServices;

namespace SandSim.Core;

/// <summary>A gas species in the coarse field. Blittable.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct Species
{
    /// <summary>kg/mol.</summary>
    public float MolarMass;
    /// <summary>Specific heat at constant volume, J/(kg·K).</summary>
    public float Cv;
    /// <summary>Material this is the vapour of, or 0 for background air.</summary>
    public ushort SourceMaterialId;
    private ushort _pad;
}

/// <summary>
/// Gas species table: index 0 is air; index i (1 ≤ i &lt; material count) is the vapour species of
/// material i, so a vaporised cell's mass can be added to its own species (architecture §2.3).
/// </summary>
public sealed class SpeciesTable
{
    public const int Air = 0;
    public const double GasConstant = 8.314462618; // J/(mol·K)

    private readonly Species[] _species;
    private readonly string[] _names;

    public int Count => _species.Length;
    public ref readonly Species this[int id] => ref _species[id];
    public string NameOf(int id) => _names[id];
    public ReadOnlySpan<Species> AsSpan() => _species;

    public SpeciesTable(Species[] species, string[] names)
    {
        _species = (Species[])species.Clone();
        _names = (string[])names.Clone();
    }

    /// <summary>Vapour species index for a material.</summary>
    public static int VapourOf(ushort materialId) => materialId;

    /// <summary>Air plus one vapour species per non-empty material, from the material table's data.</summary>
    public static SpeciesTable CreateDefault(MaterialTable materials)
    {
        var s = new Species[materials.Count];
        var n = new string[materials.Count];
        s[Air] = new Species { MolarMass = (float)materials.Air.MolarMass, Cv = (float)materials.Air.Cv };
        n[Air] = materials.Air.Name;
        for (int i = 1; i < materials.Count; i++)
        {
            var v = materials.Vapours[i];
            n[i] = v.Name;
            s[i] = new Species { MolarMass = (float)v.MolarMass, Cv = (float)v.Cv, SourceMaterialId = (ushort)i };
        }
        return new SpeciesTable(s, n);
    }
}
