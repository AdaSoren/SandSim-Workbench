using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

[Collection("models")]
public class LiveModelTests
{
    [Theory]
    [InlineData("claude-code")]
    [InlineData("claude-code-v2")]
    [InlineData("claude-code-v2-float-trial")]
    [InlineData("claude-v2-gas-leftovers")]
    [InlineData("grok-build")]
    public void Every_plugin_records_what_it_was_built_from(string name)
    {
        var e = Paths.Catalog.Find(name)!;
        Assert.Null(e.Problem);
        Assert.NotNull(e.Build);
        Assert.Matches("^[0-9a-f]{40}$", e.Build!.Commit!);
        Assert.Contains(e.Build.Mode, new[] { "live", "frozen" });
        Assert.StartsWith(e.Build.Mode + " @ " + e.Build.Commit![..7], e.SourceLabel);
        if (e.Build.IsLive)
        {
            // Live: the commit built is the entrant's branch tip, exported by `git archive` into models/<name>/live/.
            Assert.True(Directory.Exists(e.Build.Repo));
            string stamp = File.ReadAllText(Path.Combine(Paths.Models, name, "live", "commit.txt")).Trim();
            Assert.Equal(stamp, e.Build.Commit);
            Assert.True(Directory.Exists(Path.Combine(Paths.Models, name, "live", "tree", "src", "SandSim.Core")));
            // Committed files only: the export holds no git metadata and none of the entrant's working-tree junk.
            Assert.False(Directory.Exists(Path.Combine(Paths.Models, name, "live", "tree", ".git")));
        }
        else
        {
            // Frozen fallback: the recorded snapshot commit.
            Assert.Equal(e.Manifest!.Commit, e.Build.Commit);
            Assert.True(Directory.Exists(Path.Combine(Paths.Models, name, "source", "src", "SandSim.Core")));
        }
    }

    [Fact]
    public void Claude_v2_implements_the_v2_contract_natively()
    {
        var cat = Paths.Catalog;
        var entry = cat.Find("claude-code-v2")!;
        Assert.Same(entry, cat.Find("sandsim-v2"));
        using var m = cat.Load(entry);
        var sim = m.Harness;
        Assert.True(sim.SupportsSceneSpec);
        var spec = V2.Scenes.Single(s => s.Id == "habitat");
        Assert.True(sim.TryLoadSceneSpec(spec, out string? err), err);
        Assert.Equal(spec.Components.Count, sim.Components.Count);
        var h = new List<ComponentHealth>();
        Assert.True(sim.ReadComponentHealth(h));
        Assert.All(h, x => Assert.Equal(1.0, x.Health, 6));
        // Gas is filled natively (the pass-1 entrants get no gas from a painted official scene).
        var pressure = new float[sim.Grid.Width * sim.Grid.Height];
        Assert.True(sim.ReadOverlay(OverlayKind.Pressure, pressure));
        Assert.Contains(pressure, p => p > 50_000f);
        Assert.Equal(StepStatus.Ok, sim.Step(sim.SuggestedDt).Status);
    }

    [Theory]
    [InlineData("claude-v2-c", true)]
    [InlineData("claude-code-v2", false)]
    public void Inspect_lists_a_cells_contents_when_the_model_reports_them(string name, bool reports)
    {
        var entry = Paths.Catalog.Find(name)!;
        using var m = Paths.Catalog.Load(entry);
        var sim = m.Harness;
        Assert.True(sim.TryLoadSceneSpec(V2.Scenes.Single(s => s.Id == "habitat"), out string? err), err);
        var pressure = new float[sim.Grid.CellCount];
        Assert.True(sim.ReadOverlay(OverlayKind.Pressure, pressure));
        int i = Array.FindIndex(pressure, p => p > 50_000f); // a cell of cabin air
        var ci = sim.InspectCell(i % sim.Grid.Width, i / sim.Grid.Width);
        var rows = CompositionText.Rows(ci.Composition);
        if (!reports)
        {
            Assert.Null(ci.Composition);
            Assert.Empty(rows);
            return;
        }
        Assert.Contains(rows, r => r.Name == "nitrogen" && r.Phase == "gas");
        Assert.Equal(1.0, ci.Composition!.Sum(p => p.Fraction), 9);
        Assert.Equal(ci.MassKg, ci.Composition!.Sum(p => p.MassKg), ci.MassKg * 1e-5);
    }

    [Fact]
    public void Phase_view_reads_gas_and_liquid_from_temperature_for_the_v2_material_table()
    {
        var cat = Paths.Catalog;
        var entry = cat.Find("claude-code-v2")!;
        using var m = cat.Load(entry);
        var sim = m.Harness;
        Assert.True(sim.TryLoadSceneSpec(V2.Scenes.Single(s => s.Id == "habitat"), out string? err), err);
        var phases = MaterialPhaseTable.For(entry, sim.Materials);
        Assert.True(phases.UsesTemperature); // no "phase" keys: melt / boil points + the Temperature overlay decide
        int n = sim.Grid.CellCount;
        float[] Read(OverlayKind k) { var b = new float[n]; Assert.True(sim.ReadOverlay(k, b)); return b; }
        var cur = new CellPhase[n];
        CompositeViews.ComputePhases(phases, Read(OverlayKind.Material), Read(OverlayKind.Pressure), ReadOnlySpan<float>.Empty, cur, Read(OverlayKind.Temperature));
        // Air shows up in the Material overlay as the gas species (nitrogen, oxygen), not as vacuum: it must read as gas.
        Assert.True(cur.Count(c => c == CellPhase.Gas) > 3000);
        Assert.True(cur.Count(c => c == CellPhase.Solid) is > 100 and < 1500); // the walls only
    }
}
