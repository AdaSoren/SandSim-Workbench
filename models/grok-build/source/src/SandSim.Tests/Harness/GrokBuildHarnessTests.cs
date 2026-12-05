using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.GrokBuild;
using Xunit;

namespace SandSim.Tests.Harness;

/// <summary>The Grok Build adapter drives the sim's own event/slow layers and books every input.</summary>
public class GrokBuildHarnessTests
{
    private static StepResult RunUntilQuiet(ISimHarness sim, double maxT, double dt = 0.001)
    {
        StepResult r = default;
        while (sim.SimTime < maxT)
        {
            r = sim.Step(dt);
            Assert.Equal(StepStatus.Ok, r.Status);
            if (sim.Events.All(e => e.State != EventState.Running)) break;
        }
        return r;
    }

    private static void AssertNoEnergyCreated(ISimHarness sim, AuditTotals start)
    {
        var a = sim.ReadAudit();
        Assert.True(a.EnergyJ - (start.EnergyJ + a.InjectedEnergyJ) <= 1e-6 * System.Math.Abs(a.EnergyJ),
            $"energy {a.EnergyJ} > start {start.EnergyJ} + injected {a.InjectedEnergyJ}");
        Assert.True(System.Math.Abs(a.MassKg - (start.MassKg + a.InjectedMassKg)) <= 1e-9 * a.MassKg, "mass drift");
    }

    [Fact]
    public void Materials_ComeFromTheSim_WithVacuumAtZero()
    {
        using var sim = new GrokBuildHarness();
        Assert.Equal("vacuum", sim.Materials[0].Name.ToLowerInvariant());
        Assert.Contains(sim.Materials, m => m.Name.ToLowerInvariant() == "aluminium");
        Assert.Equal(sim.World.WidthInCells, sim.Grid.Width);
    }

    [Fact]
    public void Bullet_IntoPlate_DamagesIt_AndBooksItsMassAndEnergy()
    {
        using var sim = new GrokBuildHarness();
        sim.LoadScene("bullet-plate");
        var start = sim.ReadAudit();
        var spec = new ProjectileSpec
        {
            Shape = ProjectileShape.Rectangle, LengthM = 0.03, WidthM = 0.03, Material = "steel", SpeedMs = 300,
            DirectionDeg = 0, Start = StartMode.DistanceBeforeTarget, TargetXM = 1.20, TargetYM = 0.635, StartDistanceM = 0.085,
        };
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        Assert.True(sim.ReadAudit().InjectedMassKg > 0);
        RunUntilQuiet(sim, 0.2);
        var ev = sim.Events.Single(e => e.Id == id);
        Assert.Equal(EventState.Settled, ev.State);
        Assert.True(ev.HasLastFrame);
        Assert.NotNull(sim.GetEventFrame(id, EventFrameWhich.Last));
        var m = new System.Collections.Generic.Dictionary<string, double>();
        sim.ReadMetrics(m);
        Assert.True(m["bonds_broken_frac_plate"] > 0, "the plate should lose bonds");
        AssertNoEnergyCreated(sim, start);
    }

    [Fact]
    public void Laser_OnPlate_HeatsIt_AsInjectedEnergy()
    {
        using var sim = new GrokBuildHarness();
        sim.LoadScene("laser-plate");
        var start = sim.ReadAudit();
        var spec = new LaserSpec { OriginXM = 0.2, OriginYM = 0.655, DirectionDeg = 0, PowerW = 1e7, BeamWidthM = 0.01, PulseDurationS = 2e-3 };
        Assert.True(sim.TryLaunchEvent(spec, out _, out string? err), err);
        RunUntilQuiet(sim, 0.1);
        var a = sim.ReadAudit();
        Assert.True(a.InjectedEnergyJ > 0);
        var t = new float[sim.Grid.CellCount];
        Assert.True(sim.ReadOverlay(OverlayKind.Temperature, t));
        Assert.True(t.Where(v => !float.IsNaN(v)).Max() > 303, "the lit face should warm (20 kJ into a 1 cm column)");
        AssertNoEnergyCreated(sim, start);
    }

