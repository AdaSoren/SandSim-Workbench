using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>The planet-city multi-scale scene (docs/planet-city-scene.md): file, scenarios, and native loads.</summary>
public class PlanetCitySceneTests
{
    internal static SceneSpec Spec => V2.Scenes.Single(s => s.Id == "planet-city");
    internal static readonly string[] ScenarioNames = { "planet-city-small-hit", "planet-city-big-hit" };

    [Fact]
    public void Scene_is_valid_and_spans_the_intended_scales()
    {
        var s = Spec;
        Assert.Empty(s.Validate());
        Assert.Equal(0.25, s.CellSizeM);
        Assert.Equal((640, 256), (s.WidthCells, s.HeightCells));
        Assert.Equal(GravityKind.Uniform, s.Gravity.Kind);
        var r = SceneRaster.Rasterize(s);
        var cells = r.ComponentInfos.ToDictionary(c => c.Tag, c => c.InitialCells);
        foreach (string tag in new[] { "bedrock", "crust", "regolith", "street", "tower_a", "tower_a_tank", "tower_b", "block_c", "block_d", "kiosks" })
            Assert.True(cells.GetValueOrDefault(tag) > 0, $"component {tag} has no cells");
        // Planet blocks are tens of metres (bedrock) and metres (crust); building walls are one base cell or thinner.
        var bedrock = s.Ops.Where(o => o.Component == "bedrock" && o.Label!.StartsWith("bedrock c")).ToList();
        Assert.True(bedrock.Max(o => o.WM) >= 19.5);
        Assert.All(s.Ops.Where(o => o.Component == "crust"), o => Assert.InRange(o.WM, 1.0, 5.0));
        Assert.All(s.Ops.Where(o => o.Op == "shell" && o.Component!.StartsWith("tower")), o => Assert.True(o.ThicknessM <= s.CellSizeM));
        // Buildings hold air.
        Assert.Equal(4, s.Ops.Count(o => o.Op == "gas"));
        Assert.True(r.GasSpecies.Count(g => g >= 0) > 2000);
    }

    [Fact]
    public void Scenarios_reference_the_scene_aim_inside_it_and_need_the_finest_rung()
    {
        var s = Spec;
        foreach (string name in ScenarioNames)
        {
            var sc = Scenario.Load(V2.Scenario(name));
            Assert.Equal("planet-city", sc.Scene);
            var p = Assert.IsType<ProjectileSpec>(Assert.Single(sc.Events));
            Assert.InRange(p.TargetXM, 0, s.WidthM);
            Assert.InRange(p.TargetYM, 0, s.HeightM);
            Assert.InRange(p.SpeedMs, 7000, 8000); // orbital
            Assert.NotEqual(0, p.DirectionDeg % 90); // at an angle
            // The start point is inside the grid.
            double rad = p.DirectionDeg * Math.PI / 180;
            double sx = p.TargetXM - p.StartDistanceM * Math.Cos(rad), sy = p.TargetYM - p.StartDistanceM * Math.Sin(rad);
            Assert.InRange(sx, 0, s.WidthM);
            Assert.InRange(sy, 0, s.HeightM);
            // Smallest projectile extent is well under a base cell: 4 particles across it needs rung 4 (1/16 cell).
            double extent = p.Shape == ProjectileShape.Circle ? 2 * p.RadiusM : Math.Min(p.LengthM, p.WidthM);
            Assert.True(extent / 4 < s.CellSizeM / 8, $"{name}: extent {extent} m does not force the finest rung");
        }
    }

    [Fact]
    public void Stub_loads_planet_city_natively()
    {
        using var sim = new StubHarness();
        SceneFiles.Load(sim, "planet-city", new[] { V2.ScenesDir });
        Assert.Equal((640, 256), (sim.Grid.Width, sim.Grid.Height));
        Assert.Equal(Spec.Components.Count, sim.Components.Count);
        Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
    }
}

[Collection("models")]
public class PlanetCityModelTests
{
    [Fact]
    public void Claude_v2_lists_and_loads_planet_city_natively_with_air_in_the_towers()
    {
        var cat = Paths.Catalog;
        var entry = cat.Find("claude-code-v2")!;
        using var m = cat.Load(entry);
        var sim = m.Harness;
        var scenes = SceneCatalog.Build(sim, entry, Paths.Neutral, V2.Scenes);
        var row = SceneCatalog.Find(scenes, "v2:planet-city");
        Assert.NotNull(row);
        Assert.True(row!.IsOfficial);
        var report = SceneCatalog.Load(sim, entry, row);
        Assert.True(report!.Native);
        Assert.Equal((640, 256), (sim.Grid.Width, sim.Grid.Height));
        Assert.Equal(PlanetCitySceneTests.Spec.Components.Count, sim.Components.Count);
        var pressure = new float[sim.Grid.CellCount];
        Assert.True(sim.ReadOverlay(OverlayKind.Pressure, pressure));
        Assert.True(pressure.Count(p => p > 50_000f) > 2000);
        var h = new List<ComponentHealth>();
        Assert.True(sim.ReadComponentHealth(h));
        Assert.All(h, x => Assert.Equal(1.0, x.Health, 6));
        Assert.Equal(StepStatus.Ok, sim.Step(sim.SuggestedDt).Status);
    }
}
