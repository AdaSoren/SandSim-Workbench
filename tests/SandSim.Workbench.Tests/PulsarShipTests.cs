using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>Pulsar4X material keys -> scene materials (ShipSceneImport.MapMaterial).</summary>
public class PulsarMaterialMappingTests
{
    [Theory]
    [InlineData("stainless-steel", "steel", "resource")]
    [InlineData("copper", "copper", "resource")]
    [InlineData("tungsten", "steel", "resource")]
    [InlineData("armor:stainless-steel", "steel", "resource")]
    [InlineData("armor:aluminium", "aluminium", "resource")]
    [InlineData("armor:plastic", "plastic", "resource")]
    [InlineData("ntp", "lh2", "resource")]
    [InlineData("contents:water", "water", "resource")]
    [InlineData("composite:aluminium=0.219|stainless-steel=0.781", "steel", "composite")]
    [InlineData("composite:aluminium=0.455|iron=0.318|plastic=0.227", "aluminium", "composite")]
    // Shares add up per scene material: lithium and plastic are both plastic (0.700) here.
    [InlineData("composite:copper=0.098|graphite=0.135|lithium=0.538|plastic=0.162|rare-earth-elements=0.067", "plastic", "composite")]
    [InlineData("composite:graphite=0.333|tungsten=0.667", "steel", "composite")]
    [InlineData("composite:graphite=0.642|stainless-steel=0.061|tungsten=0.297", "carbon", "composite")]
    [InlineData("composite:lox=0.769|methane=0.231", "lox", "composite")]
    [InlineData("composite:fissile-fuels=0.702|graphite=0.175|stainless-steel=0.117|titanium=0.006", "ceramic", "composite")]
    [InlineData("composite:aluminium=0.083|plastic=0.333|silicon=0.584", "ceramic", "composite")]
    [InlineData("composite:nickel=0.219|stainless-steel=0.521|tungsten=0.260", "steel", "composite")]
    public void Known_keys_map_by_resource_and_by_dominant_share(string key, string material, string rule)
    {
        var m = ShipSceneImport.MapMaterial(key);
        Assert.Equal(material, m.Material);
        Assert.Equal(rule, m.Rule);
        Assert.NotNull(V2Materials.Canonical(m.Material));
    }

    [Theory]
    // Ordnance in magazines: no resource name, so the key's density decides.
    [InlineData("contents:flashpoint-opa-dart", 3375, "aluminium")]
    [InlineData("contents:flashpoint-mcrn-torpedo", 5785.7, "titanium")]
    [InlineData("composite:flashpoint-opa-dart=0.082|flashpoint-opa-mirv=0.918", 218.2, "plastic")]
    [InlineData("unobtainium", 19000, "copper")]
    // A composite mostly of unknown resources falls back to density too.
    [InlineData("composite:copper=0.1|exotic-matter=0.9", 1100, "plastic")]
    public void Unknown_keys_fall_back_to_the_nearest_density(string key, double density, string material)
    {
        var m = ShipSceneImport.MapMaterial(key, density);
        Assert.Equal(material, m.Material);
        Assert.Equal("density fallback", m.Rule);
    }

    [Fact]
    public void Unknown_keys_without_a_density_get_the_default()
    {
        var m = ShipSceneImport.MapMaterial("contents:mystery-box");
        Assert.Equal(ShipSceneImport.DefaultMaterial, m.Material);
        Assert.Equal("default fallback", m.Rule);
    }

    [Fact]
    public void Cryogenic_liquids_load_cold_and_everything_else_at_room_temperature()
    {
        Assert.Equal(90, ShipSceneImport.MapMaterial("lox").TemperatureK);
        Assert.Equal(20, ShipSceneImport.MapMaterial("ntp").TemperatureK);
        Assert.Equal(ShipSceneImport.RoomK, ShipSceneImport.MapMaterial("stainless-steel").TemperatureK);
        Assert.True(ShipSceneImport.MapMaterial("composite:lox=0.769|methane=0.231").IsLiquid);
        Assert.False(ShipSceneImport.MapMaterial("copper").IsLiquid);
    }

