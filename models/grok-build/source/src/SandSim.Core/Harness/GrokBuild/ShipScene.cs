using System;
using System.Collections.Generic;

namespace SandSim.Core.Harness.GrokBuild;

/// <summary>
/// "modular-ship": a 11.5 x 3.8 m side-view ship at 2 cm cells (9 x 3 chunks), zero-G, open to vacuum, built
/// from four aluminium-shelled sections: mixed-materials cabin (air, 1 atm), a vacuum cargo hold with strapped
/// crates, a cryogenic tank section (LOX and LH2 tanks inside foam), and a thruster (copper-lined chamber
/// holding hot steam, stepped niobium nozzle). Post-run tools work: scene authoring only, no sim logic.
/// All internal walls that separate gas volumes sit on 8-cell (coarse gas cell) boundaries.
/// </summary>
public static class ShipScene
{
    public const int WidthChunks = 9, HeightChunks = 3;
    public const double CellSize = 0.02;
    // Section x ranges (cells). Bulkheads are 2 cells thick at the start of the next section's slot.
    public const int ShipX0 = 16, ShipX1 = 496, ShipY0 = 32, ShipY1 = 160;
    public const int BulkAB = 128, BulkBC = 256, BulkCD = 400; // each bulkhead occupies [x, x+2)
    public const int AxisY = 96;                               // thruster axis row

    public const double ChamberPressure = 3.0e6, ChamberTemperature = 3300; // steam, Pa / K
    public const double UllagePressure = 1.5e5;

    // Stepped nozzle: inner half-height (cells) by column.
    public static int ChamberHalf(int x)
        => x < 416 || x >= 536 ? 0 : x < 448 ? 16 : x < 464 ? 8 : x < 488 ? 16 : x < 512 ? 24 : 32;

