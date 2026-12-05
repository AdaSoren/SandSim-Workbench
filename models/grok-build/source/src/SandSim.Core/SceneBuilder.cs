namespace SandSim.Core;

/// <summary>Small authoring helpers over <see cref="World.SetCell"/>. Rectangles are inclusive-exclusive.</summary>
public static class SceneBuilder
{
    public static void FillRect(World world, int x0, int y0, int x1, int y1, ushort materialId, ushort componentId = 0)
    {
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
                world.SetCell(x, y, materialId, componentId);
    }

    /// <summary>A closed rectangular shell of the given wall thickness; the interior is set to vacuum.</summary>
    public static void Shell(World world, int x0, int y0, int x1, int y1, int thickness, ushort wallMaterial, ushort componentId)
    {
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                bool wall = x < x0 + thickness || x >= x1 - thickness || y < y0 + thickness || y >= y1 - thickness;
                world.SetCell(x, y, wall ? wallMaterial : MaterialIds.Vacuum, wall ? componentId : (ushort)0);
            }
        }
    }
}

/// <summary>Authored test / demo scenes.</summary>
public static class Scenes
{
    /// <summary>Description of the sealed ship's layout, for tests and the viewer.</summary>
    public readonly record struct ShipLayout(
        int X0, int Y0, int X1, int Y1, int Thickness,
        ushort HullId, ushort CargoId, int SandX0, int SandY0, int SandX1, int SandY1)
    {
        public bool IsInterior(int x, int y)
            => x >= X0 + Thickness && x < X1 - Thickness && y >= Y0 + Thickness && y < Y1 - Thickness;
        public bool IsShell(int x, int y)
            => x >= X0 && x < X1 && y >= Y0 && y < Y1 && !IsInterior(x, y);
    }

    /// <summary>
    /// A sealed ship: a solid wall shell (component "hull") in a 4×3-chunk world (256×192 cells) at
    /// 0.05 m base cells, with a block of sand (component "cargo_sand") floating in the vacuum interior.
    /// The sand block deliberately straddles chunk boundaries.
    /// </summary>
    public static World SealedShip(out ShipLayout layout, double baseCellSize = 0.05)
    {
        var world = new World(4, 3, baseCellSize, MaterialTable.CreateDefault());
        // Allocate the whole grid so the interior vacuum is explicit cells.
        SceneBuilder.FillRect(world, 0, 0, world.WidthInCells, world.HeightInCells, MaterialIds.Vacuum);

        var hull = world.Components.Add(objectId: 1, tag: "hull");
        var cargo = world.Components.Add(objectId: 1, tag: "cargo_sand");

        layout = new ShipLayout(16, 16, 240, 176, 4, hull.Id, cargo.Id, 50, 40, 140, 90);
        SceneBuilder.Shell(world, layout.X0, layout.Y0, layout.X1, layout.Y1, layout.Thickness, MaterialIds.Wall, hull.Id);
        SceneBuilder.FillRect(world, layout.SandX0, layout.SandY0, layout.SandX1, layout.SandY1, MaterialIds.Sand, cargo.Id);
        world.SnapshotComponentInitials();
        return world;
    }

    /// <summary>Standard sea-level air, Pa / K.</summary>
    public const double OneAtmosphere = 101_325.0;
    public const double RoomTemperature = 293.15;

    /// <summary>The sealed ship with its interior filled with air at 1 atm and 293.15 K; vacuum outside.</summary>
    public static World PressurisedShip(out ShipLayout layout, double baseCellSize = 0.05)
    {
        var world = SealedShip(out layout, baseCellSize);
        var l = layout;
        world.Gas.FillRegion((x, y) => l.IsInterior(x, y), SpeciesTable.Air, OneAtmosphere, RoomTemperature);
        return world;
    }

    /// <summary>Layout of <see cref="LongShip"/>: hull plus a weakened plastic window membrane in the left wall.</summary>
    public readonly record struct LongShipLayout(int X0, int Y0, int X1, int Y1, int Thickness,
        int WindowX, int WindowY0, int WindowY1, ushort HullId, ushort WindowId)
    {
        public bool IsCabin(int x, int y)
            => (x >= X0 + Thickness && x < X1 - Thickness && y >= Y0 + Thickness && y < Y1 - Thickness)
               || (x > WindowX && x < X0 + Thickness && y >= WindowY0 && y < WindowY1);
        public int ChunkCount(World w)
        {
            int n = 0;
            for (int ky = Y0 >> Chunk.Shift; ky <= (Y1 - 1) >> Chunk.Shift; ky++)
            for (int kx = X0 >> Chunk.Shift; kx <= (X1 - 1) >> Chunk.Shift; kx++) n++;
            return n;
        }
    }

    /// <summary>
    /// A long pressurised ship for event tests: 8×3 chunks (25.6 × 9.6 m at 5 cm cells), a steel hull 4 cells
    /// thick (anchored: it is the parent object's frame), air at 1 atm inside, vacuum outside, scene edge open
    /// to vacuum. In the left wall a 20 cm opening is closed by a one-cell plastic membrane on the outer face
    /// whose cells carry <paramref name="windowDamage"/> (a weakened window). All bonds built.
    /// </summary>
    public static World LongShip(out LongShipLayout layout, ushort windowDamage = 50_000)
    {
        var world = new World(8, 3, 0.05, MaterialTable.CreateDefault()) { Edge = SceneEdge.OpenToVacuum };
        SceneBuilder.FillRect(world, 0, 0, world.WidthInCells, world.HeightInCells, MaterialIds.Vacuum);
        var hull = world.Components.Add(objectId: 1, tag: "hull");
        var window = world.Components.Add(objectId: 1, tag: "window");
        layout = new LongShipLayout(16, 16, 496, 176, 4, 16, 88, 92, hull.Id, window.Id);
        var l = layout;
        SceneBuilder.Shell(world, l.X0, l.Y0, l.X1, l.Y1, l.Thickness, MaterialIds.Wall, hull.Id);
        SceneBuilder.FillRect(world, l.X0, l.WindowY0, l.X0 + l.Thickness, l.WindowY1, MaterialIds.Vacuum);
        SceneBuilder.FillRect(world, l.WindowX, l.WindowY0, l.WindowX + 1, l.WindowY1, MaterialIds.Plastic, window.Id);
        world.BuildBonds(0, 0, world.WidthInCells, world.HeightInCells);
        for (int y = l.WindowY0; y < l.WindowY1; y++)
            world.ChunkAt(l.WindowX, y)!.Cells[Chunk.Index(l.WindowX & Chunk.Mask, y & Chunk.Mask)].Damage = windowDamage;
        world.Gas.FillRegion((x, y) => l.IsCabin(x, y), SpeciesTable.Air, OneAtmosphere, RoomTemperature);
        world.SnapshotComponentInitials();
        return world;
    }
}
