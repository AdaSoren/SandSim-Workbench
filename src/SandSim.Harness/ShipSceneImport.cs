using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SandSim.Core.Harness;

// Pulsar4X ship designs as official v2 scenes. Pulsar4X exports a ship as a Pulsar4X.Damage.Abstractions.ShipScene
// (System.Text.Json, PascalCase, integer enums; ship frame +X nose, +Y port). ShipSceneImport turns the plan slice of
// one into an ordinary SceneSpec (rect / shell / disc / gas ops at a fixed base cell size), so every consumer of official
// scenes (scene dropdown, runner, scenarios, a model's own scene list) gets the ships without a second scene system.
// The files live in scenes/pulsar4x/*.shipscene.json; SceneFiles.LoadFolder and SceneFiles.Find pick them up.

/// <summary>The parts of a Pulsar4X ShipScene (1.1.0) the importer reads. Extra properties in the file are ignored.</summary>
public sealed class PulsarShipScene
{
    public string DesignId { get; set; } = "";
    public int LayoutVersion { get; set; }
    public string SceneHash { get; set; } = "";
    public List<PulsarMaterial> Materials { get; set; } = new();
    public List<PulsarSlice> Slices { get; set; } = new();
    public double CellHintM { get; set; }

    public PulsarMaterial? Material(string key) => Materials.FirstOrDefault(m => m.Key == key);
}

public sealed class PulsarMaterial
{
    public string Key { get; set; } = "";
    public double DensityKgM3 { get; set; }
    public double MeltingPointK { get; set; }
}

public sealed class PulsarVec2
{
    public double X { get; set; }
    public double Y { get; set; }
}

public sealed class PulsarRect
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

/// <summary>One 2D cut, ship frame, centred on the ship's origin. The first slice is the top-down plan.</summary>
public sealed class PulsarSlice
{
    public string SliceId { get; set; } = "";
    public double WidthM { get; set; }
    public double HeightM { get; set; }
    public double DepthM { get; set; }
    /// <summary>Closed outline of the outer hull (last point joins the first).</summary>
    public List<PulsarVec2> ArmorOutlineM { get; set; } = new();
    public List<PulsarBlock> Blocks { get; set; } = new();
}

/// <summary>Pulsar4X BlockShape (integer in the file).</summary>
public enum PulsarBlockShape { Rectangle = 0, Circle = 1, RectangleShell = 2, CircleShell = 3 }

/// <summary>Pulsar4X BondKind (integer in the file).</summary>
public enum PulsarBond { Loose = 0, Bolted = 1, Welded = 2 }

/// <summary>Pulsar4X BlockContents (integer in the file).</summary>
public enum PulsarContents { Solid = 0, Armor, Structure, Machinery, Electronics, Fuel, Coolant, Explosive, Cargo, Crew, Empty }

public sealed class PulsarBlock
{
    public string SlotId { get; set; } = "";
    public PulsarBlockShape Shape { get; set; }
    public PulsarRect BoundsM { get; set; } = new();
    public string MaterialKey { get; set; } = "";
    public PulsarBond Bond { get; set; }
    public PulsarContents Contents { get; set; }
    public double MassKg { get; set; }
    public double ThicknessM { get; set; }
    public double RadiusM { get; set; }
}

/// <summary>One ship of scenes/pulsar4x/manifest.json (names and figures for the scene description).</summary>
public sealed class PulsarManifestShip
{
    public string File { get; set; } = "";
    public string DesignId { get; set; } = "";
    public string? Name { get; set; }
    public string? InstanceName { get; set; }
    public string? Role { get; set; }
    public string? Armor { get; set; }
    public int ComponentCount { get; set; }
    public double LengthM { get; set; }
    public double BeamM { get; set; }
    public double DesignMassKg { get; set; }
}

public sealed class PulsarManifest
{
    public List<PulsarManifestShip> Ships { get; set; } = new();
}

/// <summary>A Pulsar4X material key mapped to a scene material name.</summary>
/// <param name="Material">Canonical scene material name (required or optional v2 name).</param>
/// <param name="Rule">How it was chosen, for humans and tests: "resource", "composite", "density fallback", "default fallback".</param>
public sealed record PulsarMaterialMapping(string Material, string Rule)
{
    public bool IsLiquid => Material is "lox" or "lh2" or "water" or "rp1";
    public bool IsGas => Material is "air" or "nitrogen";
    /// <summary>Load temperature: cryogenic liquids below their boiling points, everything else at room temperature.</summary>
    public double TemperatureK => Material switch { "lox" => 90, "lh2" => 20, _ => ShipSceneImport.RoomK };
}