    public static World Build()
    {
        var w = new World(WidthChunks, HeightChunks, CellSize, MaterialTable.CreateDefault())
        { Edge = SceneEdge.OpenToVacuum, Gravity = GravityField.None };
        SceneBuilder.FillRect(w, 0, 0, w.WidthInCells, w.HeightInCells, MaterialIds.Vacuum);
        ushort C(string tag) => w.Components.Add(1, tag).Id;
        void Fill(int x0, int y0, int x1, int y1, ushort m, ushort c) => SceneBuilder.FillRect(w, x0, y0, x1, y1, m, c);

        // ---- Aluminium shells (one component per section; bulkheads belong to the section on their left) ----
        ushort shA = C("shell_mixed"), shB = C("shell_cargo"), shC = C("shell_cryo"), shD = C("shell_thruster");
        void Shell(int x0, int x1, ushort c)
        {
            Fill(x0, ShipY0, x1, ShipY0 + 2, MaterialIds.Aluminium, c);   // top
            Fill(x0, ShipY1 - 2, x1, ShipY1, MaterialIds.Aluminium, c);   // bottom
        }
        Shell(ShipX0, BulkAB + 2, shA); Shell(BulkAB + 2, BulkBC + 2, shB);
        Shell(BulkBC + 2, BulkCD + 2, shC); Shell(BulkCD + 2, ShipX1, shD);
        Fill(ShipX0, ShipY0, ShipX0 + 2, ShipY1, MaterialIds.Aluminium, shA);
        Fill(BulkAB, ShipY0, BulkAB + 2, ShipY1, MaterialIds.Aluminium, shA);
        Fill(BulkBC, ShipY0, BulkBC + 2, ShipY1, MaterialIds.Aluminium, shB);
        Fill(BulkCD, ShipY0, BulkCD + 2, ShipY1, MaterialIds.Aluminium, shC);
        Fill(ShipX1 - 2, ShipY0, ShipX1, ShipY1, MaterialIds.Aluminium, shD); // aft plate (nozzle hole cut below)

        // ---- Section A: mixed materials, air at 1 atm. Interior x 18..128, y 34..158 ----
        ushort insul = C("insulation_lining"), ti = C("titanium"), frame = C("steel_frame"),
               panels = C("plastic_panels"), deck = C("composite_deck"), waterTank = C("water_tank");
        Fill(18, 34, 128, 42, MaterialIds.Insulation, insul);              // foam lining under the ceiling
        Fill(18, 42, 24, 158, MaterialIds.Titanium, ti);                  // titanium plate on the forward wall
        Fill(24, 134, 40, 158, MaterialIds.Titanium, ti);                 // titanium equipment block on the floor
        Fill(24, 96, 90, 98, MaterialIds.Wall, frame);                    // steel deck beam
        Fill(48, 42, 50, 90, MaterialIds.Wall, frame);                    // steel posts (hung from the ceiling...
        Fill(80, 58, 82, 96, MaterialIds.Wall, frame);                    //  ...standing on the beam...
        Fill(56, 98, 58, 140, MaterialIds.Wall, frame);                   //  ...hung from it...
        Fill(104, 110, 106, 158, MaterialIds.Wall, frame);                //  ...and standing on the floor)
        Fill(90, 96, 112, 98, MaterialIds.Composite, deck);               // carbon composite deck with a hatch gap
        Fill(120, 96, 128, 98, MaterialIds.Composite, deck);
        Fill(64, 42, 66, 70, MaterialIds.Plastic, panels);                // plastic partition panels
        Fill(72, 120, 74, 158, MaterialIds.Plastic, panels);
        Fill(108, 134, 124, 158, MaterialIds.Plastic, waterTank);         // plastic tank, full of water
        Fill(110, 136, 122, 158, MaterialIds.Water, waterTank);
        // ---- Section B: cargo hold (vacuum), interior x 130..256, y 34..158 ----
        ushort crate1 = C("crate_composite"), crate2 = C("crate_steel"), straps1 = C("straps_composite_crate"), straps2 = C("straps_steel_crate");
        Fill(150, 112, 186, 148, MaterialIds.Composite, crate1);          // 0.72 m composite crate, 20 cm above the floor
        Fill(166, 148, 170, 158, MaterialIds.Strap, straps1);             //   one 8 cm strap to the floor...
        Fill(166, 34, 170, 112, MaterialIds.Strap, straps1);              //   ...and one to the ceiling
        Fill(200, 128, 224, 152, MaterialIds.Wall, crate2);               // 0.48 m steel crate
        Fill(210, 152, 212, 158, MaterialIds.Strap, straps2);             //   one strap to the floor
        Fill(224, 138, 224 + (BulkBC - 224), 140, MaterialIds.Strap, straps2); //   one to the aft bulkhead
        // ---- Section C: cryogenic tanks, interior x 258..400, y 34..158 ----
        ushort loxTank = C("lox_tank"), lh2Tank = C("lh2_tank"), foam = C("cryo_insulation"), struts = C("cryo_struts"), loxLiq = C("lox"), lh2Liq = C("lh2");
        void Tank(int x0, int x1, ushort tank, ushort liq, ushort liquid)
        {
            Fill(x0 - 4, 44, x1 + 4, 148, MaterialIds.Insulation, foam);        // foam jacket
            Fill(x0, 48, x1, 144, MaterialIds.Aluminium, tank);                 // 2-cell aluminium tank wall
            Fill(x0 + 2, 50, x1 - 2, 142, MaterialIds.Vacuum, 0);
            Fill(x0 + 2, 58, x1 - 2, 142, liquid, liq);                         // liquid; top 8 rows are ullage
        }
        Tank(272, 328, loxTank, loxLiq, MaterialIds.Lox);
        Tank(344, 392, lh2Tank, lh2Liq, MaterialIds.Lh2);
        // titanium support struts (poor conductors) through the foam to the tank walls
        Fill(296, 34, 300, 48, MaterialIds.Titanium, struts); Fill(296, 144, 300, 158, MaterialIds.Titanium, struts);
        Fill(364, 34, 368, 48, MaterialIds.Titanium, struts); Fill(364, 144, 368, 158, MaterialIds.Titanium, struts);
        Fill(258, 94, 272, 98, MaterialIds.Titanium, struts); Fill(392, 94, 400, 98, MaterialIds.Titanium, struts);
        // ---- Section D: thruster. Chamber x 416..464 (+ stepped nozzle to x 536), axis y 96 ----
        ushort injector = C("injector"), liner = C("chamber_liner"), jacket = C("nozzle_jacket"), thrustFrame = C("thrust_frame");
        // cut the aft plate where the nozzle passes (the nozzle walls re-fill it below)
        Fill(ShipX1 - 2, AxisY - ChamberHalf(ShipX1 - 2) - 6, ShipX1, AxisY + ChamberHalf(ShipX1 - 2) + 6, MaterialIds.Vacuum, 0);
        Fill(410, AxisY - 22, 416, AxisY + 22, MaterialIds.Wall, injector);
        for (int x = 416; x < 536; x++)
        {
            int h = ChamberHalf(x);
            for (int k = 1; k <= 6; k++)
            {
                ushort m = k <= 3 ? MaterialIds.Copper : MaterialIds.Niobium;
                ushort c = k <= 3 ? liner : jacket;
                w.SetCell(x, AxisY - h - k, m, c);
                w.SetCell(x, AxisY + h - 1 + k, m, c);
            }
        }
        // shoulders: where a neighbouring column is wider, extend this column's wall out to its outer surface
        for (int x = 416; x < 536; x++)
        {
            int h = ChamberHalf(x), hn = Math.Max(ChamberHalf(x - 1), ChamberHalf(x + 1));
            for (int k = 7; k <= 6 + (hn - h); k++)
            {
                w.SetCell(x, AxisY - h - k, MaterialIds.Niobium, jacket);
                w.SetCell(x, AxisY + h - 1 + k, MaterialIds.Niobium, jacket);
            }
        }
        Fill(424, 34, 428, AxisY - 22, MaterialIds.Wall, thrustFrame);    // two steel struts: chamber jacket to the shell
        Fill(424, AxisY + 22, 428, 158, MaterialIds.Wall, thrustFrame);

        w.BuildBonds(0, 0, w.WidthInCells, w.HeightInCells);

        // ---- Gas ----
        w.Gas.FillRegion((x, y) => x >= 18 && x < 128 && y >= 34 && y < 158, SpeciesTable.Air, Scenes.OneAtmosphere, Scenes.RoomTemperature);
        w.Gas.FillRegion((x, y) => x >= 274 && x < 326 && y >= 50 && y < 58, SpeciesTable.VapourOf(MaterialIds.Lox), UllagePressure, 90.19);
        w.Gas.FillRegion((x, y) => x >= 346 && x < 390 && y >= 50 && y < 58, SpeciesTable.VapourOf(MaterialIds.Lh2), UllagePressure, 20.28);
        w.Gas.FillRegion((x, y) => x >= 416 && x < 464 && Math.Abs(y - AxisY + 0.5) < ChamberHalf(x),
            SpeciesTable.VapourOf(MaterialIds.Water), ChamberPressure, ChamberTemperature);
        // liquids and tanks start cold
        for (int y = 50; y < 144; y++)
            for (int x = 272; x < 396; x++) ColdIfCryo(w, x, y);
        // chamber hardware starts at room temperature (default)
        w.SnapshotComponentInitials();
        return w;
    }