    [Fact]
    public void Every_resource_maps_to_a_scene_material_name()
    {
        foreach (var (res, mat) in ShipSceneImport.Resources)
            Assert.True(V2Materials.Canonical(mat) != null, $"{res} -> {mat} is not a scene material name");
        foreach (var (mat, _) in ShipSceneImport.DensityCandidates)
            Assert.NotNull(V2Materials.Canonical(mat));
    }

    [Theory]
    [InlineData("flashpoint-ship-skiff", "pulsar4x-skiff")]
    [InlineData("default-ship-design-gunship", "pulsar4x-gunship")]
    [InlineData("some-other-design", "pulsar4x-some-other-design")]
    public void Scene_ids_drop_the_design_prefix(string designId, string id) => Assert.Equal(id, ShipSceneImport.SceneIdFor(designId));
}

/// <summary>ShipSceneImport.Convert on a small hand-made ShipScene.</summary>
public class ShipSceneConvertTests
{
    // An 8 x 4 m hull: flat sides, two 45-degree nose facets, 3 mm steel armour; a crew room in a shell, a tank of
    // propellant, a loose cargo pallet, a circular gun mount and an empty compartment.
    internal const string Sample = """
    {
      "DesignId": "default-ship-design-box", "LayoutVersion": 1, "SceneHash": "x", "CellHintM": 0.5,
      "Materials": [
        { "Key": "armor:stainless-steel", "DensityKgM3": 7900, "MeltingPointK": 1673 },
        { "Key": "composite:aluminium=0.219|stainless-steel=0.781", "DensityKgM3": 5600 },
        { "Key": "composite:aluminium=0.467|plastic=0.533", "DensityKgM3": 1800 },
        { "Key": "composite:lox=0.769|methane=0.231", "DensityKgM3": 1000 },
        { "Key": "stainless-steel", "DensityKgM3": 8000 },
        { "Key": "composite:titanium=0.667|tungsten=0.333", "DensityKgM3": 9000 }
      ],
      "Slices": [ {
        "SliceId": "plan", "WidthM": 8, "HeightM": 4, "DepthM": 2,
        "ArmorOutlineM": [ { "X": -4, "Y": -2 }, { "X": 3, "Y": -2 }, { "X": 4, "Y": -1 }, { "X": 4, "Y": 1 }, { "X": 3, "Y": 2 }, { "X": -4, "Y": 2 } ],
        "Blocks": [
          { "SlotId": "r0.0:default-design-bridge", "Shape": 2, "BoundsM": { "X": -3.5, "Y": -1.5, "Width": 2, "Height": 3 },
            "MaterialKey": "composite:aluminium=0.219|stainless-steel=0.781", "Bond": 2, "Contents": 2, "MassKg": 300, "ThicknessM": 0.1 },
          { "SlotId": "r0.0:default-design-bridge", "Shape": 0, "BoundsM": { "X": -3.4, "Y": -1.4, "Width": 1.8, "Height": 2.8 },
            "MaterialKey": "composite:aluminium=0.467|plastic=0.533", "Bond": 2, "Contents": 9, "MassKg": 200 },
          { "SlotId": "r1.0:default-design-fuel-tank", "Shape": 0, "BoundsM": { "X": -1, "Y": -1.5, "Width": 2, "Height": 3 },
            "MaterialKey": "composite:lox=0.769|methane=0.231", "Bond": 0, "Contents": 5, "MassKg": 12000 },
          { "SlotId": "r2.0:default-design-cargo-hold", "Shape": 0, "BoundsM": { "X": 1.2, "Y": -1.5, "Width": 1.6, "Height": 1.2 },
            "MaterialKey": "stainless-steel", "Bond": 0, "Contents": 8, "MassKg": 3840 },
          { "SlotId": "r3.0:default-design-gun", "Shape": 1, "BoundsM": { "X": 1.5, "Y": 0.5, "Width": 0.8, "Height": 0.8 },
            "MaterialKey": "composite:titanium=0.667|tungsten=0.333", "Bond": 1, "Contents": 0, "MassKg": 500, "RadiusM": 0.4 },
          { "SlotId": "r4.0:default-design-void", "Shape": 0, "BoundsM": { "X": 2.6, "Y": 0.5, "Width": 0.5, "Height": 0.5 },
            "MaterialKey": "stainless-steel", "Bond": 2, "Contents": 10, "MassKg": 1 },
          { "SlotId": "armor.0", "Shape": 0, "BoundsM": { "X": -4, "Y": -2, "Width": 7, "Height": 0.003 },
            "MaterialKey": "armor:stainless-steel", "Bond": 2, "Contents": 1, "MassKg": 300, "ThicknessM": 0.003 }
        ] } ]
    }
    """;