public static class ShipSceneImport
{
    /// <summary>Folder under a scenes folder that holds the Pulsar4X files.</summary>
    public const string FolderName = "pulsar4x";
    public const string FilePattern = "*.shipscene.json";
    public const string FileSuffix = ".shipscene.json";
    public const string IdPrefix = "pulsar4x-";
    /// <summary>Base cell size of every imported ship. Pulsar's CellHintM (about 0.9 m) would make most components
    /// smaller than a cell; 5 cm keeps the 1-2 cm component walls as sub-cell features and the largest ship near 1.1 M cells.</summary>
    public const double DefaultCellSizeM = 0.05;
    /// <summary>Empty vacuum around the ship's extents on every side, so a projectile can start anywhere around it.</summary>
    public const double DefaultMarginM = 6.0;
    /// <summary>Component tag of the hull armour (all of Pulsar's armour plate ids, "armor.N[.k]", share it).</summary>
    public const string ArmorTag = "armor";
    /// <summary>Label suffix of the per-cell armour rects of a slanted plate (each holds an equal share of the
    /// plate's area, so it is thinner than the plate). Straight plates are whole rects at the plate thickness.</summary>
    public const string SlantedCellLabel = "slanted cell";
    public const double RoomK = 293;
    public const double CabinPressurePa = 101325;
    /// <summary>A cargo block is drawn at its fill fraction of the bay (see <see cref="Convert"/>), never below this share.</summary>
    public const double MinCargoFill = 0.1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static PulsarShipScene Parse(string json) =>
        JsonSerializer.Deserialize<PulsarShipScene>(json, Json) ?? throw new JsonException("Not a Pulsar4X ShipScene.");

    public static bool IsShipSceneFile(string path) => path.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ ids

    private static readonly string[] DesignPrefixes = { "flashpoint-ship-", "default-ship-design-", "ship-design-", "ship-" };

    /// <summary>Scene id for a design id: "flashpoint-ship-skiff" -> "pulsar4x-skiff", "default-ship-design-miner" -> "pulsar4x-miner".</summary>
    public static string SceneIdFor(string designId)
    {
        string s = designId.Trim().ToLowerInvariant();
        foreach (string p in DesignPrefixes)
            if (s.StartsWith(p, StringComparison.Ordinal) && s.Length > p.Length) { s = s[p.Length..]; break; }
        return IdPrefix + s;
    }

    // ------------------------------------------------------------------ materials

