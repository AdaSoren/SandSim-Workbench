using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.GrokBuild;
using Xunit;

namespace SandSim.Tests.Harness;

/// <summary>Round 2: from Phase 6 a sub-cell projectile is launched by refining around its path, not refused.</summary>
public class GrokBuildRefineTests
{
    private static ProjectileSpec Slug(double diameterM) => new()
    {
        Shape = ProjectileShape.Circle, RadiusM = diameterM / 2, Material = "steel", SpeedMs = 600, DirectionDeg = 0,
        Start = StartMode.DistanceBeforeTarget, TargetXM = 1.20, TargetYM = 0.64, StartDistanceM = 0.05,
    };

    [Fact]
    public void SubCellBullet_RefinesAroundItsPath_HitsTheHull_AndBooksEverything()
    {
        using var sim = new GrokBuildHarness();
        sim.LoadScene("hull-section"); // 1 cm cells
        sim.RefinedMaxSteps = 300; // keeps the test to a minute or so; the hit is over in the first ~100 steps
        var start = sim.ReadAudit();
        Assert.True(sim.TryLaunchEvent(Slug(0.008), out int id, out string? err), err); // 8 mm: < 1 cell across
        var win = Assert.Single(sim.RefinedWindows);
        Assert.Equal(4, win.K); // 2.5 mm fine cells: the slug is 3.2 fine cells across
        Assert.True(win.Contains(115, 64) && win.Contains(121, 64)); // the path and the wall at the hit
        Assert.True((win.X1 - win.X0) * (win.Y1 - win.Y0) < 0.2 * sim.Grid.Width * sim.Grid.Height); // only around the path
        Assert.True(sim.ReadAudit().InjectedMassKg > 0);
        var a0 = sim.ReadAudit();
        Assert.True(Math.Abs(a0.MassKg - (start.MassKg + a0.InjectedMassKg)) <= 1e-9 * a0.MassKg, "refining changed the mass");

        // The slug shows on the view grid (downsampled), and inspecting it says it is refined.
        var mat = new float[sim.Grid.CellCount];
        Assert.True(sim.ReadOverlay(OverlayKind.Material, mat));
        int steel = sim.Materials.Single(m => m.Name == "Wall").Id;
        Assert.Contains(Enumerable.Range(110, 10), x => mat[64 * sim.Grid.Width + x] == steel);
        Assert.Equal(4, sim.InspectCell(121, 64).RefineFactor);
        var rects = new List<DebugRect>();
        sim.ReadDebugRects(rects);
        Assert.Contains(rects, r => r.Kind == DebugRectKind.RefinedWindow);

        double t = 0;
        while (t < 0.2 && sim.Events.Any(e => e.State == EventState.Running)) { Assert.Equal(StepStatus.Ok, sim.Step(0.002).Status); t += 0.002; }
        var ev = sim.Events.Single(e => e.Id == id);
        Assert.NotEqual(EventState.Running, ev.State); // settled or handed off at the step cap
        Assert.NotNull(sim.GetEventFrame(id, EventFrameWhich.First));
        Assert.NotNull(sim.GetEventFrame(id, EventFrameWhich.Last));
        var m = new Dictionary<string, double>();
        sim.ReadMetrics(m);
        Assert.True(m["bonds_broken_frac_hull"] > 0, "the hull should lose bonds where the slug hit");
        Assert.True(m["bonds_broken_frac_hull"] < 0.05, "only locally");
        Assert.Equal(1, m["refined_windows"]); // damaged: stays fine
        // A few more slow steps (gas coupling across the window edge, audited), then the books.
        for (int i = 0; i < 5; i++) Assert.Equal(StepStatus.Ok, sim.Step(0.1).Status);
        var a = sim.ReadAudit();
        Assert.True(Math.Abs(a.MassKg - (start.MassKg + a.InjectedMassKg)) <= 1e-9 * a.MassKg, "mass drift");
        Assert.True(a.EnergyJ - (start.EnergyJ + a.InjectedEnergyJ) <= 1e-6 * Math.Abs(a.EnergyJ), "energy created");
    }

    [Fact]
    public void TooSmallEvenRefined_OrALaserIntoAWindow_IsRefusedWithAReason()
    {
        using var sim = new GrokBuildHarness();
        sim.LoadScene("hull-section");
        var tiny = Slug(0.0004); // 0.4 mm: 0.64 fine cells even at 16x
        Assert.False(sim.TryLaunchEvent(tiny, out _, out string? err));
        Assert.Contains("too small even refined 16x", err);
        Assert.Empty(sim.RefinedWindows);
        // An 8 mm pellet in open space opens a window; a laser through it is refused (not yet supported).
        var pellet = new ProjectileSpec { Shape = ProjectileShape.Circle, RadiusM = 0.004, Material = "plastic", SpeedMs = 50, DirectionDeg = 0,
            Start = StartMode.Position, StartXM = 0.3, StartYM = 0.05 };
        Assert.True(sim.TryLaunchEvent(pellet, out _, out err), err);
        Assert.Equal(4, Assert.Single(sim.RefinedWindows).K);
        var laser = new LaserSpec { OriginXM = 0.05, OriginYM = 0.05, DirectionDeg = 0, PowerW = 1e6, BeamWidthM = 0.01, PulseDurationS = 0.01 };
        Assert.False(sim.TryLaunchEvent(laser, out _, out err));
        Assert.Contains("refined window", err);
    }
}
