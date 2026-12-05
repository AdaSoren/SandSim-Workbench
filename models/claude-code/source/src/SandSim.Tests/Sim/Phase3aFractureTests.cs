using System;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>
/// 3a go / no-go: a thin plastic plate snaps under a given impulse; a thicker
/// steel plate, same impulse, does not. (No Box2D.)
/// </summary>
public class Phase3aFractureTests
{
    private readonly ITestOutputHelper _out;
    public Phase3aFractureTests(ITestOutputHelper output) => _out = output;

    private static readonly MaterialTable M = Phase1aSceneTests.Materials;

    /// <summary>The impulse used for both plates, N·s, straight down at mid-span over a 6 cm radius.</summary>
    internal const double ImpulseNs = 300;

    internal static (int X0, int Y0, int X1, int Y1) PlateRect(World w, double bottomM, double thicknessM)
    {
        var (x0, y0) = w.WorldToCell(0.18, bottomM + thicknessM - 1e-6);
        var (x1, y1) = w.WorldToCell(2.38 - 1e-6, bottomM + 1e-6);
        return (x0, y0, x1, y1);
    }

    private (FractureResult R, int Groups, bool EndsConnected) Strike(Simulation sim, (int X0, int Y0, int X1, int Y1) r, double midYm)
    {
        var w = sim.World;
        var f = new FractureSolver(w, r.X0, r.Y0, r.X1, r.Y1);
        double ke = f.ApplyImpulse(1.28, midYm, 0.06, ImpulseNs, -90);
        w.InjectedEnergyJ += ke; // the impulse is an external input
        var res = f.Run(0.025);
        sim.CheckAudit("fracture"); // throws on mass change or energy gain
        var groups = FractureSolver.BondedGroups(w, r.X0, r.Y0, r.X1, r.Y1);
        var left = groups.FindIndex(g => g.Contains((r.X0, r.Y0)));
        var right = groups.FindIndex(g => g.Contains((r.X1, r.Y1)));
        _out.WriteLine($"nodes {res.Nodes}, bonds {res.BondsAtStart}, broken {res.BondsBroken}, groups {groups.Count}, peak strain/failure {res.MaxStrainRatio:F2}, KE {ke:G3} J -> heat {res.HeatJ:G3} J");
        return (res, groups.Count, left == right);
    }

    [Fact]
    public void ThinPlasticPlate_Snaps_UnderTheImpulse()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("plates");
        var w = sim.World;
        var r = PlateRect(w, 0.9, 0.02);
        Assert.All(Enumerable.Range(r.X0, r.X1 - r.X0 + 1), x => Assert.Equal("plastic", w.Report(x, r.Y0).MaterialName));
        var (res, groups, endsConnected) = Strike(sim, r, 0.91);
        Assert.True(res.BondsBroken > 0);
        Assert.True(groups >= 2, "the plate should have broken into pieces");
        Assert.False(endsConnected, "the two supports should no longer be joined through the plate");
        Assert.True(res.MaxStrainRatio > 1);
        // Broken bonds show as damage; all impulse energy ended as heat.
        Assert.Contains(Enumerable.Range(r.X0, r.X1 - r.X0 + 1), x => w.CellAt(x, r.Y0).Damage > 0 || w.CellAt(x, r.Y1).Damage > 0);
        Assert.Equal(res.InjectedEnergyJ, res.HeatJ, 6);
        Assert.Equal(0, sim.Audit.Violations);
    }

    [Fact]
    public void ThickSteelPlate_SameImpulse_DoesNotSnap()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("plates");
        var w = sim.World;
        var r = PlateRect(w, 0.3, 0.08);
        Assert.Equal("steel", w.Report((r.X0 + r.X1) / 2, (r.Y0 + r.Y1) / 2).MaterialName);
        int bondsBefore = w.CountBonds(2);
        var (res, groups, endsConnected) = Strike(sim, r, 0.34);
        Assert.Equal(0, res.BondsBroken);
        Assert.Equal(1, groups);
        Assert.True(endsConnected);
        Assert.True(res.MaxStrainRatio < 0.6, $"steel should stay well below failure, peak ratio {res.MaxStrainRatio}");
        Assert.Equal(bondsBefore, w.CountBonds(2));
        Assert.Equal(0, sim.Audit.Violations);
    }

    [Fact]
    public void BondLattice_IsBuiltFromTheMaterialTable()
    {
        var w = Phase2aGasFieldTests.Library.Build("plates");
        var plastic = w.Components.Single(c => c.Tag == "plastic_plate");
        var steel = w.Components.Single(c => c.Tag == "steel_plate");
        // Every interior cell of a plate has its 8 bonds; the lattice is per object.
        // Owned bonds per cell: 4 (right, down, two diagonals) except on the bottom row (right only).
        Assert.True(plastic.InitialBondCount > 2 * plastic.InitialCellCount);  // 2 rows: ~2.5 per cell
        Assert.True(steel.InitialBondCount > 3 * steel.InitialCellCount);      // 8 rows: ~3.6 per cell
        Assert.Equal(plastic.InitialBondCount, w.CountBonds(plastic.Id));
        Assert.Equal(steel.InitialBondCount, w.CountBonds(steel.Id));
        var r = PlateRect(w, 0.3, 0.08);
        Assert.True(w.Bonded(r.X0 + 5, r.Y0 + 2, 1, 1));
        // Anchors are flagged; non-structural materials (powder) never join the lattice.
        Assert.True((w.CellAt(r.X0, r.Y0).Flags & CellFlags.Anchored) != 0);
        Assert.False((w.CellAt(r.X0 + 50, r.Y0).Flags & CellFlags.Anchored) != 0);
        int sand = M.RequireId("sand");
        w.SetCell(100, 10, sand);
        w.SetCell(101, 10, sand);
        Assert.Equal(0, w.Bonds[w.Index(100, 10)]);
        var f = new FractureSolver(w, 90, 5, 110, 15);
        Assert.Equal(0, f.NodeCount);
    }

    [Fact]
    public void StrongerImpulse_BreaksMore_AndBrokenBondsStayBroken()
    {
        int Broken(double j)
        {
            var w = Phase2aGasFieldTests.Library.Build("plates");
            var r = PlateRect(w, 0.9, 0.02);
            var f = new FractureSolver(w, r.X0, r.Y0, r.X1, r.Y1);
            f.ApplyImpulse(1.28, 0.91, 0.06, j, -90);
            f.Run(0.025);
            // A second solve over the same lattice does not heal anything.
            var f2 = new FractureSolver(w, r.X0, r.Y0, r.X1, r.Y1);
            Assert.True(f2.SpringCount <= f.SpringCount);
            return f.SpringCount - f2.SpringCount;
        }
        int low = Broken(40), high = Broken(ImpulseNs);
        Assert.Equal(0, low);
        Assert.True(high > 0);
    }
}