    /// <summary>Pulsar4X resource names (lower case) and the scene material each stands for.</summary>
    public static readonly IReadOnlyDictionary<string, string> Resources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["stainless-steel"] = "steel", ["steel"] = "steel", ["iron"] = "steel", ["nickel"] = "steel",
        // No tungsten in the v2 material list: steel is the nearest hard, high-melting structural metal.
        ["tungsten"] = "steel", ["rare-earth-elements"] = "steel",
        ["aluminium"] = "aluminium", ["aluminum"] = "aluminium",
        ["titanium"] = "titanium",
        ["copper"] = "copper",
        ["plastic"] = "plastic", ["polymer"] = "plastic", ["rubber"] = "plastic",
        // Lithium (battery cells): light and flammable; plastic is the nearest of the available names.
        ["lithium"] = "plastic",
        ["graphite"] = "carbon", ["carbon"] = "carbon", ["carbon-fibre"] = "carbon", ["carbon-fiber"] = "carbon",
        // Reactor fuel (oxide pellets) and silicon: brittle, ceramic-like.
        ["fissile-fuels"] = "ceramic", ["uranium"] = "ceramic", ["thorium"] = "ceramic", ["silicon"] = "ceramic", ["ceramic"] = "ceramic",
        ["glass"] = "glass",
        ["water"] = "water", ["ice"] = "water",
        ["lox"] = "lox", ["oxygen"] = "lox",
        // "ntp": nuclear-thermal propellant, liquid hydrogen (Pulsar gives it 70.8 kg/m^3, melting point 14 K).
        ["lh2"] = "lh2", ["hydrogen"] = "lh2", ["ntp"] = "lh2",
        // Hydrocarbon fuels: RP-1 is the liquid fuel in the material list.
        ["methane"] = "rp1", ["rp1"] = "rp1", ["rp-1"] = "rp1", ["kerosene"] = "rp1", ["hydrocarbons"] = "rp1",
        ["air"] = "air", ["nitrogen"] = "nitrogen",
        ["rock"] = "rock", ["regolith"] = "rock", ["minerals"] = "rock",
        ["wood"] = "wood",
    };

    /// <summary>Candidates for keys the table does not know, with reference densities (kg/m^3): the nearest by
    /// log-density wins. Structural solids only, so an unknown munition or part never becomes a liquid.</summary>
    public static readonly IReadOnlyList<(string Material, double DensityKgM3)> DensityCandidates = new[]
    {
        ("plastic", 1200.0), ("aluminium", 2700.0), ("titanium", 4500.0), ("steel", 7900.0), ("copper", 8960.0),
    };

    /// <summary>Material for a key with neither a known resource nor a density.</summary>
    public const string DefaultMaterial = "aluminium";

    /// <summary>
    /// Map a Pulsar4X material key to a scene material.
    /// "armor:&lt;res&gt;" and "contents:&lt;res&gt;" map by the resource; "composite:a=0.4|b=0.6" sums the shares per scene
    /// material and takes the largest (unknown resources pool their shares; if that pool is larger, or nothing is known,
    /// the density rule decides); a bare resource maps through <see cref="Resources"/>. Anything else: the
    /// <see cref="DensityCandidates"/> entry nearest the key's density, or <see cref="DefaultMaterial"/> without one.
    /// </summary>
    public static PulsarMaterialMapping MapMaterial(string key, double? densityKgM3 = null)
    {
        string k = (key ?? "").Trim();
        int colon = k.IndexOf(':');
        string kind = colon > 0 ? k[..colon].ToLowerInvariant() : "";
        string body = colon > 0 ? k[(colon + 1)..] : k;
        if (kind == "composite")
        {
            var shares = new Dictionary<string, double>(StringComparer.Ordinal);
            double unknown = 0;
            foreach (string part in body.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                string res = (eq > 0 ? part[..eq] : part).Trim();
                double share = eq > 0 && double.TryParse(part[(eq + 1)..], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : 0;
                if (Resources.TryGetValue(res, out string? mat)) shares[mat] = shares.GetValueOrDefault(mat) + share;
                else unknown += share;
            }
            if (shares.Count > 0)
            {
                // Largest share; on a tie the material met first in the key wins (OrderByDescending is stable).
                var best = shares.OrderByDescending(p => p.Value).First();
                if (best.Value >= unknown) return new(best.Key, "composite");
            }
            return ByDensity(densityKgM3);
        }
        if (Resources.TryGetValue(body, out string? m)) return new(m, "resource");
        return ByDensity(densityKgM3);
    }

    private static PulsarMaterialMapping ByDensity(double? densityKgM3)
    {
        if (densityKgM3 is not { } d || !(d > 0) || double.IsInfinity(d)) return new(DefaultMaterial, "default fallback");
        var best = DensityCandidates.OrderBy(c => Math.Abs(Math.Log(c.DensityKgM3 / d))).First();
        return new(best.Material, "density fallback");
    }

    // ------------------------------------------------------------------ conversion

    /// <summary>
    /// The plan slice of <paramref name="ship"/> as an official scene, zero-G, vacuum outside.
    /// <list type="bullet">
    /// <item>Grid: the ship's extents (armour outline and blocks) plus <paramref name="marginM"/> of vacuum on every side,
    /// rounded up to whole cells, ship centred. Ship +X (nose) is scene +x (right), ship +Y (port) is scene +y (up).</item>
    /// <item>Components: one per Pulsar slot id (tag = the slot id, e.g. "r0.0:default-design-bridge-well"), in order of
    /// first appearance, then <see cref="ArmorTag"/> for all armour plates.</item>
    /// <item>Blocks: Rectangle -> rect, Circle -> disc, RectangleShell -> shell, CircleShell -> disc with a vacuum disc
    /// inside. Crew blocks are cabin air at 101 kPa (gas op); Empty blocks stay vacuum; Cargo blocks are drawn at their
    /// fill fraction (mass over density x area x slice depth, at least <see cref="MinCargoFill"/>) about the block
    /// centre; every other block is solid or liquid by its material. Loose solids are "free" (their own body), liquids
    /// "none", everything else "structure".</item>
    /// <item>Armour: Pulsar's armour plate blocks (straight plates and a staircase of squares for slanted ones) are
    /// replaced by the armour outline drawn at the plate thickness on the inside of the outline: one thin rect per
    /// straight segment, and for slanted segments one sub-cell rect per cell the segment crosses (4-connected, no
    /// diagonal gaps), each holding an equal share of the segment's plate area.</item>
    /// </list>
    /// </summary>
    public static SceneSpec Convert(PulsarShipScene ship, string? id = null, string? description = null,
        double cellSizeM = DefaultCellSizeM, double marginM = DefaultMarginM)
    {
        if (ship.Slices.Count == 0) throw new InvalidOperationException($"ShipScene '{ship.DesignId}' has no slices.");
        if (!(cellSizeM > 0)) throw new ArgumentOutOfRangeException(nameof(cellSizeM));
        var slice = ship.Slices[0];
        double c = cellSizeM;

        // Extents in the ship frame.
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        void Grow(double x, double y) { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
        foreach (var p in slice.ArmorOutlineM) Grow(p.X, p.Y);
        foreach (var b in slice.Blocks)
        {
            if (b.Contents == PulsarContents.Armor || !(b.BoundsM.Width > 0) || !(b.BoundsM.Height > 0)) continue;
            Grow(b.BoundsM.X, b.BoundsM.Y); Grow(b.BoundsM.X + b.BoundsM.Width, b.BoundsM.Y + b.BoundsM.Height);
        }
        if (double.IsInfinity(minX)) throw new InvalidOperationException($"ShipScene '{ship.DesignId}' has no geometry.");
        int wCells = (int)Math.Ceiling((maxX - minX + 2 * marginM) / c - 1e-9);
        int hCells = (int)Math.Ceiling((maxY - minY + 2 * marginM) / c - 1e-9);
        // Whole cells, so the ship sits on the same cell boundaries as the grid. Centred.
        double offX = Math.Round((0.5 * wCells * c - 0.5 * (minX + maxX)) / c) * c;
        double offY = Math.Round((0.5 * hCells * c - 0.5 * (minY + maxY)) / c) * c;

        var spec = new SceneSpec
        {
            Id = id ?? SceneIdFor(ship.DesignId),
            Description = description ?? $"Pulsar4X design {ship.DesignId} (ShipScene plan slice).",
            WidthM = wCells * c,
            HeightM = hCells * c,
            CellSizeM = c,
            Gravity = new GravitySpec { Kind = GravityKind.None },
            Exterior = "vacuum",
            DefaultTemperatureK = RoomK,
        };

        double Density(string key) => ship.Material(key)?.DensityKgM3 ?? 0;
        var tags = new List<string>();
        foreach (var b in slice.Blocks)
            if (b.Contents != PulsarContents.Armor && !string.IsNullOrEmpty(b.SlotId) && !tags.Contains(b.SlotId)) tags.Add(b.SlotId);

        // ---- component blocks
        foreach (var b in slice.Blocks)
        {
            if (b.Contents == PulsarContents.Armor) continue;
            var r = b.BoundsM;
            if (!(r.Width > 0) || !(r.Height > 0) || b.Contents == PulsarContents.Empty) continue;
            string? tag = string.IsNullOrEmpty(b.SlotId) ? null : b.SlotId;
            double x = r.X + offX, y = r.Y + offY;
            string label = $"{b.SlotId} {b.Contents.ToString().ToLowerInvariant()} {b.Shape} ({b.MaterialKey})";

            if (b.Contents == PulsarContents.Crew)
            {
                spec.Ops.Add(new SceneOpSpec
                {
                    Op = "gas", Label = label + " cabin air", Component = tag, Species = "air",
                    XM = x, YM = y, WM = r.Width, HM = r.Height, PressurePa = CabinPressurePa, TemperatureK = RoomK,
                });
                continue;
            }

            var map = MapMaterial(b.MaterialKey, Density(b.MaterialKey));
            if (map.IsGas)
            {
                spec.Ops.Add(new SceneOpSpec
                {
                    Op = "gas", Label = label, Component = tag, Species = map.Material,
                    XM = x, YM = y, WM = r.Width, HM = r.Height, PressurePa = CabinPressurePa, TemperatureK = RoomK,
                });
                continue;
            }
            string bond = map.IsLiquid ? "none" : b.Bond == PulsarBond.Loose ? "free" : "structure";
            double? temp = map.TemperatureK != RoomK ? map.TemperatureK : null;
            SceneOpSpec Op(string op) => new()
            {
                Op = op, Label = label, Component = tag, Material = map.Material, Bond = bond, TemperatureK = temp,
            };

            if (b.Contents == PulsarContents.Cargo)
            {
                double rho = Density(b.MaterialKey);
                double fill = rho > 0 && slice.DepthM > 0 ? b.MassKg / (rho * r.Width * r.Height * slice.DepthM) : 1;
                fill = Math.Clamp(double.IsFinite(fill) ? fill : 1, MinCargoFill, 1);
                double s = Math.Sqrt(fill), w = r.Width * s, h = r.Height * s;
                var o = Op("rect");
                o.XM = x + 0.5 * (r.Width - w); o.YM = y + 0.5 * (r.Height - h); o.WM = w; o.HM = h;
                spec.Ops.Add(o);
                continue;
            }

            switch (b.Shape)
            {
                case PulsarBlockShape.Circle:
                case PulsarBlockShape.CircleShell:
                {
                    double rad = b.RadiusM > 0 ? b.RadiusM : 0.5 * Math.Min(r.Width, r.Height);
                    var o = Op("disc");
                    o.XM = x + 0.5 * r.Width; o.YM = y + 0.5 * r.Height; o.RadiusM = rad;
                    spec.Ops.Add(o);
                    if (b.Shape == PulsarBlockShape.CircleShell && b.ThicknessM > 0 && rad - b.ThicknessM > 0.5 * c)
                        spec.Ops.Add(new SceneOpSpec
                        {
                            Op = "disc", Label = label + " hollow", Material = "vacuum",
                            XM = o.XM, YM = o.YM, RadiusM = rad - b.ThicknessM,
                        });
                    break;
                }
                case PulsarBlockShape.RectangleShell when b.ThicknessM > 0 && 2 * b.ThicknessM < Math.Min(r.Width, r.Height):
                {
                    var o = Op("shell");
                    o.XM = x; o.YM = y; o.WM = r.Width; o.HM = r.Height; o.ThicknessM = b.ThicknessM;
                    spec.Ops.Add(o);
                    break;
                }
                default:
                {
                    var o = Op("rect");
                    o.XM = x; o.YM = y; o.WM = r.Width; o.HM = r.Height;
                    spec.Ops.Add(o);
                    break;
                }
            }
        }

        // ---- armour outline
        var plates = slice.Blocks.Where(b => b.Contents == PulsarContents.Armor).ToList();
        if (slice.ArmorOutlineM.Count >= 3)
        {
            string armorKey = plates.Count > 0 ? plates[0].MaterialKey : "armor:aluminium";
            double t = plates.Count > 0 ? plates.Max(b => b.ThicknessM) : 0;
            if (!(t > 0)) t = 0.002;
            var map = MapMaterial(armorKey, Density(armorKey));
            AddArmor(spec, slice.ArmorOutlineM, offX, offY, t, map.Material, $"armour {armorKey} {t * 1000:0.#} mm");
            tags.Add(ArmorTag);
        }
        foreach (string tag in tags) spec.Components.Add(new SceneComponentSpec { Tag = tag });
        return spec;
    }

    private static void AddArmor(SceneSpec spec, List<PulsarVec2> outline, double offX, double offY, double t, string material, string label)
    {
        double c = spec.CellSizeM;
        int n = outline.Count;
        double area2 = 0;
        for (int i = 0; i < n; i++)
        {
            var a = outline[i]; var b = outline[(i + 1) % n];
            area2 += a.X * b.Y - b.X * a.Y;
        }
        double inward = area2 >= 0 ? 1 : -1; // counter-clockwise outline: the inside is on the left
        void Rect(double x, double y, double w, double h, string what) => spec.Ops.Add(new SceneOpSpec
        {
            Op = "rect", Label = $"{label} {what}", Component = ArmorTag, Material = material, Bond = "structure",
            XM = x, YM = y, WM = w, HM = h,
        });

        for (int s = 0; s < n; s++)
        {
            double ax = outline[s].X + offX, ay = outline[s].Y + offY;
            double bx = outline[(s + 1) % n].X + offX, by = outline[(s + 1) % n].Y + offY;
            double dx = bx - ax, dy = by - ay, len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) continue;
            double nx = -dy / len * inward, ny = dx / len * inward; // inward normal
            // Plates are far thinner than a cell. Every plate rect is placed on whole-cell boundaries along the plate
            // and against the cell's lower / left edge across it, so the starter SceneRaster (rounding) and a
            // half-coverage rasteriser pick the same cells. A straight plate keeps its real thickness in every cell it
            // covers (its ends are extended to the cells holding the corners, which the next plate shares).
            const double straight = 1e-4;
            bool thin = t < c;
            if (Math.Abs(dy) <= straight * len)
            {
                double ym = 0.5 * (ay + by) + 0.5 * t * Math.Sign(ny);
                if (!thin) { Rect(Math.Min(ax, bx), ym - 0.5 * t, Math.Abs(dx), t, $"segment {s}"); continue; }
                double x0 = Math.Floor(Math.Min(ax, bx) / c + 1e-9) * c, x1 = Math.Ceiling(Math.Max(ax, bx) / c - 1e-9) * c;
                if (x1 - x0 < c) x1 = x0 + c;
                Rect(x0, Math.Floor(ym / c) * c, x1 - x0, t, $"segment {s}");
                continue;
            }
            if (Math.Abs(dx) <= straight * len)
            {
                double xm = 0.5 * (ax + bx) + 0.5 * t * Math.Sign(nx);
                if (!thin) { Rect(xm - 0.5 * t, Math.Min(ay, by), t, Math.Abs(dy), $"segment {s}"); continue; }
                double y0 = Math.Floor(Math.Min(ay, by) / c + 1e-9) * c, y1 = Math.Ceiling(Math.Max(ay, by) / c - 1e-9) * c;
                if (y1 - y0 < c) y1 = y0 + c;
                Rect(Math.Floor(xm / c) * c, y0, t, y1 - y0, $"segment {s}");
                continue;
            }
            // Slanted: the cells the segment's inner face crosses (shifted half a plate inward), 4-connected.
            double sx = 0.5 * t * nx, sy = 0.5 * t * ny;
            var cells = new List<(int I, int J)>();
            int steps = Math.Max(2, (int)Math.Ceiling(len / (c / 8)));
            (int, int)? last = null;
            for (int k = 0; k <= steps; k++)
            {
                double px = ax + sx + dx * k / steps, py = ay + sy + dy * k / steps;
                var cell = ((int)Math.Floor(px / c), (int)Math.Floor(py / c));
                if (last is { } l && cell != l)
                {
                    if (cell.Item1 != l.Item1 && cell.Item2 != l.Item2)
                    {
                        // Diagonal step: add the face neighbour nearer the line, so the plate has no corner-only gap.
                        var c1 = (cell.Item1, l.Item2); var c2 = (l.Item1, cell.Item2);
                        double d1 = LineDistance(c1, c, ax + sx, ay + sy, dx, dy, len), d2 = LineDistance(c2, c, ax + sx, ay + sy, dx, dy, len);
                        var mid = d1 <= d2 ? c1 : c2;
                        if (!cells.Contains(mid)) cells.Add(mid);
                    }
                    if (!cells.Contains(cell)) cells.Add(cell);
                }
                else if (last == null) cells.Add(cell);
                last = cell;
            }
            double share = len * t / cells.Count; // plate area per cell, m^2
            bool flat = Math.Abs(dx) >= Math.Abs(dy);
            foreach (var (i, j) in cells)
            {
                double d = Math.Min(share / c, c);
                if (flat) Rect(i * c, j * c, c, d, $"segment {s} {SlantedCellLabel}");
                else Rect(i * c, j * c, d, c, $"segment {s} {SlantedCellLabel}");
            }
        }
    }

    private static double LineDistance((int I, int J) cell, double c, double ax, double ay, double dx, double dy, double len)
    {
        double px = (cell.I + 0.5) * c - ax, py = (cell.J + 0.5) * c - ay;
        return Math.Abs(px * dy - py * dx) / len;
    }

    // ------------------------------------------------------------------ files

    /// <summary>Scene description from the manifest entry when there is one.</summary>
    public static string Describe(PulsarShipScene ship, PulsarManifestShip? m, string fileName)
    {
        string name = m?.Name ?? ship.DesignId;
        string who = m?.InstanceName is { Length: > 0 } inst ? $" ({inst})" : "";
        string role = m?.Role is { Length: > 0 } r ? $", {r}" : "";
        string dims = m != null && m.LengthM > 0 ? $" {m.LengthM:0.#} x {m.BeamM:0.#} m, design mass {m.DesignMassKg / 1000:0} t," : "";
        string armour = m?.Armor is { Length: > 0 } a ? $" armour {a}." : "";
        return $"Pulsar4X {name}{who}{role}:{dims}{armour} Imported from {fileName} (ShipScene plan slice, +x nose, +y port) at "
             + $"{DefaultCellSizeM * 100:0} cm cells with {DefaultMarginM:0} m of vacuum around, zero-G. Components are Pulsar slot ids; "
             + "crew spaces hold cabin air, other cavities are vacuum.";
    }

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (DateTime Mtime, long Length, DateTime ManifestMtime, string Json)> Cache = new(StringComparer.Ordinal);

    /// <summary>Import one ShipScene file (description from manifest.json beside it, if any). Conversions are cached per
    /// file and modification time; every call returns a fresh SceneSpec.</summary>
    public static SceneSpec Load(string path)
    {
        string full = Path.GetFullPath(path);
        var fi = new FileInfo(full);
        string manifestPath = Path.Combine(fi.DirectoryName ?? ".", "manifest.json");
        DateTime manifestMtime = File.Exists(manifestPath) ? File.GetLastWriteTimeUtc(manifestPath) : DateTime.MinValue;
        lock (CacheLock)
        {
            if (Cache.TryGetValue(full, out var hit) && hit.Mtime == fi.LastWriteTimeUtc && hit.Length == fi.Length && hit.ManifestMtime == manifestMtime)
                return SceneSpec.Parse(hit.Json);
        }
        var ship = Parse(File.ReadAllText(full));
        PulsarManifestShip? entry = null;
        if (File.Exists(manifestPath))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<PulsarManifest>(File.ReadAllText(manifestPath), Json);
                entry = manifest?.Ships.FirstOrDefault(s => string.Equals(s.File, fi.Name, StringComparison.OrdinalIgnoreCase))
                        ?? manifest?.Ships.FirstOrDefault(s => s.DesignId == ship.DesignId);
            }
            catch (JsonException) { /* description falls back to the design id */ }
        }
        var spec = Convert(ship, SceneIdFor(ship.DesignId), Describe(ship, entry, fi.Name));
        string json = spec.ToJson();
        lock (CacheLock) Cache[full] = (fi.LastWriteTimeUtc, fi.Length, manifestMtime, json);
        return SceneSpec.Parse(json);
    }

    /// <summary>The ShipScene files in <paramref name="scenesDir"/>/pulsar4x, sorted by name.</summary>
    public static IEnumerable<string> Files(string scenesDir)
    {
        string dir = Path.Combine(scenesDir, FolderName);
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return Directory.GetFiles(dir, FilePattern).OrderBy(f => f, StringComparer.Ordinal);
    }

    /// <summary>Every ship in <paramref name="scenesDir"/>/pulsar4x as a scene.</summary>
    public static List<SceneSpec> LoadFolder(string scenesDir) => Files(scenesDir).Select(Load).ToList();

    /// <summary>The ship whose scene id is <paramref name="id"/> in <paramref name="scenesDir"/>/pulsar4x, or null.</summary>
    public static SceneSpec? Find(string scenesDir, string id)
    {
        if (!id.StartsWith(IdPrefix, StringComparison.Ordinal)) return null;
        foreach (string f in Files(scenesDir))
        {
            // Cheap check on the file name first ("...-skiff.shipscene.json" for "pulsar4x-skiff"), then the design id.
            string stem = Path.GetFileName(f)[..^FileSuffix.Length];
            if (SceneIdFor(stem) == id || stem.EndsWith("-" + id[IdPrefix.Length..], StringComparison.Ordinal))
            {
                var s = Load(f);
                if (s.Id == id) return s;
            }
        }
        foreach (string f in Files(scenesDir))
        {
            var s = Load(f);
            if (s.Id == id) return s;
        }
        return null;
    }
}