    private static SceneSpec Convert() => ShipSceneImport.Convert(ShipSceneImport.Parse(Sample));

    [Fact]
    public void The_scene_is_valid_zero_g_vacuum_with_margins()
    {
        var s = Convert();
        Assert.Empty(s.Validate());
        Assert.Equal("pulsar4x-box", s.Id);
        Assert.Equal(GravityKind.None, s.Gravity.Kind);
        Assert.Equal("vacuum", s.Exterior);
        Assert.Equal(ShipSceneImport.DefaultCellSizeM, s.CellSizeM);
        Assert.InRange(s.WidthM, 8 + 2 * ShipSceneImport.DefaultMarginM, 8 + 2 * ShipSceneImport.DefaultMarginM + s.CellSizeM);
        Assert.InRange(s.HeightM, 4 + 2 * ShipSceneImport.DefaultMarginM, 4 + 2 * ShipSceneImport.DefaultMarginM + s.CellSizeM);
        // Nothing within the margin.
        var r = SceneRaster.Rasterize(s);
        int m = (int)Math.Floor(ShipSceneImport.DefaultMarginM / s.CellSizeM) - 1;
        for (int y = 0; y < r.Height; y++)
            for (int x = 0; x < r.Width; x++)
                if (x < m || y < m || x >= r.Width - m || y >= r.Height - m)
                    Assert.True(r.Material[r.Index(x, y)] == 0 && r.GasSpecies[r.Index(x, y)] < 0, $"matter in the margin at {x},{y}");
    }

    [Fact]
    public void Components_are_the_slot_ids_then_the_armour()
    {
        var s = Convert();
        Assert.Equal(new[] { "r0.0:default-design-bridge", "r1.0:default-design-fuel-tank", "r2.0:default-design-cargo-hold",
            "r3.0:default-design-gun", "r4.0:default-design-void", ShipSceneImport.ArmorTag }, s.Components.Select(c => c.Tag));
        // Armour plate blocks become one component, drawn from the outline, not from the staircase blocks.
        Assert.DoesNotContain(s.Ops, o => o.Component?.StartsWith("armor.") == true);
    }

    [Fact]
    public void Blocks_become_shells_gas_liquids_crates_and_discs()
    {
        var s = Convert();
        var bridge = s.Ops.Where(o => o.Component == "r0.0:default-design-bridge").ToList();
        Assert.Contains(bridge, o => o.Op == "shell" && o.Material == "steel" && Math.Abs(o.ThicknessM - 0.1) < 1e-12);
        Assert.Contains(bridge, o => o.Op == "gas" && o.Species == "air" && o.PressurePa == 101325);
        var tank = s.Ops.Single(o => o.Component == "r1.0:default-design-fuel-tank");
        Assert.Equal(("lox", "none", 90.0), (tank.Material, tank.Bond, tank.TemperatureK ?? 0));
        // Cargo: 3840 kg of steel at 8000 kg/m^3 in 1.6 x 1.2 x 2 m = 12.5 % of the bay, about its centre, loose.
        var crate = s.Ops.Single(o => o.Component == "r2.0:default-design-cargo-hold");
        Assert.Equal(("rect", "steel", "free"), (crate.Op, crate.Material, crate.Bond));
        Assert.Equal(0.125 * 1.6 * 1.2, crate.WM * crate.HM, 6);
        var gun = s.Ops.Single(o => o.Component == "r3.0:default-design-gun");
        // titanium 0.667 against tungsten (steel) 0.333; bolted mounts stay part of the structure.
        Assert.Equal(("disc", "titanium", "structure", 0.4),(gun.Op, gun.Material, gun.Bond, gun.RadiusM));
        Assert.DoesNotContain(s.Ops, o => o.Component == "r4.0:default-design-void");
    }

