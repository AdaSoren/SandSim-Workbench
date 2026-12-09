using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

[Collection("models")]
public class CompositeViewTests
{
    private static (LoadedModel Model, ISimHarness Sim) Load(string model, string scene)
    {
        var cat = Paths.Catalog;
        var entry = cat.Find(model)!;
        var m = cat.Load(entry);
        RunnerHostLoad(m, entry, scene);
        return (m, m.Harness);
    }

    private static void RunnerHostLoad(LoadedModel m, ModelEntry entry, string scene)
    {
        var scenes = SceneCatalog.Build(m.Harness, entry, Paths.Neutral, null);
        var s = SceneCatalog.Find(scenes, scene) ?? throw new InvalidOperationException("no scene " + scene);
        SceneCatalog.Load(m.Harness, entry, s);
    }

    [Theory]
    [InlineData("claude-code", "habitat-holed")]
    [InlineData("grok-build", "pressurised-ship")]
    [InlineData("grok-build", "modular-ship")]
    public void Phases_come_from_materials_json_and_gas_from_pressure(string model, string scene)
    {
        var (m, sim) = Load(model, scene);
        using var _ = m;
        var phases = MaterialPhaseTable.For(m.Entry, sim.Materials);
        Assert.NotNull(phases.SourceFile);
        foreach (var mat in sim.Materials)
            Assert.True(phases.KnownFromFile(mat.Id), $"{model}: {mat.Name} phase not in materials.json");
        Assert.Equal(CellPhase.Vacuum, phases.BasePhase(0));

        int n = sim.Grid.CellCount;
        var matF = new float[n]; var pF = new float[n];
        sim.ReadOverlay(OverlayKind.Material, matF);
        sim.ReadOverlay(OverlayKind.Pressure, pF);
        var ph = new CellPhase[n];
        CompositeViews.ComputePhases(phases, matF, pF, ReadOnlySpan<float>.Empty, ph);
        Assert.Contains(CellPhase.Gas, ph);
        Assert.Contains(CellPhase.Solid, ph);
        // Gas only ever appears in empty cells; occupied cells keep their material's phase.
        for (int i = 0; i < n; i++)
            if (matF[i] > 0) Assert.Equal(phases.BasePhase((int)matF[i]), ph[i]);
    }

    [Fact]
    public void Cryogenic_liquids_stay_liquid()
    {
        var (m, sim) = Load("grok-build", "modular-ship");
        using var _ = m;
        var phases = MaterialPhaseTable.For(m.Entry, sim.Materials);
        foreach (var mat in sim.Materials.Where(x => x.Name is "LOX" or "LH2"))
            Assert.Equal(CellPhase.Liquid, phases.BasePhase(mat.Id));
    }

    [Fact]
    public void Phase_view_highlights_cells_whose_phase_changed_since_previous_step()
    {
        var (m, sim) = Load("claude-code", "habitat-holed");
        using var _ = m;
        var phases = MaterialPhaseTable.For(m.Entry, sim.Materials);
        var g = sim.Grid;
        int n = g.CellCount;
        CellPhase[] Snap()
        {
            var matF = new float[n]; var pF = new float[n];
            sim.ReadOverlay(OverlayKind.Material, matF);
            sim.ReadOverlay(OverlayKind.Pressure, pF);
            var ph = new CellPhase[n];
            CompositeViews.ComputePhases(phases, matF, pF, ReadOnlySpan<float>.Empty, ph);
            return ph;
        }
        var prev = Snap();
        for (int i = 0; i < 3; i++) Assert.Equal(StepStatus.Ok, sim.Step(0.1).Status);
        var cur = Snap();
        int changed = Enumerable.Range(0, n).Count(i => prev[i] != cur[i]);
        Assert.True(changed > 0, "expected the leaking habitat to turn some vacuum cells into gas");

        var mat = new float[n]; var pr = new float[n];
        sim.ReadOverlay(OverlayKind.Material, mat);
        sim.ReadOverlay(OverlayKind.Pressure, pr);
        var a = new byte[n * 4]; var b = new byte[n * 4];
        CompositeViews.Render(OverlayKind.Phase, g.Width, g.Height, mat, pr, ReadOnlySpan<float>.Empty, cur, prev, sim.Materials, a);
        CompositeViews.Render(OverlayKind.Phase, g.Width, g.Height, mat, pr, ReadOnlySpan<float>.Empty, cur, ReadOnlySpan<CellPhase>.Empty, sim.Materials, b);
        int magenta = 0;
        for (int i = 0; i < n; i++)
            if (a[i * 4] == CompositeViews.Changed.R && a[i * 4 + 1] == CompositeViews.Changed.G && a[i * 4 + 2] == CompositeViews.Changed.B) magenta++;
        Assert.True(magenta > 0);
        for (int i = 0; i < n * 4; i += 4)
            Assert.False(b[i] == CompositeViews.Changed.R && b[i + 1] == CompositeViews.Changed.G && b[i + 2] == CompositeViews.Changed.B);
    }

    [Fact]
    public void Tracker_compares_with_the_previous_distinct_frame_only()
    {
        var t = new PhaseChangeTracker();
        var a = new[] { CellPhase.Vacuum, CellPhase.Solid };
        var b = new[] { CellPhase.Gas, CellPhase.Solid };
        t.Update(1, "live:0", a);
        Assert.True(t.Previous.IsEmpty);
        t.Update(1, "live:0", a); // redraw of the same frame
        Assert.True(t.Previous.IsEmpty);
        t.Update(1, "live:1", b);
        Assert.Equal(CellPhase.Vacuum, t.Previous[0]);
        t.Update(2, "live:0", a); // scene reloaded
        Assert.True(t.Previous.IsEmpty);
    }

    [Fact]
    public void Game_and_phase_are_workbench_views_not_model_overlays()
    {
        Assert.Equal(OverlayKind.Material, CompositeViews.ModelOverlayFor(OverlayKind.Game));
        Assert.Equal(OverlayKind.Material, CompositeViews.ModelOverlayFor(OverlayKind.Phase));
        Assert.Equal(OverlayKind.Pressure, CompositeViews.ModelOverlayFor(OverlayKind.Pressure));
    }
}
