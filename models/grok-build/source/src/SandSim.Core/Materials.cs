using System;
using System.Runtime.InteropServices;

namespace SandSim.Core;

/// <summary>Default phase of a material. Solvers switch on this data, never on a material id.</summary>
public enum MaterialPhase : byte
{
    Empty = 0,
    Solid = 1,
    Powder = 2,
    Liquid = 3,
    Gas = 4,
}

/// <summary>
/// One row of the material table. Blittable, explicit field order, SI units.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct Material
{
    /// <summary>kg/m³. Mass of a cell is Density × cell area (2D, unit depth of 1 m).</summary>
    public float Density;
    /// <summary>K.</summary>
    public float MeltingPointK;
    /// <summary>K.</summary>
    public float BoilingPointK;
    /// <summary>J/(kg·K).</summary>
    public float HeatCapacity;
    /// <summary>W/(m·K).</summary>
    public float ThermalConductivity;
    /// <summary>0–1.</summary>
    public float Emissivity;
    /// <summary>Bond (tensile) strength, Pa. A bond breaks when its strain exceeds BondStrength / YoungsModulus.</summary>
    public float BondStrength;
    /// <summary>Young's modulus, Pa (bond stiffness, structural materials).</summary>
    public float YoungsModulus;
    /// <summary>Packed display colour, R in the low byte (matches SimFramebuffer byte order).</summary>
    public uint ColorRgba;
    public MaterialPhase Phase;
    /// <summary>1 if the material participates in the bond lattice.</summary>
    public byte Structural;
    /// <summary>Ductile failure strain in 0.1 % units (150 = 15 %). 0 = brittle: bonds break at the yield strain
    /// BondStrength / YoungsModulus. Above that, a ductile bond flows plastically (its rest length follows)
    /// until its total strain reaches this value. Fills the old padding, so the row stays 40 bytes.</summary>
    public ushort FailureStrainPermille;

    public readonly double FailureStrain => FailureStrainPermille / 1000.0;

    public readonly bool IsStructural => Structural != 0;

    public static uint Rgba(byte r, byte g, byte b, byte a = 255)
        => (uint)(r | (g << 8) | (b << 16) | (a << 24));
}

/// <summary>Well-known ids of the shipped <c>data/materials.json</c> (scene authoring only; solvers never switch on
/// them). Id 0 is always vacuum. A test checks the file still matches.</summary>
public static class MaterialIds
{
    public const ushort Vacuum = 0;
    public const ushort Wall = 1;
    public const ushort Sand = 2;
    public const ushort Water = 3;
    public const ushort Plastic = 4;
    public const ushort Aluminium = 5;
    // Added with the modular-ship scene (post-run tools work, not part of Grok Build's scored run).
    public const ushort Titanium = 6;
    public const ushort Composite = 7;
    public const ushort Insulation = 8;
    public const ushort Copper = 9;
    public const ushort Niobium = 10;
    public const ushort Strap = 11;
    public const ushort Lox = 12;
    public const ushort Lh2 = 13;
}

/// <summary>Data-driven, versioned material table. Index 0 is reserved for empty / vacuum.</summary>
public sealed class MaterialTable
{
    private readonly Material[] _materials;
    private readonly string[] _names;

    public int Version { get; }
    public int Count => _materials.Length;

    /// <summary>Vapour species data per material (index = material id; unused for id 0), and the background air.</summary>
    internal VapourData[] Vapours { get; init; } = Array.Empty<VapourData>();
    internal VapourData Air { get; init; } = new("Air", 0.02897, 718);

    public MaterialTable(int version, Material[] materials, string[] names)
    {
        if (materials.Length == 0 || materials[0].Phase != MaterialPhase.Empty)
            throw new ArgumentException("Material 0 must be the empty / vacuum material.", nameof(materials));
        if (names.Length != materials.Length)
            throw new ArgumentException("One name per material is required.", nameof(names));
        Version = version;
        _materials = (Material[])materials.Clone();
        _names = (string[])names.Clone();
    }

    public ref readonly Material this[int id] => ref _materials[id];

    public string NameOf(int id) => _names[id];

    /// <summary>Read-only view of the flat table, e.g. to hand to a native kernel.</summary>
    public ReadOnlySpan<Material> AsSpan() => _materials;

    /// <summary>The default table, loaded from <c>data/materials.json</c> at startup (<see cref="MaterialData.LoadDefault"/>).</summary>
    public static MaterialTable CreateDefault() => MaterialData.LoadDefault();
}