    [Fact]
    public void Armour_follows_the_outline_at_plate_thickness_without_gaps()
    {
        var s = Convert();
        var armour = s.Ops.Where(o => o.Component == ShipSceneImport.ArmorTag).ToList();
        Assert.All(armour, o => Assert.Equal(("rect", "steel", "structure"), (o.Op, o.Material, o.Bond)));
        // The four straight sides are single rects at the real 3 mm.
        var straight = armour.Where(o => o.Label?.EndsWith(ShipSceneImport.SlantedCellLabel) != true).ToList();
        Assert.Equal(4, straight.Count);
        Assert.All(straight, o => Assert.Equal(0.003, Math.Min(o.WM, o.HM), 9));
        // Plate area equals outline length x 3 mm (straight sides exactly, slanted facets share it out per cell).
        double perimeter = 7 + 2 * Math.Sqrt(2) + 2 + 7 + 4;
        Assert.Equal(perimeter * 0.003, armour.Sum(o => o.WM * o.HM), 4);
        // The slanted facets are 4-connected: rasterised, every armour cell on a facet touches the next by a face.
        var r = SceneRaster.Rasterize(s);
        int armourId = s.ComponentId(ShipSceneImport.ArmorTag);
        var cells = new HashSet<(int, int)>();
        for (int y = 0; y < r.Height; y++)
            for (int x = 0; x < r.Width; x++)
                if (r.Component[r.Index(x, y)] == armourId) cells.Add((x, y));
        // Flood fill by faces: the whole outline is one closed ring.
        var seen = new HashSet<(int, int)>();
        var stack = new Stack<(int, int)>();
        stack.Push(cells.First());
        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            if (!seen.Add((x, y))) continue;
            foreach (var n in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
                if (cells.Contains(n) && !seen.Contains(n)) stack.Push(n);
        }
        Assert.Equal(cells.Count, seen.Count);
        // The ring encloses the hull: the cell at the ship's centre is not reachable from the grid edge through non-armour cells.
        var outside = new HashSet<(int, int)>();
        stack.Push((0, 0));
        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            if (x < 0 || y < 0 || x >= r.Width || y >= r.Height || cells.Contains((x, y)) || !outside.Add((x, y))) continue;
            stack.Push((x + 1, y)); stack.Push((x - 1, y)); stack.Push((x, y + 1)); stack.Push((x, y - 1));
        }
        Assert.DoesNotContain((r.Width / 2, r.Height / 2), outside);
    }
}

[Collection("models")]
public class ShipSceneModelTests
{
    [Fact]
    public void A_converted_ship_loads_and_steps_in_claude_v2_c()
    {
        var spec = ShipSceneImport.Convert(ShipSceneImport.Parse(ShipSceneConvertTests.Sample));
        var entry = Paths.Catalog.Find("claude-v2-c")!;
        using var m = Paths.Catalog.Load(entry);
        var sim = m.Harness;
        Assert.True(sim.TryLoadSceneSpec(spec, out string? err), err);
        Assert.Equal(spec.Components.Select(c => c.Tag), sim.Components.Select(c => c.Tag));
        var a0 = sim.ReadAudit();
        Assert.True(a0.MassKg > 0);
        for (int i = 0; i < 20; i++) Assert.Equal(StepStatus.Ok, sim.Step(sim.SuggestedDt).Status);
        var a1 = sim.ReadAudit();
        Assert.True(double.IsFinite(a1.MassKg) && double.IsFinite(a1.EnergyJ));
        Assert.Equal(a0.MassKg, a1.MassKg, a0.MassKg * 1e-6);
    }
}

/// <summary>The seven Pulsar4X ships in scenes/pulsar4x, as official scenes and loaded into claude-v2-c.</summary>
[Collection("models")]
public class PulsarShipSceneTests
{
    public static string Dir => Path.Combine(V2.ScenesDir, ShipSceneImport.FolderName);

