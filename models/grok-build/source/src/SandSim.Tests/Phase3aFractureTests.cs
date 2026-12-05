using System.Linq;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>3a go / no-go: a thin plastic plate snaps under a given impulse; a thicker steel plate,
/// same impulse, does not. (No Box2D.)</summary>
public class Phase3aFractureTests
{
    /// <summary>Impulse per metre of depth, N·s/m (e.g. 1 kg/m striking at 150 m/s).</summary>
    public const double Impulse = 150.0;

    internal static (World world, FractureSolver.Result result, int bonds) StrikePlate(ushort material, int thickness)
    {
        // 0.8 m plate at 1 cm cells, held at both ends (4-cell supports), struck in the middle.
        var world = new World(2, 1, 0.01, MaterialTable.CreateDefault());
        var plate = world.Components.Add(1, "plate");
        SceneBuilder.FillRect(world, 20, 30, 100, 30 + thickness, material, plate.Id);
        int bonds = world.BuildBonds(0, 0, world.WidthInCells, world.HeightInCells);
        world.SnapshotComponentInitials();
        var solver = new FractureSolver(world, 0, 0, world.WidthInCells, world.HeightInCells, (x, y) => x < 24 || x >= 96);
        solver.ApplyImpulse(58, 30, 62, 30 + thickness, 0, Impulse);
        var result = solver.Run(0.003);
        return (world, result, bonds);
    }

    private static bool SupportsConnected(World world)
    {
        var groups = FractureSolver.BondedGroups(world, 0, 0, world.WidthInCells, world.HeightInCells);
        return groups.Any(g => g.Contains((20, 30)) && g.Contains((99, 30)));
    }

    [Fact]
    public void ThinPlasticPlate_SnapsUnderTheImpulse()
    {
        var (world, r, bonds) = StrikePlate(MaterialIds.Plastic, thickness: 2);
        Assert.True(r.BrokenBonds > 0);
        Assert.Equal(bonds - r.BrokenBonds, world.CountBonds());
        Assert.False(SupportsConnected(world), "plate should be broken through between its supports");
        Assert.True(FractureSolver.BondedGroups(world, 0, 0, 256, 64).Count >= 2);
        // Damage is recorded on the cells along the break.
        Assert.Contains(Enumerable.Range(20, 80), x => world.GetCell(x, 30).Damage > 0 || world.GetCell(x, 31).Damage > 0);
        // Mechanical energy never exceeded what the impulse injected.
        Assert.True(r.MaxMechanicalEnergy <= r.InjectedEnergy * (1 + 1e-9));
    }

    [Fact]
    public void ThickerSteelPlate_SameImpulse_DoesNotSnap()
    {
        var (world, r, bonds) = StrikePlate(MaterialIds.Wall, thickness: 6);
        Assert.Equal(0, r.BrokenBonds);
        Assert.Equal(bonds, world.CountBonds());
        Assert.True(SupportsConnected(world));
        Assert.Single(FractureSolver.BondedGroups(world, 0, 0, 256, 64));
        Assert.True(r.MaxMechanicalEnergy <= r.InjectedEnergy * (1 + 1e-9));
        Assert.True(r.FinalMechanicalEnergy < r.InjectedEnergy); // damped, nothing created
    }

    [Fact]
    public void BondLattice_IsBuiltOnStructuralCellsOnly_AndCountedPerComponent()
    {
        var world = new World(1, 1, 0.01, MaterialTable.CreateDefault());
        var c = world.Components.Add(1, "plate");
        SceneBuilder.FillRect(world, 10, 10, 20, 12, MaterialIds.Plastic, c.Id); // 10×2 structural
        SceneBuilder.FillRect(world, 10, 12, 20, 14, MaterialIds.Sand);          // powder below: no bonds
        int n = world.BuildBonds(0, 0, 64, 64);
        // 10×2 block, 8-neighbour lattice: horizontal 9·2 + vertical 10 + diagonals 2·9 = 46.
        Assert.Equal(46, n);
        Assert.Equal(0, world.GetBonds(15, 12));
        world.SnapshotComponentInitials();
        Assert.Equal(46, world.Components[c.Id].InitialBondCount);
        Assert.True(world.Materials[MaterialIds.Plastic].IsStructural);
        Assert.False(world.Materials[MaterialIds.Sand].IsStructural);
    }

    [Fact]
    public void FractureStep_UsesACflLimitedTimestep()
    {
        var (_, r, _) = StrikePlate(MaterialIds.Wall, 6);
        double c = System.Math.Sqrt(2.0e11 / 7850);
        Assert.True(r.Dt <= 0.01 / c, $"dt {r.Dt:E2}");
    }
}
