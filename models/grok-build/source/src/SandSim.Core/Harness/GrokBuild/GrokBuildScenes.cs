using System;
using System.Collections.Generic;

namespace SandSim.Core.Harness.GrokBuild;

/// <summary>
/// Scenes the adapter offers. Each builds a World with Grok Build's own authoring API (the same calls its
/// tests use) and says how events in it should be anchored and settled. Scene authoring only: no sim logic.
/// </summary>
internal sealed class GrokScene
{
    public string Id = "";
    public string Description = "";
    public Func<World> Build = null!;
    /// <summary>Structural cells held fixed during events (the parent object's frame).</summary>
    public Func<World, AnchorSpec> Anchors = _ => AnchorSpec.ByMaterial();
    /// <summary>Event settle / timestep settings for this scene (as in the sim's own tests).</summary>
    public Action<EventSettings> Tune = _ => { };
    /// <summary>Component id -> a fine cell inside the volume it encloses (for the 7a pressure metric).</summary>
    public Func<World, Dictionary<ushort, (int x, int y)>> Enclosed = _ => new();
}

internal static class GrokBuildScenes
{
    // Event settings the sim's own tests use for scenes with no gas to settle (Phase4cSourceTests.Quick).
    private static void Quick(EventSettings s) { s.SettleSteps = 20; s.SettleTime = 1e-3; s.MaxDt = 1e-4; }
    // Scenes with gas: the sim's defaults, with the lattice-friendly max dt its source tests use.
    private static void Gas(EventSettings s) { s.MaxDt = 1e-4; }

    public static readonly GrokScene[] All =
    {
        new()
        {
            Id = "sealed-ship",
            Description = "Scenes.SealedShip: wall shell, sand block in a vacuum interior, gravity down (Phase 1).",
            Build = () => Scenes.SealedShip(out _),
            Anchors = _ => AnchorSpec.ByMaterial(MaterialIds.Wall),
        },
        new()
        {
            Id = "sealed-ship-zero-g",
            Description = "Scenes.SealedShip with gravity off (1c).",
            Build = () => { var w = Scenes.SealedShip(out _); w.Gravity = GravityField.None; return w; },
            Anchors = _ => AnchorSpec.ByMaterial(MaterialIds.Wall),
        },
        new()
        {
            Id = "sealed-ship-point-gravity",
            Description = "Scenes.SealedShip with gravity toward the ship centre (1c).",
            Build = () =>
            {
                var w = Scenes.SealedShip(out var l);
                var c = new System.Numerics.Vector2((l.X0 + l.X1) * 0.5f * (float)w.BaseCellSize, (l.Y0 + l.Y1) * 0.5f * (float)w.BaseCellSize);
                w.Gravity = GravityField.TowardPoint(c, 9.80665f * 4f);
                return w;
            },
            Anchors = _ => AnchorSpec.ByMaterial(MaterialIds.Wall),
        },
        new()
        {
            Id = "pressurised-ship",
            Description = "Scenes.PressurisedShip: the sealed ship with air at 1 atm inside, vacuum outside (Phase 2). Use the Vacuum brush on the hull to punch a hole.",
            Build = () => { var w = Scenes.PressurisedShip(out _); w.Edge = SceneEdge.OpenToVacuum; return w; },
            Anchors = _ => AnchorSpec.ByMaterial(MaterialIds.Wall),
            Tune = Gas,
            Enclosed = _ => new() { [1] = (128, 140) },
        },
        new()
        {
            Id = "long-ship",
            Description = "Scenes.LongShip: 25.6 x 9.6 m pressurised habitat, steel hull (anchored), weakened plastic window in the left wall, open edge (4a). Blast target.",
            Build = () => Scenes.LongShip(out _),
            Anchors = _ => AnchorSpec.ByMaterial(MaterialIds.Wall),
            Enclosed = _ => new() { [1] = (100, 92) },
        },
        new()
        {
            Id = "hull-section",
            Description = "2.56 x 1.28 m at 1 cm cells, zero-G, open edge: 2 cm aluminium cabin hull (component hull) with air at 1 atm and a steel equipment block on the floor. Hull held fixed away from the left wall's middle. Bullet target.",
            Build = HullSection,
            Anchors = _ => AnchorSpec.ByRects(MaterialIds.Aluminium, (120, 16, 248, 40), (120, 88, 248, 112), (140, 16, 248, 112)),
            Tune = Gas,
            Enclosed = _ => new() { [1] = (180, 50) },
        },
        new()
        {
            Id = "modular-ship",
            Description = "11.5 x 3.8 m at 2 cm cells, zero-G: four aluminium-shelled sections: mixed-materials cabin (air), vacuum cargo hold with strapped crates, LOX/LH2 tanks in foam, and a thruster (copper chamber with 3 MPa / 3300 K steam, stepped niobium nozzle). Post-run tools scene.",
            Build = ShipScene.Build,
            Anchors = ShipScene.Anchors,
            Tune = Gas,
            Enclosed = ShipScene.Enclosed,
        },
        new()
        {
            Id = "laser-plate",
            Description = "1.28 x 1.28 m at 1 cm cells, vacuum, closed edge: a 4 cm plastic plate (x 0.60-0.64 m) held at its ends (the 4c laser scene).",
            Build = LaserPlate,
            Anchors = _ => AnchorSpec.ByRects(MaterialIds.Plastic, (0, 0, 128, 34), (0, 96, 128, 128)),
            Tune = Quick,
        },
        new()
        {
            Id = "bullet-plate",
            Description = "2.56 x 1.28 m at 1 cm cells, vacuum: a 2 cm aluminium plate at x = 1.20 m held at its top and bottom 4 rows (the 4c bullet scene).",
            Build = () => BulletPlate(2),
            Anchors = w => AnchorSpec.ByRects(MaterialIds.Aluminium, (0, 0, 256, 44), (0, 84, 256, 128)),
            Tune = Quick,
        },
    };

