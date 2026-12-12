using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

public enum SceneSource
{
    /// <summary>Authored by the entrant, inside its own code or data.</summary>
    Model,
    /// <summary>Authored by the workbench (Marie): neutral scene files, or model-specific scenes listed in model.json.</summary>
    Workbench,
}

/// <summary>One row of the scene dropdown.</summary>
public sealed record SceneEntry(string Key, string Id, string Description, SceneSource Source, WorkbenchScene? Neutral, SceneSpec? Official = null)
{
    public const string NeutralPrefix = "wb:";
    public const string OfficialPrefix = "v2:";
    public bool IsNeutral => Neutral != null;
    /// <summary>An official metre-based v2 scene: loaded natively by sims that implement TryLoadSceneSpec, else painted.</summary>
    public bool IsOfficial => Official != null;
    public string Label => IsOfficial ? (Id.StartsWith(ShipSceneImport.IdPrefix, StringComparison.Ordinal) ? $"{Id}  (Pulsar4X ship)" : $"{Id}  (official v2)") : IsNeutral ? $"{Id}  (any model)" : Source == SceneSource.Workbench ? $"{Id}  (this model only)" : Id;
}

/// <summary>
/// A model-neutral scene: drawn through ISimHarness.Paint onto a model's blank
/// "canvas" scene, using material names with fallbacks. Coordinates are fractions
/// of the canvas grid (0..1, top-left origin), sizes in metres where noted, so the
/// same file runs on any grid. Saved as scenes/*.json.
///
/// Limits (it only uses the shared contract): painted cells are booked by the sim
/// as injected mass/energy; no gas fill, components, bonds or joints beyond what the
/// sim does with painted cells; grid size and cell size come from the canvas scene.
/// </summary>
public sealed class WorkbenchScene
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Paint every non-vacuum canvas cell back to vacuum first.</summary>
    public bool Clear { get; set; } = true;
    /// <summary>
    /// Empty border as a fraction of the canvas on each side (0..0.45, default 0.25).
    /// Ops are placed in the inner rectangle and metre sizes are scaled by (1-2*margin),
    /// so the object is smaller and centred, leaving room for a projectile to start.
    /// The shared contract cannot enlarge a model's grid.
    /// </summary>
    public double Margin { get; set; } = DefaultMargin;
    public const double DefaultMargin = 0.25;
    public List<SceneOp> Ops { get; set; } = new();

    public static WorkbenchScene Load(string path) =>
        JsonSerializer.Deserialize<WorkbenchScene>(File.ReadAllText(path), ModelManifest.Json) ?? throw new InvalidDataException(path);

    public static List<WorkbenchScene> LoadFolder(string? dir)
    {
        var list = new List<WorkbenchScene>();
        if (dir == null || !Directory.Exists(dir)) return list;
        foreach (string f in Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
            if (!SceneFiles.IsSceneFile(f)) // official metre-based scenes share the folder; they load through SceneFiles
                list.Add(Load(f));
        return list;
    }

    /// <summary>Load the canvas scene and paint this scene onto it. Runs model code: call on the sim thread.</summary>
    public SceneLoadReport Apply(ISimHarness sim, string canvasSceneId)
    {
        var report = new SceneLoadReport { CanvasScene = canvasSceneId };
        sim.LoadScene(canvasSceneId);
        var g = sim.Grid;
        if (Clear)
        {
            var mat = new float[g.CellCount];
            if (sim.ReadOverlay(OverlayKind.Material, mat))
                for (int i = 0; i < mat.Length; i++)
                    if (mat[i] != 0) report.CellsPainted += sim.Paint(PaintOp.Vacuum(i % g.Width, i / g.Width, 0));
        }
        double margin = Math.Clamp(Margin, 0, 0.45);
        double scale = 1 - 2 * margin;
        foreach (var op in Ops)
            op.Apply(sim, g, report, margin, scale);
        return report;
    }

    public static int? MatchMaterial(IReadOnlyList<MaterialInfo> materials, IEnumerable<string> names)
    {
        static string Norm(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        foreach (string want in names)
        {
            string n = Norm(want);
            foreach (var m in materials)
                if (Norm(m.Name) == n) return m.Id;
        }
        return null;
    }
}

/// <summary>One drawing op. Op: rect | shell | disc | heat.</summary>
public sealed class SceneOp
{
    public string Op { get; set; } = "rect";
    public string? Label { get; set; }
    /// <summary>Left / top edge (rect, shell, heat) or centre (disc), as a fraction of the grid.</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
    /// <summary>Optional width / height in metres; when &gt; 0 they replace W / H (e.g. a plate of fixed thickness).</summary>
    public double WM { get; set; }
    public double HM { get; set; }
    /// <summary>Shell wall thickness, m (at least one cell).</summary>
    public double ThicknessM { get; set; } = 0.02;
    /// <summary>Disc radius, m.</summary>
    public double RadiusM { get; set; } = 0.05;
    /// <summary>Material names in order of preference; the first one the model has wins.</summary>
    public List<string> Material { get; set; } = new();
    /// <summary>Heat op: temperature change, K.</summary>
    public double DeltaK { get; set; }

    internal void Apply(ISimHarness sim, GridInfo g, SceneLoadReport report, double margin = 0, double scale = 1)
    {
        string what = Label ?? Op;
        double fx = margin + X * scale, fy = margin + Y * scale;
        double w = W * scale, h = H * scale;
        double wM = WM * scale, hM = HM * scale;
        double thickM = ThicknessM * scale, radM = RadiusM * scale;
        int? matId = null;
        if (Op != "heat")
        {
            matId = WorkbenchScene.MatchMaterial(sim.Materials, Material);
            if (matId == null)
            {
                report.Warnings.Add($"{what}: model has none of [{string.Join(", ", Material)}]; skipped");
                return;
            }
            string got = sim.Materials.First(m => m.Id == matId).Name;
            if (Material.Count > 0 && !string.Equals(got, Material[0], StringComparison.OrdinalIgnoreCase))
                report.Substitutions.Add($"{what}: {Material[0]} -> {got}");
        }

        int x0 = (int)Math.Round(fx * g.Width), y0 = (int)Math.Round(fy * g.Height);
        int x1 = wM > 0 ? x0 + Math.Max(1, (int)Math.Round(wM / g.CellSizeM)) : (int)Math.Round((fx + w) * g.Width);
        int y1 = hM > 0 ? y0 + Math.Max(1, (int)Math.Round(hM / g.CellSizeM)) : (int)Math.Round((fy + h) * g.Height);
        int t = Math.Max(1, (int)Math.Round(thickM / g.CellSizeM));
        Func<int, int, bool> inside = Op switch
        {
            "rect" or "heat" => (x, y) => true,
            "shell" => (x, y) => x < x0 + t || x >= x1 - t || y < y0 + t || y >= y1 - t,
            "disc" => DiscTest(g, fx, fy, radM, out x0, out y0, out x1, out y1),
            _ => throw new InvalidDataException($"unknown scene op '{Op}'"),
        };
        x0 = Math.Clamp(x0, 0, g.Width); x1 = Math.Clamp(x1, 0, g.Width);
        y0 = Math.Clamp(y0, 0, g.Height); y1 = Math.Clamp(y1, 0, g.Height);
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                if (!inside(x, y)) continue;
                report.CellsPainted += Op == "heat"
                    ? sim.Paint(PaintOp.Heat(x, y, 0, DeltaK))
                    : sim.Paint(PaintOp.Material(x, y, 0, matId!.Value));
            }
    }

    private static Func<int, int, bool> DiscTest(GridInfo g, double x, double y, double radiusM, out int x0, out int y0, out int x1, out int y1)
    {
        double cx = x * g.Width, cy = y * g.Height, r = Math.Max(0.5, radiusM / g.CellSizeM);
        x0 = (int)Math.Floor(cx - r); x1 = (int)Math.Ceiling(cx + r) + 1;
        y0 = (int)Math.Floor(cy - r); y1 = (int)Math.Ceiling(cy + r) + 1;
        return (x, y) => (x + 0.5 - cx) * (x + 0.5 - cx) + (y + 0.5 - cy) * (y + 0.5 - cy) <= r * r;
    }
}

