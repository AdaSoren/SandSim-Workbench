using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Workbench.Tests;

[Collection("models")]
public class MaterialMassTests
{
    private readonly ITestOutputHelper _out;
    public MaterialMassTests(ITestOutputHelper o) { _out = o; }

    private static MaterialMassReport Compute(ISimHarness sim, int generation, MaterialMassTracker tracker)
    {
        var g = sim.Grid;
        var mat = new float[g.CellCount];
        if (!sim.ReadOverlay(OverlayKind.Material, mat)) Array.Fill(mat, 0f);
        tracker.MinInterval = TimeSpan.Zero;
        return tracker.Update(sim, mat, g, sim.ReadAudit(), generation, sim.Materials);
    }

    private void Dump(string label, MaterialMassReport r)
    {
        _out.WriteLine($"== {label}: available={r.Available} depth={r.SlabDepthM:G4} m  grid sum now {r.GridTotalNowKg:G6} kg (load {r.GridTotalAtLoadKg:G6})  audit now {r.AuditMassNowKg:G6} kg (load {r.AuditMassAtLoadKg:G6})  compute {r.ComputeMs:F2} ms");
        foreach (var row in r.Rows)
            _out.WriteLine($"   {row.Name,-22} load {row.AtLoadKg,12:G6}  now {row.NowKg,12:G6}  change {row.ChangeKg,12:G5}  {(double.IsNaN(row.ChangePercent) ? "new" : row.ChangePercent.ToString("+0.##;-0.##;0") + "%")}");
    }

    [Theory]
    [InlineData("claude-code-v2")]
    [InlineData("claude-code-v2-float-trial")]
    [InlineData("claude-v2-gas-leftovers")]
    [InlineData("claude-code")]
    [InlineData("grok-build")]
    public void At_load_the_view_grid_sum_matches_the_audit_and_nothing_has_changed(string model)
    {
        var entry = Paths.Catalog.Find(model)!;
        using var m = Paths.Catalog.Load(entry);
        var sim = m.Harness;
        var scenes = SceneCatalog.Build(sim, entry, Paths.Neutral, V2.Scenes);
        var ship = SceneCatalog.Find(scenes, "v2:ship-modular");
        if (ship != null) SceneCatalog.Load(sim, entry, ship);
        var tracker = new MaterialMassTracker();
        var r = Compute(sim, 1, tracker);
        Dump(model + " ship-modular at load", r);
        if (!r.Available) return;
        Assert.True(r.Rows.Count > 0);
        Assert.All(r.Rows, row => Assert.Equal(row.AtLoadKg, row.NowKg, 9));
        Assert.Equal(r.AuditMassNowKg, r.GridTotalNowKg, Math.Max(1e-9, 1e-3 * r.AuditMassNowKg));
    }

    [Fact]
    public void A_brush_edit_shows_up_as_a_change_for_that_material_only()
    {
        var entry = Paths.Catalog.Find("claude-code-v2")!;
        using var m = Paths.Catalog.Load(entry);
        var sim = m.Harness;
        var scenes = SceneCatalog.Build(sim, entry, Paths.Neutral, V2.Scenes);
        SceneCatalog.Load(sim, entry, SceneCatalog.Find(scenes, "v2:ship-modular")!);
        var tracker = new MaterialMassTracker();
        var before = Compute(sim, 1, tracker);
        Dump("claude-code-v2 ship-modular at load", before);

        // Paint a disc of steel into the vacuum above the ship (a stand-in for an injected projectile).
        int steel = sim.Materials.First(x => x.Name.Equals("steel", StringComparison.OrdinalIgnoreCase)).Id;
        var g = sim.Grid;
        int changed = sim.Paint(PaintOp.Material(g.Width / 2, 3, 4, steel));
        Assert.True(changed > 0);
        var after = Compute(sim, 1, tracker);
        Dump($"claude-code-v2 after painting {changed} steel cells, audit injected {sim.ReadAudit().InjectedMassKg:G5} kg", after);

        var row = after.Rows.Single(r => r.MaterialId == steel);
        Assert.Equal(0, row.AtLoadKg);
        Assert.True(row.NowKg > 0);
        Assert.Equal(sim.ReadAudit().InjectedMassKg, row.NowKg, 1e-4 * row.NowKg);
        foreach (var r in after.Rows.Where(r => r.MaterialId != steel))
            Assert.Equal(r.AtLoadKg, r.NowKg, 1e-6 * Math.Max(1, r.AtLoadKg));

        // Reloading the scene (Load / reset scene) starts a new baseline.
        SceneCatalog.Load(sim, entry, SceneCatalog.Find(scenes, "v2:ship-modular")!);
        var reset = Compute(sim, 2, tracker);
        Assert.DoesNotContain(reset.Rows, r => r.MaterialId == steel);
        Assert.All(reset.Rows, r => Assert.Equal(r.AtLoadKg, r.NowKg, 9));
    }
}