    [Fact]
    public void Refusals_ExplainWhy()
    {
        using var sim = new GrokBuildHarness();
        sim.LoadScene("bullet-plate");
        var p = new ProjectileSpec { Material = "steel", SpeedMs = 100, Start = StartMode.Position, StartXM = 0.5, StartYM = 0.6, RadiusM = 0.03, MassKg = 1 };
        Assert.False(sim.TryLaunchEvent(p, out _, out string? err));
        Assert.Contains("massKg", err);
        p.MassKg = null; p.Material = "sand";
        Assert.False(sim.TryLaunchEvent(p, out _, out err));
        Assert.Contains("structural", err);
        p.Material = "aluminium"; p.StartXM = 1.21; // inside the plate
        Assert.False(sim.TryLaunchEvent(p, out _, out err));
        Assert.Contains("overlaps", err);
        var miss = new LaserSpec { OriginXM = 0.2, OriginYM = 0.2, DirectionDeg = 180, PowerW = 1e6 };
        Assert.False(sim.TryLaunchEvent(miss, out _, out err));
        Assert.Contains("no matter", err);
        Assert.Empty(sim.Events);
        var off = new ProjectileSpec { Material = "steel", SpeedMs = 100, Start = StartMode.DistanceBeforeTarget, TargetXM = 0, TargetYM = 0, StartDistanceM = 1, RadiusM = 0.15 };
        Assert.False(sim.TryLaunchEvent(off, out _, out err));
        Assert.Contains("outside the scene", err);
        Assert.DoesNotContain("smaller than one cell", err);
    }

    [Fact]
    public void Brush_EditsAreBookedAsInjected()
    {
        using var sim = new GrokBuildHarness();
        sim.LoadScene("pressurised-ship");
        var start = sim.ReadAudit();
        int n = sim.Paint(PaintOp.Vacuum(16 + 1, 96, 3)); // a hole in the left hull wall
        Assert.True(n > 0);
        Assert.True(sim.ReadAudit().InjectedMassKg < 0);
        n = sim.Paint(PaintOp.Heat(128, 16 + 1, 2, 500));
        Assert.True(n > 0);
        for (int i = 0; i < 5; i++) Assert.Equal(StepStatus.Ok, sim.Step(0.1).Status);
        var m = new System.Collections.Generic.Dictionary<string, double>();
        sim.ReadMetrics(m);
        Assert.True(m["vented_mass_kg"] + m["off_scene_mass_kg"] > 0, "air should leak through the hole");
        AssertNoEnergyCreated(sim, start);
    }

    [Fact]
    public void LauncherDefaults_LaunchOnEveryScene_AndTheHullShotHits()
    {
        using var sim = new GrokBuildHarness();
        foreach (var scene in sim.Scenes)
        {
            sim.LoadScene(scene.Id);
            var p = new ProjectileSpec { Name = "projectile", Material = "steel", SpeedMs = 300 };
            var l = new LaserSpec();
            var b = new BlastSpec();
            LauncherDefaults.Apply(p, l, b, sim.Grid, (x, y) => sim.InspectCell(x, y).MaterialId != 0);
            Assert.True(sim.TryLaunchEvent(p, out int id, out string? err), $"{scene.Id}: {err}");
            Assert.True(id > 0);
            // Leave a clean scene for the next iteration.
            sim.LoadScene(scene.Id);
        }

        sim.LoadScene("hull-section");
        var start = sim.ReadAudit();
        var slug = new ProjectileSpec { Name = "slug", Material = "steel", SpeedMs = 500 };
        LauncherDefaults.Apply(slug, new LaserSpec(), new BlastSpec(), sim.Grid, (x, y) => sim.InspectCell(x, y).MaterialId != 0);
        Assert.True(sim.TryLaunchEvent(slug, out _, out string? e2), e2);
        RunUntilQuiet(sim, 0.2);
        var m = new System.Collections.Generic.Dictionary<string, double>();
        sim.ReadMetrics(m);
        Assert.True(m.GetValueOrDefault("bonds_broken_frac_hull", 0) > 0
                    || m.GetValueOrDefault("shards", 0) > 0
                    || m.GetValueOrDefault("off_scene_mass_kg", 0) > 0,
            "default launcher values should produce a visible hit on hull-section");
        AssertNoEnergyCreated(sim, start);
    }

    [Fact]
    public void Rectangle30By10cm_LaunchesOnEverySceneWithCellsAtMost10cm()
    {
        using var sim = new GrokBuildHarness();
        foreach (var scene in sim.Scenes)
        {
            sim.LoadScene(scene.Id);
            Assert.True(sim.Grid.CellSizeM <= 0.1, scene.Id);
            var p = new ProjectileSpec
            {
                Shape = ProjectileShape.Rectangle, LengthM = 0.3, WidthM = 0.1,
                Material = "steel", SpeedMs = 300, DirectionDeg = 0,
                Start = StartMode.DistanceBeforeTarget,
            };
            var l = new LaserSpec();
            var b = new BlastSpec();
            LauncherDefaults.Apply(p, l, b, sim.Grid, (x, y) => sim.InspectCell(x, y).MaterialId != 0);
            // Apply may bump size; restore the 0.3 × 0.1 m Jon typed, keeping the aimed start.
            p.LengthM = 0.3; p.WidthM = 0.1;
            Assert.True(sim.TryLaunchEvent(p, out _, out string? err), $"{scene.Id}: {err}");
            sim.LoadScene(scene.Id);
        }
    }
}