public sealed class SceneLoadReport
{
    public string? CanvasScene { get; set; }
    /// <summary>Set when an official scene was loaded by the sim itself (no painting).</summary>
    public bool Native { get; set; }
    public string? OfficialScene { get; set; }
    public int CellsPainted { get; set; }
    public List<string> Warnings { get; } = new();
    public List<string> Substitutions { get; } = new();

    public override string ToString()
    {
        var parts = new List<string>();
        if (Native) parts.Add($"official scene '{OfficialScene}' loaded natively");
        if (CanvasScene != null) parts.Add($"painted {CellsPainted} cells on canvas '{CanvasScene}'");
        if (Substitutions.Count > 0) parts.Add("substituted: " + string.Join("; ", Substitutions));
        if (Warnings.Count > 0) parts.Add("warnings: " + string.Join("; ", Warnings));
        return string.Join(". ", parts);
    }
}

/// <summary>Builds the grouped scene list for a model and loads entries from it.</summary>
public static class SceneCatalog
{
    public static List<SceneEntry> Build(ISimHarness sim, ModelEntry model, IReadOnlyList<WorkbenchScene> neutral, IReadOnlyList<SceneSpec>? official = null)
    {
        var wbIds = new HashSet<string>(model.WorkbenchSceneIds, StringComparer.Ordinal);
        var list = new List<SceneEntry>();
        foreach (var s in sim.Scenes)
            if (!wbIds.Contains(s.Id))
                list.Add(new SceneEntry(s.Id, s.Id, s.Description, SceneSource.Model, null));
        foreach (var s in sim.Scenes)
            if (wbIds.Contains(s.Id))
                list.Add(new SceneEntry(s.Id, s.Id, s.Description, SceneSource.Workbench, null));
        if (model.CanvasScene != null && sim.Scenes.Any(s => s.Id == model.CanvasScene))
            foreach (var n in neutral)
                list.Add(new SceneEntry(SceneEntry.NeutralPrefix + n.Id, n.Id, n.Description, SceneSource.Workbench, n));
        if (official != null && (sim.SupportsSceneSpec || model.CanvasScene != null && sim.Scenes.Any(s => s.Id == model.CanvasScene)))
            foreach (var o in official)
                list.Add(new SceneEntry(SceneEntry.OfficialPrefix + o.Id, o.Id, o.Description, SceneSource.Workbench, null, o));
        return list;
    }

