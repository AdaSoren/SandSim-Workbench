using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

[Collection("models")]
public class SceneCatalogTests
{
    [Fact]
    public void Grok_build_lists_its_scenes_as_model_and_modular_ship_as_workbench()
    {
        var cat = Paths.Catalog;
        var entry = cat.Find("grok-build")!;
        using var m = cat.Load(entry);
        var scenes = SceneCatalog.Build(m.Harness, entry, Paths.Neutral);
        Assert.Equal(SceneSource.Model, scenes.Single(s => s.Id == "hull-section").Source);
        var ship = scenes.Single(s => s.Id == "modular-ship");
        Assert.Equal(SceneSource.Workbench, ship.Source);
        Assert.False(ship.IsNeutral);
        Assert.Contains(scenes, s => s.Key == "wb:wb-plate" && s.Source == SceneSource.Workbench);
        // Model scenes come first, then workbench scenes.
        int lastModel = scenes.FindLastIndex(s => s.Source == SceneSource.Model);
        int firstWb = scenes.FindIndex(s => s.Source == SceneSource.Workbench);
        Assert.True(lastModel < firstWb);
    }

    [Theory]
    [InlineData("stub")]
    [InlineData("grok-build")]
    [InlineData("claude-code")]
    [InlineData("claude-code-v2")]
    [InlineData("claude-code-v2-float-trial")]
    [InlineData("claude-v2-gas-leftovers")]
    public void Neutral_plate_scene_paints_on_every_model(string model)
    {
        var cat = Paths.Catalog;
        var entry = cat.Find(model)!;
        using var m = cat.Load(entry);
        var sim = m.Harness;
        var scenes = SceneCatalog.Build(sim, entry, Paths.Neutral);
        var report = SceneCatalog.Load(sim, entry, SceneCatalog.Find(scenes, "wb:wb-plate")!);
        Assert.NotNull(report);
        Assert.Empty(report!.Warnings);
        Assert.True(report.CellsPainted > 0);
        var g = sim.Grid;
        int alu = WorkbenchScene.MatchMaterial(sim.Materials, new[] { "aluminium" })!.Value;
        var mat = new float[g.CellCount];
        Assert.True(sim.ReadOverlay(OverlayKind.Material, mat));
        int cx = (int)(0.5 * g.Width), cy = g.Height / 2;
        Assert.Equal(alu, (int)mat[cy * g.Width + cx]);
        Assert.Equal(0, (int)mat[cy * g.Width + 2]); // cleared to vacuum away from the plate
        Assert.Equal(StepStatus.Ok, sim.Step(sim.SuggestedDt).Status);
    }

    [Fact]
    public void Material_names_match_loosely_and_fall_back_in_order()
    {
        using var stub = new StubHarness();
        Assert.Equal(stub.Materials.First(x => x.Name == "aluminium").Id, WorkbenchScene.MatchMaterial(stub.Materials, new[] { "Aluminium" }));
        Assert.Equal(stub.Materials.First(x => x.Name == "steel").Id, WorkbenchScene.MatchMaterial(stub.Materials, new[] { "unobtainium", "steel" }));
        Assert.Null(WorkbenchScene.MatchMaterial(stub.Materials, new[] { "unobtainium" }));
    }

    [Fact]
    public void Margin_shrinks_and_centres_content_leaving_an_empty_border()
    {
        using var stub = new StubHarness();
        var scene = new WorkbenchScene
        {
            Id = "wide",
            Margin = 0.25,
            Clear = true,
            Ops = { new SceneOp { Op = "rect", X = 0, Y = 0, W = 1, H = 1, Material = { "aluminium", "steel" } } },
        };
        var report = scene.Apply(stub, "stub-hull");
        Assert.True(report.CellsPainted > 0);
        var g = stub.Grid;
        var mat = new float[g.CellCount];
        Assert.True(stub.ReadOverlay(OverlayKind.Material, mat));
        int alu = WorkbenchScene.MatchMaterial(stub.Materials, new[] { "aluminium" })!.Value;
        int mid = (g.Height / 2) * g.Width + g.Width / 2;
        int left = (g.Height / 2) * g.Width + 1;
        int right = (g.Height / 2) * g.Width + g.Width - 2;
        Assert.Equal(alu, (int)mat[mid]);
        Assert.Equal(0, (int)mat[left]);
        Assert.Equal(0, (int)mat[right]);
        int inner = (int)Math.Round(0.5 * g.Width);
        Assert.Equal(alu, (int)mat[(g.Height / 2) * g.Width + inner]);
    }

    [Fact]
    public void Max_start_distance_is_the_run_from_the_target_to_the_scene_edge()
    {
        using var stub = new StubHarness();
        var g = stub.Grid;
        // Direction 0° is +x, so backing up from mid-scene hits the left edge.
        double midX = g.OriginXM + g.WidthM * 0.5, midY = g.OriginYM + g.HeightM * 0.5;
        Assert.Equal(midX - g.OriginXM, EventGeometry.MaxDistanceBeforeTargetInside(midX, midY, 0, g), 6);
        Assert.Equal(g.OriginXM + g.WidthM - midX, EventGeometry.MaxDistanceBeforeTargetInside(midX, midY, 180, g), 6);
        Assert.Equal(0, EventGeometry.MaxDistanceBeforeTargetInside(g.OriginXM, midY, 0, g), 6);
    }
}
