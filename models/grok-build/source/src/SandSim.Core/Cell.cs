using System.Runtime.InteropServices;

namespace SandSim.Core;

/// <summary>
/// One fine cell. Blittable, 16 bytes, explicit layout for a later native port. Temperature is a double
/// so heat exchange round-off stays far below the conservation audit's tolerance.
/// <c>component_id</c> is deliberately not here: it lives in a parallel array on the chunk
/// so the cellular automaton never has to touch it (architecture §2.2, §2.6).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct Cell
{
    /// <summary>K.</summary>
    public double Temperature;
    /// <summary>Index into the material table. 0 = empty / vacuum.</summary>
    public ushort MaterialId;
    /// <summary>See <see cref="CellFlags"/>.</summary>
    public ushort Flags;
    /// <summary>Non-zero if this cell belongs to a rigid shard (Phase 3b).</summary>
    public ushort BodyId;
    /// <summary>Bond / integrity damage, structural cells only (Phase 3).</summary>
    public ushort Damage;

    public readonly bool IsEmpty => MaterialId == MaterialIds.Vacuum;
}

public static class CellFlags
{
    public const ushort None = 0;
    public const ushort Structural = 1 << 0;
    public const ushort OnFire = 1 << 1;
}