    /// <summary>Find an entry by key, or by bare id (scenario files name scenes by id).</summary>
    public static SceneEntry? Find(IReadOnlyList<SceneEntry> scenes, string keyOrId) =>
        scenes.FirstOrDefault(s => s.Key == keyOrId)
        ?? scenes.FirstOrDefault(s => s.Key == SceneEntry.OfficialPrefix + keyOrId)
        ?? scenes.FirstOrDefault(s => s.Id == keyOrId);

    /// <summary>
    /// For scenario files, which name scenes by bare id: an official v2 scene wins over a model scene with the same id
    /// (the UI selects by key, so it still reaches the model's own scene).
    /// </summary>
    public static SceneEntry? FindForScenario(IReadOnlyList<SceneEntry> scenes, string id) =>
        scenes.FirstOrDefault(s => s.Key == SceneEntry.OfficialPrefix + id) ?? Find(scenes, id);

    /// <summary>The note a model without the ambient-air boundary gets when it loads a "boundary": "ambient" scene.</summary>
    public const string AmbientUnsupported = "this model has no ambient-air boundary: the grid edges are vacuum, so open air drains out";

    /// <summary>A scene asks for ambient-air edges (SceneSpec.Boundary) but the sim does not support them: it loaded the
    /// scene with its usual vacuum edges. Say so in the load report.</summary>
    public static void NoteAmbient(ISimHarness sim, SceneSpec spec, SceneLoadReport report)
    {
        if (spec.AmbientBoundary && !sim.SupportsAmbientBoundary) report.Warnings.Add(AmbientUnsupported);
    }

    /// <summary>Load a scene entry. Runs model code: call on the sim thread.</summary>
    public static SceneLoadReport? Load(ISimHarness sim, ModelEntry model, SceneEntry entry)
    {
        if (entry.Official != null)
        {
            // Optional materials (glass) the model lacks are replaced by their stand-in (ceramic).
            var subs = new List<string>();
            var spec = V2Materials.WithFallbacks(entry.Official, sim.Materials, subs);
            if (sim.SupportsSceneSpec)
            {
                if (!sim.TryLoadSceneSpec(spec, out string? err))
                    throw new InvalidOperationException($"{model.DisplayName} could not load official scene '{entry.Id}': {err}");
                var native = new SceneLoadReport { Native = true, OfficialScene = entry.Id };
                foreach (var sub in subs) native.Substitutions.Add(sub);
                NoteAmbient(sim, entry.Official, native);
                return native;
            }
            var painted = SpecPainter.Apply(sim, spec, model.CanvasScene ?? throw new InvalidOperationException($"{model.Name} has no canvasScene and no TryLoadSceneSpec"));
            NoteAmbient(sim, entry.Official, painted);
            return painted;
        }
        if (entry.Neutral == null)
        {
            sim.LoadScene(entry.Id);
            return null;
        }
        return entry.Neutral.Apply(sim, model.CanvasScene ?? throw new InvalidOperationException($"{model.Name} has no canvasScene"));
    }
}
