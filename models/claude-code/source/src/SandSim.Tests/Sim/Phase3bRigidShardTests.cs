using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>
/// 3b go / no-go: the snapped shard becomes a Box2D body and continues as a
/// rigid piece; powder in the same scene still uses CA.
/// </summary>
public class Phase3bRigidShardTests
{
    private readonly ITestOutputHelper _out;
    public Phase3bRigidShardTests(ITestOutputHelper output) => _out = output;

    private static readonly MaterialTable M = Phase1aSceneTests.Materials;

    /// <summary>Strike the plastic plate at mid-span (the 3a impulse), then detach what broke free.</summary>
    private (Simulation Sim, List<RigidBody> Bodies) SnapPlastic()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("plates-planet");
        var w = sim.World;
        var r = Phase3aFractureTests.PlateRect(w, 0.9, 0.02);
        var f = new FractureSolver(w, r.X0, r.Y0, r.X1, r.Y1);
        w.InjectedEnergyJ += f.ApplyImpulse(1.28, 0.91, 0.06, Phase3aFractureTests.ImpulseNs, -90);
        var res = f.Run(0.025);
        sim.CheckAudit("fracture");
        var groups = FractureSolver.BondedGroups(w, r.X0, r.Y0, r.X1, r.Y1);
        _out.WriteLine($"broken {res.BondsBroken}, groups: {string.Join(", ", groups.Select(g => $"{g.Count} cells x {g.Min(c => c.X)}..{g.Max(c => c.X)}"))}");
        var bodies = sim.DetachShards(r.X0, r.Y0, r.X1, r.Y1, eventId: 1);
        return (sim, bodies);
    }

    [Fact]
    public void SnappedShard_BecomesABox2DBody_AndFallsAsARigidPiece()
    {
        var (sim, bodies) = SnapPlastic();
        var w = sim.World;
        int plastic = M.RequireId("plastic"), sand = M.RequireId("sand");
        Assert.NotEmpty(bodies);
        var shard = bodies.OrderByDescending(b => b.Cells.Length).First();
        int cells0 = shard.Cells.Length, bonds0 = shard.InternalBondCount();
        var (x0, y0) = sim.Bodies.CentreOfMass(shard);
        var shape0 = shard.Cells.Select(c => (c.Lx, c.Ly)).OrderBy(p => p).ToArray();
        _out.WriteLine($"{bodies.Count} bodies; shard {cells0} cells, {bonds0} bonds, {shard.MassKg:G4} kg at ({x0:F3}, {y0:F3}), outline {shard.Outline.Count} vertices");
        Assert.True(cells0 >= 4);
        Assert.True(shard.Outline.Count >= 4);
        // Shadow cells carry the body id; the grid sees the shard as solid plastic.
        int shadows = 0;
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = 0; x < w.WidthCells; x++)
                if (w.CellAt(x, y).BodyId == shard.Id) { shadows++; Assert.Equal(plastic, w.MaterialAt(x, y)); }
        Assert.Equal(cells0, shadows);

        // Sand on the steel plate is CA powder: it slumps into a pile meanwhile.
        int sandCells = w.CountMaterial(sand);
        int sandTop0 = TopRow(w, sand);
        double maxSpeed = 0;
        for (int i = 0; i < 150; i++)
        {
            sim.Step(1.0 / 60);
            var (vx, vy) = sim.Bodies.Velocity(shard);
            maxSpeed = Math.Max(maxSpeed, Math.Sqrt(vx * vx + vy * vy));
        }
        var (x1, y1) = sim.Bodies.CentreOfMass(shard);
        var (fvx, fvy) = sim.Bodies.Velocity(shard);
        _out.WriteLine($"after 2.5 s: shard at ({x1:F3}, {y1:F3}), v=({fvx:F3}, {fvy:F3}), angle {sim.Bodies.Angle(shard):F3} rad, max speed {maxSpeed:F2} m/s; sand top row {sandTop0} -> {TopRow(w, sand)}");
        _out.WriteLine($"audit: checks {sim.Audit.Checks}, max energy balance {sim.Audit.MaxEnergyBalanceJ:G3} J, work from heat {sim.Bodies.WorkFromHeatJ:G3} J");

        // It fell about 0.6 m and came to rest on the steel plate (top at 0.38 m).
        Assert.True(y1 < y0 - 0.4, "the shard should have fallen");
        Assert.InRange(y1, 0.38, 0.38 + 0.2);
        Assert.True(Math.Sqrt(fvx * fvx + fvy * fvy) < 0.05, "the shard should be at rest on the plate");
        // Free fall over ~0.6 m: v = sqrt(2 g h) ~ 3.4 m/s, never more.
        Assert.InRange(maxSpeed, 2.5, Math.Sqrt(2 * 9.81 * (y0 - 0.38)) + 0.1);
        // Rigid: same cells, same local shape, same internal bonds.
        Assert.Equal(cells0, shard.Cells.Length);
        Assert.Equal(shape0, shard.Cells.Select(c => (c.Lx, c.Ly)).OrderBy(p => p).ToArray());
        Assert.Equal(bonds0, shard.InternalBondCount());
        // Its shadow is back in the grid at the new place, still body cells, the same count give or take rotation sampling.
        var shadowY = new List<int>();
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = 0; x < w.WidthCells; x++)
                if (w.CellAt(x, y).BodyId == shard.Id) shadowY.Add(y);
        Assert.InRange(shadowY.Count, cells0 * 9 / 10, cells0 * 11 / 10);
        Assert.True(shadowY.Min() > w.WorldToCell(0, 0.6).Y);

        // The sand stayed CA powder: never a body, slumped from its block, all cells kept.
        Assert.Equal(sandCells, w.CountMaterial(sand));
        Assert.True(TopRow(w, sand) > sandTop0, "the sand block should have slumped");
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = 0; x < w.WidthCells; x++)
                if (w.MaterialAt(x, y) == sand) Assert.Equal(0, w.CellAt(x, y).BodyId);

        Assert.Equal(0, sim.Audit.Violations);
    }

    [Fact]
    public void Detach_ConservesMassAndEnergy_AndTinyPiecesBecomeDebris()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("plates-planet");
        var w = sim.World;
        var (m0, e0) = sim.Totals();
        int plastic = M.RequireId("plastic");
        // Cut a 10x2 piece and a 1x2 sliver out of the plastic plate by hand.
        var r = Phase3aFractureTests.PlateRect(w, 0.9, 0.02);
        void CutColumn(int x) { for (int y = r.Y0; y <= r.Y1; y++) for (int dy = -1; dy <= 1; dy++) w.BreakBond(x, y, 1, dy); }
        CutColumn(100); CutColumn(110); CutColumn(111);
        var bodies = sim.DetachShards(r.X0, r.Y0, r.X1, r.Y1);
        var b = Assert.Single(bodies);
        Assert.Equal(20, b.Cells.Length);
        Assert.Equal(20 * w.CellMass(plastic), b.MassKg, 9);
        // The sliver (2 cells) became debris: the CA moves it.
        Assert.True((w.CellAt(111, r.Y0).Flags & CellFlags.Debris) != 0);
        var (m1, e1) = sim.Totals();
        Assert.Equal(m0, m1, 9);
        Assert.True(Math.Abs(e1 - e0) < 1e-3, $"energy changed by {e1 - e0} J"); // float32 Box2D pose vs. the grid centre
        Assert.True(e1 <= e0 + 1e-3);
        for (int i = 0; i < 60; i++) sim.Step(1.0 / 60);
        Assert.NotEqual(plastic, w.MaterialAt(111, r.Y0)); // the debris fell
        Assert.Equal(0, sim.Audit.Violations);
        Assert.True(sim.Totals().EnergyJ <= e0 + 1e-6 * Math.Abs(e0));
    }

    private static int TopRow(World w, int material)
    {
        for (int y = 0; y < w.HeightCells; y++)
            for (int x = 0; x < w.WidthCells; x++)
                if (w.MaterialAt(x, y) == material) return y;
        return -1;
    }
}