    private static void ColdIfCryo(World w, int x, int y)
    {
        ushort m = w.GetMaterial(x, y);
        double t = m == MaterialIds.Lox ? 90.19 : m == MaterialIds.Lh2 ? 20.28 : 0;
        if (t > 0) w.SetCell(x, y, m, w.GetComponentId(x, y), t - 0.01); // just below boiling
        // tank walls and foam sit at room temperature (their own conduction cools them over time)
    }

    /// <summary>The outer aluminium skin (top, bottom, forward wall) is held fixed during events: it is the
    /// ship's frame. Bulkheads, tank walls, crates, straps and the engine are free to break and detach.</summary>
    public static AnchorSpec Anchors(World w)
        => AnchorSpec.ByRects(MaterialIds.Aluminium, (0, ShipY0, w.WidthInCells, ShipY0 + 2),
            (0, ShipY1 - 2, w.WidthInCells, ShipY1), (ShipX0, 0, ShipX0 + 2, w.HeightInCells));

    public static Dictionary<ushort, (int x, int y)> Enclosed(World w)
    {
        ushort Id(string tag) { foreach (var c in w.Components.All) if (c.Tag == tag) return c.Id; return 0; }
        return new()
        {
            [Id("shell_mixed")] = (36, 70),     // upper-left cabin bay
            [Id("lox_tank")] = (300, 53),       // LOX ullage
            [Id("lh2_tank")] = (366, 53),       // LH2 ullage
        };
    }

    /// <summary>The outline of the ship as a human-readable section list, for docs and tests.</summary>
    public static readonly (string name, int x0, int x1)[] Sections =
    {
        ("mixed", ShipX0, BulkAB + 2), ("cargo", BulkAB + 2, BulkBC + 2), ("cryo", BulkBC + 2, BulkCD + 2), ("thruster", BulkCD + 2, ShipX1),
    };
}