    // id, file, armour material, armour thickness (m)
    public static readonly (string Id, string File, string Armour, double ThicknessM)[] Ships =
    {
        ("pulsar4x-skiff", "flashpoint-ship-skiff.shipscene.json", "steel", 0.002),
        ("pulsar4x-tachi", "flashpoint-ship-tachi.shipscene.json", "aluminium", 0.003),
        ("pulsar4x-xerxes", "flashpoint-ship-xerxes.shipscene.json", "steel", 0.003),
        ("pulsar4x-tynan", "flashpoint-ship-tynan.shipscene.json", "steel", 0.003),
        ("pulsar4x-gunship", "default-ship-design-gunship.shipscene.json", "plastic", 0.003),
        ("pulsar4x-freighter", "default-ship-design-freighter.shipscene.json", "plastic", 0.001),
        ("pulsar4x-miner", "default-ship-design-miner.shipscene.json", "plastic", 0.001),
    };

    public static IEnumerable<object[]> Ids => Ships.Select(s => new object[] { s.Id });

    private static PulsarManifestShip Manifest(string file)
    {
        var m = JsonSerializer.Deserialize<PulsarManifest>(File.ReadAllText(Path.Combine(Dir, "manifest.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        return m.Ships.Single(s => s.File == file);
    }

    [Fact]
    public void All_seven_ships_are_official_scenes()
    {
        var ids = V2.Scenes.Select(s => s.Id).ToList();
        foreach (var s in Ships) Assert.Contains(s.Id, ids);
        Assert.Equal(Ships.Length, ids.Count(i => i.StartsWith(ShipSceneImport.IdPrefix, StringComparison.Ordinal)));
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void Ship_scene_is_valid_with_real_components_dimensions_and_armour(string id)
    {
        var ship = Ships.Single(s => s.Id == id);
        var man = Manifest(ship.File);
        var spec = SceneFiles.Find(id, new[] { V2.ScenesDir });
        Assert.NotNull(spec);
        Assert.Empty(spec!.Validate());
        Assert.Equal(id, spec.Id);
        Assert.Contains(man.Name!, spec.Description);
        Assert.Equal(GravityKind.None, spec.Gravity.Kind);
        Assert.Equal("vacuum", spec.Exterior);

        // Components: Pulsar slot ids ("r<row>.<n>:<design component id>"), one per component slot, then the armour.
        var tags = spec.Components.Select(c => c.Tag).ToList();
        Assert.Equal(ShipSceneImport.ArmorTag, tags[^1]);
        // Slot ids are kept verbatim, including Pulsar's own spellings ("default-design_solarpanel", "default-design-NTR1.8").
        var file = ShipSceneImport.Parse(File.ReadAllText(Path.Combine(Dir, ship.File)));
        var slotIds = file.Slices[0].Blocks.Where(b => b.Contents != PulsarContents.Armor).Select(b => b.SlotId).ToHashSet();
        Assert.All(tags.Take(tags.Count - 1), t =>
        {
            Assert.Matches(@"^r\d+\.\d+:\S+$", t);
            Assert.Contains(t, slotIds);
        });
        Assert.Equal(man.ComponentCount, tags.Count - 1);

        // Dimensions: the armour spans the manifest's length and beam.
        var armour = spec.Ops.Where(o => o.Component == ShipSceneImport.ArmorTag).ToList();
        double len = armour.Max(o => o.XM + o.WM) - armour.Min(o => o.XM);
        double beam = armour.Max(o => o.YM + o.HM) - armour.Min(o => o.YM);
        Assert.InRange(len, man.LengthM - 0.1, man.LengthM + 0.1);
        Assert.InRange(beam, man.BeamM - 0.1, man.BeamM + 0.1);
        Assert.True(spec.WidthM >= man.LengthM + 2 * ShipSceneImport.DefaultMarginM - 1e-6);
        Assert.True(spec.HeightM >= man.BeamM + 2 * ShipSceneImport.DefaultMarginM - 1e-6);
        Assert.InRange(spec.WidthM / spec.CellSizeM * spec.HeightM / spec.CellSizeM, 1, 1.5e6);

        // Hull armour: the manifest's material at its thickness.
        Assert.All(armour, o => Assert.Equal(ship.Armour, o.Material));
        // Straight plates at the nominal thickness, every one of them.
        var straight = armour.Where(o => o.Label?.EndsWith(ShipSceneImport.SlantedCellLabel) != true).ToList();
        Assert.NotEmpty(straight);
        Assert.All(straight, o => Assert.Equal(ship.ThicknessM, Math.Min(o.WM, o.HM), 9));
        // Plate area: at least outline length x thickness (slanted plates hold exactly their share, straight ones are
        // extended at most one cell at each end to reach the corner cells).
        var outline = file.Slices[0].ArmorOutlineM;
        double perimeter = 0;
        for (int i = 0; i < outline.Count; i++)
        {
            var p = outline[i]; var q = outline[(i + 1) % outline.Count];
            perimeter += Math.Sqrt((q.X - p.X) * (q.X - p.X) + (q.Y - p.Y) * (q.Y - p.Y));
        }
        double area = armour.Sum(o => o.WM * o.HM), nominal = perimeter * ship.ThicknessM;
        Assert.InRange(area, nominal * (1 - 1e-6), nominal + straight.Count * 2 * spec.CellSizeM * ship.ThicknessM + 1e-9);
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void Ship_loads_in_claude_v2_c_and_steps_cleanly(string id)
    {
        var entry = Paths.Catalog.Find("claude-v2-c")!;
        Assert.Null(entry.Problem);
        using var m = Paths.Catalog.Load(entry);
        var sim = m.Harness;
        SceneFiles.Load(sim, id, new[] { V2.ScenesDir });
        Assert.Equal(id, sim.CurrentSceneId);

        var spec = SceneFiles.Find(id, new[] { V2.ScenesDir })!;
        var comps = sim.Components;
        Assert.Equal(spec.Components.Count, comps.Count);
        for (int i = 0; i < comps.Count; i++)
        {
            Assert.Equal(i + 1, comps[i].Id);
            Assert.Equal(spec.Components[i].Tag, comps[i].Tag);
        }
        Assert.True(comps.Single(c => c.Tag == ShipSceneImport.ArmorTag).InitialCells > 0);
        Assert.True(comps.Count(c => c.InitialCells > 0) >= comps.Count / 2, "most components have cells");

        var a0 = sim.ReadAudit();
        Assert.True(a0.MassKg > 0 && double.IsFinite(a0.MassKg), $"mass {a0.MassKg}");

        // Inspect names a component: the cell at an armour op's centre belongs to the armour.
        var g = sim.Grid;
        var plate = spec.Ops.First(o => o.Component == ShipSceneImport.ArmorTag && o.WM > g.CellSizeM);
        int px = (int)((plate.XM + 0.5 * plate.WM - g.OriginXM) / g.CellSizeM);
        int py = g.Height - 1 - (int)((plate.YM + 0.5 * plate.HM - g.OriginYM) / g.CellSizeM);
        Assert.Equal(spec.ComponentId(ShipSceneImport.ArmorTag), sim.InspectCell(px, py).ComponentId);

        double dt = sim.SuggestedDt > 0 ? sim.SuggestedDt : 1e-3;
        for (int i = 0; i < 20; i++)
        {
            var r = sim.Step(dt);
            Assert.Equal(StepStatus.Ok, r.Status);
        }
        var a1 = sim.ReadAudit();
        Assert.True(double.IsFinite(a1.MassKg) && double.IsFinite(a1.EnergyJ), $"audit {a1.MassKg} kg {a1.EnergyJ} J");
        Assert.Equal(a0.MassKg, a1.MassKg, a0.MassKg * 1e-6);
        // Every cell holding matter (or gas) has a finite temperature; claude-v2-c reports NaN for empty vacuum cells.
        var t = new float[g.Width * g.Height];
        var rho = new float[g.Width * g.Height];
        Assert.True(sim.ReadOverlay(OverlayKind.Temperature, t));
        Assert.True(sim.ReadOverlay(OverlayKind.Density, rho));
        int matter = 0, bad = 0;
        for (int i = 0; i < t.Length; i++)
        {
            if (!(rho[i] > 0)) continue;
            matter++;
            if (!float.IsFinite(t[i]) || t[i] <= 0) bad++;
        }
        Assert.True(matter > 1000, $"{matter} cells with matter");
        Assert.Equal(0, bad);
    }
}