    private static World HullSection()
    {
        var world = new World(4, 2, 0.01, MaterialTable.CreateDefault()) { Edge = SceneEdge.OpenToVacuum, Gravity = GravityField.None };
        SceneBuilder.FillRect(world, 0, 0, 256, 128, MaterialIds.Vacuum);
        var hull = world.Components.Add(1, "hull");
        var equipment = world.Components.Add(1, "equipment");
        SceneBuilder.Shell(world, 120, 16, 248, 112, 2, MaterialIds.Aluminium, hull.Id);
        SceneBuilder.FillRect(world, 200, 80, 232, 110, MaterialIds.Wall, equipment.Id);
        world.BuildBonds(0, 0, 256, 128);
        world.Gas.FillRegion((x, y) => x >= 122 && x < 246 && y >= 18 && y < 110 && !(x >= 200 && x < 232 && y >= 80),
            SpeciesTable.Air, Scenes.OneAtmosphere, Scenes.RoomTemperature);
        world.SnapshotComponentInitials();
        return world;
    }

    private static World LaserPlate()
    {
        var world = new World(2, 2, 0.01, MaterialTable.CreateDefault());
        SceneBuilder.FillRect(world, 0, 0, 128, 128, MaterialIds.Vacuum);
        var t = world.Components.Add(1, "target");
        SceneBuilder.FillRect(world, 60, 30, 64, 100, MaterialIds.Plastic, t.Id);
        world.BuildBonds(0, 0, 128, 128);
        world.SnapshotComponentInitials();
        return world;
    }

    private static World BulletPlate(int thickness)
    {
        var world = new World(4, 2, 0.01, MaterialTable.CreateDefault());
        SceneBuilder.FillRect(world, 0, 0, 256, 128, MaterialIds.Vacuum);
        var plate = world.Components.Add(1, "plate");
        SceneBuilder.FillRect(world, 120, 40, 120 + thickness, 88, MaterialIds.Aluminium, plate.Id);
        world.BuildBonds(0, 0, 256, 128);
        world.SnapshotComponentInitials();
        return world;
    }
}
