namespace SandSim.Core;

/// <summary>The four owned bond directions: +x, +y, (+x,+y), (−x,+y). With the reverse bonds owned by
/// neighbours, every structural cell is bonded to all 8 neighbours.</summary>
public static class BondDirs
{
    public const int Count = 4;
    public static readonly int[] Dx = { 1, 0, 1, -1 };
    public static readonly int[] Dy = { 0, 1, 1, 1 };
    public static bool IsDiagonal(int bit) => bit >= 2;
}
