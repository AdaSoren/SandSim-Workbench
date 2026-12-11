using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>
/// The optional "boundary" scene field ("ambient": ambient air beyond the grid edges, docs/planet-city-variants.md).
/// Old scenes (no field) still validate and load as before; models without support load an ambient scene with vacuum
/// edges and a load warning, without crashing.
/// </summary>
public class AmbientBoundarySceneTests
{
    /// <summary>A small open atmosphere: 20 x 10 m at 0.25 m cells, 2 m of rock, hydrostatic air above, 1 g.</summary>
    internal static SceneSpec SmallAtmosphere(string? boundary)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("{ \"id\": \"ambient-small\", \"description\": \"small open atmosphere\", \"widthM\": 20, \"heightM\": 10, \"cellSizeM\": 0.25,");
        sb.Append(" \"gravity\": { \"kind\": \"uniform\", \"ax\": 0, \"ay\": -9.81 }, \"exterior\": \"vacuum\", \"defaultTemperatureK\": 293,");
        if (boundary != null) sb.Append($" \"boundary\": \"{boundary}\",");
        sb.Append(" \"components\": [ { \"tag\": \"ground\" } ], \"ops\": [");
        sb.Append(" { \"op\": \"rect\", \"component\": \"ground\", \"material\": \"rock\", \"xM\": 0, \"yM\": 0, \"wM\": 20, \"hM\": 2 }");
        double h = 287.05 * 293 / 9.81;
        for (int r = 0; r < 32; r++)
        {
            double y = 2 + 0.25 * r;
            double p = 101325 * Math.Exp(-(y + 0.125 - 2) / h);
            sb.Append($", {{ \"op\": \"gas\", \"species\": \"air\", \"xM\": 0, \"yM\": {y.ToString("R", inv)}, \"wM\": 20, \"hM\": 0.25, \"pressurePa\": {p.ToString("R", inv)} }}");
        }
        sb.Append(" ] }");
        return SceneSpec.Parse(sb.ToString());
    }

    [Fact]
    public void Validation_accepts_the_boundary_field_and_old_scenes()
    {
        Assert.Empty(SmallAtmosphere("ambient").Validate());
        Assert.Empty(SmallAtmosphere("exterior").Validate());
        Assert.Empty(SmallAtmosphere(null).Validate());
        Assert.Contains(SmallAtmosphere("periodic").Validate(), e => e.Contains("boundary"));
        Assert.True(SmallAtmosphere("Ambient").AmbientBoundary); // names are case-insensitive, like materials
        Assert.False(SmallAtmosphere(null).AmbientBoundary);
        // every committed scene still validates; only planet-city-atmosphere uses the field
        foreach (var s in V2.Scenes)
        {
            Assert.True(s.Validate().Count == 0, $"{s.Id}: {string.Join("; ", s.Validate())}");
            if (s.Id == PlanetCityVariantSceneTests.Atmosphere) Assert.Equal("ambient", s.Boundary);
            else Assert.Null(s.Boundary);
        }
    }

    [Fact]
    public void Boundary_round_trips_and_stays_absent_when_absent()
    {
        var a = SceneSpec.Parse(SmallAtmosphere("ambient").ToJson());
        Assert.Equal("ambient", a.Boundary);
        string old = SmallAtmosphere(null).ToJson();
        Assert.DoesNotContain("\"boundary\"", old);
        Assert.DoesNotContain("AmbientBoundary", old);
        Assert.Null(SceneSpec.Parse(old).Boundary);
    }

    [Fact]
    public void Stub_loads_an_ambient_scene_with_vacuum_edges()
    {
        using var sim = new StubHarness();
        Assert.False(((ISimHarness)sim).SupportsAmbientBoundary);
        Assert.True(sim.TryLoadSceneSpec(SmallAtmosphere("ambient"), out var err), err);
        Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
    }
}

[Collection("models")]
public class AmbientBoundaryModelTests
{
    /// <summary>Every model loads an ambient scene without crashing and steps it. Only claude-v2-gas-leftovers supports
    /// the ambient edges; the others get a load warning (vacuum edges).</summary>
    [Theory]
    [InlineData("stub", false)]
    [InlineData("grok-build", false)]
    [InlineData("claude-code", false)]
    [InlineData("claude-code-v2", false)]
    [InlineData("claude-code-v2-float-trial", false)]
    [InlineData("claude-v2-gas-leftovers", true)]
    public void Ambient_scene_loads_on_every_model(string model, bool supported)
    {
        var cat = Paths.Catalog;
        var entry = cat.Find(model)!;
        using var m = cat.Load(entry);
        var sim = m.Harness;
        Assert.Equal(supported, sim.SupportsAmbientBoundary);
        var spec = SmallAtmosphere();
        var scenes = SceneCatalog.Build(sim, entry, Paths.Neutral, new[] { spec });
        var row = SceneCatalog.Find(scenes, "v2:" + spec.Id);
        Assert.NotNull(row);
        var report = SceneCatalog.Load(sim, entry, row!);
        Assert.NotNull(report);
        Assert.Equal(!supported, report!.Warnings.Contains(SceneCatalog.AmbientUnsupported));
        for (int k = 0; k < 3; k++) Assert.Equal(StepStatus.Ok, sim.Step(sim.SuggestedDt > 0 ? sim.SuggestedDt : 1e-3).Status);
        // the same scene without the field: no ambient warning
        var plain = SceneCatalog.Build(sim, entry, Paths.Neutral, new[] { AmbientBoundarySceneTests.SmallAtmosphere(null) });
        var r2 = SceneCatalog.Load(sim, entry, SceneCatalog.Find(plain, "v2:" + spec.Id)!);
        Assert.DoesNotContain(SceneCatalog.AmbientUnsupported, r2!.Warnings);
    }

    static SceneSpec SmallAtmosphere() => AmbientBoundarySceneTests.SmallAtmosphere("ambient");

    /// <summary>On the live gas-leftovers build the small open atmosphere keeps its air with ambient edges (and loses it
    /// with vacuum edges, as before).</summary>
    [Fact]
    public void Gas_leftovers_holds_the_open_air_with_ambient_edges()
    {
        double AirLeft(string? boundary)
        {
            var cat = Paths.Catalog;
            var entry = cat.Find("claude-v2-gas-leftovers")!;
            using var m = cat.Load(entry);
            var sim = m.Harness;
            Assert.True(sim.TryLoadSceneSpec(AmbientBoundarySceneTests.SmallAtmosphere(boundary), out var err), err);
            double Sum()
            {
                var p = new float[sim.Grid.CellCount];
                Assert.True(sim.ReadOverlay(OverlayKind.Pressure, p));
                double s = 0;
                foreach (float v in p) if (float.IsFinite(v)) s += v;
                return s;
            }
            double p0 = Sum();
            for (int k = 0; k < 30; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
            return Sum() / p0;
        }
        double amb = AirLeft("ambient"), vac = AirLeft(null);
        Assert.InRange(amb, 0.9999, 1.0001);
        Assert.True(vac < 0.8, $"vacuum edges kept {vac:P1}");
    }
}
